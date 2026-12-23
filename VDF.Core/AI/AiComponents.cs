// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using VDF.Core.Utils;

namespace VDF.Core.AI {
	public enum AiComponentsState { Missing, RuntimeMissing, ModelMissing, Ready, Unsupported }

	public readonly record struct AiDownloadProgress(string Step, long BytesDone, long? BytesTotal);

	/// <summary>
	/// Locates and downloads the two components AI matching needs: the ONNX Runtime library
	/// and the DINOv2-small embedding model. Nothing is bundled with VDF releases, the FFmpeg
	/// pattern: opt-in download on first use into <c>{StateFolder}/ai</c>. Every file is pinned
	/// by SHA256, so it does not matter which of its sources delivered it. Under Native AOT the
	/// OnnxRuntime *Managed* wrapper is pure P/Invoke; a DllImport resolver points its
	/// "onnxruntime" import at the downloaded library, so no native lib has to sit next to the
	/// executable.
	/// </summary>
	public static partial class AiComponents {
		/// <summary>
		/// Pinned ONNX Runtime version. Must match the Microsoft.ML.OnnxRuntime.Managed
		/// PackageReference. To move to another version: check the signature of Microsoft's
		/// NuGet package (dotnet nuget verify), build the mirror archives from it (the
		/// platform's library plus onnxruntime-LICENSE.txt and onnxruntime-ThirdPartyNotices.txt
		/// in one zip), upload them to the ai-models-v1 release and renew every hash in
		/// <see cref="RuntimePackages"/>. Recheck VcRuntimeLibraries as well,
		/// and docs/Privacy.md in the ONNX Runtime repo for what it sends and how to stop it
		/// (<see cref="DisableRuntimeTelemetry"/>).
		/// </summary>
		public const string RuntimeVersion = "1.32.0";

		/// <param name="Library">The library's name in both archives and in <see cref="AiFolder"/>.</param>
		/// <param name="MirrorSha256">Hash of onnxruntime-{platform}-{version}.zip on the VDF repo.</param>
		/// <param name="MicrosoftArchive">Name of the release archive on microsoft/onnxruntime.</param>
		internal sealed record RuntimePackage(string Library, string MirrorSha256, string MicrosoftArchive, string MicrosoftSha256);

		/// <summary>
		/// The platforms ONNX Runtime still has a library for. Intel Macs are not among them
		/// since version 1.24, so VDF runs there without AI matching.
		/// </summary>
		internal static readonly IReadOnlyDictionary<string, RuntimePackage> RuntimePackages = new Dictionary<string, RuntimePackage> {
			["win-x64"] = new("onnxruntime.dll",
				"ef783d2b94f2b83ca309b7220005f808002927443b559220ae5782d798244aad",
				$"onnxruntime-win-x64-{RuntimeVersion}.zip",
				"aaa1d04fcf86bd31e84b90bc0cbde80e632bd0720dcc5d8ba05c4fe45c09d127"),
			["win-arm64"] = new("onnxruntime.dll",
				"9c06f469b38c24b223e22377765682ab85b2145bbe987b4e6ccfe404f7ceed79",
				$"onnxruntime-win-arm64-{RuntimeVersion}.zip",
				"5eacf4eb3bee0cc99e280ddef563c90c561de61b1e08809fe648922326e3ce50"),
			["linux-x64"] = new("libonnxruntime.so",
				"b33c241a12615933b5c1ccc867ca1a1ad76b9f6e18820f3f78b2421a5028a1f1",
				$"onnxruntime-linux-x64-{RuntimeVersion}.tgz",
				"bb169b7e374731730d2ae406fb39de7be4b315f413a9132efe896261c31bb503"),
			["linux-arm64"] = new("libonnxruntime.so",
				"225904ab3f4f1cdfda0defdd0f024da6d3badca49b8526795e289616d9cbedd9",
				$"onnxruntime-linux-aarch64-{RuntimeVersion}.tgz",
				"81a46251dd90da4122f4b9ceb4433f836fbc79ee1eddffca7c09033af81a1939"),
			["osx-arm64"] = new("libonnxruntime.dylib",
				"297d913802fef37f59cb82165bd2ea3cc010db47097b96260ab38c5fde6ec7b0",
				$"onnxruntime-osx-arm64-{RuntimeVersion}.tgz",
				"8ddca23f532b9d4fbb279ba9b08dab6c0ac94fdc9aec2eb44a1db7049216c043"),
		};

		public const string ModelFileName = "dinov2-small-int8.onnx";
		/// <summary>SHA256 of the model file (Xenova/dinov2-small ONNX export, quantized, Apache-2.0).</summary>
		public const string ModelSha256 = "3afdc8bc63b50558d6e5770f5b799bb82455c2311183a2de43803f343a29d917";
		// Primary: mirrored release asset on the VDF repo (stable bytes, hash-pinned).
		// Fallback: the upstream HuggingFace export the mirror was taken from.
		const string MirrorUrl = "https://github.com/0x90d/videoduplicatefinder/releases/download/ai-models-v1/";
		const string ModelFallbackUrl = "https://huggingface.co/Xenova/dinov2-small/resolve/main/onnx/model_quantized.onnx";
		const string VersionMarkerFileName = "runtime.version";

		public static string AiFolder => TestAiFolder.Value ?? Path.Combine(CoreUtils.StateFolder, "ai");
		public static string ModelPath => TestOverrideModelPath ?? Path.Combine(AiFolder, ModelFileName);

		/// <summary>
		/// Test hook: points ModelPath at the checked-in tiny embedder and makes
		/// EnsureReady succeed, so suites exercise the AI pipeline without downloads
		/// (the native runtime comes from the test projects' full OnnxRuntime package).
		/// </summary>
		internal static string? TestOverrideModelPath;

		/// <summary>
		/// Test hook: redirects AiFolder for the calling test's async flow only. AsyncLocal
		/// rather than a static field because OnnxEmbedderTests load the real runtime in
		/// parallel and must not resolve it from another test's folder.
		/// </summary>
		internal static readonly AsyncLocal<string?> TestAiFolder = new();

		/// <summary>Test hook: stands in for the platform VDF runs on, e.g. "osx-x64".</summary>
		internal static readonly AsyncLocal<string?> TestPlatform = new();

		/// <summary>OS and architecture of this process, named as in <see cref="RuntimePackages"/>.</summary>
		static string Platform => TestPlatform.Value ??
			$"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

		/// <summary>False where ONNX Runtime has no library, so AI matching cannot be set up at all.</summary>
		public static bool IsSupported => RuntimePackages.ContainsKey(Platform);

		/// <summary>Why <see cref="IsSupported"/> is false, for the frontends without translations.</summary>
		public static string UnsupportedMessage =>
			(Platform == "osx-x64"
				? $"AI matching is not available on Macs with an Intel chip: ONNX Runtime {RuntimeVersion} no longer supports them. On a Mac with an Apple chip, use the osx-arm64 build of VDF."
				: $"AI matching is not available on this system: there is no ONNX Runtime {RuntimeVersion} for {Platform}.") +
			" Turn AI matching off to scan without it.";

		static bool resolverInstalled;
		static readonly object resolverLock = new();

		/// <summary>
		/// The Visual C++ runtime the pinned Windows build links dynamically (dumpbin
		/// /dependents of onnxruntime.dll 1.32.0). VDF itself is Native AOT and its FFmpeg
		/// is static, so machines without the redistributable run VDF fine until AI matching
		/// tries to load the runtime. Recheck when bumping RuntimeVersion.
		/// </summary>
		static readonly string[] VcRuntimeLibraries = { "VCRUNTIME140.dll", "VCRUNTIME140_1.dll", "MSVCP140.dll", "MSVCP140_1.dll" };

		public static AiComponentsState GetState() {
			if (!IsSupported) return AiComponentsState.Unsupported;
			bool runtime = FindRuntimeLibrary() != null && HasCurrentRuntimeVersion();
			bool model = File.Exists(ModelPath);
			if (runtime && model) return AiComponentsState.Ready;
			if (runtime) return AiComponentsState.ModelMissing;
			if (model) return AiComponentsState.RuntimeMissing;
			return AiComponentsState.Missing;
		}

		public static bool IsReady => GetState() == AiComponentsState.Ready;

		/// <summary>
		/// Throws with an actionable message when the components are not present, or when
		/// the runtime is present but cannot be loaded (the scan should fail at its start,
		/// not after the file list has been built).
		/// </summary>
		public static void EnsureReady() {
			if (TestOverrideModelPath != null)
				return;
			AiComponentsState state = GetState();
			if (state == AiComponentsState.Unsupported)
				throw new PlatformNotSupportedException(UnsupportedMessage);
			if (state != AiComponentsState.Ready)
				throw new InvalidOperationException(
					$"AI matching components are not available ({state}). " +
					$"Download them in Settings → Matching, or place onnxruntime {RuntimeVersion} and {ModelFileName} into '{AiFolder}'.");
			LoadRuntime();
		}

		static bool HasCurrentRuntimeVersion() {
			try {
				string marker = Path.Combine(AiFolder, VersionMarkerFileName);
				return File.Exists(marker) && File.ReadAllText(marker).Trim() == RuntimeVersion;
			}
			catch { return false; }
		}

		/// <summary>The downloaded ONNX Runtime library file, or null when absent.</summary>
		internal static string? FindRuntimeLibrary() {
			try {
				if (!Directory.Exists(AiFolder)) return null;
				// Windows: onnxruntime.dll — Linux: libonnxruntime.so.<ver> — macOS: libonnxruntime.<ver>.dylib
				return Directory.EnumerateFiles(AiFolder)
					.Where(f => {
						string name = Path.GetFileName(f);
						return name.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase) &&
							!name.Contains("providers", StringComparison.OrdinalIgnoreCase) &&
							(name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
							 name.Contains(".so", StringComparison.OrdinalIgnoreCase) ||
							 name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase));
					})
					.OrderByDescending(f => Path.GetFileName(f).Length) // prefer the fully-versioned real file over a bare symlink copy
					.FirstOrDefault();
			}
			catch { return null; }
		}

		/// <summary>
		/// Routes the Managed wrapper's "onnxruntime" DllImport to the downloaded library.
		/// Must run before the first OnnxRuntime native call (OnnxEmbedder does so).
		/// SetDllImportResolver may only be called once per assembly, hence the guard.
		/// </summary>
		internal static void EnsureResolverInstalled() {
			if (resolverInstalled) return;
			lock (resolverLock) {
				if (resolverInstalled) return;
				DisableRuntimeTelemetry();
				NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly,
					(name, _, _) => ResolveRuntimeImport(name, FindRuntimeLibrary()));
				resolverInstalled = true;
			}
		}

		/// <summary>
		/// ONNX Runtime reports its use to Microsoft unless told otherwise. The
		/// Linux and macOS libraries do that over HTTPS on their own and keep a device ID on disk
		/// (docs/Privacy.md in their repo), while VDF promises that nothing leaves the computer.
		/// This variable is their complete off switch, but they read it only once, when the runtime
		/// starts, so it has to be set before the library is loaded. The Windows library ignores it
		/// and only writes Windows trace events, which OnnxEmbedder turns off through the API.
		/// </summary>
		static void DisableRuntimeTelemetry() {
			Environment.SetEnvironmentVariable(TelemetryOffVariable, "1");
			// Outside Windows .NET keeps its own copy of the environment, which native code never sees.
			int result = OperatingSystem.IsWindows() ? 0
				: OperatingSystem.IsMacOS() ? SetEnvMac(TelemetryOffVariable, "1", 1)
				: SetEnvLinux(TelemetryOffVariable, "1", 1);
			if (result != 0)
				throw new InvalidOperationException($"Could not switch off the usage reports of ONNX Runtime (error {Marshal.GetLastPInvokeError()}), so it was not loaded.");
		}

		internal const string TelemetryOffVariable = "ORT_DISABLE_TELEMETRY";

		[LibraryImport("libc", EntryPoint = "setenv", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
		private static partial int SetEnvLinux(string name, string value, int overwrite);

		[LibraryImport("/usr/lib/libc.dylib", EntryPoint = "setenv", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
		private static partial int SetEnvMac(string name, string value, int overwrite);

		/// <summary>
		/// Loads the downloaded runtime before anything touches an OnnxRuntime type. A load
		/// failure inside the wrapper's static constructor would surface as a
		/// TypeInitializationException that stays cached for the rest of the process, so
		/// installing the missing piece would not help until VDF is restarted.
		/// </summary>
		internal static void LoadRuntime() {
			EnsureResolverInstalled();
			string? lib = FindRuntimeLibrary();
			if (lib != null)
				LoadRuntimeLibrary(lib);
		}

		/// <summary>
		/// The DllImport resolver. Nothing downloaded falls through to default probing (test
		/// runs ship the runtime next to their binaries). A download that will not load must
		/// NOT fall through: Windows has its own onnxruntime.dll in System32 (Windows ML), and
		/// default probing binds to that one. It is an older version, so the wrapper died with
		/// "Unable to find an entry point named 'OrtGetApiBase'" on older Windows builds and
		/// with an access violation on newer ones.
		/// </summary>
		internal static IntPtr ResolveRuntimeImport(string libraryName, string? downloadedLibrary) {
			if (!libraryName.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase) || downloadedLibrary == null)
				return IntPtr.Zero;
			return LoadRuntimeLibrary(downloadedLibrary);
		}

		// Loading an already loaded path just returns the same module, so no caching needed.
		static IntPtr LoadRuntimeLibrary(string lib) {
			try {
				return NativeLibrary.Load(lib);
			}
			catch (Exception e) when (e is DllNotFoundException or BadImageFormatException) {
				throw new InvalidOperationException(DescribeRuntimeLoadFailure(lib, e.Message, MissingVcRuntimeLibraries()), e);
			}
		}

		internal static string DescribeRuntimeLoadFailure(string lib, string reason, IReadOnlyList<string> missingVcRuntime) {
			string message = $"ONNX Runtime {RuntimeVersion} could not be loaded from '{lib}': {reason}";
			if (missingVcRuntime.Count == 0)
				return message;
			string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
			return message + Environment.NewLine +
				$"The Microsoft Visual C++ Redistributable is missing or outdated (not found: {string.Join(", ", missingVcRuntime)}). " +
				$"Install the current one from https://aka.ms/vc14/vc_redist.{arch}.exe and restart VDF.";
		}

		/// <summary>The VC++ runtime libraries the Windows runtime needs that the OS cannot find.</summary>
		internal static List<string> MissingVcRuntimeLibraries() {
			var missing = new List<string>();
			if (!OperatingSystem.IsWindows())
				return missing;
			foreach (string dll in VcRuntimeLibraries) {
				if (NativeLibrary.TryLoad(dll, out IntPtr handle))
					NativeLibrary.Free(handle);
				else
					missing.Add(dll);
			}
			return missing;
		}

		internal readonly record struct DownloadSource(Uri Url, string Sha256);

		/// <summary>
		/// Where the runtime for a platform comes from. First the mirror on the VDF repo, built from
		/// Microsoft's signed NuGet package: it holds only the library VDF loads and its license
		/// texts, a tenth of the Windows archive. Then Microsoft's own release, which was offline
		/// for three weeks in November 2026 (#956).
		/// </summary>
		internal static IReadOnlyList<DownloadSource> GetRuntimeSources(string platform) {
			RuntimePackage package = RuntimePackages[platform];
			return new DownloadSource[] {
				new(new Uri($"{MirrorUrl}onnxruntime-{platform}-{RuntimeVersion}.zip"), package.MirrorSha256),
				new(new Uri($"https://github.com/microsoft/onnxruntime/releases/download/v{RuntimeVersion}/{package.MicrosoftArchive}"), package.MicrosoftSha256),
			};
		}

		/// <summary>Downloads whatever is missing (runtime and/or model). Safe to call when Ready.</summary>
		public static async Task DownloadAsync(IProgress<AiDownloadProgress>? progress, CancellationToken token) {
			if (!IsSupported)
				throw new PlatformNotSupportedException(UnsupportedMessage);
			Directory.CreateDirectory(AiFolder);
			using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };

			var downloads = new List<Func<CancellationToken, Task>>(2);
			if (FindRuntimeLibrary() == null || !HasCurrentRuntimeVersion())
				downloads.Add(ct => DownloadRuntimeAsync(http, progress, ct));
			if (!File.Exists(ModelPath))
				downloads.Add(ct => DownloadModelAsync(http, progress, ct));
			// Both at once shortens the first-use wait. Consumers already key progress off
			// AiDownloadProgress.Step.
			await RunDownloadsAsync(downloads, token);
		}

		/// <summary>
		/// Runs the given downloads concurrently. The first failure cancels the
		/// remaining downloads (no point finishing the sibling once the feature
		/// cannot become ready) and its exception surfaces — specifically NOT the
		/// sibling's induced OperationCanceledException, which Task.WhenAll would
		/// otherwise rethrow when the canceled task comes first in the list.
		/// </summary>
		internal static async Task RunDownloadsAsync(IReadOnlyList<Func<CancellationToken, Task>> downloads, CancellationToken token) {
			if (downloads.Count == 0)
				return;
			if (downloads.Count == 1) {
				await downloads[0](token);
				return;
			}
			using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
			List<Task> tasks = downloads.Select(RunOne).ToList();
			async Task RunOne(Func<CancellationToken, Task> download) {
				try {
					await download(linkedCts.Token);
				}
				catch {
					linkedCts.Cancel();
					throw;
				}
			}
			try {
				await Task.WhenAll(tasks);
			}
			catch when (!token.IsCancellationRequested) {
				foreach (Task t in tasks) {
					Exception? real = t.Exception?.InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException);
					if (real != null)
						System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(real).Throw();
				}
				throw;
			}
		}

		/// <summary>
		/// Downloads from the first source that delivers the pinned bytes and returns the file.
		/// A source that fails, or delivers anything else, is skipped; the last one's error surfaces.
		/// </summary>
		internal static async Task<string> DownloadVerifiedAsync(HttpClient http, IReadOnlyList<DownloadSource> sources,
			Func<DownloadSource, string> destination, string step, IProgress<AiDownloadProgress>? progress, CancellationToken token) {
			for (int i = 0; ; i++) {
				DownloadSource source = sources[i];
				string path = destination(source);
				try {
					await DownloadUtils.DownloadFileAsync(http, source.Url, path, step,
						(done, total) => progress?.Report(new AiDownloadProgress(step, done, total)), token);
					string hash;
					await using (FileStream file = File.OpenRead(path))
						hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
					if (!hash.Equals(source.Sha256, StringComparison.OrdinalIgnoreCase))
						throw new IOException($"{step} download failed the integrity check (SHA256 {hash}, expected {source.Sha256}).");
					return path;
				}
				catch (Exception e) when (i < sources.Count - 1 && !token.IsCancellationRequested) {
					Logger.Instance.Info($"{step}: {source.Url} did not work ({e.Message}), trying {sources[i + 1].Url}.");
				}
			}
		}

		static async Task DownloadRuntimeAsync(HttpClient http, IProgress<AiDownloadProgress>? progress, CancellationToken token) {
			string platform = Platform;
			// Per-attempt temp dir: a fixed shared path let two VDF processes (GUI + CLI,
			// or Web + CLI in one container) clobber each other's in-progress download —
			// FileShare.None collisions, or one process's cleanup deleting the other's files.
			string tempRoot = Path.Combine(Path.GetTempPath(), $"VDF.AiDownload.{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempRoot);
			try {
				string archive = await DownloadVerifiedAsync(http, GetRuntimeSources(platform),
					source => Path.Combine(tempRoot, Path.GetFileName(source.Url.LocalPath)),
					$"ONNX Runtime {RuntimeVersion}", progress, token);
				token.ThrowIfCancellationRequested();
				InstallRuntime(archive, RuntimePackages[platform].Library, AiFolder);
			}
			finally {
				try { Directory.Delete(tempRoot, true); } catch { }
			}
		}

		/// <summary>
		/// Puts the library and its license texts from either archive into <paramref name="folder"/>.
		/// Only the one file VDF loads: Microsoft's archives also hold import libraries, debug
		/// symbols and, on Linux and macOS, the same library under three names.
		/// </summary>
		internal static void InstallRuntime(string archivePath, string libraryName, string folder) {
			string extractDir = archivePath + ".extracted";
			Directory.CreateDirectory(extractDir);
			ArchiveUtils.Extract(archivePath, extractDir,
				archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ArchiveKind.Zip : ArchiveKind.TarGz);

			string? Find(params string[] names) => names
				.SelectMany(name => Directory.EnumerateFiles(extractDir, name, SearchOption.AllDirectories))
				.FirstOrDefault();
			string library = Find(libraryName)
				?? throw new IOException($"No {libraryName} in the ONNX Runtime archive ({Path.GetFileName(archivePath)}).");

			// Purge any previously installed runtime BEFORE copying: older VDF versions kept
			// Microsoft's file names, which carry the version (libonnxruntime.so.1.23.2), so
			// FindRuntimeLibrary could keep loading the stale one while the marker claims the
			// new version. The marker goes first: without it, an interrupted install counts as
			// missing instead of Ready.
			File.Delete(Path.Combine(folder, VersionMarkerFileName));
			foreach (string old in Directory.EnumerateFiles(folder)) {
				if (Path.GetFileName(old).Contains("onnxruntime", StringComparison.OrdinalIgnoreCase))
					try { File.Delete(old); } catch { /* loaded/locked — overwritten below */ }
			}

			File.Copy(library, Path.Combine(folder, libraryName), overwrite: true);
			foreach (string text in new[] { "LICENSE", "ThirdPartyNotices" }) {
				string target = $"onnxruntime-{text}.txt";
				if (Find(target, $"{text}.txt", text) is { } source)
					File.Copy(source, Path.Combine(folder, target), overwrite: true);
			}
			File.WriteAllText(Path.Combine(folder, VersionMarkerFileName), RuntimeVersion);
		}

		static async Task DownloadModelAsync(HttpClient http, IProgress<AiDownloadProgress>? progress, CancellationToken token) {
			// Unique temp name for the same two-process reason as the runtime download;
			// the final File.Move is atomic either way.
			string tempPath = ModelPath + $".{Guid.NewGuid():N}.download";
			var sources = new DownloadSource[] {
				new(new Uri(MirrorUrl + ModelFileName), ModelSha256),
				new(new Uri(ModelFallbackUrl), ModelSha256),
			};
			try {
				await DownloadVerifiedAsync(http, sources, _ => tempPath, "AI model", progress, token);
				File.Move(tempPath, ModelPath, overwrite: true);
			}
			finally {
				try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
			}
		}

	}
}
