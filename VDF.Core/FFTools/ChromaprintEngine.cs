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

using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using VDF.Core.Chromaprint;
using VDF.Core.Chromaprint.Pipeline;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;

namespace VDF.Core.FFTools {

	/// <summary>
	/// Extracts audio from a video file via FFmpeg and computes a Chromaprint-style
	/// audio fingerprint stored as an array of aggregated 1-second <c>uint</c> blocks.
	/// </summary>
	internal static class ChromaprintEngine {
		const int TimeoutMs = 30_000; // 30 seconds max for process exit after stream ends
		// Max time one read may wait for the next PCM chunk before the child counts as wedged.
		const int StallTimeoutMs = 120_000;
		const int TargetSampleRate = 11025;

		const int TargetChannels = 1;
		// Read PCM in 32 KB chunks — keeps memory low while giving ChromaContext
		// enough samples to process multiple frames per iteration.
		const int ReadBufferSize = 32_768;
		// A file with damaged audio can make FFmpeg report an error per packet; the first few
		// thousand characters say what is wrong, and appending all of it costs quadratic time.
		internal const int MaxErrOutputChars = 8_192;

		/// <summary>
		/// Extracts the audio fingerprint for <paramref name="filePath"/>.
		/// Returns <c>null</c> when the file has no audio stream or extraction fails.
		/// Returns an empty array when the file has no usable audio.
		/// </summary>
		internal static uint[]? ExtractFingerprint(string filePath, bool extendedLogging, CancellationToken ct = default, Action<double>? onProgress = null) =>
			ExtractFingerprints(filePath, extendedLogging, s_unshifted, ct, onProgress)?[0];

		/// <summary>Number of steps one fingerprint block (one second) is divided into by <see cref="ExtractShiftedFingerprints"/>.</summary>
		internal const int SubSecondSteps = 8;

		// Sample counts to skip before the first block.
		static readonly int[] s_unshifted = { 0 };
		static readonly int[] s_subSecondShifts = Enumerable.Range(1, SubSecondSteps - 1).Select(k => k * TargetSampleRate / SubSecondSteps).ToArray();

		/// <summary>
		/// Fingerprints <paramref name="filePath"/> with its start moved by 1/8 to 7/8 of a second
		/// (index 0 is 1/8), all from one read of the file. The blocks of a fingerprint are one second
		/// long and counted from the file's own start, so an excerpt cut between two blocks of its source
		/// does not line up with them (#935); one of these does, to within 1/16 of a second.
		/// The last block is left out: it covers less than a second, unlike the source's block there.
		/// Returns <c>null</c> when extraction fails.
		/// </summary>
		internal static uint[][]? ExtractShiftedFingerprints(string filePath, bool extendedLogging, CancellationToken ct = default, Action<double>? onProgress = null) =>
			ExtractFingerprints(filePath, extendedLogging, s_subSecondShifts, ct, onProgress)?
				.Select(fingerprint => fingerprint.Length == 0 ? fingerprint : fingerprint[..^1]).ToArray();

		/// <summary>One fingerprint per entry of <paramref name="shifts"/>; all empty when the file has no usable audio.</summary>
		static uint[][]? ExtractFingerprints(string filePath, bool extendedLogging, int[] shifts, CancellationToken ct, Action<double>? onProgress) {
			if (FfmpegEngine.UseNativeBinding) {
				try {
					return ExtractFingerprintsNative(filePath, extendedLogging, shifts, ct, onProgress);
				}
				catch (Exception e) {
					Logger.Instance.Warn(
						$"[ChromaprintEngine] Native binding failed on '{Path.GetFileName(filePath)}', " +
						$"falling back to process mode. Exception: {e.Message}");
				}
			}
			return ExtractFingerprintsProcess(filePath, extendedLogging, shifts, ct);
		}

		/// <summary>Feeds one PCM stream to a fingerprinter per shift, each skipping its first samples.</summary>
		sealed class ShiftedFingerprinter {
			readonly ChromaContext[] contexts;
			readonly int[] samplesToSkip;

			internal ShiftedFingerprinter(int[] shifts) {
				samplesToSkip = (int[])shifts.Clone();
				contexts = new ChromaContext[shifts.Length];
				for (int i = 0; i < contexts.Length; i++) {
					contexts[i] = new ChromaContext();
					contexts[i].Start();
				}
			}

			internal void Feed(ReadOnlySpan<short> samples) {
				for (int i = 0; i < contexts.Length; i++) {
					int skip = Math.Min(samplesToSkip[i], samples.Length);
					samplesToSkip[i] -= skip;
					if (skip < samples.Length)
						contexts[i].Feed(samples[skip..]);
				}
			}

			internal uint[][] Finish() {
				var fingerprints = new uint[contexts.Length][];
				for (int i = 0; i < contexts.Length; i++) {
					contexts[i].Finish();
					fingerprints[i] = contexts[i].GetRawFingerprint();
				}
				return fingerprints;
			}
		}

		/// <summary>Native path: uses FFmpeg.AutoGen bindings — no process spawning.</summary>
		static uint[][]? ExtractFingerprintsNative(string filePath, bool extendedLogging, int[] shifts, CancellationToken ct, Action<double>? onProgress) {
			var sw = extendedLogging ? Stopwatch.StartNew() : null;

			// Suppress noisy FFmpeg warnings (e.g. AAC "Could not update timestamps
			// for skipped samples") that flood the debug console and can stall threads.
			// The CLI process path uses -loglevel quiet; match that here.
			int prevLogLevel = FFmpeg.AutoGen.ffmpeg.av_log_get_level();
			FFmpeg.AutoGen.ffmpeg.av_log_set_level(extendedLogging
				? FFmpeg.AutoGen.ffmpeg.AV_LOG_ERROR
				: FFmpeg.AutoGen.ffmpeg.AV_LOG_FATAL);
			try {
				using var decoder = new AudioStreamDecoder(filePath, TargetSampleRate, ct);
				if (!decoder.HasAudioStream)
					return Array.ConvertAll(shifts, _ => Array.Empty<uint>());

				var ctx = new ShiftedFingerprinter(shifts);
				int totalSamples = decoder.DecodeAll(samples => ctx.Feed(samples), ct, onProgress);

				if (ct.IsCancellationRequested)
					return null;

				if (totalSamples < Chroma.FrameSize) // too short to fingerprint
					return null;

				uint[][] result = ctx.Finish();

				if (extendedLogging)
					Logger.Instance.Info($"[ChromaprintEngine] {Path.GetFileName(filePath)}: " +
						$"native, total={sw!.ElapsedMilliseconds}ms, " +
						$"samples={totalSamples}, blocks={result[0].Length}, " +
						$"thread={Environment.CurrentManagedThreadId}");

				return result;
			}
			finally {
				FFmpeg.AutoGen.ffmpeg.av_log_set_level(prevLogLevel);
			}
		}

		/// <summary>CLI fallback: spawns an FFmpeg process and streams PCM from stdout.</summary>
		static uint[][]? ExtractFingerprintsProcess(string filePath, bool extendedLogging, int[] shifts, CancellationToken ct) {
			var psi = new ProcessStartInfo {
				FileName = FfmpegEngine.FFmpegPath,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = extendedLogging,
				WindowStyle = ProcessWindowStyle.Hidden,
				WorkingDirectory = Path.GetDirectoryName(FfmpegEngine.FFmpegPath) ?? string.Empty
			};

			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel");
			psi.ArgumentList.Add(extendedLogging ? "error" : "quiet");
			psi.ArgumentList.Add("-nostdin");
			psi.ArgumentList.Add("-i");
			psi.ArgumentList.Add(FFToolsUtils.LongPathFix(filePath));
			psi.ArgumentList.Add("-vn");                                // drop video
			psi.ArgumentList.Add("-ac"); psi.ArgumentList.Add(TargetChannels.ToString());
			psi.ArgumentList.Add("-ar"); psi.ArgumentList.Add(TargetSampleRate.ToString());
			psi.ArgumentList.Add("-f");  psi.ArgumentList.Add("s16le"); // raw 16-bit LE PCM
			psi.ArgumentList.Add("pipe:1");
			FFToolsUtils.DieWithVdf(psi);

			using var process = new Process { StartInfo = psi };
			string errOutput = string.Empty;

			try {
				var sw = extendedLogging ? Stopwatch.StartNew() : null;
				process.Start();
				FFToolsUtils.LowerChildPriority(process);

				if (extendedLogging) {
					process.ErrorDataReceived += (_, e) => {
						if (e.Data?.Length > 0 && errOutput.Length < MaxErrOutputChars)
							errOutput += Environment.NewLine + e.Data;
					};
					process.BeginErrorReadLine();
				}

				// Stream PCM directly into the fingerprinter in small chunks instead of
				// buffering the entire audio into memory.  This allows Chromaprint to
				// process frames in parallel with FFmpeg's decode and keeps memory flat.
				var ctx = new ShiftedFingerprinter(shifts);

				var stream = process.StandardOutput.BaseStream;
				var buf = new byte[ReadBufferSize];
				int totalBytes = 0;
				// Carry buffer for an odd trailing byte from the previous read
				// (PCM samples are 2 bytes each, reads may return odd byte counts)
				byte leftoverByte = 0;
				bool hasLeftover = false;

				while (true) {
					if (ct.IsCancellationRequested) {
						KillProcess(process);
						return null;
					}

					// Bounded read, same trap as the other CLI paths (#865): a synchronous Read
					// blocks forever when ffmpeg wedges mid-stream (dead share, stalled
					// demuxer), and the cancellation check above only runs between reads. The
					// budget is generous — a slow share may take a while to hand over the next
					// PCM chunk — but a child that goes silent that long is not coming back.
					var readTask = stream.ReadAsync(buf, 0, buf.Length, ct);
					if (!readTask.Wait(StallTimeoutMs, ct)) {
						// Also observes the read left pending, which faults once the pipe breaks.
						FFToolsUtils.KillAndDrain(process, readTask);
						Logger.Instance.Warn($"[ChromaprintEngine] {Path.GetFileName(filePath)}: " +
							$"FFmpeg stopped producing audio for {StallTimeoutMs / 1000}s, giving up on this file.");
						return null;
					}
					int bytesRead = readTask.GetAwaiter().GetResult(); // completed; unwraps a read failure
					if (bytesRead <= 0) break;

					totalBytes += bytesRead;

					// Prepend leftover byte from previous iteration if any
					byte[]? merged = null;
					if (hasLeftover) {
						merged = new byte[1 + bytesRead];
						merged[0] = leftoverByte;
						Buffer.BlockCopy(buf, 0, merged, 1, bytesRead);
						bytesRead += 1;
						hasLeftover = false;
					}

					// If odd number of bytes, save the last one for next iteration
					byte[] source = merged ?? buf;
					if (bytesRead % 2 != 0) {
						leftoverByte = source[bytesRead - 1];
						hasLeftover = true;
						bytesRead--;
					}

					if (bytesRead >= 2) {
						var samples = MemoryMarshal.Cast<byte, short>(
							source.AsSpan(0, bytesRead));
						ctx.Feed(samples);
					}
				}

				if (ct.IsCancellationRequested) {
					KillProcess(process);
					return null;
				}

				// The PCM is complete (stdout at EOF), so the fingerprint stands either way; a child
				// that does not exit in time is killed rather than left running behind the scan.
				if (process.SafeHandle.WaitForExitOrKillOnTimeout(TimeSpan.FromMilliseconds(TimeoutMs)).Canceled)
					Logger.Instance.Warn($"[ChromaprintEngine] {Path.GetFileName(filePath)}: FFmpeg did not exit after its audio ended; stopped it.");
				process.WaitForExit(); // flush the async stderr handler, see dotnet/runtime#18789

				if (extendedLogging && errOutput.Length > 0)
					Logger.Instance.Info($"[ChromaprintEngine] {Path.GetFileName(filePath)}: {errOutput}");

				if (totalBytes < Chroma.FrameSize * 2) // too short to fingerprint
					return null;

				uint[][] result = ctx.Finish();

				if (extendedLogging)
					Logger.Instance.Info($"[ChromaprintEngine] {Path.GetFileName(filePath)}: " +
						$"process, total={sw!.ElapsedMilliseconds}ms, " +
						$"pcm={totalBytes / 1024}KB, blocks={result[0].Length}");

				return result;
			}
			catch (OperationCanceledException) {
				KillProcess(process);
				return null;
			}
			catch (Exception ex) {
				// The bounded read reports through a Task, so a failed (or canceled) read
				// arrives wrapped; log the real reason rather than "One or more errors occurred".
				Exception real = ex is AggregateException ae && ae.InnerExceptions.Count == 1
					? ae.InnerExceptions[0] : ex;
				KillProcess(process);
				if (real is OperationCanceledException)
					return null;
				Logger.Instance.Warn($"[ChromaprintEngine] Failed on '{filePath}': {real.Message}");
				return null;
			}
		}

		static void KillProcess(Process process) {
			try {
				if (!process.HasExited)
					process.Kill();
			}
			catch { }
		}
	}
}
