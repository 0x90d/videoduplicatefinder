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

using System.Runtime.InteropServices;
using VDF.Core.AI;

namespace VDF.Core.Tests.AI;

[Collection("DatabaseUtils")] // AiPartialVerificationScanTests redirects the same model path
public class AiComponentsTests {

	[Fact]
	public void RuntimeSources_AreTheMirrorThenMicrosoft_EachWithItsOwnPinnedHash() {
		var hashes = new List<string>();
		foreach (string platform in AiComponents.RuntimePackages.Keys) {
			var sources = AiComponents.GetRuntimeSources(platform);

			Assert.Equal(2, sources.Count);
			Assert.StartsWith("https://github.com/0x90d/videoduplicatefinder/releases/download/", sources[0].Url.AbsoluteUri);
			Assert.EndsWith($"/onnxruntime-{platform}-{AiComponents.RuntimeVersion}.zip", sources[0].Url.AbsoluteUri);
			Assert.StartsWith($"https://github.com/microsoft/onnxruntime/releases/download/v{AiComponents.RuntimeVersion}/", sources[1].Url.AbsoluteUri);
			Assert.EndsWith(platform.StartsWith("win") ? ".zip" : ".tgz", sources[1].Url.AbsoluteUri);
			hashes.AddRange(sources.Select(s => s.Sha256));
		}
		Assert.All(hashes, hash => Assert.Matches("^[0-9a-f]{64}$", hash));
		Assert.Equal(hashes.Count, hashes.Distinct().Count()); // a hash pasted into the wrong line
	}

	[Fact]
	public void ManagedWrapper_IsTheVersionTheDownloadIsPinnedTo() {
		string? version = typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly
			.GetCustomAttributes(false).OfType<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion;
		Assert.StartsWith(AiComponents.RuntimeVersion, version);
	}

	/// <summary>Answers every request from a table; anything else is a 404.</summary>
	sealed class FakeServer(Dictionary<string, byte[]> files) : HttpMessageHandler {
		public List<string> Requests { get; } = new();
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
			string url = request.RequestUri!.AbsoluteUri;
			Requests.Add(url);
			return Task.FromResult(files.TryGetValue(url, out byte[]? content)
				? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
				: new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
		}
	}

	const string Mirror = "https://mirror.test/a.bin", Origin = "https://origin.test/b.bin";
	static readonly byte[] Good = { 1, 2, 3 }, Tampered = { 1, 2, 4 };

	static async Task<(byte[]? content, Exception? error, List<string> requests)> Download(byte[]? mirror, byte[]? origin) {
		string folder = Directory.CreateTempSubdirectory("vdf-ai-download").FullName;
		var files = new Dictionary<string, byte[]>();
		if (mirror != null) files[Mirror] = mirror;
		if (origin != null) files[Origin] = origin;
		var server = new FakeServer(files);
		string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Good)).ToLowerInvariant();
		try {
			using var http = new HttpClient(server);
			string path = await AiComponents.DownloadVerifiedAsync(http,
				new AiComponents.DownloadSource[] { new(new Uri(Mirror), hash), new(new Uri(Origin), hash) },
				source => Path.Combine(folder, Path.GetFileName(source.Url.LocalPath)), "Test", null, CancellationToken.None);
			return (File.ReadAllBytes(path), null, server.Requests);
		}
		catch (Exception e) {
			return (null, e, server.Requests);
		}
		finally {
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task Download_FirstSourceWorks_TheSecondIsNotAsked() {
		var (content, _, requests) = await Download(mirror: Good, origin: Good);
		Assert.Equal(Good, content);
		Assert.Equal(new[] { Mirror }, requests);
	}

	[Theory]
	[InlineData(false)] // offline, as Microsoft's page in November 2026 (#956)
	[InlineData(true)]  // delivers something else than the pinned file
	public async Task Download_FirstSourceUnusable_TheSecondIsUsed(bool tampered) {
		var (content, _, requests) = await Download(mirror: tampered ? Tampered : null, origin: Good);
		Assert.Equal(Good, content);
		Assert.Equal(new[] { Mirror, Origin }, requests);
	}

	[Fact]
	public async Task Download_NoSourceDeliversThePinnedFile_Fails() {
		var (content, error, _) = await Download(mirror: Tampered, origin: Tampered);
		Assert.Null(content);
		Assert.Contains("integrity check", Assert.IsType<IOException>(error).Message);
	}

	/// <summary>A zip with the given entries, each holding its own name.</summary>
	static string Archive(string folder, params string[] entries) {
		string path = Path.Combine(folder, "runtime.zip");
		using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
		foreach (string entry in entries) {
			using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
			writer.Write(entry);
		}
		return path;
	}

	[Theory]
	[InlineData("onnxruntime.dll", "onnxruntime-LICENSE.txt", "onnxruntime-ThirdPartyNotices.txt")] // the mirror
	[InlineData("onnxruntime-win-x64-1/lib/onnxruntime.dll", "onnxruntime-win-x64-1/LICENSE", "onnxruntime-win-x64-1/ThirdPartyNotices.txt")] // Microsoft
	public void InstallRuntime_ReplacesTheOldRuntime_WithTheLibraryAndItsLicenseTexts(string library, string license, string notices) {
		string temp = Directory.CreateTempSubdirectory("vdf-ai-archive").FullName;
		string folder = Directory.CreateTempSubdirectory("vdf-ai-install").FullName;
		try {
			// What VDF 4.2.0 and older left behind, on whichever system.
			foreach (string old in new[] { "onnxruntime.dll", "onnxruntime.lib", "onnxruntime_providers_shared.dll", "libonnxruntime.so.1.23.2", "libonnxruntime.1.23.2.dylib" })
				File.WriteAllText(Path.Combine(folder, old), "old");
			File.WriteAllText(Path.Combine(folder, "runtime.version"), "1.23.2");
			File.WriteAllText(Path.Combine(folder, AiComponents.ModelFileName), "model");

			AiComponents.InstallRuntime(Archive(temp, library, license, notices,
				"onnxruntime-win-x64-1/lib/onnxruntime.lib", "onnxruntime-win-x64-1/lib/onnxruntime.pdb"), "onnxruntime.dll", folder);

			Assert.Equal(new[] { AiComponents.ModelFileName, "onnxruntime-LICENSE.txt", "onnxruntime-ThirdPartyNotices.txt", "onnxruntime.dll", "runtime.version" }.Order(StringComparer.Ordinal),
				Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
			Assert.Equal(library, File.ReadAllText(Path.Combine(folder, "onnxruntime.dll")));
			Assert.Equal(license, File.ReadAllText(Path.Combine(folder, "onnxruntime-LICENSE.txt")));
			AiComponents.TestAiFolder.Value = folder;
			Assert.Equal(AiComponentsState.Ready, AiComponents.GetState());
			Assert.Equal(Path.Combine(folder, "onnxruntime.dll"), AiComponents.FindRuntimeLibrary());
		}
		finally {
			AiComponents.TestAiFolder.Value = null;
			Directory.Delete(temp, true);
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public void InstallRuntime_ArchiveWithoutTheLibrary_LeavesTheOldRuntimeAlone() {
		string temp = Directory.CreateTempSubdirectory("vdf-ai-archive").FullName;
		string folder = Directory.CreateTempSubdirectory("vdf-ai-install").FullName;
		try {
			File.WriteAllText(Path.Combine(folder, "onnxruntime.dll"), "old");
			File.WriteAllText(Path.Combine(folder, "runtime.version"), "1.23.2");

			Assert.Throws<IOException>(() => AiComponents.InstallRuntime(Archive(temp, "readme.txt"), "onnxruntime.dll", folder));

			Assert.Equal("old", File.ReadAllText(Path.Combine(folder, "onnxruntime.dll")));
			Assert.True(File.Exists(Path.Combine(folder, "runtime.version")));
		}
		finally {
			Directory.Delete(temp, true);
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public void RuntimeOfAnOlderVdf_CountsAsMissing() {
		string folder = BrokenRuntimeFolder();
		File.WriteAllText(Path.Combine(folder, "runtime.version"), "1.23.2");
		File.WriteAllBytes(Path.Combine(folder, AiComponents.ModelFileName), new byte[16]);
		try {
			AiComponents.TestAiFolder.Value = folder;
			Assert.Equal(AiComponentsState.RuntimeMissing, AiComponents.GetState());
		}
		finally {
			AiComponents.TestAiFolder.Value = null;
			Directory.Delete(folder, true);
		}
	}

	[Theory]
	[InlineData("osx-x64", false)]
	[InlineData("osx-arm64", true)]
	[InlineData("win-x64", true)]
	[InlineData("win-arm64", true)]
	[InlineData("linux-x64", true)]
	[InlineData("linux-arm64", true)]
	public void IsSupported_EveryReleasePlatformExceptIntelMacs(string platform, bool expected) {
		AiComponents.TestPlatform.Value = platform;
		Assert.Equal(expected, AiComponents.IsSupported);
	}

	[Fact]
	public async Task IntelMac_SaysWhy_AndDownloadsNothing() {
		string folder = Path.Combine(Path.GetTempPath(), "vdf-ai-intel-" + Guid.NewGuid().ToString("N"));
		AiComponents.TestPlatform.Value = "osx-x64";
		AiComponents.TestAiFolder.Value = folder;

		Assert.Equal(AiComponentsState.Unsupported, AiComponents.GetState());
		Assert.False(AiComponents.IsReady);
		Assert.Contains("Intel", Assert.Throws<PlatformNotSupportedException>(AiComponents.EnsureReady).Message);
		var ex = await Assert.ThrowsAsync<PlatformNotSupportedException>(() => AiComponents.DownloadAsync(null, CancellationToken.None));
		Assert.Contains("Intel", ex.Message);
		Assert.False(Directory.Exists(folder));
	}

	[Fact]
	public void ModelSha256_IsPinned() {
		// The download verifies against this constant — a typo would brick the feature.
		Assert.Equal(64, AiComponents.ModelSha256.Length);
		Assert.All(AiComponents.ModelSha256, c => Assert.True(Uri.IsHexDigit(c)));
	}

	[Theory]
	[InlineData(false, false, false)]
	[InlineData(true, false, true)]
	[InlineData(false, true, true)]
	[InlineData(true, true, true)]
	public void NeedsAiComponents_TracksEveryAiFeature(bool union, bool partial, bool expected) {
		var settings = new Settings { UseAiMatching = union, EnableAiPartialDetection = partial };
		Assert.Equal(expected, settings.NeedsAiComponents);
	}

	[Fact]
	public void NeedsAiComponents_IsNotSerializedIntoSettingsJson() {
		// Computed gate only — persisting it would add a dead key that a hand-edited
		// settings file could set to a value the getter then silently contradicts.
		string json = System.Text.Json.JsonSerializer.Serialize(
			new Settings { UseAiMatching = true }, VDF.Core.Utils.CoreJsonContext.Default.Settings);
		Assert.DoesNotContain("NeedsAiComponents", json);
	}

	[Fact]
	public async Task RunDownloadsAsync_RunsDownloadsConcurrently() {
		// Each download only completes once the other has started — sequential
		// execution would deadlock here and trip the timeout.
		var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var bStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var downloads = new List<Func<CancellationToken, Task>> {
			async ct => { aStarted.SetResult(); await bStarted.Task.WaitAsync(ct); },
			async ct => { bStarted.SetResult(); await aStarted.Task.WaitAsync(ct); },
		};

		await AiComponents.RunDownloadsAsync(downloads, new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
	}

	[Fact]
	public async Task RunDownloadsAsync_FailureCancelsSiblingAndSurfacesTheRealError() {
		var siblingCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var downloads = new List<Func<CancellationToken, Task>> {
			// The sibling: runs "forever" until the failure cancels it. It is FIRST in
			// the list, so a naive Task.WhenAll await would rethrow its cancellation
			// instead of the real error below.
			async ct => {
				try { await Task.Delay(Timeout.Infinite, ct); }
				finally { siblingCanceled.TrySetResult(); }
			},
			ct => Task.FromException(new IOException("model corrupt")),
		};

		var ex = await Assert.ThrowsAsync<IOException>(() =>
			AiComponents.RunDownloadsAsync(downloads, CancellationToken.None));
		Assert.Equal("model corrupt", ex.Message);
		await siblingCanceled.Task.WaitAsync(TimeSpan.FromSeconds(10));
	}

	[Fact]
	public async Task RunDownloadsAsync_UserCancellationSurfacesAsCancellation() {
		using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
		var downloads = new List<Func<CancellationToken, Task>> {
			ct => Task.Delay(Timeout.Infinite, ct),
			ct => Task.Delay(Timeout.Infinite, ct),
		};

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
			AiComponents.RunDownloadsAsync(downloads, cts.Token));
	}

	/// <summary>A folder holding a runtime library file that will not load.</summary>
	static string BrokenRuntimeFolder() {
		string folder = Directory.CreateTempSubdirectory("vdf-ai-broken").FullName;
		string name = OperatingSystem.IsWindows() ? "onnxruntime.dll"
			: OperatingSystem.IsMacOS() ? $"libonnxruntime.{AiComponents.RuntimeVersion}.dylib"
			: $"libonnxruntime.so.{AiComponents.RuntimeVersion}";
		File.WriteAllBytes(Path.Combine(folder, name), new byte[4096]);
		return folder;
	}

	/// <summary>
	/// The reported crash: the downloaded runtime would not load (its Visual C++ runtime
	/// was missing), the resolver fell through to default probing, and that bound Windows'
	/// own older System32\onnxruntime.dll, which then failed with "Unable to find an entry
	/// point named 'OrtGetApiBase'" (or an access violation on newer Windows builds).
	/// </summary>
	[Fact]
	public void ResolveRuntimeImport_DownloadThatWillNotLoad_FailsInsteadOfFallingBackToAnotherOnnxRuntime() {
		string folder = BrokenRuntimeFolder();
		try {
			string lib = Directory.GetFiles(folder).Single();

			var ex = Assert.Throws<InvalidOperationException>(() => AiComponents.ResolveRuntimeImport("onnxruntime", lib));

			Assert.Contains(lib, ex.Message);
			Assert.Contains(AiComponents.RuntimeVersion, ex.Message);
		}
		finally {
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public void ResolveRuntimeImport_NothingDownloaded_FallsThroughToDefaultProbing() {
		// Test runs (and a runtime placed next to the executable) rely on default probing.
		Assert.Equal(IntPtr.Zero, AiComponents.ResolveRuntimeImport("onnxruntime", null));
		Assert.Equal(IntPtr.Zero, AiComponents.ResolveRuntimeImport("kernel32", @"C:\does\not\matter.dll"));
	}

	[Fact]
	public void EnsureReady_RuntimeThatWillNotLoad_FailsBeforeTheScanStarts() {
		string folder = BrokenRuntimeFolder();
		File.WriteAllText(Path.Combine(folder, "runtime.version"), AiComponents.RuntimeVersion);
		File.WriteAllBytes(Path.Combine(folder, AiComponents.ModelFileName), new byte[16]);
		try {
			AiComponents.TestAiFolder.Value = folder;
			// Every file is in place, so the settings page says Ready...
			Assert.Equal(AiComponentsState.Ready, AiComponents.GetState());

			// ...but the scan start (PrepareSearch / PrepareCompare) must stop with the reason.
			var ex = Assert.Throws<InvalidOperationException>(AiComponents.EnsureReady);
			Assert.Contains("could not be loaded", ex.Message);
		}
		finally {
			AiComponents.TestAiFolder.Value = null;
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public void DescribeRuntimeLoadFailure_NamesTheMissingVcRuntimeAndWhereToGetIt() {
		string message = AiComponents.DescribeRuntimeLoadFailure(@"C:\vdf\ai\onnxruntime.dll", "The specified module could not be found.",
			new[] { "VCRUNTIME140_1.dll", "MSVCP140_1.dll" });

		Assert.Contains(@"C:\vdf\ai\onnxruntime.dll", message);
		Assert.Contains("The specified module could not be found.", message);
		Assert.Contains("Visual C++ Redistributable", message);
		Assert.Contains("VCRUNTIME140_1.dll, MSVCP140_1.dll", message);
		Assert.Contains("https://aka.ms/vc14/vc_redist.", message);
	}

	[Fact]
	public void DescribeRuntimeLoadFailure_DoesNotBlameTheVcRuntimeWhenItIsInstalled() {
		string message = AiComponents.DescribeRuntimeLoadFailure("/state/ai/libonnxruntime.so.1.23.2", "invalid ELF header", Array.Empty<string>());

		Assert.Contains("invalid ELF header", message);
		Assert.DoesNotContain("Visual C++", message);
	}

	[Fact]
	public void MissingVcRuntimeLibraries_ReportsExactlyWhatTheSystemLacks() {
		List<string> missing = AiComponents.MissingVcRuntimeLibraries();

		if (!OperatingSystem.IsWindows()) {
			Assert.Empty(missing);
			return;
		}
		// No false alarms where the redistributable is installed (a misspelled name would
		// show up here), and every absent one is named.
		string[] expected = new[] { "VCRUNTIME140.dll", "VCRUNTIME140_1.dll", "MSVCP140.dll", "MSVCP140_1.dll" }
			.Where(dll => !File.Exists(Path.Combine(Environment.SystemDirectory, dll)))
			.ToArray();
		Assert.Equal(expected, missing);
	}

	[Fact]
	public void EnsureReady_HonorsTestOverride() {
		string? prev = AiComponents.TestOverrideModelPath;
		try {
			AiComponents.TestOverrideModelPath = @"D:\some\model.onnx";
			AiComponents.EnsureReady(); // must not throw
			Assert.Equal(@"D:\some\model.onnx", AiComponents.ModelPath);
		}
		finally {
			AiComponents.TestOverrideModelPath = prev;
		}
	}
}
