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

using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FFmpeg.AutoGen;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;

namespace VDF.Core.FFTools {
	internal enum FfmpegDownloadPhase { Downloading, Verifying, Extracting }

	internal readonly record struct FfmpegDownloadProgress(FfmpegDownloadPhase Phase, string DisplayName, long BytesDone, long? BytesTotal);

	internal sealed record FfmpegDownloadPlan(Uri DownloadUrl, string ArchiveFileName, ArchiveKind ArchiveKind, string DisplayName);

	/// <summary>
	/// Downloads and installs the shared FFmpeg/FFprobe build matching the compiled-in
	/// FFmpeg.AutoGen binding version. One implementation for every frontend — the GUI
	/// and the Web UI previously each carried a full copy of this logic, and only the
	/// AI component downloader had the mid-transfer stall guard.
	/// </summary>
	internal static partial class FfmpegDownloader {
		internal const long MaxDownloadBytes = 500 * 1024 * 1024; // 500 MB safety cap

		internal enum DownloadOS { Windows, Linux, OSX }

		const string BtbNRepo = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/";
		/// <summary>Names every file of the release with its hash, so it also tells which versions there are.</summary>
		const string ChecksumFileName = "checksums.sha256";

		/// <summary>The FFmpeg major version the compiled FFmpeg.AutoGen binding expects, or 0 when unknown.</summary>
		internal static int MapToFfmpegMajor(int avcodecMajor, int avformatMajor, int avutilMajor) {
			int[] majors = { avcodecMajor, avformatMajor, avutilMajor };
			int want = 0;
			foreach (var m in majors) {
				int v = m switch {
					63 => 9,
					62 => 8,
					61 => 7,
					60 => 6,
					59 => 5,
					58 => 4,
					_ => 0
				};
				if (v > want) want = v;
			}
			return want;
		}

		internal static string VersionTagForMajor(int ffMajor) => ffMajor switch {
			// Only the fallback for when BtbN's file list cannot be read: they publish the
			// latest minor per major and drop the one before, so any version written down
			// here stops existing sooner or later (8.0 did, then 9.0).
			// FindDownloadPlansAsync asks the list.
			9 => "9.1",
			8 => "8.1",
			7 => "7.1",
			6 => "6.1",
			5 => "5.1",
			_ => "7.1"
		};

		static int BindingMajor => MapToFfmpegMajor(
			ffmpeg.LIBAVCODEC_VERSION_MAJOR, ffmpeg.LIBAVFORMAT_VERSION_MAJOR, ffmpeg.LIBAVUTIL_VERSION_MAJOR);

		static DownloadOS? CurrentOS =>
			RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? DownloadOS.Windows :
			RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? DownloadOS.Linux :
			RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? DownloadOS.OSX :
			null;

		/// <summary>Whether there is a download for this system at all, without asking the network which version it is.</summary>
		internal static List<FfmpegDownloadPlan> GetDownloadPlans() =>
			CurrentOS is { } os
				? GetDownloadPlans(os, RuntimeInformation.ProcessArchitecture, VersionTagForMajor(BindingMajor))
				: new List<FfmpegDownloadPlan>();

		/// <summary>
		/// What to download, for the newest minor version published of <paramref name="ffMajor"/>.
		/// Every minor of a major has the same library versions, so the binding loads any of them.
		/// </summary>
		internal static async Task<List<FfmpegDownloadPlan>> FindDownloadPlansAsync(HttpClient http, DownloadOS os, Architecture arch, int ffMajor, CancellationToken token) {
			List<FfmpegDownloadPlan> fallback = GetDownloadPlans(os, arch, VersionTagForMajor(ffMajor));
			if (fallback.Count == 0)
				return fallback;
			string listing;
			try {
				listing = await GetChecksumListingAsync(http, new Uri(BtbNRepo + ChecksumFileName), token);
			}
			catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !token.IsCancellationRequested) {
				Logger.Instance.Warn($"FFmpeg download: could not read which versions are available ({ex.Message}), trying {fallback[0].DisplayName}");
				return fallback;
			}
			var published = PublishedVersion().Matches(listing)
				.Where(m => m.Groups["major"].Value == ffMajor.ToString(CultureInfo.InvariantCulture))
				.Select(m => int.Parse(m.Groups["minor"].Value, CultureInfo.InvariantCulture))
				.Distinct()
				.OrderDescending()
				.Select(minor => GetDownloadPlans(os, arch, string.Create(CultureInfo.InvariantCulture, $"{ffMajor}.{minor}")))
				// A version can be there for some systems only while its builds are being uploaded.
				.FirstOrDefault(plans => TryParseExpectedChecksum(listing, plans[0].ArchiveFileName) != null);
			if (published != null)
				return published;
			Logger.Instance.Warn($"FFmpeg download: no FFmpeg {ffMajor} build for this system is listed, trying {fallback[0].DisplayName}");
			return fallback;
		}

		[GeneratedRegex(@"ffmpeg-n(?<major>[0-9]{1,3})\.(?<minor>[0-9]{1,3})-latest-")]
		private static partial Regex PublishedVersion();

		/// <summary>
		/// What BtbN publishes as shared builds: win64, winarm64, linux64 and linuxarm64 (the
		/// 32-bit and armhf builds stopped before 8.1). There is no shared macOS build anywhere
		/// (yt-dlp's FFmpeg-Builds README: "There are currently no MacOS builds"), so macOS gets
		/// no plan and the frontends point to Homebrew instead.
		/// </summary>
		internal static List<FfmpegDownloadPlan> GetDownloadPlans(DownloadOS os, Architecture arch, string versionTag) {
			(string Rid, ArchiveKind Kind, string Repo, string Display)? pick = os switch {
				DownloadOS.Windows => arch switch {
					Architecture.X64 => ("win64", ArchiveKind.Zip, BtbNRepo, "Windows x64"),
					Architecture.Arm64 => ("winarm64", ArchiveKind.Zip, BtbNRepo, "Windows ARM64"),
					_ => ((string, ArchiveKind, string, string)?)null
				},
				DownloadOS.Linux => arch switch {
					Architecture.X64 => ("linux64", ArchiveKind.TarXz, BtbNRepo, "Linux x64"),
					Architecture.Arm64 => ("linuxarm64", ArchiveKind.TarXz, BtbNRepo, "Linux ARM64"),
					_ => ((string, ArchiveKind, string, string)?)null
				},
				_ => null
			};
			if (pick == null)
				return new List<FfmpegDownloadPlan>();
			(string rid, ArchiveKind kind, string repo, string display) = pick.Value;
			string ext = kind == ArchiveKind.Zip ? "zip" : "tar.xz";
			string file = $"ffmpeg-n{versionTag}-latest-{rid}-gpl-shared-{versionTag}.{ext}";
			return new List<FfmpegDownloadPlan> {
				new(new Uri(repo + file), file, kind, $"{display} ({versionTag})")
			};
		}

		/// <summary>
		/// Downloads, verifies, extracts and installs FFmpeg/FFprobe into the app folder.
		/// Returns the bin target folder on success. Throws PlatformNotSupportedException
		/// when no build exists for this platform/architecture, the last
		/// HttpRequestException when every plan's download failed, and lets extraction/
		/// installation errors (IOException, UnauthorizedAccessException, checksum
		/// mismatch) propagate — callers map those onto their own user messaging.
		/// </summary>
		internal static async Task<string> DownloadAndInstallAsync(IProgress<FfmpegDownloadProgress>? progress, CancellationToken token) {
			if (GetDownloadPlans().Count == 0)
				throw new PlatformNotSupportedException("No FFmpeg download is available for this platform/architecture.");

			using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
			List<FfmpegDownloadPlan> plans = await FindDownloadPlansAsync(http, CurrentOS!.Value, RuntimeInformation.ProcessArchitecture, BindingMajor, token);
			HttpRequestException? lastHttpError = null;
			foreach (FfmpegDownloadPlan plan in plans) {
				// Per-attempt temp dir: a fixed shared path let two VDF processes clobber
				// each other's in-progress download (same hardening as the AI downloader).
				string tempRoot = Path.Combine(Path.GetTempPath(), $"VDF.FFmpegDownload.{Guid.NewGuid():N}");
				try {
					string downloadPath = Path.Combine(tempRoot, plan.ArchiveFileName);
					string extractDir = Path.Combine(tempRoot, "extracted");
					Directory.CreateDirectory(extractDir);

					try {
						await DownloadUtils.DownloadFileAsync(http, plan.DownloadUrl, downloadPath, plan.DisplayName,
							(done, total) => progress?.Report(new FfmpegDownloadProgress(FfmpegDownloadPhase.Downloading, plan.DisplayName, done, total)),
							token, MaxDownloadBytes);
						progress?.Report(new FfmpegDownloadProgress(FfmpegDownloadPhase.Verifying, plan.DisplayName, 0, null));
						await VerifyChecksumAsync(http, plan.DownloadUrl, downloadPath, plan.ArchiveFileName, token);
						progress?.Report(new FfmpegDownloadProgress(FfmpegDownloadPhase.Extracting, plan.DisplayName, 0, null));
						ArchiveUtils.Extract(downloadPath, extractDir, plan.ArchiveKind);
						return InstallFromExtracted(extractDir);
					}
					catch (HttpRequestException ex) {
						lastHttpError = ex; // try the next plan (if any)
					}
				}
				finally {
					try { Directory.Delete(tempRoot, true); } catch { }
				}
			}
			throw lastHttpError!;
		}

		static string InstallFromExtracted(string extractedFolder) {
			string targetFolder = Path.Combine(CoreUtils.CurrentFolder, "bin");
			Directory.CreateDirectory(targetFolder);
			string targetLibFolder = RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
				? Path.Combine(CoreUtils.CurrentFolder, "lib")
				: targetFolder;
			Directory.CreateDirectory(targetLibFolder);
			CopyFfmpegFiles(extractedFolder, targetFolder, targetLibFolder);
			RemoveOutdatedLibraries(new[] { targetFolder, targetLibFolder, CoreUtils.CurrentFolder });
			return targetFolder;
		}

		/// <summary>
		/// The new libraries are in place: drop the ones of another FFmpeg version from VDF's own
		/// folders, typically what an older VDF downloaded. Never touches folders VDF does not own.
		/// </summary>
		internal static void RemoveOutdatedLibraries(IEnumerable<string> folders) {
			foreach (string folder in folders.Distinct(StringComparer.Ordinal)) {
				var removed = FFmpegNative.NativeLibraryVersions.RemoveOtherMajors(folder, ffmpeg.LibraryVersionMap);
				if (removed.Count > 0)
					Logger.Instance.Info($"Removed FFmpeg libraries of another version from {folder}: {string.Join(", ", removed)}");
			}
		}

		static void CopyFfmpegFiles(string sourceRoot, string targetFolder, string targetLibFolder) {
			string ffmpegName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ffmpeg.exe" : "ffmpeg";
			string ffprobeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ffprobe.exe" : "ffprobe";

			string? ffmpegPath = Directory.EnumerateFiles(sourceRoot, ffmpegName, SearchOption.AllDirectories).FirstOrDefault();
			string? ffprobePath = Directory.EnumerateFiles(sourceRoot, ffprobeName, SearchOption.AllDirectories).FirstOrDefault();

			if (ffmpegPath == null || ffprobePath == null)
				throw new FileNotFoundException("ffmpeg/ffprobe not found in the extracted archive.");

			string? binFolder = Path.GetDirectoryName(ffmpegPath);
			if (string.IsNullOrEmpty(binFolder))
				throw new DirectoryNotFoundException("Failed to locate ffmpeg folder in the archive.");

			foreach (var file in Directory.EnumerateFiles(binFolder)) {
				string fileName = Path.GetFileName(file);
				CopyFile(file, Path.Combine(targetFolder, fileName));
			}

			var libraryFiles = FFmpegHelper.GenerateLibraryFileNames();
			foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories)) {
				var fileName = Path.GetFileName(file);
				if (libraryFiles.Contains(fileName, StringComparer.OrdinalIgnoreCase)) {
					CopyFile(file, Path.Combine(targetLibFolder, fileName));
				}
			}
		}

		static void CopyFile(string sourcePath, string destinationPath) {
			string targetPath = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
				? FFToolsUtils.LongPathFix(destinationPath)
				: destinationPath;
			File.Copy(sourcePath, targetPath, true);
		}

		/// <summary>Extracts the hash for <paramref name="archiveFileName"/> from a GNU sha256sum listing, or null.</summary>
		internal static string? TryParseExpectedChecksum(string checksumText, string archiveFileName) {
			foreach (var line in checksumText.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
				// Format: "hash  filename" (GNU sha256sum)
				var parts = line.Split("  ", 2, StringSplitOptions.None);
				if (parts.Length == 2 && parts[1].Trim().Equals(archiveFileName, StringComparison.OrdinalIgnoreCase))
					return parts[0].Trim().ToLowerInvariant();
			}
			return null;
		}

		static async Task<string> GetChecksumListingAsync(HttpClient http, Uri url, CancellationToken token) {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
			cts.CancelAfter(TimeSpan.FromSeconds(30));
			return await http.GetStringAsync(url, cts.Token);
		}

		/// <summary>
		/// Best-effort integrity check: an unreachable or slow checksums.sha256 only logs
		/// a warning (the install must not depend on a second endpoint being up), but a
		/// present-and-mismatching hash aborts with InvalidOperationException.
		/// </summary>
		static async Task VerifyChecksumAsync(HttpClient http, Uri downloadUrl, string filePath, string archiveFileName, CancellationToken token) {
			// Derive checksums URL from download URL (same directory, different file)
			var checksumUrl = new Uri(downloadUrl, ChecksumFileName);
			try {
				string checksumText = await GetChecksumListingAsync(http, checksumUrl, token);

				string? expectedHash = TryParseExpectedChecksum(checksumText, archiveFileName);
				if (expectedHash == null) {
					Logger.Instance.Warn($"FFmpeg download: no checksum entry found for '{archiveFileName}', skipping verification");
					return;
				}

				await using var fs = File.OpenRead(filePath);
				var actualHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, token));

				if (actualHash != expectedHash)
					throw new InvalidOperationException(
						$"Checksum mismatch for '{archiveFileName}': expected {expectedHash}, got {actualHash}. The download may be corrupted or tampered with.");
			}
			catch (HttpRequestException) {
				Logger.Instance.Warn("FFmpeg download: could not fetch checksums.sha256, skipping verification");
			}
			catch (OperationCanceledException) when (!token.IsCancellationRequested) {
				// The 30 s fetch budget elapsed. Previously this bubbled up as a
				// TaskCanceledException and aborted the whole install, defeating the
				// best-effort intent — a slow checksum host must not block FFmpeg.
				Logger.Instance.Warn("FFmpeg download: checksum fetch timed out, skipping verification");
			}
		}
	}
}
