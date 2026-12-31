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
using VDF.Core.AI;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core {
	public sealed partial class ScanEngine {
		// Calibrated on real footage: true matches of re-encoded clips sit at cosine
		// 0.89-0.95, indistinguishable per-frame from same-scene noise — the
		// discriminator is several frames agreeing on ONE time offset, and then the footage
		// itself (AiPartialVerifier), which is why so few of them are enough here.
		const int AiPartialMinConsistentHits = 3;
		const double AiPartialMinCoverage = 0.1;
		const int AiPartialMaxFramesPerFile = 400;

		/// <summary>
		/// Sampling interval for the dense pass: short clips sample every 5 s (a 75 s cut
		/// still yields ~15 query frames), long recordings settle at 15 s, and the frame
		/// cap keeps multi-hour files bounded.
		/// </summary>
		internal static double GetAiPartialIntervalSeconds(double durationSeconds) =>
			Math.Max(Math.Clamp(durationSeconds / 60d, 5d, 15d), durationSeconds / AiPartialMaxFramesPerFile);

		/// <summary>
		/// Visual partial/time-shift detection: matches dense keyframe embeddings by
		/// temporal offset consistency, so a trimmed or embedded clip finds its source
		/// with no audio required (works on silent, muted and re-dubbed copies — the
		/// cases the Chromaprint pass cannot cover). Runs after the audio pass; of a group
		/// found there (or by the visual duplicate scan) one video is compared.
		/// </summary>
		/// <summary>What the last dense sampling phase did, for tests and diagnostics.</summary>
		internal (int Extracted, int Cached, int Failed, int SkippedFailed) LastDenseSamplingCounts { get; private set; }

		internal void ScanForPartialDuplicatesVisual() {
			// Claim the phase BEFORE the prep work below. Scanning the database for eligible
			// videos and loading the keyframe sidecar are silent minutes on a large library,
			// and leaving the previous phase's label ("verifying partial clips") plus its
			// finished counters on screen made that read as a hang (#865, same lesson as #831).
			InitProgress(1, T("Scan.Stage.AiPrepare"));

			var videos = KeepOneFilePerGroup(DatabaseUtils.Database
				.Where(e => !e.invalid && !e.IsImage && !e.Flags.Has(EntryFlags.TooDark) &&
						(e.mediaInfo?.Duration.TotalSeconds ?? 0) >= 3)
				.OrderByDescending(e => e.mediaInfo!.Duration));

			if (videos.Count < 2) {
				Logger.Instance.Info("AI partial detection: fewer than 2 eligible videos, skipping.");
				return;
			}

			// ── Phase A: dense keyframe embeddings (sidecar-cached) ─────────────
			var store = DenseEmbeddingStore.Load();
			if (store.LoadFailed) {
				Logger.Instance.Warn(T("Log.AiPartialSkipped"));
				return;
			}
			store.RekeyToDatabase(AllDatabasePaths(), DatabaseUtils.Database);
			if (store.Count > 0)
				Logger.Instance.Info($"AI partial detection: keyframe cache loaded ({store.Count:N0} record(s)).");
			InitProgress(videos.Count, T("Scan.Stage.AiDenseSampling"));
			var dense = new DenseEmbeddingStore.DenseRecord?[videos.Count];
			int extracted = 0, cached = 0, failed = 0, skippedFailed = 0;
			using (var embedder = new OnnxEmbedder(AiComponents.ModelPath)) {
				object embedLock = new();
				// Sampling keyframes for a large library runs for hours, and the sidecar used
				// to be written only after the very last file - so a crash, or the kill that
				// ends a run the user believes is hung, threw ALL of it away and the next scan
				// started from zero (#865). Checkpoint on the database's own interval instead.
				var storeCheckpoint = new PeriodicCheckpoint(TimeSpan.FromMinutes(Settings.DatabaseCheckpointIntervalMinutes));
				void TryCheckpointStore() =>
					storeCheckpoint.TryRun(() => {
						// No pruning mid-phase: records are still being added, and the keep-set
						// is only meaningful for the final save.
						store.Save(keepOnly: null);
						Logger.Instance.Info($"AI partial detection: keyframe cache checkpointed ({store.Count:N0} record(s)).");
					});
				void ProcessVideo(int i) {
					if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
						return;
					FileEntry entry = videos[i];
					try {
						var info = new FileInfo(entry.Path);
						if (!info.Exists)
							return;
						if (store.TryGet(entry.Path, info.Length, info.LastWriteTimeUtc.Ticks, out var cachedRecord)) {
							if (!cachedRecord.IsFailure) {
								dense[i] = cachedRecord;
								Interlocked.Increment(ref cached);
								return;
							}
							// Failed on an earlier scan and unchanged since: decoding it again
							// would fail again, after hours on a large file (#880). Same rule as
							// failed frame sampling, and the same setting brings it back.
							if (!Settings.AlwaysRetryFailedSampling) {
								Interlocked.Increment(ref skippedFailed);
								return;
							}
						}
						double duration = entry.mediaInfo!.Duration.TotalSeconds;
						double interval = GetAiPartialIntervalSeconds(duration);
						int frameCount = SampleDenseEmbeddings(entry.Path, interval, embedder, embedLock, out var embedded, out bool embedderFailed);
						if (frameCount < 0) {
							// Already logged by the engine; partial embeddings are discarded so
							// the record stays all-or-nothing like before.
							Interlocked.Increment(ref failed);
							// Remembered, unless the fault was the embedder's (an ONNX runtime
							// problem would otherwise mark every file) or the scan was stopped.
							if (!embedderFailed && !cancelationTokenSource.IsCancellationRequested)
								store.Put(entry.Path, DenseEmbeddingStore.DenseRecord.Failure(info.Length, info.LastWriteTimeUtc.Ticks, (float)interval));
							return;
						}
						var record = new DenseEmbeddingStore.DenseRecord(info.Length, info.LastWriteTimeUtc.Ticks, (float)interval, embedded.ToArray());
						store.Put(entry.Path, record);
						dense[i] = record;
						Interlocked.Increment(ref extracted);
					}
					catch (OperationCanceledException) {
						throw;
					}
					catch (Exception e) {
						Interlocked.Increment(ref failed);
						Logger.Instance.Warn($"AI partial detection: dense sampling failed for '{entry.Path}': {e.Message}");
					}
					finally {
						IncrementProgress(Path.GetFileName(entry.Path));
						TryCheckpointStore();
					}
				}

				try {
					// Per-drive concurrency (#857): this phase reads WHOLE files off disk
					// (GetDenseAiFrames decodes the full video), so it must respect the same
					// per-drive caps as the gather pass. The previous flat global degree let
					// every worker pile onto whatever drive the queue served next,
					// seek-thrashing spinning disks and network shares.
					List<DriveScanGroup> driveGroups = DriveScanPlanner.PartitionByDrive(videos);
					int[][] groupIndexes = DriveScanPlanner.MapEntryIndexes(videos, driveGroups);
					if (Settings.MaxDegreeOfParallelism == 1) {
						// Documented promise: 1 = strictly one file at a time (drives sequential).
						foreach (int[] indexes in groupIndexes)
							foreach (int i in indexes) {
								cancelationTokenSource.Token.ThrowIfCancellationRequested();
								ProcessVideo(i);
							}
					}
					else {
						DriveScanPlanner.ClassifyGroups(driveGroups, Settings.DriveTypeOverrides,
							DriveScanPlanner.IsNetworkRoot,
							group => DriveScanPlanner.ProbeSeekLatencyMs(group.Entries),
							DriveScanPlanner.QueryHasSeekPenalty);
						DriveScanPlanner.AssignParallelism(driveGroups, Settings.MaxDegreeOfParallelism, Settings.HddMaxDegreeOfParallelism, Environment.ProcessorCount);
						var driveTasks = new List<Task>(driveGroups.Count);
						for (int g = 0; g < driveGroups.Count; g++) {
							DriveScanGroup group = driveGroups[g];
							int[] indexes = groupIndexes[g];
							Logger.Instance.Info($"AI partial detection: drive '{group.Root}': {indexes.Length:N0} video(s), concurrency {group.DegreeOfParallelism} ({(group.SpeedClass == DriveSpeedClass.Fast ? "fast" : "slow")}, {group.ClassSource})");
							driveTasks.Add(Task.Run(() => Parallel.ForEach(indexes, new ParallelOptions {
								CancellationToken = cancelationTokenSource.Token,
								MaxDegreeOfParallelism = group.DegreeOfParallelism
							}, ProcessVideo)));
						}
						Task.WaitAll(driveTasks.ToArray());
					}
				}
				catch (OperationCanceledException) { }
				catch (AggregateException ae) when (ae.Flatten().InnerExceptions.All(e => e is OperationCanceledException)) { }
			}
			// Keep-set = the whole database, NOT this scan's eligible videos: pruning to the
			// eligible set wiped other libraries' records on every alternating scan, and even
			// evicted videos the earlier passes had just grouped.
			// Its own stage: writing a multi-gigabyte sidecar is minutes of silence that
			// otherwise sat behind the sampling phase's completed counters (#865).
			InitProgress(1, T("Scan.Stage.AiPersist"));
			store.Save(WithPathsOnMissingDrives(AllDatabasePaths(), store.Paths));
			IncrementProgress(string.Empty);
			if (cancelationTokenSource.IsCancellationRequested)
				return;
			LastDenseSamplingCounts = (extracted, cached, failed, skippedFailed);
			Logger.Instance.Info($"AI partial detection: dense embeddings ready for {videos.Count - failed - skippedFailed} video(s) ({cached} cached, {extracted} computed, {failed} failed, {skippedFailed} skipped after failing on an earlier scan).");

			// ── Phase B: offset-consistent matching ─────────────────────────────
			float hitThreshold = Settings.AiPartialHitPercent / 100f;
			int hammingBound = EmbeddingMath.SignatureHammingBound(hitThreshold);
			// Sign signatures once per frame: the popcount prefilter in
			// TryMatchDenseFrames discards the vast majority of frame pairs at a
			// fraction of the exact dot product's cost.
			var signatures = new ulong[][]?[videos.Count];
			for (int i = 0; i < videos.Count; i++)
				if (dense[i] is { } record)
					signatures[i] = ComputeDenseSignatures(record);
			InitProgress(Math.Max(videos.Count - 1, 1), T("Scan.Stage.AiPartialCompare"));
			(var matches, long pairsChecked) = CollectPartialMatchCandidates(videos,
				pairPrefilter: (i, j) => dense[i] != null && dense[j] != null,
				tryMatchPair: (i, j) =>
					TryMatchDenseFrames(dense[i]!, dense[j]!, signatures[i]!, signatures[j]!, hitThreshold, hammingBound, out float sim, out int offsetSec)
						? (sim, offsetSec)
						: null);
			if (cancelationTokenSource.IsCancellationRequested)
				return;

			// Always, also without "Require visual match": that setting is about audio matches, which
			// are worth reporting for the sound alone. Keyframes that look alike prove nothing (#947).
			var confirmed = VerifyAiPartialCandidates(videos, dense, DropKnownPairs(videos, matches));
			if (cancelationTokenSource.IsCancellationRequested)
				return;
			var assignments = AssignPartialClipGroups(confirmed);
			EmitPartialClipAssignments(videos, assignments, DuplicateFlags.PartialClip | DuplicateFlags.AiMatched,
				(source, clip, sim, offsetSec) => Logger.Instance.Info(
					$"[AI-Partial] {Path.GetFileName(clip.Path)} in {Path.GetFileName(source.Path)}: sim={sim:P1} @ {offsetSec:0.#}s (hit threshold {Settings.AiPartialHitPercent:F0}%)"));
			Logger.Instance.Info($"AI partial detection: checked {pairsChecked} pair(s), found {matches.Count} candidate match(es), formed {assignments.Count} clip-source assignment(s).");
		}

		/// <summary>
		/// Samples a video's keyframes and embeds them. Returns the number of frames, or a negative
		/// number when the file could not be decoded; <paramref name="embedderFailed"/> tells that
		/// apart from a fault of the AI runtime.
		/// </summary>
		int SampleDenseEmbeddings(string path, double interval, OnnxEmbedder embedder, object embedLock, out List<byte[]> embedded, out bool embedderFailed) {
			// Frames stream straight from ffmpeg into 16-frame embedding batches of
			// pooled buffers — at most one batch per worker is alive, instead of the
			// whole 400-frame sweep (up to 60 MB, twice) the old code held (#878).
			// Invalid slots (dark or duplicated frames) stay on the timeline as
			// empty arrays — never embedded, never matched.
			var frames = embedded = new List<byte[]>(96);
			var filter = new DenseFrameFilter();
			var batch = new List<byte[]>(OnnxEmbedder.MaxBatch);
			var batchSlots = new List<int>(OnnxEmbedder.MaxBatch);
			bool failed = false;
			void FlushBatch() {
				if (batch.Count == 0)
					return;
				byte[][] vectors;
				// Inference is serial (one session, CPU-bound) while other files
				// decode; ffmpeg simply blocks on its full stdout pipe meanwhile.
				try {
					lock (embedLock)
						vectors = embedder.EmbedBatchQuantized(batch);
				}
				catch {
					failed = true;
					throw;
				}
				for (int k = 0; k < vectors.Length; k++)
					frames[batchSlots[k]] = vectors[k];
				foreach (byte[] frame in batch)
					FramePool.Shared.Return(frame);
				batch.Clear();
				batchSlots.Clear();
			}
			int frameCount;
			try {
				frameCount = FfmpegEngine.StreamDenseAiFrames(path, interval, AiPartialMaxFramesPerFile,
					Settings.ExtendedFFToolsLogging, frame => {
						int slot = frames.Count;
						frames.Add(Array.Empty<byte>());
						if (filter.IsUsable(frame)) {
							batch.Add(frame);
							batchSlots.Add(slot);
							if (batch.Count == OnnxEmbedder.MaxBatch)
								FlushBatch();
						}
						else
							FramePool.Shared.Return(frame);
					}, cancelationTokenSource.Token);
				if (frameCount >= 0)
					FlushBatch();
			}
			finally {
				// A failure mid-stream leaves unflushed frames behind — recycle them.
				foreach (byte[] frame in batch)
					FramePool.Shared.Return(frame);
				batch.Clear();
			}
			embedderFailed = failed;
			return frameCount;
		}

		// Frame usability (dark frames, duplicated keyframes) lives in DenseFrameFilter
		// now — decided per frame as the sweep streams, see the excluded-frame rationale
		// there. Excluded slots stay on the timeline so index↔time holds.

		/// <summary>Sign signatures aligned with the record's frames; empty for invalid slots.</summary>
		internal static ulong[][] ComputeDenseSignatures(DenseEmbeddingStore.DenseRecord record) {
			var signatures = new ulong[record.Frames.Length][];
			for (int f = 0; f < record.Frames.Length; f++)
				signatures[f] = record.Frames[f].Length == 0
					? Array.Empty<ulong>()
					: EmbeddingMath.SignSignature(record.Frames[f]);
			return signatures;
		}

		/// <summary>Test/diagnostic convenience: computes signatures and bound on the fly.</summary>
		internal static bool TryMatchDenseFrames(
			DenseEmbeddingStore.DenseRecord source, DenseEmbeddingStore.DenseRecord clip,
			float hitThreshold, out float similarity, out int offsetSeconds) =>
			TryMatchDenseFrames(source, clip, ComputeDenseSignatures(source), ComputeDenseSignatures(clip),
				hitThreshold, EmbeddingMath.SignatureHammingBound(hitThreshold), out similarity, out offsetSeconds);

		/// <summary>
		/// Frame-level matching between two dense embedding timelines: looks for the position at
		/// which the most clip frames find a similar source frame. Every clip frame counts once,
		/// however many source frames look like it: counting all of them let four hits of one
		/// repetitive scene pass as evidence, and in a library shot on one set nearly every pair
		/// had those (#947). The clip also has to fit into the source at that position, and a
		/// share of all its frames has to agree. Similarity is the mean cosine of those frames; the
		/// offset is where the clip starts within the source, give or take
		/// <see cref="GetAiPartialReachSeconds"/>.
		/// </summary>
		internal static bool TryMatchDenseFrames(
			DenseEmbeddingStore.DenseRecord source, DenseEmbeddingStore.DenseRecord clip,
			ulong[][] sourceSignatures, ulong[][] clipSignatures,
			float hitThreshold, int signatureHammingBound,
			out float similarity, out int offsetSeconds) {
			similarity = 0f;
			offsetSeconds = 0;
			double window = GetAiPartialWindowSeconds(source.IntervalSeconds, clip.IntervalSeconds);
			double slack = source.IntervalSeconds + clip.IntervalSeconds;
			double latest = (source.Frames.Length - 1) * (double)source.IntervalSeconds - (clip.Frames.Length - 1) * (double)clip.IntervalSeconds;
			List<(int clipFrame, double offset, float cos)>? hits = null;
			int usable = 0, hitFrames = 0;
			for (int c = 0; c < clip.Frames.Length; c++) {
				byte[] clipFrame = clip.Frames[c];
				if (clipFrame.Length == 0)
					continue; // invalid slot (dark or duplicated frame)
				usable++;
				ulong[] clipSignature = clipSignatures[c];
				double clipTime = c * clip.IntervalSeconds;
				bool hit = false;
				for (int s = 0; s < source.Frames.Length; s++) {
					if (source.Frames[s].Length == 0)
						continue;
					double offset = s * source.IntervalSeconds - clipTime;
					if (offset < -slack || offset > latest + slack)
						continue; // the clip would start before the source or run past its end
					// Sign-LSH prefilter: pairs whose sign patterns differ too much cannot
					// reach the cosine threshold (see SignatureHammingBound) — skip the dot.
					if (EmbeddingMath.HammingDistance(clipSignature, sourceSignatures[s]) > signatureHammingBound)
						continue;
					float cos = EmbeddingMath.CosineSimilarity(clipFrame, source.Frames[s]);
					if (cos < hitThreshold)
						continue;
					hits ??= new List<(int, double, float)>();
					hits.Add((c, offset, cos));
					hit = true;
				}
				if (hit)
					hitFrames++;
			}
			int needed = Math.Max(AiPartialMinConsistentHits, (int)Math.Ceiling(usable * AiPartialMinCoverage));
			if (hits == null || hitFrames < needed)
				return false;

			// Overlapping windows, a quarter of their width apart. Each clip frame adds its best
			// hit to every window it falls into; the hits come grouped by clip frame.
			double step = window / 4;
			double first = hits.Min(h => h.offset);
			int windows = (int)((hits.Max(h => h.offset) - first) / step) + 1;
			var total = new float[windows];
			var count = new int[windows];
			var bestOfFrame = new float[windows];
			for (int i = 0; i < hits.Count;) {
				int frame = hits[i].clipFrame;
				Array.Clear(bestOfFrame);
				for (; i < hits.Count && hits[i].clipFrame == frame; i++) {
					double position = (hits[i].offset - first) / step;
					for (int w = Math.Max(0, (int)Math.Ceiling(position - 2)); w <= Math.Min(windows - 1, (int)(position + 2)); w++)
						bestOfFrame[w] = Math.Max(bestOfFrame[w], hits[i].cos);
				}
				for (int w = 0; w < windows; w++)
					if (bestOfFrame[w] > 0) {
						total[w] += bestOfFrame[w];
						count[w]++;
					}
			}
			int best = 0;
			for (int w = 1; w < windows; w++)
				if (total[w] > total[best])
					best = w;
			if (count[best] < needed)
				return false;

			double center = first + best * step;
			double offsets = 0;
			for (int i = 0; i < hits.Count;) {
				int frame = hits[i].clipFrame;
				float bestCos = 0;
				double bestOffset = 0;
				for (; i < hits.Count && hits[i].clipFrame == frame; i++)
					if (hits[i].cos > bestCos && Math.Abs(hits[i].offset - center) <= window / 2 + 1e-6)
						(bestCos, bestOffset) = (hits[i].cos, hits[i].offset);
				if (bestCos > 0)
					offsets += bestOffset;
			}
			similarity = total[best] / count[best];
			offsetSeconds = (int)Math.Max(0, Math.Round(offsets / count[best]));
			return true;
		}

		/// <summary>
		/// Width of the time window in which the hits of one clip position fall: the sampling
		/// intervals of both files plus the distance between keyframes, usually up to 10 seconds.
		/// </summary>
		static double GetAiPartialWindowSeconds(float sourceInterval, float clipInterval) => sourceInterval + clipInterval + 10;

		/// <summary>How many seconds the offset of <see cref="TryMatchDenseFrames"/> can be wrong by.</summary>
		internal static int GetAiPartialReachSeconds(float sourceInterval, float clipInterval) =>
			(int)Math.Ceiling(GetAiPartialWindowSeconds(sourceInterval, clipInterval) / 2);

		/// <summary>Reads frames for the verification; replaceable so tests run without FFmpeg.</summary>
		internal AiPartialVerifier.FrameReader? ReadAiPartialFrames;

		/// <summary>
		/// Looks at the footage itself for every candidate and keeps the clips that really show it,
		/// at the exact offset found on the way. As in the audio pass, a clip whose source turns out
		/// wrong goes on to its next candidate.
		/// </summary>
		List<(int sourceIdx, int clipIdx, float sim, double offsetSec)> VerifyAiPartialCandidates(
			List<FileEntry> videos, DenseEmbeddingStore.DenseRecord?[] dense,
			List<(int sourceIdx, int clipIdx, float sim, double offsetSec)> candidates) {
			if (candidates.Count == 0)
				return candidates;
			var indexOf = new Dictionary<FileEntry, int>(videos.Count, ReferenceEqualityComparer.Instance);
			for (int i = 0; i < videos.Count; i++)
				indexOf[videos[i]] = i;
			AiPartialVerifyCache.Identity IdentityOf(int i) => new(videos[i].Path, dense[i]!.FileSize, dense[i]!.MTimeUtcTicks);

			string file = AiPartialVerifyCache.FilePath;
			var cache = AiPartialVerifyCache.Load(file);
			var checkpoint = new PeriodicCheckpoint(TimeSpan.FromMinutes(Settings.DatabaseCheckpointIntervalMinutes));
			var exactOffsets = new System.Collections.Concurrent.ConcurrentDictionary<(int, int), double>();
			long asked = 0, reused = 0;
			using var embedder = new OnnxEmbedder(AiComponents.ModelPath);
			object embedLock = new();
			var verifier = new AiPartialVerifier(frames => {
				lock (embedLock)
					return embedder.EmbedBatchQuantized(frames);
			}, ReadAiPartialFrames);

			var kept = RunPartialClipVisualGate(videos, candidates, (source, clip, offsetSec, _) => {
				Interlocked.Increment(ref asked);
				int si = indexOf[source], ci = indexOf[clip];
				int reach = GetAiPartialReachSeconds(dense[si]!.IntervalSeconds, dense[ci]!.IntervalSeconds);
				var key = new AiPartialVerifyCache.PairKey(IdentityOf(si), IdentityOf(ci), (int)offsetSec, reach);
				if (cache.TryGet(key, out var measured))
					Interlocked.Increment(ref reused);
				else {
					AiPartialVerifier.Measurement? fresh = null;
					try {
						fresh = verifier.Measure(source.Path, source.mediaInfo!.Duration.TotalSeconds, clip.Path, clip.mediaInfo!.Duration.TotalSeconds,
							offsetSec, reach, cancelationTokenSource.Token);
					}
					catch (Exception e) when (e is not OperationCanceledException) {
						Logger.Instance.Warn($"AI partial detection: could not compare '{clip.Path}' with '{source.Path}': {e.Message}");
					}
					if (fresh == null)
						return (false, 0f); // nothing to look at, so nothing that confirms it
					measured = fresh.Value;
					cache.Put(key, measured);
					checkpoint.TryRun(() => cache.Save(file, keepOnly: null));
				}
				bool pass = AiPartialVerifier.Passes(measured);
				if (pass)
					exactOffsets[(si, ci)] = measured.OffsetSeconds;
				if (Settings.ExtendedFFToolsLogging)
					Logger.Instance.Info($"[AI-Partial] {(pass ? "Confirmed" : "Dropped")} {Path.GetFileName(clip.Path)} in {Path.GetFileName(source.Path)} @ {measured.OffsetSeconds:0.#}s: {Describe(measured)}");
				return (pass, measured.Embedding);
			}, aiPass: true);

			cache.Save(file, AllDatabasePaths(), Enumerable.Range(0, videos.Count).Where(i => dense[i] != null)
				.Select(IdentityOf).GroupBy(id => id.Path).ToDictionary(g => g.Key, g => g.First(), CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal));
			Logger.Instance.Info($"AI partial detection: compared the footage of {asked} pair(s), {reused} of them answered from the last scan.");
			return kept.Select(k => (k.sourceIdx, k.clipIdx, k.sim, exactOffsets[(k.sourceIdx, k.clipIdx)])).ToList();
		}

		static string Describe(AiPartialVerifier.Measurement m) => FormattableString.Invariant(
			$"embedding {m.Embedding * 100:0.0}%, lead {m.Lead * 100:0.0}%, motion {m.Motion * 100:0.0}% over {m.Frames} frame(s)");
	}
}
