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

using System.Text.Json;
using VDF.Core;
using VDF.Core.ViewModels;

namespace VDF.CLI.Commands {
	/// <summary>Drives ScanEngine operations and bridges the async-void/event API to awaitable Tasks.</summary>
	internal static class ScanRunner {
		/// <summary>Runs StartSearch() then StartCompare() (the full pipeline).</summary>
		internal static async Task<HashSet<DuplicateItem>> RunScanAndCompareAsync(ScanEngine engine, CancellationToken ct) {
			await RunSearchAsync(engine, ct);
			return await RunCompareAsync(engine, ct);
		}

		/// <summary>
		/// Headless first-use download of the AI components (ONNX Runtime + model) when an
		/// AI option is enabled — the CLI counterpart of the GUI's download prompt. Must run
		/// before StartSearch, whose PrepareSearch fails fast on missing components.
		/// </summary>
		internal static async Task EnsureAiComponentsAsync(VDF.Core.Settings settings, CancellationToken ct) {
			if (!settings.NeedsAiComponents)
				return;
			if (VDF.Core.AI.AiComponents.IsReady)
				return;
			Console.Error.WriteLine($"[scan] Downloading AI components (ONNX Runtime {VDF.Core.AI.AiComponents.RuntimeVersion} + model, ~35 MB) to '{VDF.Core.AI.AiComponents.AiFolder}'...");
			// One line per ~5 MB, not per chunk — CI logs stay readable. Buckets are
			// per step: the runtime and model download concurrently, and a shared
			// counter would swallow whichever step reaches a bucket second.
			var lastReported = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
			var progress = new Progress<VDF.Core.AI.AiDownloadProgress>(p => {
				long bucket = p.BytesDone / (5 * 1024 * 1024);
				if (lastReported.TryGetValue(p.Step, out long prev) && prev == bucket) return;
				lastReported[p.Step] = bucket;
				Console.Error.WriteLine($"[scan]   {p.Step}: {p.BytesDone / (1024 * 1024)} MB{(p.BytesTotal.HasValue ? $" / {p.BytesTotal.Value / (1024 * 1024)} MB" : string.Empty)}");
			});
			await VDF.Core.AI.AiComponents.DownloadAsync(progress, ct);
			Console.Error.WriteLine("[scan] AI components ready.");
		}

		/// <summary>
		/// An AI option on a system without ONNX Runtime (Intel Macs): the error to print before
		/// the scan. Null when no AI option is on or AI matching works here.
		/// </summary>
		internal static string? AiProblem(VDF.Core.Settings settings) =>
			settings.NeedsAiComponents && !VDF.Core.AI.AiComponents.IsSupported
				? $"Error: {VDF.Core.AI.AiComponents.UnsupportedMessage}"
				: null;

		/// <summary>How the native-binding check looks for FFmpeg of another version; tests swap it.</summary>
		internal static Func<VDF.Core.FFTools.FFmpegNative.NativeLibraryMismatch?> FindNativeMismatch =
			VDF.Core.FFTools.FFmpegNative.NativeLibraryVersions.FindMismatch;

		/// <summary>
		/// --native-ffmpeg, but the FFmpeg libraries found are another version (typically an
		/// FFmpeg 8 left from before VDF moved to FFmpeg 9): the error to print before the scan,
		/// with the reason and both ways out. Null when the native binding was not asked for or
		/// nothing of another version is in the way.
		/// </summary>
		internal static string? NativeFfmpegProblem(VDF.Core.Settings settings) {
			if (!settings.UseNativeFfmpegBinding)
				return null;
			var mismatch = FindNativeMismatch();
			if (mismatch == null)
				return null;
			return $"Error: {VDF.Core.FFTools.FFmpegNative.FFmpegHelper.DescribeMismatch(mismatch)}{Environment.NewLine}" +
				$"Install the {mismatch.Needed} shared libraries next to vdf-cli (Windows and Linux: the gpl-shared build from " +
				"https://github.com/BtbN/FFmpeg-Builds/releases; macOS: brew upgrade ffmpeg), or run without --native-ffmpeg.";
		}

		/// <summary>
		/// Ctrl+C: the process ends as soon as the command returns, whatever the scan's threads are
		/// doing, so what they have finished is saved before.
		/// </summary>
		static void SaveAndStop(ScanEngine engine) {
			engine.SaveProgress();
			engine.Stop();
		}

		/// <summary>Runs StartSearch() only (enumerate files and build hashes).</summary>
		internal static async Task RunSearchAsync(ScanEngine engine, CancellationToken ct) {
			var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			engine.BuildingHashesDone += OnDone;
			engine.ScanAborted += OnAborted;
			ct.Register(() => { SaveAndStop(engine); tcs.TrySetCanceled(); });

			// searchAndCompare:false — the CLI drives comparison as a separate awaitable step
			// (RunCompareAsync). Letting StartSearch auto-chain into StartCompare would run the
			// comparison twice, and the two concurrent SaveDatabase calls crash on the temp
			// database file (#803).
			engine.StartSearch(searchAndCompare: false);
			await tcs.Task;
			// A stopped scan reports its hashes as done too; the comparison must not start then.
			ct.ThrowIfCancellationRequested();

			engine.BuildingHashesDone -= OnDone;
			engine.ScanAborted -= OnAborted;

			void OnDone(object? s, EventArgs e) => tcs.TrySetResult();
			void OnAborted(object? s, EventArgs e) => tcs.TrySetCanceled();
		}

		/// <summary>Runs StartCompare() only (assumes database already populated by a prior scan).</summary>
		internal static async Task<HashSet<DuplicateItem>> RunCompareAsync(ScanEngine engine, CancellationToken ct) {
			var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			engine.ScanDone += OnDone;
			engine.ScanAborted += OnAborted;
			ct.Register(() => { SaveAndStop(engine); tcs.TrySetCanceled(); });

			engine.StartCompare();
			await tcs.Task;

			engine.ScanDone -= OnDone;
			engine.ScanAborted -= OnAborted;

			return engine.Duplicates;

			void OnDone(object? s, EventArgs e) => tcs.TrySetResult();
			void OnAborted(object? s, EventArgs e) => tcs.TrySetCanceled();
		}

		internal static void WireProgress(ScanEngine engine) {
			engine.FilesEnumerated += (_, _) =>
				Console.Error.WriteLine("[scan] File enumeration complete.");

			engine.BuildingHashesDone += (_, _) =>
				Console.Error.WriteLine("[scan] Hashing complete.");

			engine.Progress += (_, e) => Console.Error.Write($"\r{FormatProgress(e)}    ");

			engine.ScanDone += (_, _) => {
				Console.Error.WriteLine();
				Console.Error.WriteLine("[scan] Comparison complete.");
			};

			engine.ScanAborted += (_, _) => {
				Console.Error.WriteLine();
				Console.Error.WriteLine("[scan] Aborted.");
			};
		}


		internal static string FormatProgress(ScanProgressSnapshot e) {
			string stage = string.IsNullOrEmpty(e.CurrentStage)
				? string.Empty
				: e.StageMax > 0 ? $"  ({e.CurrentStage} {e.StageCurrent}/{e.StageMax})" : $"  ({e.CurrentStage})";
			string path = TruncatePath(e.CurrentFile, 60);
			// The file list is still being built: how many files there will be is not known yet.
			if (e.MaxPosition <= 0)
				return $"[scan] {e.CurrentPosition} files  {path}{stage}";
			int pct = (int)(100L * e.CurrentPosition / e.MaxPosition);
			string eta = e.Remaining == TimeSpan.Zero ? "..." : e.Remaining.ToString(@"m\mss\s");
			return $"[{pct,3}%] {e.CurrentPosition}/{e.MaxPosition}  ETA {eta}  {path}{stage}";
		}

		internal static Settings LoadOrCreateSettings(FileInfo? settingsFile) {
			if (settingsFile == null || !settingsFile.Exists)
				return new Settings();

			try {
				var json = File.ReadAllText(settingsFile.FullName);
				return JsonSerializer.Deserialize(json, VDF.Core.Utils.CoreJsonContext.Default.Settings) ?? new Settings();
			}
			catch (Exception ex) {
				Console.Error.WriteLine($"Warning: could not load settings file '{settingsFile.FullName}': {ex.Message}");
				return new Settings();
			}
		}

		static string TruncatePath(string path, int maxLen) {
			if (path.Length <= maxLen) return path;
			return "..." + path[^(maxLen - 3)..];
		}
	}
}
