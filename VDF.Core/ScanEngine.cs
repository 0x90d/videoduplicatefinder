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

global using System;
global using System.Collections.Concurrent;
global using System.Collections.Generic;
global using System.IO;
global using System.Threading;
global using System.Threading.Tasks;
global using Size = System.Drawing.Size;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Text.Json;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core {
	public sealed partial class ScanEngine {
		public HashSet<DuplicateItem> Duplicates { get; set; } = new HashSet<DuplicateItem>();
		public Settings Settings { get; set; } = new Settings();
		public event EventHandler<ScanProgressSnapshot>? Progress {
			add => progress.Progress += value;
			remove => progress.Progress -= value;
		}
		public event EventHandler? BuildingHashesDone;
		public event EventHandler? ScanDone;
		public event EventHandler? ScanAborted;
		public event EventHandler? ThumbnailsRetrieved;
		public event Action<int, int>? ThumbnailProgress;
		public event EventHandler? FilesEnumerated;
		public event EventHandler? DatabaseCleaned;

		/// <summary>Encoded placeholder image (PNG/JPEG bytes) shown when thumbnail extraction fails.</summary>
		public byte[]? NoThumbnailImage;

		internal PauseTokenSource pauseTokenSource = new();
		internal CancellationTokenSource cancelationTokenSource = new();
		internal readonly List<float> positionList = new();
		// The video compare switches from the linear pair loop to duration buckets at this
		// many videos (avoids bucket overhead on small libraries). Internal so tests can
		// drive the bucketed path deliberately.
		internal const int BucketActivationThreshold = 5000;
		// Live only while a scan's hashing phase runs (see StartSearch): receives decoded
		// 224x224 RGB frames and writes int8 embeddings into the union embedding sidecar.
		AI.EmbeddingPipeline? aiEmbeddingPipeline;
		// Paths BuildFileList just enumerated. GatherInfos skips its existence check for these: on a
		// network share each check is a round trip, repeated for every file on every rescan. Only
		// valid until gathering ends, so a later compare-only run checks the disk again.
		internal HashSet<string>? filesFoundThisScan;
		// The union pass's embedding sidecar. Loaded when an AI-enabled scan starts (or
		// lazily for a compare-only run), saved after the hashing phase, and released once
		// the compare snapshots are built — embeddings only occupy memory while needed.
		internal AI.UnionEmbeddingStore? unionEmbeddingStore;

		public ScanEngine() =>
			// Armed and disarmed by the isScanning setter, so an idle engine owns no ticking timer.
			progressHeartbeat = new Timer(_ => HeartbeatTick(), null,
											Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

		// The main process yields CPU to foreground apps while a scan runs, restored the
		// instant scanning ends — hooked on the setter so EVERY exit path (done/abort/stop
		// via CancelAllTasks) restores. BelowNormal only cedes under contention, so an
		// unattended scan still runs at full speed. Best-effort.
		bool isScanning {
			get;
			set {
				if (field == value) return;
				field = value;
				progressHeartbeat.Change(
					value ? progressHeartbeatIntervall : Timeout.InfiniteTimeSpan,
					value ? progressHeartbeatIntervall : Timeout.InfiniteTimeSpan);
				if (!value) {
					progress.ResetWithoutPublish();
				}
				try {
					using var p = Process.GetCurrentProcess();
					p.PriorityClass = value ? ProcessPriorityClass.BelowNormal
											: ProcessPriorityClass.Normal;
				}
				catch { /* priority is a nicety; never let it break a scan */ }
			}
		}
		/// <summary>False once a scan has really ended: <see cref="Stop"/> raises ScanAborted while its threads are still finishing.</summary>
		internal bool IsScanRunning => isScanning;
		int scanProgressMaxValue;
		readonly Stopwatch SearchTimer = new();
		public Stopwatch ElapsedTimer = new();
		int processedFiles;
		// The phase clock reads ElapsedTimer, which Pause stops: a wall-clock start counted paused
		// time as work and inflated the estimate after every pause.
		TimeSpan phaseStartElapsed;
		// Optional cost of the phase's items, for phases whose items differ wildly in cost (see
		// EstimateRemainingByWork). Zero total means "count items", as before.
		long progressWorkTotal;
		long progressWorkDone;
		readonly ScanProgress progress = new(TimeSpan.FromMilliseconds(300));
		// Elapsed and Remaining only ever reach a frontend on a Progress event, and a phase can
		// run for minutes without completing a single file — the partial-clip visual gate decodes
		// frames for a handful of assignments, one slow source stalling the counter. The whole
		// status block (counter, ETA, stage label and clock) then sat frozen while the scan ran
		// on, which reads as a hang (#831). The heartbeat re-sends the last snapshot with a live
		// clock whenever real progress has gone quiet.
		static readonly TimeSpan progressHeartbeatIntervall = TimeSpan.FromMilliseconds(500);
		readonly Timer progressHeartbeat;
		// What BuildFileList is reading at this moment, and the files found so far. Published by the
		// heartbeat only: a report per folder would be throttled away, and then a folder that never
		// answers (a slow or switched off network drive) is not the one on screen (#1002).
		// Null outside of BuildFileList.
		volatile string? fileListPath;
		int fileListCount;
		const int maxExcludedLogsPerReason = 5;
		// On a network share each directory listing is a round trip, so listing several folders at once hides the latency.
		const int networkFolderWalkParallelism = 8;
		/// <summary>Folders listed at once. A setting of 1 promises one read at a time, on network shares too.</summary>
		internal static int FolderWalkParallelism(bool isNetwork, int maxDegreeOfParallelism) =>
			isNetwork && maxDegreeOfParallelism != 1 ? networkFolderWalkParallelism : 1;
		readonly ConcurrentDictionary<string, int> excludedReasonCounts = new();
		readonly ConcurrentDictionary<string, int> excludedReasonLoggedCounts = new();
		// Files whose stored pHash for the comparison position is null. Dedupes the
		// per-pair log spam from #754: one bad file otherwise produces a line per
		// candidate it's compared against (thousands of lines from a handful of files).
		readonly ConcurrentDictionary<string, byte> missingPHashFiles = new(
			CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		internal DateTime lastCheckpointTime = DateTime.MinValue;
		readonly object checkpointLock = new();
		// The running stage's way to save what it has done so far, null while there is nothing worth
		// saving. Pause, the periodic checkpoint, an error and a closing app all go through it, so a
		// stage that registers one (BeginProgressSaves) is covered by all of them.
		Action? saveStageProgress;
		// Changes the comparison made to the loaded database that are not on disk yet. Few places make
		// any, and each sets this, so the comparison need not rewrite the whole file at every
		// checkpoint. Only ever set once the database is loaded: an empty one must not replace the user's.
		internal volatile bool databaseUnsaved;
		// processedFiles at the last save; -1 when a save is due whatever the count.
		volatile int processedFilesSaved;
		// Per-drive done/total accounting; non-null only while GatherInfos runs, so progress
		// events of every other phase carry Drives = null and the UI hides the drive rows.
		DriveProgressTracker? driveProgressTracker;
		// True between StartSearch beginning a log session and the chained StartCompare
		// joining it; lets a standalone StartCompare open its own session instead.
		bool compareIsChainedToSearch;

		string T(string key, params object[] args) =>
			LanguageService.Instance.Get(Settings.LanguageCode, key, args);

		internal void InitProgress(int count, string stage, long workTotal = 0) {
			phaseStartElapsed = ElapsedTimer.Elapsed;
			scanProgressMaxValue = count;
			processedFiles = 0;
			progressWorkTotal = workTotal;
			progressWorkDone = 0;
			lastCheckpointTime = DateTime.UtcNow;
			driveProgressTracker = null; // compare phases re-init progress; they have no per-drive data
			// Publish the new phase's zeroed counters at once. A phase whose first item takes minutes
			// (the visual gate decodes frames off disk) would otherwise leave the previous phase's
			// finished-looking numbers on screen, and leave the heartbeat with nothing to refresh.
			currentStageLabel = stage;
			// Phase-transition memory line: memory reports (#878) never told us WHICH
			// phase ballooned; now every log carries the curve.
			Logger.Instance.Info($"Memory: {CoreUtils.DescribeProcessMemory()}");
			progress.Reset(p => p with {
				Elapsed = ElapsedTimer.Elapsed,
				MaxPosition = count,
				CurrentStage = stage,
			});
		}
		void ResetExcludedLogging() {
			excludedReasonCounts.Clear();
			excludedReasonLoggedCounts.Clear();
		}
		/// <summary>
		/// Worker count for the phases that read media outside the per-drive gathering loop.
		/// The setting's -1 means "all CPU cores" (its tooltip, and the budget
		/// <see cref="DriveScanPlanner.AssignParallelism"/> gives gathering). Passed through as is,
		/// it is ParallelOptions' "unlimited": the partial-clip visual gate's workers block on
		/// FFmpeg, so the thread pool kept adding workers until hundreds of FFmpeg processes
		/// read from a network share at once and nearly all of them timed out. ParallelOptions
		/// rejects 0, which maps the same way.
		/// </summary>
		internal static int ResolveMediaReadParallelism(int configured, int processorCount) =>
			configured <= 0 ? Math.Max(1, processorCount) : configured;

		internal int ParallelDegree => ResolveMediaReadParallelism(Settings.MaxDegreeOfParallelism, Environment.ProcessorCount);

		/// <summary>
		/// Resolves the worker count for the CPU-bound matching phases, independent of
		/// <see cref="Settings.MaxDegreeOfParallelism"/> (a media-READ knob tuned to
		/// storage — throttling it for an HDD must not serialize the compare phase,
		/// and its -1/"unlimited" sentinel is likewise a poor fit for pure CPU work).
		/// A positive configured value is honored up to the logical CPU count;
		/// 0 or negative selects automatic: most of the machine, minus one or two
		/// reserved cores so the UI and the system stay responsive.
		/// </summary>
		internal static int CalculateMatchingParallelism(int configured, int processorCount) {
			processorCount = Math.Max(1, processorCount);
			if (configured > 0)
				return Math.Min(configured, processorCount);

			int reservedProcessors = processorCount >= 8 ? 2 : processorCount >= 2 ? 1 : 0;
			int reserveCap = Math.Max(1, processorCount - reservedProcessors);
			int percentageCap = Math.Max(1, (int)Math.Ceiling(processorCount * 0.80d));
			return Math.Min(reserveCap, percentageCap);
		}

		int MatchingParallelDegree => CalculateMatchingParallelism(Settings.MatchingMaxDegreeOfParallelism, Environment.ProcessorCount);

		// The pHash quorum's requiredMatches is identical for every pair in a scan
		// (sampleCount always equals positionList.Count), so the compare phase precomputes
		// it once here and the per-pair hot path in CheckIfDuplicate reads it instead of
		// re-clamping and re-ceiling on every candidate. Null outside a scan — the direct
		// and diagnostic callers fall back to computing it locally.
		int? matchingRequiredSampleMatches;

		// Status-bar label for the current phase. Empty during per-file analysis (which reports
		// its own sub-stages via ReportStage); set by the compare phases so the UI shows
		// "comparing …" instead of leaving the last analyzed file path on screen, which looked
		// like a frozen analysis.
		string currentStageLabel = string.Empty;
		void LogExcludedFile(FileEntry entry, string reason) {
			if (!Settings.LogExcludedFiles)
				return;
			var totalCount = excludedReasonCounts.AddOrUpdate(reason, 1, (_, count) => count + 1);
			var loggedCount = excludedReasonLoggedCounts.GetOrAdd(reason, 0);
			if (loggedCount >= maxExcludedLogsPerReason)
				return;
			loggedCount = excludedReasonLoggedCounts.AddOrUpdate(reason, 1, (_, count) => count + 1);
			if (loggedCount <= maxExcludedLogsPerReason)
				Logger.Instance.Warn(T("Log.ExcludedFile", entry.Path, reason, totalCount));
		}
		void LogExcludedSummary() {
			if (!Settings.LogExcludedFiles || excludedReasonCounts.IsEmpty)
				return;
			Logger.Instance.Warn(T("Log.ExcludedFilesSummary"));
			foreach (var reason in excludedReasonCounts.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) {
				var loggedCount = excludedReasonLoggedCounts.TryGetValue(reason.Key, out var value) ? value : 0;
				var suppressedCount = Math.Max(0, reason.Value - loggedCount);
				var suppressionText = suppressedCount > 0 ? T("Log.ExcludedFilesSuppressed", suppressedCount) : string.Empty;
				Logger.Instance.Warn(T("Log.ExcludedFilesSummaryItem", reason.Key, reason.Value, suppressionText));
			}
		}

		/// <summary>
		/// Linear extrapolation of the current phase's remaining time from what it has spent so far.
		/// Clamped at zero: the final item's push has processed == maxPosition, which drove the old
		/// expression negative — rendering as "~0s left" while the phase was still working (#831).
		/// </summary>
		internal static TimeSpan EstimateRemaining(TimeSpan phaseElapsed, int processed, int maxPosition) {
			int remaining = maxPosition - (processed + 1);
			if (remaining <= 0 || processed < 0 || phaseElapsed <= TimeSpan.Zero)
				return TimeSpan.Zero;
			return TimeSpan.FromTicks(phaseElapsed.Ticks * remaining / (processed + 1));
		}

		/// <summary>
		/// The same extrapolation over the cost of the work instead of the number of items: when a
		/// few items take minutes and the rest milliseconds, the item count says nothing about the
		/// time left. Until some cost has been done there is nothing to extrapolate from, so the
		/// caller falls back to the item count (null).
		/// </summary>
		internal static TimeSpan? EstimateRemainingByWork(TimeSpan phaseElapsed, long workDone, long workTotal) {
			if (workTotal <= 0 || workDone <= 0 || phaseElapsed <= TimeSpan.Zero)
				return null;
			if (workDone >= workTotal)
				return TimeSpan.Zero;
			return TimeSpan.FromTicks((long)(phaseElapsed.Ticks * ((double)(workTotal - workDone) / workDone)));
		}

		internal TimeSpan EstimateRemaining(int processed, int maxPosition) {
			TimeSpan phaseElapsed = ElapsedTimer.Elapsed - phaseStartElapsed;
			return EstimateRemainingByWork(phaseElapsed, Interlocked.Read(ref progressWorkDone), progressWorkTotal)
				?? EstimateRemaining(phaseElapsed, processed, maxPosition);
		}

		/// <summary>
		/// <see cref="progressHeartbeat"/>'s callback. The worker-thread pushes raise Progress inside
		/// the scan task, where StartSearch/StartCompare own the catch; this one runs on a threadpool
		/// thread, where a subscriber's exception would take the process down instead. The clock is
		/// cosmetic — never let it end a scan.
		/// </summary>
		internal void HeartbeatTick() {
			try {
				EmitProgressHeartbeat();
			}
			catch (Exception ex) {
				Logger.Instance.Warn($"Progress heartbeat failed (the scan continues): {ex.Message}");
			}
			TryCheckpoint();
		}

		/// <summary>
		/// Re-raises the last progress snapshot with a fresh clock and re-estimated remaining time.
		/// Fires off <see cref="progressHeartbeat"/> while a scan is active, and stays quiet while
		/// real progress is already flowing or the scan is paused (Pause stops ElapsedTimer, so the
		/// clock is meant to stand still).
		/// </summary>
		internal void EmitProgressHeartbeat() {
			if (!ElapsedTimer.IsRunning) return; // a late tick must not repaint a finished scan
			string? listing = fileListPath;
			progress.Heartbeat(p => p with {
				CurrentFile = listing ?? p.CurrentFile,
				CurrentPosition = listing == null ? p.CurrentPosition : Volatile.Read(ref fileListCount),
				Elapsed = ElapsedTimer.Elapsed,
				Remaining = EstimateRemaining(p.CurrentPosition, p.MaxPosition),
			});
		}

		// Used by IncrementProgress and to report what's happening to a file
		// mid-processing without advancing the file counter.
		// Throttled to the same cadence for both so a stuck file's last-reported
		// stage (e.g. "sampling frame 2/5") hints at where it froze.
		internal void ReportProgress(string path, string stage, int stageCurrent = 0, int stageMax = 0, bool ignoreInterval = false) {
			progress.Update(p => p with {
				CurrentPosition = processedFiles,
				CurrentFile = path,
				Elapsed = ElapsedTimer.Elapsed,
				Remaining = EstimateRemaining(processedFiles, scanProgressMaxValue),
				CurrentStage = stage,
				StageCurrent = stageCurrent,
				StageMax = stageMax,
				Drives = driveProgressTracker?.Snapshot(),
			}, ignoreInterval);

			TryCheckpoint();
		}

		/// <param name="work">This item's share of the phase's workTotal (see InitProgress); ignored when the phase counts items.</param>
		internal void IncrementProgress(string path, long work = 0) {
			if (work > 0)
				Interlocked.Add(ref progressWorkDone, work);
			// Atomic: workers of all concurrent drive groups increment this counter, and a
			// torn increment would lose the processedFiles == scanProgressMaxValue final push.
			int processed = Interlocked.Increment(ref processedFiles);
			var ignoreInterval = processed == scanProgressMaxValue;
			ReportProgress(path, currentStageLabel, ignoreInterval: ignoreInterval);
		}

		/// <summary>
		/// Saves the scan's progress when a checkpoint is due: every
		/// <see cref="Settings.DatabaseCheckpointIntervalMinutes"/>, and while the scan is paused as
		/// soon as another item is done, because workers finish the file they are on after the click.
		/// </summary>
		void TryCheckpoint() {
			if (!IsCheckpointDue() || !Monitor.TryEnter(checkpointLock))
				return; // a save is running already; this thread has better things to do than wait for it
			try {
				if (IsCheckpointDue())
					SaveProgress();
			}
			finally {
				Monitor.Exit(checkpointLock);
			}
		}

		bool IsCheckpointDue() {
			if (saveStageProgress == null && !databaseUnsaved)
				return false;
			if (pauseTokenSource.IsPaused)
				return processedFiles != processedFilesSaved;
			return Settings.DatabaseCheckpointIntervalMinutes > 0 &&
				DateTime.UtcNow - lastCheckpointTime >= TimeSpan.FromMinutes(Settings.DatabaseCheckpointIntervalMinutes);
		}

		/// <summary>
		/// Writes everything the scan has finished so far to disk, waiting for a save already running.
		/// Call it before the process ends: a scan in progress then loses only the files it is on.
		/// Does nothing when no scan is running. Best-effort: it runs on worker threads inside loops
		/// that a failed save must not abort, and the save at the end of a stage still follows.
		/// </summary>
		public void SaveProgress() {
			lock (checkpointLock) {
				if (saveStageProgress == null && !databaseUnsaved)
					return;
				processedFilesSaved = processedFiles;
				try {
					saveStageProgress?.Invoke();
					if (databaseUnsaved)
						SaveDatabaseChanges();
					Logger.Instance.Info(pauseTokenSource.IsPaused
						? "Paused: progress saved — safe to close the app (a later rescan resumes from it)."
						: "Scan progress saved to disk.");
				}
				catch (Exception ex) {
					Logger.Instance.Warn($"Saving the scan progress failed (the scan continues): {ex}");
				}
				// Counted from the end, so that a save slower than the interval is not followed by the next at once.
				lastCheckpointTime = DateTime.UtcNow;
			}
		}

		/// <summary>Saves the database outside of gathering, where <see cref="databaseUnsaved"/> tracks its changes.</summary>
		void SaveDatabaseChanges() {
			databaseUnsaved = false; // first: a change made while the file is written belongs to the next save
			try {
				DatabaseUtils.SaveDatabase();
			}
			catch {
				databaseUnsaved = true;
				throw;
			}
		}

		/// <summary>
		/// Registers how to save the progress of the stage that starts now. <paramref name="save"/> runs
		/// while the stage's workers go on, never twice at a time. Returns it for <see cref="FinishProgressSaves"/>.
		/// </summary>
		internal Action BeginProgressSaves(Action save) {
			lock (checkpointLock) {
				saveStageProgress = save;
				processedFilesSaved = -1;
				lastCheckpointTime = DateTime.UtcNow;
			}
			return save;
		}

		/// <summary>
		/// Ends the stage with its last save, also after Stop. Under the lock, so that it does not race
		/// a checkpoint and <see cref="SaveProgress"/> only returns once it is on disk. A stopped scan can
		/// still be finishing when the next one runs, so only the stage's own registration is removed.
		/// </summary>
		internal void FinishProgressSaves(Action registered, Action finalSave) {
			lock (checkpointLock) {
				finalSave();
				if (ReferenceEquals(saveStageProgress, registered))
					saveStageProgress = null;
			}
		}

		public static bool FFmpegExists => !string.IsNullOrEmpty(FfmpegEngine.FFmpegPath);
		public static bool FFprobeExists => !string.IsNullOrEmpty(FFProbeEngine.FFprobePath);
		public static bool NativeFFmpegExists => FFTools.FFmpegNative.FFmpegHelper.DoFFmpegLibraryFilesExist;

		/// <param name="searchAndCompare">
		/// When true (GUI/Web default) the search chains straight into <see cref="StartCompare"/>.
		/// Callers that drive the two phases separately — the CLI runs hashing and comparison as
		/// distinct awaitable steps — must pass false, otherwise compare runs twice and the two
		/// concurrent <see cref="DatabaseUtils.SaveDatabase"/> calls race over the temp database
		/// file (#803).
		/// </param>
		public async void StartSearch(bool searchAndCompare = true) {
			CancellationTokenSource? scan = null;
			try {
				PrepareSearch();
				scan = cancelationTokenSource;
				SearchTimer.Start();
				ElapsedTimer.Start();
				Logger.Instance.BeginSession(T("Log.SessionScan"));
				compareIsChainedToSearch = true;
				Logger.Instance.Info(T("Log.BuildingFileList"));
				await BuildFileList(scan.Token);
				Logger.Instance.Info(T("Log.FinishedBuildingFileList", SearchTimer.StopGetElapsedAndRestart()));
				FilesEnumerated?.Invoke(this, new EventArgs());
				// The scan's own: a stopped scan that is still finishing must not close or use the next one's.
				AudioFrameStore? frameStore = null;
				Action progressSaves = BeginProgressSaves(() => {
					// Before the database: the audio of a file that has its fingerprint there is not read again.
					frameStore?.Flush();
					SaveGatheringProgress();
				});
				try {
					if (!scan.IsCancellationRequested && Settings.UseAiMatching) {
						unionEmbeddingStore = AI.UnionEmbeddingStore.Load();
						if (unionEmbeddingStore.LoadFailed)
							Logger.Instance.Warn(T("Log.AiMatchingSkipped")); // the compare finds the empty store and abstains
						else {
							unionEmbeddingStore.RekeyToDatabase(AllDatabasePaths(), DatabaseUtils.Database);
							aiEmbeddingPipeline = new AI.EmbeddingPipeline(AI.AiComponents.ModelPath, unionEmbeddingStore, scan.Token);
						}
					}
					Logger.Instance.Info(T("Log.GatheringMediaInfo"));
					if (!scan.IsCancellationRequested) {
						if (Settings.EnablePartialClipDetection)
							frameStore = await Task.Run(OpenFrameStore);
						await GatherInfos(frameStore);
						if (frameStore != null && !scan.IsCancellationRequested)
							await Task.Run(() => PruneFrameStore(frameStore, scan.Token));
					}
					if (aiEmbeddingPipeline != null) {
						// The bounded queue keeps this drain short, but on a slow CPU a few
						// hundred frames can still be pending — give the wait its own stage.
						InitProgress(1, T("Scan.Stage.AiEmbedding"));
						await aiEmbeddingPipeline.CompleteAsync();
						IncrementProgress(string.Empty);
						Logger.Instance.Info($"AI embeddings computed for this scan: {aiEmbeddingPipeline.EmbeddedCount}");
					}
				}
				finally {
					filesFoundThisScan = null;
					frameStore?.Dispose();
					aiEmbeddingPipeline?.Dispose();
					aiEmbeddingPipeline = null;
				}
				Logger.Instance.Info(T("Log.FinishedGatheringHashes", SearchTimer.StopGetElapsedAndRestart()));
				foreach (string line in FfmpegEngine.AutoTuner.Summary())
					Logger.Instance.Info($"Hardware acceleration 'auto': {line}.");
				// Save before signaling completion: consumers (e.g. the CLI) may treat the
				// event as "done" and exit the process, which previously killed this thread
				// mid-write and left a torn ScannedFiles_new.db behind.
				// The embedding store stays loaded for the chained compare phase.
				FinishProgressSaves(progressSaves, () => {
					unionEmbeddingStore?.Save(WithPathsOnMissingDrives(AllDatabasePaths(), unionEmbeddingStore.Paths));
					SaveDatabaseChanges();
				});
				if (IsReplaced(scan))
					return;
				BuildingHashesDone?.Invoke(this, new EventArgs());
				if (!scan.IsCancellationRequested) {
					if (searchAndCompare)
						RunCompare(continuesSearch: true);
					else
						isScanning = false; // search-only: no StartCompare to clear it
				}
				else {
					isScanning = false;
					ScanAborted?.Invoke(this, new EventArgs());
					Logger.Instance.Info(T("Log.ScanAborted"));
				}
			}
			catch (Exception ex) {
				AbortScanOnError(ex, scan);
			}
		}

		/// <summary>
		/// The checkpoint of the gathering stage, which changes the database all the time. The sidecar
		/// is not pruned here: the keep-set is only worth building for the stage's last save.
		/// </summary>
		internal void SaveGatheringProgress() {
			unionEmbeddingStore?.Save(keepOnly: null);
			DatabaseUtils.SaveDatabase();
			Logger.Instance.Info(T("Log.DatabaseCheckpoint", DatabaseUtils.Database.Count));
		}

		/// <summary>Opening reads through the whole file, which shows as a stage of its own once that can take a while.</summary>
		AudioFrameStore? OpenFrameStore() {
			var file = new FileInfo(AudioFrameStore.FilePath);
			if (file.Exists && file.Length >= frameStoreSizeWorthAStage)
				InitProgress(1, T("Scan.Stage.AudioFrames"));
			return AudioFrameStore.Open(file.FullName);
		}
		internal long frameStoreSizeWorthAStage = 100L << 20;

		void PruneFrameStore(AudioFrameStore store, CancellationToken ct) =>
			store.Prune(DatabaseUtils.Database.Where(e => e.AudioFingerprint?.Length > 0).Select(e => e.AudioFingerprint!), (done, total) => {
				if (done == 0)
					InitProgress(total, T("Scan.Stage.AudioFrames"));
				else
					IncrementProgress(string.Empty);
			}, ct);

		public void StartCompare() => RunCompare(continuesSearch: false);

		async void RunCompare(bool continuesSearch) {
			CancellationTokenSource? scan = null;
			try {
				// Standalone compare runs (GUI compare-only rescan, CLI compare command) get
				// their own log session; a compare chained to StartSearch stays in the scan's.
				if (!compareIsChainedToSearch)
					Logger.Instance.BeginSession(T("Log.SessionCompare"));
				compareIsChainedToSearch = false;
				PrepareCompare(continuesSearch);
				scan = cancelationTokenSource;
				if (!pauseTokenSource.IsPaused) { // otherwise Resume starts them
					SearchTimer.Start();
					ElapsedTimer.Start();
				}
				await Task.Run(PrepareCompareEntries);
				Logger.Instance.Info(T("Log.ScanForDuplicates"));
				if (!scan.IsCancellationRequested)
					await Task.Run(ScanForDuplicates, scan.Token);
				if (!scan.IsCancellationRequested && Settings.EnablePartialClipDetection)
					await Task.Run(ScanForPartialDuplicates, scan.Token);
				// After the audio pass: of what it already grouped only one file is compared, the
				// visual pass only adds pairs audio could not see (no/replaced audio, music-only).
				if (!scan.IsCancellationRequested && Settings.EnableAiPartialDetection)
					await Task.Run(ScanForPartialDuplicatesVisual, scan.Token);
				if (!scan.IsCancellationRequested)
					await Task.Run(BackfillTrackLanguages, scan.Token);
				if (scan.IsCancellationRequested) {
					// The passes swallow their internal OperationCanceledExceptions, so a
					// Stop pressed during any of them would otherwise fall through to
					// ScanDone and present partial results as a completed scan.
					AbortScanOnError(new OperationCanceledException(), scan);
					return;
				}
				SearchTimer.Stop();
				ElapsedTimer.Stop();
				Logger.Instance.Info(T("Log.FinishedScanForDuplicates", SearchTimer.Elapsed));
				LogGroupStatistics();
				Logger.Instance.Info(T("Log.HighlightingBestResults"));
				HighlightBestMatches();
				// Save before signaling completion — see the matching comments in StartSearch.
				lock (checkpointLock)
					SaveDatabaseChanges();
				isScanning = false;
				ScanDone?.Invoke(this, new EventArgs());
				Logger.Instance.Info(T("Log.ScanDone"));
			}
			catch (Exception ex) {
				AbortScanOnError(ex, scan);
			}
		}

		/// <summary>
		/// Whether another scan has started since <paramref name="scan"/> did. <see cref="Stop"/> reports
		/// the end while the threads are still finishing, so the next scan can start before the stopped one
		/// has ended. What is shared belongs to the new one from then on: its state, its saves, its results
		/// and the events that tell how it ends.
		/// </summary>
		bool IsReplaced(CancellationTokenSource? scan) => scan != null && !ReferenceEquals(scan, cancelationTokenSource);

		/// <summary>
		/// Terminates a scan whose task died on an exception. StartSearch/StartCompare are
		/// async void, so anything escaping them lands on the UI thread's
		/// SynchronizationContext instead of a caller's catch block: the app survived, but
		/// isScanning stayed true, ScanDone/ScanAborted never fired and Stop had no task
		/// left to cancel — the GUI sat on "Stopping all scan threads..." until the user
		/// killed the process (#821, an OutOfMemoryException during a database checkpoint).
		/// No unconditional database save here: after an unknown failure the in-memory database
		/// may not be loaded yet (e.g. PrepareSearch threw), and persisting it would overwrite the
		/// user's good database file with an empty one. <see cref="SaveProgress"/> only writes what
		/// a stage registered or changed, which none does before the database is loaded.
		/// </summary>
		/// <param name="scan">The cancel source of the scan that ends, null when it did not get that far.</param>
		void AbortScanOnError(Exception ex, CancellationTokenSource? scan) {
			if (IsReplaced(scan)) {
				if (ex is not OperationCanceledException)
					Logger.Instance.Error($"The scan stopped before this one ended with an error: {ex}");
				return;
			}
			compareIsChainedToSearch = false;
			// Normally cleared when gathering ends; a file list that died first must not leave
			// stale "seen on disk" paths for a later compare-only run on this engine.
			filesFoundThisScan = null;
			if (ex is OperationCanceledException)
				Logger.Instance.Info(T("Log.ScanAborted"));
			else
				Logger.Instance.Error($"Scan aborted because of an unexpected error: {ex}");
			SearchTimer.Stop();
			ElapsedTimer.Stop();
			// Before anyone hears of the end: the CLI exits the process on it.
			SaveProgress();
			saveStageProgress = null;
			isScanning = false;
			ScanAborted?.Invoke(this, new EventArgs());
		}

		void PrepareSearch() {
			ResetExcludedLogging();
			//Using VDF.GUI we know fftools exist at this point but VDF.Core might be used in other projects as well
			if (!Settings.UseNativeFfmpegBinding && !FFmpegExists)
				throw new FFNotFoundException("Cannot find FFmpeg");
			if (!FFprobeExists)
				throw new FFNotFoundException("Cannot find FFprobe");
			if (Settings.UseNativeFfmpegBinding && !FFTools.FFmpegNative.FFmpegHelper.DoFFmpegLibraryFilesExist)
				throw new FFNotFoundException($"Cannot find FFmpeg libraries. {FFTools.FFmpegNative.FFmpegHelper.DescribeExpectedLibraries()}");
			// Fail fast with an actionable message instead of erroring on every file later.
			if (Settings.NeedsAiComponents)
				AI.AiComponents.EnsureReady();

			CancelAllTasks();

			FfmpegEngine.HardwareAccelerationMode = Settings.HardwareAccelerationMode;
			FfmpegEngine.AutoTuner.Reset();
			FfmpegEngine.ThumbnailTuner.Reset();
			FfmpegEngine.CustomFFArguments = Settings.CustomFFArguments;
			FfmpegEngine.UseNativeBinding = Settings.UseNativeFfmpegBinding;
			DatabaseUtils.CustomDatabaseFolder = Settings.CustomDatabaseFolder;
			DatabaseUtils.InvalidateDatabaseFolder();
			ScanCrashJournal.Initialize(DatabaseUtils.GetDatabaseFolderPath());
			// The database is about to be read from disk again.
			saveStageProgress = null;
			databaseUnsaved = false;
			Duplicates.Clear();
			positionList.Clear();
			ElapsedTimer.Reset();
			SearchTimer.Reset();

			BuildPositionList();
			NormalizeScanPaths();

			isScanning = true;
		}

		void BuildPositionList() {
			positionList.Clear();
			positionList.AddRange(BuildSamplePositions(Settings.ThumbnailCount));
		}

		/// <summary>
		/// Relative positions (between 0 and 1, both exclusive) of the frames sampled per
		/// video: evenly spaced, never the very first or last frame. The one definition for
		/// the scan, the thumbnail reload, the pair diagnostic and the frontends that show
		/// the sampled frames, so that what is shown is what was compared.
		/// </summary>
		public static List<float> BuildSamplePositions(int thumbnailCount) {
			var positions = new List<float>(Math.Max(0, thumbnailCount));
			float positionCounter = 0f;
			for (int i = 0; i < thumbnailCount; i++) {
				positionCounter += 1.0F / (thumbnailCount + 1);
				positions.Add(positionCounter);
			}
			return positions;
		}

		/// <summary>
		/// FileEntry.Folder is always an absolute path without a trailing separator, but the
		/// include/blacklist entries arrive as typed (CLI flags, Web text fields, JSON settings).
		/// A relative path or trailing slash made the StartsWith inclusion check silently skip
		/// every database entry — scans found 0 duplicates with no hint why (issue #790).
		/// Only looks at the text: scans start on the UI thread, so anything that asks the disk
		/// belongs in <see cref="ResolveScanPathSpellings"/>.
		/// </summary>
		void NormalizeScanPaths() {
			static HashSet<string> Normalize(HashSet<string> paths) {
				var result = new HashSet<string>();
				foreach (var path in paths) {
					// An exclude pattern without a root ("*sample*") matches folder names anywhere;
					// as a path below the working directory it would match nothing.
					if (path.IndexOfAny(['*', '?']) >= 0 && !Path.IsPathRooted(path)) {
						result.Add(path);
						continue;
					}
					string normalized = path;
					try {
						normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
					}
					catch { /* keep the original string if it cannot be resolved */ }
					result.Add(normalized);
				}
				return result;
			}
			Settings.IncludeList = Normalize(Settings.IncludeList);
			Settings.BlackList = Normalize(Settings.BlackList);
		}

		/// <summary>Replaceable so tests can see when the disk is asked.</summary>
		internal Func<string, string> resolveOnDiskSpelling = FileUtils.ResolveOnDiskSpelling;
		/// <summary>Replaceable so tests can play a drive that does not answer.</summary>
		internal Func<string, bool> directoryExists = Directory.Exists;

		/// <summary>
		/// Gives the include and exclude folders their spelling on disk. Every scanned file path is
		/// built from the include folders: on a case- or normalization-insensitive volume a
		/// differently spelled one still resolves, and would otherwise make every file look new on
		/// every scan. Lists each folder's parents, and an unreachable server can take seconds to
		/// give up, so this must run on a background thread.
		/// </summary>
		void ResolveScanPathSpellings(Action<string>? onFolder = null) {
			string Resolve(string path) {
				onFolder?.Invoke(path);
				return resolveOnDiskSpelling(path);
			}
			Settings.IncludeList = Settings.IncludeList.Select(Resolve).ToHashSet();
			Settings.BlackList = Settings.BlackList.Select(Resolve).ToHashSet();
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		double GetGrayBytesIndex(FileEntry entry, float position) =>
			entry.GetGrayBytesIndex(position, Settings.MaxSamplingDurationSeconds);

		/// <summary>
		/// Keep-set for the AI sidecar caches: every path the scan database knows. Sidecar
		/// records are pruned only when their file left the database entirely — pruning by
		/// the current scan's eligible set would wipe other libraries' expensive embeddings
		/// on every alternating scan.
		/// </summary>
		static HashSet<string> AllDatabasePaths() =>
			DatabaseUtils.Database.Select(e => e.Path).ToHashSet(
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

		// Drives and shares are mounted below these. Without a mount there, a path says nothing about its file.
		static readonly string[] mountContainers = ["/Volumes/", "/mnt/", "/media/", "/run/media/"];
		/// <summary><see cref="IsDriveReady"/> for where the root is always "/", so it is always ready.</summary>
		internal static bool IsOnMissingDrive(string path, IReadOnlyList<string> mountRoots) =>
			!IsDriveReady(path) && !Directory.Exists(Path.GetPathRoot(path)) || // a share given as \\server\share is never "ready"
			!CoreUtils.IsWindows && mountContainers.Any(c => path.StartsWith(c, StringComparison.Ordinal)) &&
				DriveScanPlanner.GetRootKey(path, mountRoots) == "/";
		/// <summary>
		/// Adds the paths of <paramref name="stored"/> that are on a drive that is not connected: their
		/// entries can be gone from the database, but computing their AI data again can take hours.
		/// </summary>
		internal static HashSet<string> WithPathsOnMissingDrives(IReadOnlySet<string> databasePaths, IEnumerable<string> stored) {
			var keep = new HashSet<string>(databasePaths, CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
			var mountRoots = DriveScanPlanner.SnapshotMountRoots();
			keep.UnionWith(stored.Where(p => !databasePaths.Contains(p))
				.GroupBy(p => Path.GetDirectoryName(p)) // one drive check per folder
				.Where(folder => IsOnMissingDrive(folder.First(), mountRoots))
				.SelectMany(folder => folder));
			return keep;
		}

		/// <param name="continuesSearch">
		/// The compare is the second half of a running scan. That scan's pause and stop state stays
		/// in force: a pause clicked while the last files were read used to be dropped here, and the
		/// comparison ran although the window said "Paused" (#937).
		/// </param>
		internal void PrepareCompare(bool continuesSearch = false) {
			// Fail fast like PrepareSearch: the visual partial pass constructs the ONNX
			// session at the END of a compare run — without this gate a compare-only run
			// with missing components dies hours in with a raw DllNotFoundException. The
			// union pass only reads cached embeddings at compare time and needs nothing.
			if (Settings.EnableAiPartialDetection)
				AI.AiComponents.EnsureReady();
			if (positionList.Count == 0) {
				// Fresh process running compare-only (CLI 'compare' on an existing database):
				// the list is built during PrepareSearch, which never ran here (issue #790).
				BuildPositionList();
			}
			else if (Settings.ThumbnailCount != positionList.Count) {
				throw new Exception("Number of thumbnails can't be changed between quick rescans! Rescan has been aborted.");
			}
			NormalizeScanPaths();

			if (!continuesSearch)
				CancelAllTasks();

			Duplicates.Clear();
			SearchTimer.Reset();
			if (!ElapsedTimer.IsRunning && !continuesSearch)
				ElapsedTimer.Reset();

			isScanning = true;
		}

		/// <summary>
		/// The part of a compare's preparation that reads the disk or walks the whole database.
		/// Runs on a background thread: compares are started from the UI thread.
		/// </summary>
		internal void PrepareCompareEntries() {
			ResolveScanPathSpellings();
			bool loadedHere = DatabaseUtils.Database.Count == 0;
			if (loadedHere) {
				// Also a compare-only concern: the database is normally loaded by
				// StartSearch's BuildFileList, which never ran in this process (issue #790).
				DatabaseUtils.CustomDatabaseFolder = Settings.CustomDatabaseFolder;
				DatabaseUtils.InvalidateDatabaseFolder();
				// Loading migrates old entries and the check below refreshes their flags.
				databaseUnsaved = DatabaseUtils.LoadDatabase();
			}
			// BuildFileList normally drops these; without it a respelled file is compared with itself.
			// Also needed when the database was loaded earlier (the GUI loads it at startup): include
			// folders take their on-disk spelling, so entries stored under another one fall out of scope.
			if (PruneStaleSpellings() + RespellEntriesUnderIncludeFolders() > 0)
				databaseUnsaved = true;
			if (loadedHere) {
				// The invalid flag is not persisted and defaults to true; it is normally
				// cleared per entry by StartSearch's hashing pass. Without this pass a
				// compare-only run sees every imported entry as invalid (0 files compared).
				foreach (FileEntry entry in DatabaseUtils.Database) {
					entry.invalid = InvalidEntry(entry, out _, out string? reason);
					if (entry.invalid && reason != null)
						LogExcludedFile(entry, reason);
				}
			}

			// #863: a compare-only run (CLI compare, quick rescan) never goes through
			// BuildFileList, so crash breadcrumbs from a previous session stayed uncollected -
			// a file that took the process down inside the partial-clip visual gate was
			// decoded again on the next run and killed it again. Collect them here too;
			// after a full scan in the same session this finds nothing.
			ScanCrashJournal.Initialize(DatabaseUtils.GetDatabaseFolderPath());
			QuarantineCrashSuspects();
		}

		void CancelAllTasks() {
			if (!cancelationTokenSource.IsCancellationRequested)
				cancelationTokenSource.Cancel();
			cancelationTokenSource = new CancellationTokenSource();
			pauseTokenSource = new PauseTokenSource();
			isScanning = false;
		}

		/// <summary>
		/// #861: a native access violation (corrupt file inside an FFmpeg library) kills the
		/// process without any managed error path — nothing gets flagged, so every following
		/// scan re-attempts the same file and dies at the same point. If a previous session
		/// left crash breadcrumbs, flag the files that were in flight like a completed
		/// failure: they are skipped from now on (recoverable via the "always retry failed
		/// files" setting) and the log finally names the file that took the app down.
		/// </summary>
		void QuarantineCrashSuspects() {
			List<ScanCrashJournal.Suspect> suspects = ScanCrashJournal.CollectLeftovers();
			int flagged = ApplyCrashQuarantine(DatabaseUtils.Database, suspects,
				entry => Logger.Instance.Warn(T("Log.CrashQuarantine", entry.Path)));
			// The breadcrumbs are deleted on collection, so the flags they produced must hit
			// disk now: a compare-only run never saves the database on its own, and losing
			// the flags would re-arm the crash for the following run (#863).
			if (flagged > 0)
				DatabaseUtils.SaveDatabase();
		}

		/// <summary>
		/// Whether an entry still needs an audio-fingerprint extraction pass.
		/// Failed entries carry AudioFingerprintError with an empty fingerprint, crash-quarantined
		/// ones (#861) with a null one; <paramref name="alwaysRetryFailedSampling"/> re-enables both.
		/// A usable fingerprint next to the flag is kept.
		/// </summary>
		internal static bool NeedsAudioFingerprint(FileEntry entry, bool partialClipDetectionEnabled, bool alwaysRetryFailedSampling) =>
			partialClipDetectionEnabled &&
			!entry.IsImage &&
			!entry.Flags.Has(EntryFlags.NoAudioTrack) &&
			!entry.Flags.Has(EntryFlags.SilentAudioTrack) &&
			(entry.Flags.Has(EntryFlags.AudioFingerprintError)
				? alwaysRetryFailedSampling && !(entry.AudioFingerprint?.Length > 0)
				: entry.AudioFingerprint == null);

		/// <summary>
		/// Whether the partial-clip visual gate must not decode this pair. ThumbnailError marks
		/// files whose frame extraction failed - including files quarantined by the crash
		/// journal after a native decoder crash (#863). Decoding them again would fail again at
		/// best and take the process down at worst; the audio match alone decides for such pairs.
		/// </summary>
		internal static bool PartialVerifyDecodeBlocked(FileEntry source, FileEntry clip) =>
			source.Flags.Has(EntryFlags.ThumbnailError) || clip.Flags.Has(EntryFlags.ThumbnailError);

		/// <summary>Flags every database entry named by a crash suspect; returns how many were flagged.</summary>
		internal static int ApplyCrashQuarantine(IEnumerable<FileEntry> entries,
			IReadOnlyList<ScanCrashJournal.Suspect> suspects, Action<FileEntry>? onQuarantined = null) {
			if (suspects.Count == 0)
				return 0;
			var byPath = new Dictionary<string, string>(
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
			foreach (ScanCrashJournal.Suspect suspect in suspects)
				byPath.TryAdd(suspect.Path, suspect.Phase);
			int flagged = 0;
			foreach (FileEntry entry in entries) {
				if (!byPath.TryGetValue(entry.Path, out string? phase))
					continue;
				// Audio crashes only poison the fingerprint pass — the entry's gray bytes
				// are typically fine, so it must stay comparable by video.
				if (phase == ScanCrashJournal.PhaseAudio)
					entry.Flags.Set(EntryFlags.AudioFingerprintError);
				else
					// Sampling, image and partial-verify crashes all poison frame decoding.
					// ThumbnailError also blocks the partial-clip visual gate from decoding
					// the file again (PartialVerifyDecodeBlocked, #863).
					entry.Flags.Set(EntryFlags.ThumbnailError);
				flagged++;
				onQuarantined?.Invoke(entry);
			}
			return flagged;
		}

		internal Task BuildFileList(CancellationToken cancellationToken) => Task.Run(() => {
			fileListCount = 0;
			// How many files there are is only known at the end: a maximum of 0 says so.
			InitProgress(0, T("Scan.Stage.BuildingFileList"));
			try {
				ReadFileList(cancellationToken);
			}
			finally {
				fileListPath = null;
			}
		});

		void ReadFileList(CancellationToken cancellationToken) {

			ResolveScanPathSpellings(path => fileListPath = path);
			fileListPath = string.Empty; // reading the database, no folder
			DatabaseUtils.LoadDatabase();
			QuarantineCrashSuspects();

			int prunedSpellings = PruneStaleSpellings();
			if (prunedSpellings > 0)
				Logger.Instance.Info($"Removed {prunedSpellings:N0} stale database entr{(prunedSpellings == 1 ? "y" : "ies")} left by case- or normalization-only renames");

			int oldFileCount = DatabaseUtils.Database.Count;

			var relinkBySize = BuildRelinkIndex();
			var folderListings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
			int relinkedCount = 0;
			filesFoundThisScan = new HashSet<string>(CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

			foreach (string path in Settings.IncludeList) {
				if (cancellationToken.IsCancellationRequested)
					return;
				fileListPath = path;
				if (!directoryExists(path)) {
					// A disconnected network drive or removed folder would otherwise be
					// skipped without a trace, making the scan look broken (0 files found).
					Logger.Instance.Warn($"Search directory not found or inaccessible, skipping: '{path}'. If this is a network drive, make sure it is connected (or use the \\\\server\\share UNC path instead of a drive letter).");
					continue;
				}

				foreach (FileInfo file in FileUtils.GetFilesRecursive(path, Settings.IgnoreReadOnlyFolders, Settings.IgnoreReparsePoints,
					Settings.IncludeSubDirectories, Settings.IncludeImages, Settings.BlackList.ToList(), cancellationToken,
					FolderWalkParallelism(DriveScanPlanner.IsNetworkRoot(path), Settings.MaxDegreeOfParallelism),
					folder => fileListPath = folder, () => Interlocked.Increment(ref fileListCount))) {
					if (cancellationToken.IsCancellationRequested)
						return;
					// Looking for the old place of a moved file can wait for a drive that is gone.
					fileListPath = file.FullName;
					FileEntry fEntry;
					try {
						fEntry = new(file);
					}
					catch (Exception e) {
						//https://github.com/0x90d/videoduplicatefinder/issues/237
						Logger.Instance.Warn($"Skipped file '{file}' because of {e}");
						continue;
					}
					if (!DatabaseUtils.Database.TryGetValue(fEntry, out var dbEntry)) {
						// Path not in the DB: either a genuinely new file or one moved/renamed from a
						// path that's now gone. Relink the latter so its analysis survives the move.
						if (TryRelinkMovedFile(fEntry, relinkBySize, folderListings))
							relinkedCount++;
						else
							DatabaseUtils.Database.Add(fEntry);
					}
					else
						RefreshExistingEntry(fEntry, dbEntry);
					filesFoundThisScan.Add(fEntry.Path);
				}
			}

			Logger.Instance.Info($"Files in database: {DatabaseUtils.Database.Count:N0} ({DatabaseUtils.Database.Count - oldFileCount:N0} files added)");
			if (relinkedCount > 0)
				Logger.Instance.Info($"Detected {relinkedCount:N0} moved/renamed file(s) — reused existing analysis (no re-decode)");
		}

		// A path that is already in the database: decide whether its cached analysis survives this
		// rescan. Size changed -> content changed -> re-analyze. Same size but timestamps moved is
		// usually a touch/copy/restore or a container-only rewrite with identical bytes, and
		// re-decoding those wastes hours on big libraries — keep the cached analysis when the content
		// fingerprint PROVES the bytes unchanged. Anything unverifiable (either hash missing, file
		// unreadable, or a pre-OsHash entry not yet backfilled) re-analyzes exactly as before.
		internal static void RefreshExistingEntry(FileEntry fEntry, FileEntry dbEntry) {
			// Windows matches paths case-insensitively, so a case-only rename lands here with the old
			// spelling still stored. Take the spelling on disk so results and exports show the real name.
			if (!dbEntry.Path.Equals(fEntry.Path, StringComparison.Ordinal))
				DatabaseUtils.UpdateFilePath(fEntry.Path, dbEntry);
			if (fEntry.FileSize != dbEntry.FileSize) {
				DatabaseUtils.Database.Remove(dbEntry);
				DatabaseUtils.Database.Add(fEntry);
			}
			else if (fEntry.DateCreated != dbEntry.DateCreated ||
					fEntry.DateModified != dbEntry.DateModified) {
				string? osHash = OsHashUtils.TryCompute(fEntry.Path);
				if (osHash != null && osHash == dbEntry.OsHash) {
					// Same bytes, just re-dated: keep the analysis and refresh the timestamps
					// so the next scan doesn't re-verify.
					dbEntry.DateCreated = fEntry.DateCreated;
					dbEntry.DateModified = fEntry.DateModified;
				}
				else {
					DatabaseUtils.Database.Remove(dbEntry);
					DatabaseUtils.Database.Add(fEntry);
				}
			}
		}

		// Databases written before case- and normalization-only renames were relinked can hold the
		// same physical file twice (movie.mp4 and Movie.mp4, or café.mp4 in NFC and NFD). Both
		// resolve on an insensitive volume, so the file was compared with itself. Drop the spelling
		// that no longer exists on disk. Windows keys the database case-insensitively, but NFC/NFD
		// twins can still arise there on a share served from a normalization-insensitive volume.
		internal static int PruneStaleSpellings() {
			var stale = new List<FileEntry>();
			// A library kept twice on a case-sensitive volume (Videos and videos) makes every file a pair here.
			var folderListings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
			// Normalize() returns the same string when it is already NFC, so ASCII paths cost nothing.
			foreach (var g in DatabaseUtils.Database.GroupBy(e => FileUtils.NormalizeOrSelf(e.Path), StringComparer.OrdinalIgnoreCase)) {
				var spellings = g.ToList();
				if (spellings.Count < 2)
					continue;
				var groupStale = spellings.Where(e => spellings.Any(o => !ReferenceEquals(o, e) &&
					(FileUtils.IsStaleSpellingOf(e.Path, o.Path, folderListings) || IsUnresolvableSpellingOf(e, o)))).ToList();
				// No spelling matches the disk (renamed more than once): keep one so the
				// scan's relink moves it, and its analysis, to the current name instead of re-decoding.
				if (groupStale.Count == spellings.Count)
					groupStale.RemoveAt(0);
				stale.AddRange(groupStale);
			}
			foreach (var e in stale) {
				DatabaseUtils.Database.Remove(e);
				Logger.Instance.Info($"Removed stale spelling from database: '{e.Path}'");
			}
			return stale.Count;
		}

		// Some SMB servers match a differently cased name only some of the time, so an old spelling
		// can stop resolving even on a mount that reports itself case-insensitive. It is then a
		// missing file, which normally keeps its entry; but the same content still on disk under the
		// other spelling makes it a rename, and dropping it loses nothing a missing-file record keeps.
		static bool IsUnresolvableSpellingOf(FileEntry e, FileEntry other) =>
			e.OsHash != null && e.OsHash == other.OsHash && e.FileSize == other.FileSize &&
			!File.Exists(e.Path) && File.Exists(other.Path);

		// Include folders take their on-disk spelling, but paths stored before that keep the spelling
		// that was typed, which IsInIncludeScope no longer matches. A full scan relinks them; a
		// compare-only run doesn't scan, so respell them here. Only entries that fall under an include
		// folder when case and normalization are ignored are touched, so out-of-scope (possibly
		// offline) drives are never read.
		internal int RespellEntriesUnderIncludeFolders() {
			var includes = Settings.IncludeList.Select(FileUtils.NormalizeOrSelf).ToList();
			var respellings = new List<(FileEntry Entry, string Path)>();
			// Resolving lists every ancestor folder, so do it once per folder rather than per file.
			// Only the folder decides scope; a file name's own spelling is left to the next scan's relink.
			var folderSpellings = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var e in DatabaseUtils.Database) {
				if (IsInIncludeScope(e))
					continue;
				string folder = FileUtils.NormalizeOrSelf(e.Folder);
				// Mirrors IsInIncludeScope: without subdirectories only the include folder itself is in scope,
				// so subfolder entries would stay out of scope after a respell and cost a listing each compare.
				if (!includes.Any(f => Settings.IncludeSubDirectories ? IsAtOrUnder(folder, f) : folder.Equals(f, StringComparison.OrdinalIgnoreCase)))
					continue;
				if (!folderSpellings.TryGetValue(e.Folder, out var onDiskFolder))
					folderSpellings[e.Folder] = onDiskFolder = FileUtils.ResolveOnDiskSpelling(e.Folder);
				string onDisk = Path.Combine(onDiskFolder, Path.GetFileName(e.Path));
				if (!onDisk.Equals(e.Path, StringComparison.Ordinal))
					respellings.Add((e, onDisk));
			}
			int count = 0;
			foreach (var (e, onDisk) in respellings) {
				// Another entry already under the on-disk spelling is the same file; keep that one.
				if (DatabaseUtils.Database.TryGetValue(new FileEntry { _Path = onDisk }, out var existing) && !ReferenceEquals(existing, e))
					continue;
				DatabaseUtils.UpdateFilePath(onDisk, e);
				count++;
			}
			if (count > 0)
				Logger.Instance.Info($"Respelled {count:N0} database entr{(count == 1 ? "y" : "ies")} to match the include folders on disk");
			return count;
		}

		// Case- and normalization-blind version of IsInIncludeScope's prefix test, stopping at a folder
		// boundary so "Media" doesn't take in "media2".
		static bool IsAtOrUnder(string folder, string include) =>
			folder.StartsWith(include, StringComparison.OrdinalIgnoreCase) &&
			(folder.Length == include.Length || Path.EndsInDirectorySeparator(include) ||
			 folder[include.Length] == Path.DirectorySeparatorChar || folder[include.Length] == Path.AltDirectorySeparatorChar);

		// Index existing entries by size so a path-miss in BuildFileList can be checked for being a
		// MOVE (same content fingerprint, old path now gone) or a respelling, and relinked — reusing its
		// analysis instead of re-decoding. Keyed by size so the new file's oshash is computed only when a
		// same-size entry exists (zero reads on a fresh scan, where the DB is empty).
		internal static Dictionary<long, List<FileEntry>> BuildRelinkIndex() {
			var relinkBySize = new Dictionary<long, List<FileEntry>>();
			foreach (var e in DatabaseUtils.Database) {
				if (!relinkBySize.TryGetValue(e.FileSize, out var lst))
					relinkBySize[e.FileSize] = lst = new List<FileEntry>();
				lst.Add(e);
			}
			return relinkBySize;
		}

		// Returns true if fEntry is a moved/renamed version of an existing analysed entry — same size
		// and content fingerprint (oshash), and that entry's recorded path no longer exists — in which
		// case the existing entry is re-keyed to the new path, preserving grayBytes/mediaInfo/PHashes so
		// GatherInfos skips re-decoding it. Ambiguous matches (0 or >1 missing candidates with the same
		// oshash) fall through to "new file" so we never reuse the wrong data. A respelled file that also
		// changed returns false even though the database was updated: fEntry has replaced the old
		// analysis, so adding it again is a no-op.
		internal bool TryRelinkMovedFile(FileEntry fEntry, Dictionary<long, List<FileEntry>> relinkBySize,
			Dictionary<string, HashSet<string>>? folderListings = null) {
			if (!relinkBySize.TryGetValue(fEntry.FileSize, out var sameSize))
				return false;

			// A case- or normalization-only rename on an insensitive volume leaves the old spelling
			// resolvable, which proves it is the same physical file — no fingerprint needed, so this also
			// covers files too small for one and entries not yet backfilled. Re-key it, then let the usual
			// modified-file check decide whether its analysis still holds.
			foreach (var c in sameSize)
				if (FileUtils.IsStaleSpellingOf(c.Path, fEntry.Path, folderListings)) {
					string oldSpelling = c.Path;
					DatabaseUtils.UpdateFilePath(fEntry.Path, c);
					RefreshExistingEntry(fEntry, c);
					Logger.Instance.Info($"Respelled file relinked: '{oldSpelling}' -> '{fEntry.Path}'");
					// When the file also changed, RefreshExistingEntry already put fEntry in place of the old
					// analysis: report false so it isn't counted as reused (the caller's Add is then a no-op).
					return DatabaseUtils.Database.TryGetValue(fEntry, out var kept) && ReferenceEquals(kept, c);
				}

			// A move source is an entry whose recorded path is now gone. (A still-present path means it's
			// a copy, not a move — leave it and treat the new path as a new file.) Only fingerprinted
			// entries can be matched to a moved file's content.
			List<FileEntry>? missing = null;
			foreach (var c in sameSize)
				if (c.OsHash != null && !File.Exists(c.Path))
					(missing ??= new List<FileEntry>()).Add(c);
			if (missing == null)
				return false;

			string? oshash = OsHashUtils.TryCompute(fEntry.Path);
			if (oshash == null)
				return false;

			FileEntry? match = null;
			foreach (var c in missing)
				if (c.OsHash == oshash) {
					if (match != null)
						return false;   // more than one candidate with this fingerprint -> ambiguous, treat as new
					match = c;
				}
			if (match == null)
				return false;

			// Re-key the surviving entry to the new path. Its analysis rides along untouched; only the
			// path/date/size are refreshed so a later rescan at the new path won't flag it as modified.
			string oldPath = match.Path;
			DatabaseUtils.Database.Remove(match);
			match.Path = fEntry.Path;
			match.DateCreated = fEntry.DateCreated;
			match.DateModified = fEntry.DateModified;
			match.FileSize = fEntry.FileSize;
			DatabaseUtils.Database.Add(match);
			Logger.Instance.Info($"Moved file relinked (analysis reused): '{oldPath}' -> '{match.Path}'");
			return true;
		}

		/// <summary>
		/// A video without a picture to compare (<see cref="EntryFlags.TooDark"/>) whose audio partial
		/// clip detection can still match.
		/// </summary>
		bool MatchesByAudioOnly(FileEntry entry) =>
			Settings.EnablePartialClipDetection && !entry.IsImage && entry.Flags.Has(EntryFlags.TooDark);

		// Check if entry should be excluded from the scan for any reason
		// Returns true if the entry is invalid (should be excluded)
		internal bool InvalidEntry(FileEntry entry, out bool reportProgress, out string? reason) {
			reportProgress = true;
			reason = null;

			if (Settings.IncludeImages == false && entry.IsImage) {
				reason = "image files are disabled";
				return true;
			}
			if (Settings.BlackList.Any(f => IsBlackListed(entry.Folder, f))) {
				reason = "path is in the excluded directories list";
				return true;
			}

			/* Skip non-included file before checking if it exists
			 * This greatly improves performance if the file is on
			 * a disconnected network/mobile drive
			 */
			if (!Settings.ScanAgainstEntireDatabase && !IsInIncludeScope(entry)) {
				reportProgress = false;
				reason = "path is not in the included directories list";
				return true;
			}

			if (entry.Flags.Has(EntryFlags.ManuallyExcluded)) {
				reason = "file has been manually excluded";
				return true;
			}
			if (entry.Flags.Has(EntryFlags.TooDark) && !MatchesByAudioOnly(entry)) {
				reason = "file is marked as too dark";
				return true;
			}
			if (!Settings.IncludeMissingFiles && filesFoundThisScan?.Contains(entry.Path) != true && !File.Exists(entry.Path)) {
				reason = "file does not exist";
				return true;
			}
			if (!FileUtils.IsPathFFmpegSafe(entry.Path)) {
				entry.Flags.Set(EntryFlags.MetadataError);
				reason = "path contains characters not encodable to UTF-8 (e.g. lone surrogate from a mangled emoji) — FFmpeg cannot open it";
				return true;
			}

			if (Settings.FilterByFileSize && (entry.FileSize.BytesToMegaBytes() > Settings.MaximumFileSize ||
				entry.FileSize.BytesToMegaBytes() < Settings.MinimumFileSize)) {
				reason = "file size is outside the configured range";
				return true;
			}
			if (Settings.FilterByFilePathContains) {
				bool contains = false;
				foreach (var f in Settings.FilePathContainsTexts) {
					if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(f, entry.Path)) {
						contains = true;
						break;
					}
				}
				if (!contains) {
					reason = "file path does not match the required patterns";
					return true;
				}
			}

			if (Settings.IgnoreReparsePoints) {
				// The flag is stamped at FileEntry creation; entries from databases written
				// before it existed get a one-time stat here and carry the result forward.
				if (!entry.Flags.Has(EntryFlags.ReparsePointChecked)) {
					try {
						FileAttributes attributes = File.GetAttributes(entry.Path);
						entry.Flags.Set(EntryFlags.ReparsePoint, (attributes & FileAttributes.ReparsePoint) != 0);
						entry.Flags.Set(EntryFlags.ReparsePointChecked);
					}
					catch { } // missing/inaccessible file — the existence check above already covers it
				}
				if (entry.Flags.Has(EntryFlags.ReparsePoint)) {
					reason = "file is a reparse point";
					return true;
				}
			}
			if (Settings.FilterByFilePathNotContains) {
				bool contains = false;
				foreach (var f in Settings.FilePathNotContainsTexts) {
					if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(f, entry.Path)) {
						contains = true;
						break;
					}
				}
				if (contains) {
					reason = "file path matches an excluded pattern";
					return true;
				}
			}

			return false;
		}
		bool InvalidEntryForDuplicateCheck(FileEntry entry) =>
			entry.invalid || entry.mediaInfo == null || entry.Flags.Any(EntryFlags.ThumbnailError | EntryFlags.TooDark) || (!entry.IsImage && entry.grayBytes.Count < Settings.ThumbnailCount);

		public static Task<bool> LoadDatabase() => Task.Run(DatabaseUtils.LoadDatabase);
		/// <summary>
		/// Loads the database from a custom folder. Callers with a configured custom
		/// database folder must use this at startup — the parameterless overload resolves
		/// the DEFAULT folder, and the custom one only took effect at the first scan
		/// (PrepareSearch), so every pre-scan consumer (backup restore's tombstone checks,
		/// database viewer, entry counts) read the wrong database.
		/// </summary>
		public static Task<bool> LoadDatabase(string? customDatabaseFolder) => Task.Run(() => {
			DatabaseUtils.CustomDatabaseFolder = string.IsNullOrEmpty(customDatabaseFolder) ? null : customDatabaseFolder;
			DatabaseUtils.InvalidateDatabaseFolder();
			return DatabaseUtils.LoadDatabase();
		});
		public static void SaveDatabase() => DatabaseUtils.SaveDatabase();
		/// <inheritdoc cref="DatabaseUtils.SaveDatabaseInBackground"/>
		public static Task SaveDatabaseInBackground() => DatabaseUtils.SaveDatabaseInBackground();
		/// <inheritdoc cref="DatabaseUtils.FinishPendingSave"/>
		public static void FinishPendingSave() => DatabaseUtils.FinishPendingSave();
		public static void RemoveFromDatabase(FileEntry dbEntry) => DatabaseUtils.Database.Remove(dbEntry);

		// A DB entry can outlive its file. We tell an intentional deletion from a temporarily
		// offline drive by the file's ROOT: drive mounted but file gone = the user deleted it
		// (a "tombstone" whose fingerprint is kept when RememberDeletedContent is on, so a
		// re-download is recognized); drive itself absent (USB unplugged, letter reassigned) =
		// merely offline, must NOT count as deleted. UNC/unrooted paths can't be probed ->
		// conservative: offline, never a tombstone.
		public static bool IsDriveReady(string path) {
			try {
				string? root = Path.GetPathRoot(path);
				if (string.IsNullOrEmpty(root))
					return false;
				return new DriveInfo(root).IsReady;
			}
			catch {
				return false;
			}
		}
		public static bool PathIsTombstone(string path) => !File.Exists(path) && IsDriveReady(path);
		public static bool PathIsOffline(string path) => !File.Exists(path) && !IsDriveReady(path);

		public static void UpdateFilePathInDatabase(string newPath, FileEntry dbEntry) => DatabaseUtils.UpdateFilePath(newPath, dbEntry);
#pragma warning disable CS8601 // Possible null reference assignment
		public static bool GetFromDatabase(string path, out FileEntry? dbEntry) {
			if (!File.Exists(path)) {
				dbEntry = null;
				return false;
			}
			return DatabaseUtils.Database.TryGetValue(new FileEntry(path), out dbEntry);
		}
#pragma warning restore CS8601 // Possible null reference assignment
		public static void BlackListFileEntry(string filePath) => DatabaseUtils.BlacklistFileEntry(filePath);

		// Returns true if folderPath is covered by blacklistEntry.
		// Supports wildcard patterns (*, ?) in blacklistEntry — see https://github.com/0x90d/videoduplicatefinder/issues/582
		static bool IsBlackListed(string folderPath, string blacklistEntry) {
			bool hasWildcard = blacklistEntry.IndexOfAny(['*', '?']) >= 0;
			if (!hasWildcard) {
				if (!folderPath.StartsWith(blacklistEntry, StringComparison.OrdinalIgnoreCase))
					return false;
				if (folderPath.Length == blacklistEntry.Length)
					return true;
				//Reason: https://github.com/0x90d/videoduplicatefinder/issues/249
				string relativePath = Path.GetRelativePath(blacklistEntry, folderPath);
				return !relativePath.StartsWith('.') && !Path.IsPathRooted(relativePath);
			}
			// Wildcard pattern without path separators: match against each individual segment of folderPath
			bool hasSeparator = blacklistEntry.Contains(Path.DirectorySeparatorChar) ||
								blacklistEntry.Contains(Path.AltDirectorySeparatorChar);
			if (!hasSeparator) {
				string[] segments = folderPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
					StringSplitOptions.RemoveEmptyEntries);
				return segments.Any(s => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(blacklistEntry, s));
			}
			// Wildcard pattern with path separators: match against the full path
			return System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(blacklistEntry, folderPath);
		}

		// True if the entry's folder is covered by the current include list (honours IncludeSubDirectories).
		// Shared by the scan scope filters and the OsHash backfill so out-of-scope drives are never read.
		bool IsInIncludeScope(FileEntry entry) {
			if (!Settings.IncludeSubDirectories)
				return Settings.IncludeList.Contains(entry.Folder);
			return Settings.IncludeList.Any(f => {
				if (!entry.Folder.StartsWith(f))
					return false;
				if (entry.Folder.Length == f.Length)
					return true;
				//Reason: https://github.com/0x90d/videoduplicatefinder/issues/249
				string relativePath = Path.GetRelativePath(f, entry.Folder);
				return !relativePath.StartsWith('.') && !Path.IsPathRooted(relativePath);
			});
		}

		async Task GatherInfos(AudioFrameStore? frameStore) {
			try {
				// Cost for the time-remaining estimate: on a rescan almost every file finishes in
				// microseconds from the cache, and the few that need decoding take the time, so
				// counting files said nothing. Size stands in for a file's cost because reading it
				// (the whole audio track, over a network share) dominates.
				var analysisCost = new Dictionary<FileEntry, long>(ReferenceEqualityComparer.Instance);
				foreach (FileEntry entry in DatabaseUtils.Database)
					if (NeedsAnalysis(entry))
						analysisCost[entry] = Math.Max(1, entry.FileSize >> 20);
				// per-file analysis reports its own sub-stages
				InitProgress(DatabaseUtils.Database.Count, "", analysisCost.Values.Sum());
				// Only in-scope entries count toward a drive's done/total — out-of-scope ones
				// are skipped in microseconds and would otherwise dilute the drive bars.
				bool CountsTowardDriveProgress(FileEntry entry) =>
					Settings.ScanAgainstEntireDatabase || IsInIncludeScope(entry);
				void CompleteEntry(FileEntry entry, DriveProgressTracker.Counter driveCounter) {
					if (CountsTowardDriveProgress(entry))
						driveCounter.Complete(entry.FileSize);
					IncrementProgress(entry.Path, analysisCost.GetValueOrDefault(entry));
				}
				ValueTask ProcessEntry(FileEntry entry, DriveProgressTracker.Counter driveCounter, CancellationToken token) {
					if (!pauseTokenSource.TryWaitWhilePaused(token))
						return ValueTask.CompletedTask; // canceled while paused — the loop token ends the iteration

					try {
						entry.invalid = InvalidEntry(entry, out bool reportProgress, out string? invalidReason);
						if (entry.invalid && invalidReason != null)
							LogExcludedFile(entry, invalidReason);

						bool wasInvalid = entry.invalid;
						bool skipEntry = false;
						string? skipReason = null;
						skipEntry |= entry.invalid;
						if (!skipEntry && entry.Flags.Has(EntryFlags.ThumbnailError) && !Settings.AlwaysRetryFailedSampling) {
							skipEntry = true;
							skipReason = "previous thumbnail sampling failed and retry is disabled";
						}

						if (!skipEntry && !Settings.ScanAgainstEntireDatabase && !IsInIncludeScope(entry)) {
							skipEntry = true;
							skipReason = "path is not in the included directories list";
						}

						if (skipEntry) {
							entry.invalid = true;
							if (!wasInvalid && skipReason != null)
								LogExcludedFile(entry, skipReason);
							if (reportProgress)
								CompleteEntry(entry, driveCounter);
							return ValueTask.CompletedTask;
						}

						// Cache a cheap content fingerprint so a future scan can detect this file was
						// MOVED (same OsHash, old path gone) and relink it without re-decoding. Runs once
						// per entry — computed here for new files and backfilled for pre-OsHash entries,
						// then persisted. Best-effort: a missing/locked file leaves it null.
						// Only fingerprint files inside the include list, so "scan against entire database"
						// (which compares every historical entry) never spins up out-of-scope drives for a read.
						if (entry.OsHash == null && IsInIncludeScope(entry))
							entry.OsHash = OsHashUtils.TryCompute(entry.Path);

						// Fully cached entries finish here without touching the file again. Videos need
						// mediaInfo for their sample positions; one without it falls through to be probed.
						bool audioOnly = MatchesByAudioOnly(entry);
						if ((audioOnly || entry.grayBytes?.Count > 0) && (entry.IsImage || entry.mediaInfo != null)) {
							bool hasAllInformation = audioOnly || entry.IsImage && HasUsableCachedGray(entry, 0);
							if (!entry.IsImage && !audioOnly) {
								hasAllInformation = true;
								for (int i = 0; i < positionList.Count; i++) {
									if (HasUsableCachedGray(entry, GetGrayBytesIndex(entry, positionList[i])))
										continue;
									hasAllInformation = false;
									break;
								}
							}
							// A gray-complete entry may still need embedding backfill — but only
							// when the file is actually readable; tombstones (deleted files kept
							// for comparison) stay fully-cached and the AI pass abstains for them.
							if (hasAllInformation && !audioOnly && aiEmbeddingPipeline != null && File.Exists(entry.Path)) {
								if (entry.IsImage) {
									hasAllInformation = !aiEmbeddingPipeline.WantsEmbedding(entry, 0);
								}
								else {
									for (int i = 0; i < positionList.Count && hasAllInformation; i++)
										hasAllInformation = !aiEmbeddingPipeline.WantsEmbedding(entry, GetGrayBytesIndex(entry, positionList[i]));
								}
							}
							if (hasAllInformation) {
								// Thumbnails are cached but audio fingerprint might still be needed,
								// but a file that is away (deleted, or its drive is unmounted) has not failed.
								if (NeedsAudioFingerprint(entry, Settings.EnablePartialClipDetection, Settings.AlwaysRetryFailedSampling) &&
									File.Exists(entry.Path)) {
									string cachedAudioPath = entry.Path;
									string audioStageLabel = T("Scan.Stage.AudioFingerprint");
									ReportProgress(cachedAudioPath, audioStageLabel);
									ScanCrashJournal.Begin(ScanCrashJournal.PhaseAudio, cachedAudioPath);
									try {
										ExtractAudioFingerprint(entry, cancelationTokenSource.Token,
											onProgress: p => ReportProgress(cachedAudioPath, audioStageLabel, (int)(p * 100), 100),
											extendedLogging: Settings.ExtendedFFToolsLogging, frameStore: frameStore);
									}
									finally {
										ScanCrashJournal.End();
									}
								}
								CompleteEntry(entry, driveCounter);
								return ValueTask.CompletedTask;
							}
						}

						// Tombstone/offline safety: the file is gone (deleted, or its drive is
						// unmounted). A fully-cached entry was already kept above; one with
						// incomplete cached data cannot be (re)analysed without the file, so
						// exclude it from this scan instead of spawning ffprobe/ffmpeg on a
						// missing path (which only errors).
						if (!File.Exists(entry.Path)) {
							entry.invalid = true;
							CompleteEntry(entry, driveCounter);
							return ValueTask.CompletedTask;
						}

						if (entry.mediaInfo == null && !entry.IsImage) {
							ReportProgress(entry.Path, T("Scan.Stage.Probing"));
							MediaInfo? info = FFProbeEngine.GetMediaInfo(entry.Path, Settings.ExtendedFFToolsLogging);
							if (info == null) {
								entry.invalid = true;
								entry.Flags.Set(EntryFlags.MetadataError);
								CompleteEntry(entry, driveCounter);
								return ValueTask.CompletedTask;
							}

							entry.mediaInfo = info;
						}
						// This is for people upgrading from an older VDF version
						// Or if you create a new database, start and immediately stop the scan and then try to scan again
						entry.grayBytes ??= new Dictionary<double, byte[]?>();
						entry.PHashes ??= new Dictionary<double, ulong?>();

						// Before the samplers consult their "already sampled" gates: discard
						// legacy-sized cached frames so those positions get re-extracted (#881).
						HealLegacyGrayBytes(entry);

						if (entry.IsImage) {
							ScanCrashJournal.Begin(ScanCrashJournal.PhaseImage, entry.Path);
							try {
								if (entry.grayBytes.Count == 0) {
									if (!GetGrayBytesFromImage(entry, Settings.UseExifCreationDate, Settings.ExtendedFFToolsLogging, aiEmbeddingPipeline))
										entry.invalid = true;
								}
								else {
									// Gray bytes cached from an earlier scan — backfill just the embedding.
									TryQueueImageEmbeddingFrame(entry, aiEmbeddingPipeline, Settings.ExtendedFFToolsLogging);
								}
							}
							finally {
								ScanCrashJournal.End();
							}
						}
						else {
							string entryPath = entry.Path;
							int totalSamples = positionList.Count;
							string samplingLabel = T("Scan.Stage.SamplingFrames");
							ScanCrashJournal.Begin(ScanCrashJournal.PhaseSampling, entryPath);
							try {
								if (!FfmpegEngine.GetGrayBytesFromVideo(entry, positionList, Settings.MaxSamplingDurationSeconds,
										Settings.ExtendedFFToolsLogging,
										onSampleComplete: (done) => ReportProgress(entryPath, samplingLabel, done, totalSamples),
										embeddingSink: aiEmbeddingPipeline))
									entry.invalid = !MatchesByAudioOnly(entry);
							}
							finally {
								ScanCrashJournal.End();
							}
						}

						// Audio fingerprint — videos only, only when enabled,
						// skipped if already cached or flagged as having no audio track.
						if (NeedsAudioFingerprint(entry, Settings.EnablePartialClipDetection, Settings.AlwaysRetryFailedSampling)) {
							string audioPath = entry.Path;
							string audioLabel = T("Scan.Stage.AudioFingerprint");
							ReportProgress(audioPath, audioLabel);
							ScanCrashJournal.Begin(ScanCrashJournal.PhaseAudio, audioPath);
							try {
								ExtractAudioFingerprint(entry, cancelationTokenSource.Token,
									onProgress: p => ReportProgress(audioPath, audioLabel, (int)(p * 100), 100),
									extendedLogging: Settings.ExtendedFFToolsLogging, frameStore: frameStore);
							}
							finally {
								ScanCrashJournal.End();
							}
						}

						CompleteEntry(entry, driveCounter);
						return ValueTask.CompletedTask;
					}
					catch (OperationCanceledException) {
						throw;
					}
					catch (Exception ex) {
						// One bad file must not tear down a multi-hour scan. Flag the entry
						// so it's skipped on subsequent runs (unless AlwaysRetryFailedSampling)
						// and log enough detail to identify the culprit.
						Logger.Instance.Error($"Unhandled error processing '{entry.Path}': {ex}");
						entry.invalid = true;
						entry.Flags.Set(EntryFlags.ThumbnailError);
						CompleteEntry(entry, driveCounter);
						return ValueTask.CompletedTask;
					}
				}

				// Per-drive concurrency: one spinning disk collapses to a fraction of its
				// sequential throughput when many files are read at once (seek thrash), while
				// an SSD wants high queue depth — a single global parallelism cannot fit a
				// mixed SSD+HDD scan. Each drive therefore runs its own loop at a parallelism
				// matched to its storage, all drives concurrently, so a fast drive is never
				// held back by a slow one. Probe candidates are restricted to files this scan
				// may read anyway — classification must not spin up out-of-scope drives.
				List<DriveScanGroup> driveGroups = DriveScanPlanner.PartitionByDrive(DatabaseUtils.Database);
				if (Settings.MaxDegreeOfParallelism == 1) {
					// Documented promise: 1 = strictly one file at a time. Drives run
					// sequentially, no probing needed (speed class stays unknown).
					driveProgressTracker = new DriveProgressTracker(driveGroups, CountsTowardDriveProgress, classified: false);
					for (int i = 0; i < driveGroups.Count; i++) {
						DriveProgressTracker.Counter counter = driveProgressTracker.CounterFor(i);
						await Parallel.ForEachAsync(driveGroups[i].Entries, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = 1 },
							(entry, token) => ProcessEntry(entry, counter, token));
					}
				}
				else {
					DriveScanPlanner.ClassifyGroups(driveGroups, Settings.DriveTypeOverrides,
						DriveScanPlanner.IsNetworkRoot,
						group => DriveScanPlanner.ProbeSeekLatencyMs(
							group.Entries.Where(CountsTowardDriveProgress)),
						DriveScanPlanner.QueryHasSeekPenalty);
					DriveScanPlanner.AssignParallelism(driveGroups, Settings.MaxDegreeOfParallelism, Settings.HddMaxDegreeOfParallelism, Environment.ProcessorCount);
					driveProgressTracker = new DriveProgressTracker(driveGroups, CountsTowardDriveProgress, classified: true);
					var driveTasks = new List<Task>(driveGroups.Count);
					for (int i = 0; i < driveGroups.Count; i++) {
						DriveScanGroup group = driveGroups[i];
						DriveProgressTracker.Counter counter = driveProgressTracker.CounterFor(i);
						Logger.Instance.Info($"Drive '{group.Root}': {group.Entries.Count:N0} file(s), concurrency {group.DegreeOfParallelism} ({(group.SpeedClass == DriveSpeedClass.Fast ? "fast" : "slow")}, {group.ClassSource})");
						driveTasks.Add(Parallel.ForEachAsync(group.Entries, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = group.DegreeOfParallelism },
							(entry, token) => ProcessEntry(entry, counter, token)));
					}
					await Task.WhenAll(driveTasks);
				}
			}
			catch (OperationCanceledException) { }
			finally {
				driveProgressTracker = null;
				LogExcludedSummary();
			}
		}


	internal static void ExtractAudioFingerprint(FileEntry entry, CancellationToken ct = default, Action<double>? onProgress = null, bool extendedLogging = false, AudioFrameStore? frameStore = null) {
		uint[]? frames = FFTools.ChromaprintEngine.ExtractFrameFingerprints(entry.Path, extendedLogging, ct, onProgress);
		uint[]? fp = frames == null ? null : Chromaprint.ChromaContext.AggregateSeconds(frames);
		if (fp == null && ct.IsCancellationRequested) {
			// Stop/cancel mid-file is not a file error. Flagging here poisoned the entry
			// permanently: both the AudioFingerprintError flag and the non-null empty
			// fingerprint block every retry gate, so the file would never be fingerprinted
			// again. Leave the entry untouched and let the next scan retry it.
			return;
		}
		// A retry that works must not leave the file marked.
		entry.Flags.Set(EntryFlags.AudioFingerprintError, fp == null);
		if (fp == null) {
			// null = extraction failed (error or no audio stream)
			entry.AudioFingerprint = Array.Empty<uint>();
		}
		else if (fp.Length == 0) {
			// FFmpeg ran but produced no samples (file has no usable audio)
			entry.Flags.Set(EntryFlags.NoAudioTrack);
			entry.AudioFingerprint = Array.Empty<uint>();
		}
		else if (IsSilentFingerprint(fp)) {
			// Silent tracks produce all-zero fingerprints, which Hamming-match any
			// other silent track at 100% and cause false-positive partial-clip groups.
			entry.Flags.Set(EntryFlags.SilentAudioTrack);
			entry.AudioFingerprint = Array.Empty<uint>();
		}
		else {
			entry.AudioFingerprint = fp;
			frameStore?.Put(fp, frames!);
		}
	}

	/// <summary>
	/// Returns true when every block in the fingerprint is zero. For silent or
	/// near-silent audio the chroma bins collapse to equal values, and the 32
	/// comparison pairs in <see cref="Chromaprint.Pipeline.FingerprintCalculator"/>
	/// all resolve to the non-greater branch, producing uniformly zero blocks.
	/// </summary>
	internal static bool IsSilentFingerprint(uint[] fp) {
		if (fp.Length == 0) return false;
		for (int i = 0; i < fp.Length; i++)
			if (fp[i] != 0u) return false;
		return true;
	}

	static byte[]?[] CreateFlippedGrayBytes(FileEntry entry) {
			byte[]?[] source = entry.compareGray!;
			var flipped = new byte[]?[source.Length];
			for (int j = 0; j < source.Length; j++)
				// FlipGrayScale derives the side length from the array, so it handles both
				// current 32x32 data and 16x16 data from legacy (DbVersion < 2) databases.
				flipped[j] = GrayBytesUtils.FlipGrayScale(source[j]!);
			return flipped;
		}

		// For the flip path this runs once per entry before its pair loop — never per
		// pair, the DCT is far too expensive for the per-pair hot path. Null when any
		// position cannot be hashed (legacy 16x16 data): pHash checks using the result
		// are skipped for that entry.
		internal static ulong[]? ComputePHashesFromGray(byte[]?[] grayBytes) {
			var phashes = new ulong[grayBytes.Length];
			for (int j = 0; j < grayBytes.Length; j++) {
				byte[]? gray = grayBytes[j];
				if (gray == null || gray.Length != GrayBytesUtils.Side * GrayBytesUtils.Side)
					return null;
				phashes[j] = pHash.PerceptualHash.ComputePHashFromGray32x32(gray);
			}
			return phashes;
		}

		/// <summary>
		/// Whether two files count as being in the same folder. Depth 1 compares the folders the files are
		/// in, depth 2 the folders one level above those, and so on, stopping at the root. Whole paths are
		/// compared: comparing names only made "D:\Photos\2020" and "E:\Backup\2020" the same folder, so
		/// "different folders only" never compared the two.
		/// </summary>
		internal static bool SameFolderAtDepth(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int depth) =>
			FolderAtDepth(a, depth).Equals(FolderAtDepth(b, depth),
				CoreUtils.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

		static ReadOnlySpan<char> FolderAtDepth(ReadOnlySpan<char> folder, int depth) {
			folder = Path.TrimEndingDirectorySeparator(folder);
			for (int level = 1; level < depth; level++) {
				var parent = Path.GetDirectoryName(folder);
				if (parent.IsEmpty)
					break;
				folder = parent;
			}
			return folder;
		}

		/// <summary>
		/// Whether a pair of files is allowed to match under the configured folder match
		/// mode. Every comparison pass must apply this - the partial clip passes (audio
		/// and AI) used to skip it and grouped same-folder clips under DifferentFolderOnly (#870).
		/// </summary>
		internal bool PassesFolderMatchGate(FileEntry a, FileEntry b) =>
			Settings.FolderMatchMode switch {
				FolderMatchMode.SameFolderOnly => SameFolderAtDepth(a.Folder, b.Folder, Settings.SameFolderDepth),
				FolderMatchMode.DifferentFolderOnly => !SameFolderAtDepth(a.Folder, b.Folder, Settings.SameFolderDepth),
				_ => true,
			};

	void LogMissingPHash(string path) {
			if (missingPHashFiles.TryAdd(path, 0))
				Logger.Instance.Warn($"Missing pHash data for '{path}' — file will be skipped in pHash comparisons. Re-scan to repopulate.");
		}

	/// <summary>
		/// Builds the transient compare snapshot for <paramref name="entry"/>: gray-byte
		/// arrays aligned with <see cref="positionList"/> order and, when pHashing is
		/// enabled, the pHash of every sampled position (computed once and cached back
		/// into <see cref="FileEntry.PHashes"/> where missing — this prefill is what
		/// keeps the parallel per-pair hot path free of dictionary writes). Returns
		/// false when the stored data is incomplete for the current scan settings —
		/// those entries are excluded from the comparison instead of failing on every
		/// pair.
		/// </summary>
		/// <summary>
		/// A cached gray frame is usable when it exists and, if it holds data, that data has
		/// the current pipeline's 32x32 size. A stored null means "sampled and failed" and
		/// stays usable here — the retry policy elsewhere owns that decision. Only wrong-sized
		/// frames (legacy 16x16 data migrated from an old database, #881) disqualify the cache.
		/// </summary>
		internal static bool HasUsableCachedGray(FileEntry entry, double idx) =>
			entry.grayBytes.TryGetValue(idx, out byte[]? cached) &&
			(cached == null || cached.Length == GrayBytesUtils.Side * GrayBytesUtils.Side);

		/// <summary>
		/// Whether GatherInfos will have to read <paramref name="entry"/>'s file (probe, sample,
		/// fingerprint or embed), judged from memory only, by the rules its cached shortcut uses.
		/// Only steers the time-remaining estimate, so near enough is fine.
		/// </summary>
		internal bool NeedsAnalysis(FileEntry entry) {
			// The disk-free exclusions InvalidEntry applies; its File.Exists and stat checks are left out
			// because this runs from memory over the whole database.
			if (Settings.IncludeImages == false && entry.IsImage)
				return false;
			if (Settings.BlackList.Any(f => IsBlackListed(entry.Folder, f)))
				return false;
			if (!Settings.ScanAgainstEntireDatabase && !IsInIncludeScope(entry))
				return false;
			bool audioOnly = MatchesByAudioOnly(entry);
			if (entry.Flags.Has(EntryFlags.ManuallyExcluded) || entry.Flags.Has(EntryFlags.TooDark) && !audioOnly)
				return false;
			if (!FileUtils.IsPathFFmpegSafe(entry.Path))
				return false;
			if (entry.Flags.Has(EntryFlags.ThumbnailError) && !Settings.AlwaysRetryFailedSampling)
				return false;
			if (audioOnly && entry.mediaInfo != null)
				return NeedsAudioFingerprint(entry, Settings.EnablePartialClipDetection, Settings.AlwaysRetryFailedSampling);
			if (!(entry.grayBytes?.Count > 0) || (!entry.IsImage && entry.mediaInfo == null))
				return true;
			if (entry.IsImage) {
				if (!HasUsableCachedGray(entry, 0) || aiEmbeddingPipeline?.WantsEmbedding(entry, 0) == true)
					return true;
			}
			else {
				for (int i = 0; i < positionList.Count; i++) {
					double idx = GetGrayBytesIndex(entry, positionList[i]);
					if (!HasUsableCachedGray(entry, idx) || aiEmbeddingPipeline?.WantsEmbedding(entry, idx) == true)
						return true;
				}
			}
			return NeedsAudioFingerprint(entry, Settings.EnablePartialClipDetection, Settings.AlwaysRetryFailedSampling);
		}

		/// <summary>
		/// #881: databases migrated from the 16x16 era carry 256-byte gray frames verbatim,
		/// and every "already sampled" gate keys on position presence — so they were reused
		/// forever, and with pHash disabled nothing checked their size until
		/// <see cref="GrayBytesUtils.PercentageDifference"/> read past the end of the shorter
		/// buffer and aborted the scan. Removing them (with their stale pHashes) makes the
		/// affected positions resample like missing ones, healing the database in place.
		/// </summary>
		internal static void HealLegacyGrayBytes(FileEntry entry) {
			if (!(entry.grayBytes?.Count > 0)) return;
			List<double>? stale = null;
			foreach (var frame in entry.grayBytes)
				if (frame.Value != null && frame.Value.Length != GrayBytesUtils.Side * GrayBytesUtils.Side)
					(stale ??= new()).Add(frame.Key);
			if (stale == null) return;
			foreach (double key in stale) {
				entry.grayBytes.Remove(key);
				entry.PHashes?.Remove(key);
			}
			Logger.Instance.Info($"Resampling '{entry.Path}': {stale.Count} cached frame(s) had a legacy size and were discarded.");
		}

		internal bool TryBuildCompareSnapshot(FileEntry entry, bool usePHashing) {
			if (entry.IsImage) {
				if (!entry.grayBytes.TryGetValue(0, out byte[]? imageGray) || imageGray == null
					|| imageGray.Length != GrayBytesUtils.Side * GrayBytesUtils.Side)
					return false;
				entry.compareGray = new[] { imageGray };
				if (Settings.UseAiMatching)
					BuildAiCompareSnapshot(entry, new[] { (double)0 }, entry.compareGray);
				return true;
			}

			var gray = new byte[]?[positionList.Count];
			var positionKeys = Settings.UseAiMatching ? new double[positionList.Count] : null;
			for (int j = 0; j < positionList.Count; j++) {
				double idx = GetGrayBytesIndex(entry, positionList[j]);
				if (positionKeys != null)
					positionKeys[j] = idx;
				if (!entry.grayBytes.TryGetValue(idx, out byte[]? data) || data == null)
					return false;
				// Legacy 16x16 data from a migrated database: comparing it against a modern
				// 32x32 frame crashed the whole scan inside PercentageDifference (#881).
				// GatherInfos heals these by resampling; anything still wrong-sized here
				// (e.g. a missing file that cannot be resampled) is excluded instead.
				if (data.Length != GrayBytesUtils.Side * GrayBytesUtils.Side)
					return false;
				gray[j] = data;
			}

			if (usePHashing) {
				var phashes = new ulong[positionList.Count];
				for (int j = 0; j < positionList.Count; j++) {
					double idx = GetGrayBytesIndex(entry, positionList[j]);
					if (entry.PHashes.TryGetValue(idx, out ulong? cached) && cached.HasValue) {
						phashes[j] = cached.Value;
						continue;
					}
					phashes[j] = pHash.PerceptualHash.ComputePHashFromGray32x32(gray[j]!);
					entry.PHashes[idx] = phashes[j]; // cache for future quick rescans; also heals stored nulls
					databaseUnsaved = true;
				}
				entry.comparePHashes = phashes;
			}
			// AI snapshot last, after every validation that can still drop the entry —
			// a dropped entry must leave no dangling snapshot behind (the end-of-phase
			// cleanup only visits the validated ScanList). Missing embeddings never drop
			// an entry — the classic modes still work and the AI pass abstains for null slots.
			if (positionKeys != null)
				BuildAiCompareSnapshot(entry, positionKeys, gray);
			entry.compareGray = gray;
			return true;
		}

		/// <summary>
		/// AI-pass snapshot: the entry's quantized embeddings aligned with the compare
		/// order, plus the black-frame guard — an embedding only participates when its
		/// gray frame has enough non-dark pixels (dark frames embed near-identically
		/// regardless of content, which would turn the union pass into a false-positive
		/// generator on fade-outs and night scenes).
		/// </summary>
		void BuildAiCompareSnapshot(FileEntry entry, double[] positionKeys, byte[]?[] gray) {
			AI.UnionEmbeddingStore? store = unionEmbeddingStore;
			var embeddings = new byte[]?[positionKeys.Length];
			var valid = new bool[positionKeys.Length];
			for (int j = 0; j < positionKeys.Length; j++) {
				embeddings[j] = store?.GetEmbedding(entry, positionKeys[j]);
				valid[j] = gray[j] != null && GrayBytesUtils.VerifyGrayScaleValues(gray[j]!);
			}
			entry.compareEmbeddings = embeddings;
			entry.compareEmbeddingValid = valid;
		}

		/// <summary>
		/// Mean embedding similarity over the positions where both entries have a valid
		/// (non-dark, successfully embedded) vector; -1 when fewer than half of the
		/// compared positions qualify — the AI pass then abstains for this pair rather
		/// than letting one coincidental bright frame decide a mostly-dark file.
		/// </summary>
		internal static float ComputeAiSimilarity(FileEntry entry, FileEntry compItem) {
			byte[]?[]? ea = entry.compareEmbeddings;
			byte[]?[]? eb = compItem.compareEmbeddings;
			if (ea == null || eb == null)
				return -1f;
			bool[]? va = entry.compareEmbeddingValid;
			bool[]? vb = compItem.compareEmbeddingValid;
			int n = Math.Min(ea.Length, eb.Length);
			float sum = 0f;
			int count = 0;
			for (int j = 0; j < n; j++) {
				byte[]? x = ea[j];
				byte[]? y = eb[j];
				if (x == null || y == null)
					continue;
				if (va != null && j < va.Length && !va[j])
					continue;
				if (vb != null && j < vb.Length && !vb[j])
					continue;
				sum += AI.EmbeddingMath.CosineSimilarity(x, y);
				count++;
			}
			int requiredPositions = Math.Max(1, (n + 1) / 2);
			return count < requiredPositions ? -1f : sum / count;
		}

		internal bool CheckIfDuplicate(FileEntry entry, byte[]?[]? overrideGray, ulong[]? overridePHashes, FileEntry compItem, out float difference) =>
			CheckIfDuplicate(entry, overrideGray, overridePHashes, compItem, out difference, out _, out _);

		internal bool CheckIfDuplicate(FileEntry entry, byte[]?[]? overrideGray, ulong[]? overridePHashes, FileEntry compItem, out float difference, out bool aiMatched) =>
			CheckIfDuplicate(entry, overrideGray, overridePHashes, compItem, out difference, out aiMatched, out _);

		/// <summary>An entry's sampled frames mirrored, with their pHashes when the scan compares those.</summary>
		readonly record struct FlippedSnapshot(byte[]?[] Gray, ulong[]? PHashes);

		FlippedSnapshot CreateFlippedSnapshot(FileEntry entry) {
			byte[]?[] gray = CreateFlippedGrayBytes(entry);
			return new(gray, Settings.UsePHashing || Settings.CombineGrayscaleAndPHash ? ComputePHashesFromGray(gray) : null);
		}

		/// <summary>
		/// The mirrored half of the pair loop's verdict, for the checks a group goes through
		/// afterwards. They have to accept what the pair loop accepts: checking only the plain
		/// orientation dropped a mirrored copy again as soon as its original had another copy (#975).
		/// </summary>
		bool MatchesMirrored(FileEntry entry, FlippedSnapshot flippedEntry, FileEntry compItem) =>
			CheckIfDuplicate(entry, flippedEntry.Gray, flippedEntry.PHashes, compItem, out _);

		/// <summary>
		/// The pair verdict: the classic gray-bytes/pHash check, unioned with the AI
		/// embedding pass when <see cref="Settings.UseAiMatching"/> is on — a pair the
		/// classic mode rejects still counts as a duplicate when the mean embedding
		/// similarity reaches <see cref="Settings.AiPercent"/> (<paramref name="aiMatched"/>
		/// reports that case so callers can flag it). The AI pass only runs on the
		/// normal orientation: embeddings are measured flip-robust, so re-running it
		/// for the flipped comparison would only duplicate work.
		/// <paramref name="algorithms"/> reports which classic algorithm(s) matched;
		/// it is only populated by the combined grayscale+pHash mode (#842).
		/// </summary>
		internal bool CheckIfDuplicate(FileEntry entry, byte[]?[]? overrideGray, ulong[]? overridePHashes, FileEntry compItem, out float difference, out bool aiMatched, out DuplicateFlags algorithms) {
			aiMatched = false;
			if (CheckIfDuplicateClassic(entry, overrideGray, overridePHashes, compItem, out difference, out algorithms))
				return true;
			if (overrideGray != null || !Settings.UseAiMatching)
				return false;
			float aiSimilarity = ComputeAiSimilarity(entry, compItem);
			if (aiSimilarity < Settings.AiPercent / 100f)
				return false;
			difference = 1f - aiSimilarity;
			aiMatched = true;
			return true;
		}

		bool CheckIfDuplicateClassic(FileEntry entry, byte[]?[]? overrideGray, ulong[]? overridePHashes, FileEntry compItem, out float difference, out DuplicateFlags algorithms) {
			byte[]?[] grayBytes = overrideGray ?? entry.compareGray!;
			bool ignoreBlackPixels = Settings.IgnoreBlackPixels;
			bool ignoreWhitePixels = Settings.IgnoreWhitePixels;
			algorithms = DuplicateFlags.None;
			difference = 1f;

			if (entry.IsImage) {
				difference = ignoreBlackPixels || ignoreWhitePixels ?
								GrayBytesUtils.PercentageDifferenceWithoutSpecificPixels(grayBytes[0]!, compItem.compareGray![0]!, ignoreBlackPixels, ignoreWhitePixels) :
								GrayBytesUtils.PercentageDifference(grayBytes[0]!, compItem.compareGray![0]!);
				bool isImageDuplicate = difference <= 1.0f - Settings.Percent / 100f;
				// Images always compare by grayscale (single frame; the pHash quorum has
				// nothing to vote over) — in combined mode the badge says so honestly.
				if (isImageDuplicate && Settings.CombineGrayscaleAndPHash)
					algorithms = DuplicateFlags.GrayscaleMatched;
				return isImageDuplicate;
			}

			if (Settings.CombineGrayscaleAndPHash) {
				// #842 combined mode: both classic algorithms judge every pair. Either
				// match makes the pair a duplicate; the flags record which one(s) found
				// it, and when both did the better (smaller) difference is reported —
				// the same rule the flip-vs-normal selection uses.
				bool grayMatched = TryCompareGrayVideos(grayBytes, compItem, ignoreBlackPixels, ignoreWhitePixels, out float grayDifference);
				bool pHashMatched = TryComparePHashes(overrideGray != null ? overridePHashes : entry.comparePHashes, compItem.comparePHashes, out float pHashDifference);
				if (!grayMatched && !pHashMatched)
					return false;
				if (grayMatched)
					algorithms |= DuplicateFlags.GrayscaleMatched;
				if (pHashMatched)
					algorithms |= DuplicateFlags.PHashMatched;
				difference = grayMatched && pHashMatched ? Math.Min(grayDifference, pHashDifference)
					: grayMatched ? grayDifference : pHashDifference;
				return true;
			}

			if (Settings.UsePHashing)
				return TryComparePHashes(overrideGray != null ? overridePHashes : entry.comparePHashes, compItem.comparePHashes, out difference);

			return TryCompareGrayVideos(grayBytes, compItem, ignoreBlackPixels, ignoreWhitePixels, out difference);
		}

		bool TryComparePHashes(ulong[]? phashes, ulong[]? phashesComp, out float difference) {
			difference = 1f;
			float differenceLimitpHash = Settings.Percent / 100f;

			// Entries with unrecoverable pHash data were dropped during snapshot
			// building; a null array only occurs on the flip path when the flipped
			// hashes could not be computed.
			if (phashes == null || phashesComp == null)
				return false;

			// A pair is a duplicate when at least PHashRequiredMatchingSampleRatio
			// of the sampled positions individually pass the similarity threshold.
			// Comparing only one position made a single coincidental frame (black
			// intro, title card) enough to report two unrelated videos as
			// duplicates — and a single divergent frame enough to miss real ones.
			int sampleCount = Math.Min(phashes.Length, phashesComp.Length);
			if (sampleCount == 0)
				return false;
			// requiredMatches is the same for every pair in a scan; the compare phase
			// precomputes it (matchingRequiredSampleMatches). Direct/diagnostic callers
			// leave it null and compute locally.
			int requiredMatches = matchingRequiredSampleMatches is int precomputed && sampleCount == positionList.Count
				? precomputed
				: Math.Max(1, (int)Math.Ceiling(sampleCount * Math.Clamp(Settings.PHashRequiredMatchingSampleRatio, 0.01f, 1f)));
			int matches = 0;
			// Mean dissimilarity over ALL sampled positions, not just the matching ones:
			// dividing both orientations by the same sampleCount keeps the normal and
			// flipped `difference` values comparable for the flip-vs-normal selection in
			// TryCheckDuplicate, and stops a fully divergent frame from being hidden
			// behind the high average of the few frames that happened to pass.
			float pHashDiffSum = 0f;

			for (int j = 0; j < sampleCount; j++) {
				bool pass = pHash.PHashCompare.IsDuplicateByPercent(phashes[j], phashesComp[j], out float similarity, differenceLimitpHash, strict: true);
				pHashDiffSum += 1f - similarity;
				if (pass)
					matches++;
				else if (matches + (sampleCount - j - 1) < requiredMatches)
					return false; // quorum unreachable — skip the remaining samples
			}
			if (matches < requiredMatches)
				return false;

			difference = pHashDiffSum / sampleCount;
			return !float.IsNaN(difference);
		}

		bool TryCompareGrayVideos(byte[]?[] grayBytes, FileEntry compItem, bool ignoreBlackPixels, bool ignoreWhitePixels, out float difference) {
			difference = 1f;
			byte[]?[] compGray = compItem.compareGray!;
			float differenceLimit = (1.0f - Settings.Percent / 100f) * grayBytes.Length;
			float diffSum = 0;
			for (int j = 0; j < grayBytes.Length; j++) {
				diffSum += ignoreBlackPixels || ignoreWhitePixels ?
							GrayBytesUtils.PercentageDifferenceWithoutSpecificPixels(
								grayBytes[j]!, compGray[j]!, ignoreBlackPixels, ignoreWhitePixels) :
							GrayBytesUtils.PercentageDifference(grayBytes[j]!, compGray[j]!);
				if (diffSum > differenceLimit) // already exceeding maximum tolerated diff -> exit early
					return false;
			}
			difference = diffSum / grayBytes.Length;
			return !float.IsNaN(difference);
		}

		internal void ScanForDuplicates() {
			Dictionary<string, DuplicateItem>? duplicateDict = new();
			// Maps GroupId -> representative FileEntry for that group.
			// Used to prevent merging groups whose representatives aren't similar.
			Dictionary<Guid, FileEntry> groupRepresentatives = new();
			// Maps GroupId -> its members, so merging two groups relabels only the
			// absorbed group's items instead of scanning every duplicate found so far
			// while holding the lock.
			Dictionary<Guid, List<DuplicateItem>> groupMembers = new();
			// The mirrored frames of representatives that needed them, so a group with many
			// candidates mirrors its representative once. Only touched under the lock.
			Dictionary<FileEntry, FlippedSnapshot> flippedRepresentatives = new(ReferenceEqualityComparer.Instance);
			int mergesBlocked = 0;
			missingPHashFiles.Clear();

			//Exclude existing database entries which not met current scan settings
			List<FileEntry> ScanList = new();

			Logger.Instance.Info("Prepare list of items to compare...");
			foreach (FileEntry entry in DatabaseUtils.Database) {
				if (!InvalidEntryForDuplicateCheck(entry)) {
					ScanList.Add(entry);
				}
			}

			// Materialize per-entry compare snapshots so the per-pair hot path works on
			// plain arrays instead of probing Dictionary<double,...> with recomputed keys.
			// Entries whose stored data is incomplete for the current settings are dropped
			// here (previously they would have failed mid-comparison on every pair).
			// The combined mode (#842) needs the pHash snapshots (and flip hashes) too.
			bool usePHashing = Settings.UsePHashing || Settings.CombineGrayscaleAndPHash;
			int droppedSnapshots = 0;
			{
				if (Settings.UseAiMatching && unionEmbeddingStore == null) {
					// Compare-only run (no scan phase loaded the sidecar in this process).
					unionEmbeddingStore = AI.UnionEmbeddingStore.Load();
					if (unionEmbeddingStore.LoadFailed)
						Logger.Instance.Warn(T("Log.AiMatchingSkipped"));
					else if (unionEmbeddingStore.Count == 0)
						Logger.Instance.Info("AI matching: no cached embeddings found — the AI pass will abstain. Run a scan to compute them.");
				}
				// Also when the scan phase loaded it: entries may have been respelled or renamed since.
				unionEmbeddingStore?.RekeyToDatabase(AllDatabasePaths(), DatabaseUtils.Database);
				List<FileEntry> validated = new(ScanList.Count);
				foreach (FileEntry entry in ScanList) {
					if (TryBuildCompareSnapshot(entry, usePHashing)) {
						// compareIndex preserves list ordering so symmetric comparisons can be skipped.
						entry.compareIndex = validated.Count;
						validated.Add(entry);
					}
					else
						droppedSnapshots++;
				}
				ScanList = validated;
				// The snapshots now hold references to every embedding this compare needs;
				// drop the store so the sidecar's memory is reclaimable after the phase.
				unionEmbeddingStore = null;
			}
			if (droppedSnapshots > 0)
				Logger.Instance.Warn($"Excluded {droppedSnapshots} file(s) with incomplete cached scan data (missing or wrong-sized gray bytes for the current thumbnail positions). Rescan to repopulate.");

			Logger.Instance.Info($"Scanning for duplicates in {ScanList.Count:N0} files");
			// The effective matching configuration, so "setting X seems to do nothing"
			// reports (#893) are answerable from the log alone. GUI profile cards may
			// have overwritten what the user believes they configured.
			string matchingAlgorithm = Settings.CombineGrayscaleAndPHash ? "grayscale+pHash" : Settings.UsePHashing ? "pHash" : "grayscale";
			Logger.Instance.Info($"Matching settings: algorithm={matchingAlgorithm}, threshold={Settings.Percent}%, ignore black pixels={(Settings.IgnoreBlackPixels ? "on" : "off")}, ignore white pixels={(Settings.IgnoreWhitePixels ? "on" : "off")}, flipped compare={(Settings.CompareHorizontallyFlipped ? "on" : "off")}, AI matching={(Settings.UseAiMatching ? "on" : "off")}");
			// Precompute the pHash quorum threshold once for the whole phase (see field note).
			matchingRequiredSampleMatches = usePHashing
				? Math.Max(1, (int)Math.Ceiling(positionList.Count * Math.Clamp(Settings.PHashRequiredMatchingSampleRatio, 0.01f, 1f)))
				: null;
			int matchingParallelism = MatchingParallelDegree;
			Logger.Instance.Info($"Matching concurrency: {matchingParallelism} worker(s) on {Environment.ProcessorCount} logical processor(s) (configured: matching={Settings.MatchingMaxDegreeOfParallelism}, media reads={Settings.MaxDegreeOfParallelism})");

			InitProgress(ScanList.Count, T("Scan.Stage.ComparingDuplicates"));

			// Duration buckets are keyed by whole seconds to keep percent-based tolerance intact.
			const int bucketSizeSeconds = 1;
			var imageEntries = new List<FileEntry>();
			var videoEntries = new List<FileEntry>();
			var videoBuckets = new Dictionary<int, List<FileEntry>>();
			const int largeBucketThreshold = 400;

			for (int i = 0; i < ScanList.Count; i++) {
				var entry = ScanList[i];
				if (entry.IsImage) {
					imageEntries.Add(entry);
					continue;
				}
				videoEntries.Add(entry);
				// Bucket by duration seconds for candidate reduction in the large-data path.
				int bucketKey = (int)Math.Floor(entry.mediaInfo!.Duration.TotalSeconds / bucketSizeSeconds);
				if (!videoBuckets.TryGetValue(bucketKey, out var bucket)) {
					bucket = new List<FileEntry>();
					videoBuckets.Add(bucketKey, bucket);
				}
				bucket.Add(entry);
			}

			bool MatchesRepresentative(FileEntry representative, FileEntry other) {
				if (CheckIfDuplicate(representative, null, null, other, out _))
					return true;
				if (!Settings.CompareHorizontallyFlipped)
					return false;
				if (!flippedRepresentatives.TryGetValue(representative, out var flipped))
					flippedRepresentatives.Add(representative, flipped = CreateFlippedSnapshot(representative));
				return MatchesMirrored(representative, flipped, other);
			}

			void MergeDuplicate(FileEntry entry, FileEntry compItem, float difference, DuplicateFlags flags) {
				lock (duplicateDict) {
					bool foundBase = duplicateDict.TryGetValue(entry.Path, out DuplicateItem? existingBase);
					bool foundComp = duplicateDict.TryGetValue(compItem.Path, out DuplicateItem? existingComp);

					if (foundBase && foundComp) {
						//this happens with 4+ identical items:
						//first, 2+ duplicate groups are found independently, they are merged in this branch
						if (existingBase!.GroupId != existingComp!.GroupId) {
							// Before merging two groups, verify that the representative
							// of each group is similar to the other group's representative.
							// This prevents daisy-chain merging where a single bridging
							// pair pulls two unrelated groups together.
							if (groupRepresentatives.TryGetValue(existingBase.GroupId, out var repBase) &&
								groupRepresentatives.TryGetValue(existingComp.GroupId, out var repComp) &&
								!MatchesRepresentative(repBase, repComp)) {
								mergesBlocked++;
								return; // Representatives aren't similar — don't merge.
							}
							Guid groupID = existingComp!.GroupId;
							List<DuplicateItem> baseMembers = groupMembers[existingBase.GroupId];
							foreach (DuplicateItem dup in groupMembers[groupID]) {
								dup.GroupId = existingBase.GroupId;
								baseMembers.Add(dup);
							}
							groupMembers.Remove(groupID);
							// Keep the representative of the absorbing group; remove the merged one.
							groupRepresentatives.Remove(groupID);
						}
					}
					else if (foundBase) {
						// New item joining an existing group — verify it matches the representative.
						if (groupRepresentatives.TryGetValue(existingBase!.GroupId, out var rep) &&
							!MatchesRepresentative(rep, compItem)) {
							mergesBlocked++;
							return;
						}
						var newItem = new DuplicateItem(compItem, difference, existingBase!.GroupId, flags);
						if (duplicateDict.TryAdd(compItem.Path, newItem))
							groupMembers[existingBase.GroupId].Add(newItem);
					}
					else if (foundComp) {
						// New item joining an existing group — verify it matches the representative.
						if (groupRepresentatives.TryGetValue(existingComp!.GroupId, out var rep) &&
							!MatchesRepresentative(rep, entry)) {
							mergesBlocked++;
							return;
						}
						var newItem = new DuplicateItem(entry, difference, existingComp!.GroupId, flags);
						if (duplicateDict.TryAdd(entry.Path, newItem))
							groupMembers[existingComp.GroupId].Add(newItem);
					}
					else {
						var groupId = Guid.NewGuid();
						var compDup = new DuplicateItem(compItem, difference, groupId, flags);
						var entryDup = new DuplicateItem(entry, difference, groupId, DuplicateFlags.None);
						duplicateDict.TryAdd(compItem.Path, compDup);
						duplicateDict.TryAdd(entry.Path, entryDup);
						groupMembers[groupId] = new List<DuplicateItem> { compDup, entryDup };
						groupRepresentatives[groupId] = entry;
					}
				}
			}

			bool TryCheckDuplicate(FileEntry entry, FileEntry compItem, byte[]?[]? flippedGrayBytes, ulong[]? flippedPHashes, out float difference, out DuplicateFlags flags) {
				flags = DuplicateFlags.None;
				difference = 0;
				bool isDuplicate = CheckIfDuplicate(entry, null, null, compItem, out difference, out bool aiMatched, out DuplicateFlags algorithms);
				if (isDuplicate)
					flags |= algorithms;
				if (aiMatched)
					flags |= DuplicateFlags.AiMatched;
				if (Settings.CompareHorizontallyFlipped &&
					CheckIfDuplicate(entry, flippedGrayBytes, flippedPHashes, compItem, out float flippedDifference, out _, out DuplicateFlags flippedAlgorithms)) {
					if (!isDuplicate || flippedDifference < difference) {
						// The flipped pass is classic-only, so a better flipped match
						// supersedes an AI-only verdict (and its flag) with a classic one —
						// and carries its own orientation's algorithm flags (#842).
						flags = DuplicateFlags.Flipped | flippedAlgorithms;
						isDuplicate = true;
						difference = flippedDifference;
					}
				}
				return isDuplicate;
			}

			double GetDurationToleranceSeconds(double durationSeconds) =>
				Settings.GetDurationToleranceSeconds(durationSeconds);

			// Per-pair hot path. Roslyn emits this local function as a ~300-IL-byte method, above
			// the JIT's inline budget, so without the hint every compare loop pays a call with
			// spilled arguments per candidate pair (measurable in pHash-only mode).
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			void ComparePair(FileEntry entry, FileEntry compItem, byte[]?[]? flippedGrayBytes, ulong[]? flippedPHashes, double entryDurationSeconds, double entryToleranceSeconds) {
				if (!entry.IsImage) {
					double compDurationSeconds = compItem.mediaInfo!.Duration.TotalSeconds;
					double compToleranceSeconds = GetDurationToleranceSeconds(compDurationSeconds);
					double allowedSeconds = Math.Min(entryToleranceSeconds, compToleranceSeconds);
					double diffSeconds = Math.Abs(entryDurationSeconds - compDurationSeconds);
					if (diffSeconds > allowedSeconds)
						return;
				}

				if (!PassesFolderMatchGate(entry, compItem))
					return;

				bool isDuplicate = TryCheckDuplicate(entry, compItem, flippedGrayBytes, flippedPHashes, out float difference, out DuplicateFlags flags);

				// Hard links are the same data on disk, so a pair can only be one if the sizes match;
				// for videos the equal-duration test is a second cheap prefilter before the
				// AreSameFile syscalls. Images never carry a duration and are exempt from that
				// test. The diagnostic's copy of this gate in ScanEngine_Diagnostic.cs must agree.
				if (isDuplicate &&
					entry.FileSize == compItem.FileSize &&
					(entry.IsImage || entry.mediaInfo!.Duration == compItem.mediaInfo!.Duration) &&
					Settings.ExcludeHardLinks &&
					HardLinkUtils.AreSameFile(entry.Path, compItem.Path)) {
					isDuplicate = false;
				}

				if (isDuplicate)
					MergeDuplicate(entry, compItem, difference, flags);
			}

			// Compare one entry against candidate buckets (bucketed path).
			void CompareEntry(FileEntry entry, int entryIndex, IEnumerable<int> candidateBucketKeys) {
				if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
					return; // canceled while paused — the parallel loop's token ends the iteration

				byte[]?[]? flippedGrayBytes = null;
				ulong[]? flippedPHashes = null;
				double entryDurationSeconds = entry.mediaInfo!.Duration.TotalSeconds;
				double entryToleranceSeconds = GetDurationToleranceSeconds(entryDurationSeconds);

				if (Settings.CompareHorizontallyFlipped) {
					flippedGrayBytes = CreateFlippedGrayBytes(entry);
					if (usePHashing)
						flippedPHashes = ComputePHashesFromGray(flippedGrayBytes);
				}

				foreach (int bucketKey in candidateBucketKeys) {
					if (!videoBuckets.TryGetValue(bucketKey, out var bucketEntries))
						continue;
					foreach (var compItem in bucketEntries) {
						int compIndex = compItem.compareIndex;
						if (compIndex <= entryIndex)
							continue;

						ComparePair(entry, compItem, flippedGrayBytes, flippedPHashes, entryDurationSeconds, entryToleranceSeconds);
					}
				}
				IncrementProgress(entry.Path);
			}

			// Images are always compared linearly; bucketing is only applied to videos.
			void CompareImages() {
				Action<int> compareAction = i => {
					if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
						return; // canceled while paused — the loop guards below end the iteration

					var entry = imageEntries[i];
					byte[]?[]? flippedGrayBytes = null;
					if (Settings.CompareHorizontallyFlipped)
						flippedGrayBytes = CreateFlippedGrayBytes(entry);
					for (int n = i + 1; n < imageEntries.Count; n++) {
						var compItem = imageEntries[n];

						// Images never take the pHash branch, so no flipped pHash is needed.
						ComparePair(entry, compItem, flippedGrayBytes, null, 0d, 0d);
					}
					IncrementProgress(entry.Path);
				};

				try {
					if (imageEntries.Count >= largeBucketThreshold) {
						Parallel.For(0, imageEntries.Count, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = matchingParallelism }, compareAction);
					}
					else {
						for (int i = 0; i < imageEntries.Count && !cancelationTokenSource.IsCancellationRequested; i++)
							compareAction(i);
					}
				}
				catch (OperationCanceledException) { }
			}

			// Linear compare path for small datasets to avoid bucket bookkeeping overhead.
			void CompareVideosLinear() {
				Action<int> compareAction = i => {
					if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
						return; // canceled while paused — the loop guards below end the iteration

					var entry = videoEntries[i];
					byte[]?[]? flippedGrayBytes = null;
					ulong[]? flippedPHashes = null;
					double entryDurationSeconds = entry.mediaInfo!.Duration.TotalSeconds;
					double entryToleranceSeconds = GetDurationToleranceSeconds(entryDurationSeconds);

					if (Settings.CompareHorizontallyFlipped) {
						flippedGrayBytes = CreateFlippedGrayBytes(entry);
						if (usePHashing)
							flippedPHashes = ComputePHashesFromGray(flippedGrayBytes);
					}

					for (int n = i + 1; n < videoEntries.Count; n++) {
						var compItem = videoEntries[n];

						ComparePair(entry, compItem, flippedGrayBytes, flippedPHashes, entryDurationSeconds, entryToleranceSeconds);
					}

					IncrementProgress(entry.Path);
				};

				try {
					if (videoEntries.Count >= largeBucketThreshold) {
						Parallel.For(0, videoEntries.Count, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = matchingParallelism }, compareAction);
					}
					else {
						// compareAction returns early on cancellation instead of throwing,
						// so the sequential path must check the token itself.
						for (int i = 0; i < videoEntries.Count && !cancelationTokenSource.IsCancellationRequested; i++)
							compareAction(i);
					}
				}
				catch (OperationCanceledException) { }
			}

			try {
				CompareImages();

				if (videoEntries.Count < BucketActivationThreshold) {
					// Small dataset: keep the simpler linear path.
					CompareVideosLinear();
				}
				else {
					// Large dataset: use buckets to reduce candidate comparisons.
					var smallBuckets = videoBuckets.Where(kvp => kvp.Value.Count < largeBucketThreshold).ToList();
					var largeBuckets = videoBuckets.Where(kvp => kvp.Value.Count >= largeBucketThreshold).ToList();

					Parallel.ForEach(smallBuckets, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = matchingParallelism }, bucket => {
						foreach (var entry in bucket.Value) {
							int entryIndex = entry.compareIndex;
							double durationSeconds = entry.mediaInfo!.Duration.TotalSeconds;
							double maxDiffSeconds = GetDurationToleranceSeconds(durationSeconds);
							double minDuration = Math.Max(0d, durationSeconds - maxDiffSeconds);
							double maxDuration = durationSeconds + maxDiffSeconds;
							int minKey = (int)Math.Floor(minDuration / bucketSizeSeconds);
							int maxKey = (int)Math.Floor(maxDuration / bucketSizeSeconds);
							CompareEntry(entry, entryIndex, Enumerable.Range(minKey, maxKey - minKey + 1));
						}
					});

					foreach (var bucket in largeBuckets) {
						Parallel.For(0, bucket.Value.Count, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = matchingParallelism }, i => {
							var entry = bucket.Value[i];
							int entryIndex = entry.compareIndex;
							double durationSeconds = entry.mediaInfo!.Duration.TotalSeconds;
							double maxDiffSeconds = GetDurationToleranceSeconds(durationSeconds);
							double minDuration = Math.Max(0d, durationSeconds - maxDiffSeconds);
							double maxDuration = durationSeconds + maxDiffSeconds;
							int minKey = (int)Math.Floor(minDuration / bucketSizeSeconds);
							int maxKey = (int)Math.Floor(maxDuration / bucketSizeSeconds);
							CompareEntry(entry, entryIndex, Enumerable.Range(minKey, maxKey - minKey + 1));
						});
					}
				}
			}
			catch (OperationCanceledException) { }
			if (mergesBlocked > 0)
				Logger.Instance.Info($"Group merge validation: blocked {mergesBlocked} merge(s) where group representatives were not similar");
			if (missingPHashFiles.Count > 0)
				Logger.Instance.Warn($"pHash comparison: {missingPHashFiles.Count} file(s) had missing pHash data and were skipped in pHash comparisons. Delete the database (or rescan with 'Always retry failed sampling') to recompute.");
			Duplicates = new HashSet<DuplicateItem>(duplicateDict.Values);
			SplitDaisyChainGroups();

			// #842 combined mode: report what each algorithm contributed. The counts are
			// per flagged item (one item of each newly-found pair carries the flags).
			if (Settings.CombineGrayscaleAndPHash && Duplicates.Count > 0) {
				int grayOnly = 0, pHashOnly = 0, both = 0;
				foreach (DuplicateItem item in Duplicates) {
					bool g = item.Flags.HasFlag(DuplicateFlags.GrayscaleMatched);
					bool p = item.Flags.HasFlag(DuplicateFlags.PHashMatched);
					if (g && p) both++;
					else if (g) grayOnly++;
					else if (p) pHashOnly++;
				}
				Logger.Instance.Info($"Combined matching: {both} match(es) found by both algorithms, {grayOnly} only by grayscale, {pHashOnly} only by pHash");
			}

			// Release the transient snapshots; the gray-byte arrays themselves remain
			// owned by entry.grayBytes, only the alignment wrappers are dropped.
			foreach (FileEntry entry in ScanList) {
				entry.compareGray = null;
				entry.comparePHashes = null;
				entry.compareEmbeddings = null;
				entry.compareEmbeddingValid = null;
			}
			matchingRequiredSampleMatches = null;
		}


		internal long PartialPairsComputed; // pairs SlidingWindowCompare ran for in the last audio partial pass (tests)
		internal Action<int>? PartialSourceDone; // after each source of the audio partial pass (tests)

		/// <summary>
		/// Phase 2 comparison: find pairs where a shorter video is a partial clip of a longer one,
		/// using audio fingerprint sliding-window matching.  Results are added to Duplicates.
		/// The comparison loop runs in parallel; grouping is applied sequentially afterward.
		/// </summary>
		internal void ScanForPartialDuplicates() {
			Logger.Instance.Info("Partial clip detection: building fingerprint index...");
			CancellationTokenSource scan = cancelationTokenSource;

			// Collect eligible videos: not an image, has a usable fingerprint; of a group found
			// before, one file.
			// Exclude silent/all-zero fingerprints: they Hamming-match any other silent track
			// at 100% and produce meaningless partial-clip groups. Older scan databases written
			// before this check may still contain all-zero fingerprints, so filter at read time.
			var videos = KeepOneFilePerGroup(DatabaseUtils.Database
				.Where(e => !e.invalid && !e.IsImage &&
						!e.Flags.Has(EntryFlags.SilentAudioTrack) &&
						e.AudioFingerprint != null && e.AudioFingerprint.Length >= 2 &&
						!IsSilentFingerprint(e.AudioFingerprint))
				.OrderByDescending(e => e.mediaInfo?.Duration ?? TimeSpan.Zero)
				// Equally long videos need a fixed direction: the cache stores pairs as source and
				// clip, and only the longer fingerprint can be the source.
				.ThenByDescending(e => e.AudioFingerprint!.Length)
				.ThenBy(e => e.Path, StringComparer.Ordinal));

			if (videos.Count < 2) {
				Logger.Instance.Info("Partial clip detection: fewer than 2 eligible videos, skipping.");
				return;
			}

			Logger.Instance.Info($"Partial clip detection: comparing {videos.Count} video(s) (fingerprint blocks: min={videos.Min(e => e.AudioFingerprint!.Length)}, max={videos.Max(e => e.AudioFingerprint!.Length)})...");

			float simThreshold = (float)Settings.PartialClipSimilarityThreshold;
			var cacheKey = new PartialClipCache.SettingsKey(simThreshold, Settings.PartialClipMinRatio, (int)Settings.FolderMatchMode, Settings.SameFolderDepth);
			var identities = PartialClipCache.BuildIdentities(videos);
			var cache = PartialClipCache.Load(PartialClipCache.FilePath, cacheKey, identities, out string cacheStatus);
			if (cache.AddInterrupted(PartialClipCache.InterruptedFilePath, cacheKey))
				cacheStatus = "loaded";
			long pairsComputed = 0;

			long[] rowWork = EstimatePartialRowWork(videos, Settings.PartialClipMinRatio, cache.IsCovered);
			for (int i = 0; i < rowWork.Length; i++)
				if (cache.IsSourceSettled(i))
					rowWork[i] = 0;
			InitProgress(videos.Count - 1, T("Scan.Stage.PartialCompare"), rowWork.Sum());

			// Pairs just below the threshold may only be cut between two fingerprint blocks (#935).
			var nearMisses = new ConcurrentBag<(int sourceIdx, int clipIdx)>();
			float nearMissThreshold = Math.Min(simThreshold, PartialClipNearMissSimilarity);

			var matches = new ConcurrentBag<(int sourceIdx, int clipIdx, float sim, double offsetSec)>();
			var sourceDone = new bool[videos.Count];
			sourceDone[^1] = true; // the shortest video: nothing left to compare it with
			void SaveCompared() {
				// The flags first: a source is flagged once its matches and near misses are collected,
				// so none of them can be missing from the lists read after.
				var done = new bool[sourceDone.Length];
				for (int i = 0; i < done.Length; i++)
					done[i] = Volatile.Read(ref sourceDone[i]);
				cache.SaveInterrupted(PartialClipCache.InterruptedFilePath, cacheKey, done, matches, nearMisses);
			}
			Action progressSaves = BeginProgressSaves(SaveCompared);
			(_, long pairsChecked) = CollectPartialMatchCandidates(videos,
				pairPrefilter: (i, j) => {
					if ((videos[j].mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds < 1.0)
						return false;
					// Fingerprint block sanity (each block ≈ 1 second)
					return videos[j].AudioFingerprint!.Length <= videos[i].AudioFingerprint!.Length;
				},
				tryMatchPair: (i, j) => {
					if (cache.IsCompared(i, j)) {
						if (cache.IsOpenNearMiss(i, j))
							nearMisses.Add((i, j)); // its second look never happened, so it is still due
						return cache.TryGetMatch(i, j, out var cached) ? cached : null;
					}
					Interlocked.Increment(ref pairsComputed);
					var (sim, offsetSec) = SlidingWindowCompare(videos[j].AudioFingerprint!, videos[i].AudioFingerprint!, nearMissThreshold);
					if (sim >= simThreshold)
						return (sim, offsetSec);
					if (sim >= nearMissThreshold)
						nearMisses.Add((i, j));
					return null;
				},
				rowWork: i => rowWork[i],
				collectInto: matches,
				rowDone: i => {
					Volatile.Write(ref sourceDone[i], true);
					PartialSourceDone?.Invoke(i);
				});
			PartialPairsComputed = pairsComputed;

			// Derived from the computed pairs: a shared counter bumped for every cached pair would
			// contend across threads over billions of pairs.
			Logger.Instance.Info(cacheStatus == "loaded"
				? $"Partial clip detection: reused {pairsChecked - pairsComputed} of {pairsChecked} pair result(s) from the cache."
				: $"Partial clip detection: comparison cache not used ({cacheStatus}).");
			// The pair comparison is the expensive part. Neither a Stop nor a crash, during it or while
			// the near misses' files are read, may lose it.
			bool complete = sourceDone.All(done => done);
			FinishProgressSaves(progressSaves, () => {
				if (!complete)
					SaveCompared();
				else if (PartialClipCache.Save(PartialClipCache.FilePath, cacheKey, identities, matches, nearMisses))
					PartialClipCache.DeleteInterrupted(PartialClipCache.InterruptedFilePath);
			});

			if (IsReplaced(scan))
				return;
			// Its saves go to the complete cache, where every pair counts as compared: after a Stop that
			// would hide the matches of all pairs that were not.
			var (recheckedMatches, _) = RecheckNearMisses(videos, complete ? nearMisses : [], simThreshold, (found, open) =>
				PartialClipCache.Save(PartialClipCache.FilePath, cacheKey, identities, matches.Concat(found), open));
			foreach (var match in recheckedMatches)
				matches.Add(match);

			// --- Sequential phase: build groups from matches (preserving longest-source-first order) ---
			// A clip is kept with its first (longest) matching source. Sources whose only
			// candidate clips are already claimed are skipped entirely - adding them would
			// produce singleton groups in the result list.
			// Optional visual gate: drop pairs that match audio but differ visually at the
			// matched offset (e.g. videos sharing a backing track but otherwise unrelated).
			// Uses pHash when Settings.UsePHashing is on, else 32x32 grayscale percentage diff.
			var newMatches = DropKnownPairs(videos, matches);
			var assignments = Settings.PartialClipRequireVisualMatch
				? AssignAndVerifyPartialClipsCached(videos, identities, newMatches)
				: AssignPartialClipGroups(newMatches);

			EmitPartialClipAssignments(videos, assignments, DuplicateFlags.PartialClip,
				(source, clip, sim, offsetSec) => Logger.Instance.Info(
					$"[Partial] {Path.GetFileName(clip.Path)} in {Path.GetFileName(source.Path)}: sim={sim:P1} @ {offsetSec:0.###}s (threshold {Settings.PartialClipSimilarityThreshold:P0}, fp {clip.AudioFingerprint!.Length}/{source.AudioFingerprint!.Length} blocks)"));

			Logger.Instance.Info($"Partial clip detection: checked {pairsChecked} pair(s), found {matches.Count} candidate match(es), formed {assignments.Count} clip-source assignment(s).");
		}

		/// <summary>
		/// Lowest audio similarity worth a second, sub-second look. An excerpt cut between two
		/// one-second fingerprint blocks scores 70-80% instead of 90% and more, while unrelated audio
		/// scores 55% on average and reached 70% in 2 of 8,352 measured pairs (#935).
		/// </summary>
		internal const float PartialClipNearMissSimilarity = 0.7f;

		/// <summary>Set by tests to give the near-miss check a clip's fingerprints without a store or FFmpeg.</summary>
		internal Func<FileEntry, CancellationToken, uint[][]?>? extractShiftedFingerprints;

		/// <summary>Reads a clip's audio again when its frames are not stored; replaceable so tests run without FFmpeg.</summary>
		internal Func<FileEntry, CancellationToken, uint[]?> extractFrameFingerprints = static (entry, ct) =>
			File.Exists(entry.Path) ? ChromaprintEngine.ExtractFrameFingerprints(entry.Path, false, ct) : null;

		/// <summary>A clip's fingerprints for the near-miss check, from the store when it has them, otherwise from the file.</summary>
		uint[][]? GetShiftedFingerprints(FileEntry clip, AudioFrameStore? frameStore, CancellationToken ct) {
			if (extractShiftedFingerprints != null)
				return extractShiftedFingerprints(clip, ct);
			if (frameStore?.TryGet(clip.AudioFingerprint!) is { } stored)
				return ChromaprintEngine.ShiftedFingerprints(stored);
			if (extractFrameFingerprints(clip, ct) is not { } frames)
				return null;
			uint[][] shifted = ChromaprintEngine.ShiftedFingerprints(frames);
			if (IsCompleteRead(shifted, clip))
				frameStore?.Put(clip.AudioFingerprint!, frames);
			return shifted;
		}

		/// <summary>
		/// A read cut short (a share that drops) still returns the blocks it got; only one about as long as
		/// the stored fingerprint settles the clip. The shift and the block left out at the end cost up to two.
		/// </summary>
		static bool IsCompleteRead(uint[][] shifted, FileEntry clip) =>
			shifted.All(fingerprint => fingerprint.Length >= clip.AudioFingerprint!.Length - 2);

		/// <summary>
		/// Second chance for pairs that scored just below the threshold: compares each clip at sub-second
		/// offsets against the source fingerprints already in the database (#935). The finer fingerprints
		/// that takes are not in the database, where every file's would be held in memory for the few pairs
		/// that need them, but in <see cref="AudioFrameStore"/>, which costs disk space only. It is filled by
		/// the reads that happen anyway instead of a full audio pass over the library: a clip without stored
		/// frames has its audio read here, once. Changes nothing on the entries: a clip that cannot be read
		/// now keeps the fingerprint it has. Also returns the pairs that got no second look (unreadable clip,
		/// Stop): the pair cache must not take those for "compared, no match".
		/// </summary>
		(List<(int sourceIdx, int clipIdx, float sim, double offsetSec)> Found, List<(int sourceIdx, int clipIdx)> Open) RecheckNearMisses(
			List<FileEntry> videos, IReadOnlyCollection<(int sourceIdx, int clipIdx)> nearMisses, float simThreshold,
			Action<IEnumerable<(int sourceIdx, int clipIdx, float sim, double offsetSec)>, List<(int sourceIdx, int clipIdx)>> save) {
			var found = new ConcurrentBag<(int sourceIdx, int clipIdx, float sim, double offsetSec)>();
			var checkedPairs = new ConcurrentBag<(int sourceIdx, int clipIdx)>();
			// AudioFingerprintError next to a usable fingerprint: this very read took the process down
			// before (crash journal), so it must not be repeated.
			var clips = nearMisses.Where(m => !videos[m.clipIdx].Flags.Has(EntryFlags.AudioFingerprintError))
				.GroupBy(m => m.clipIdx, m => m.sourceIdx).OrderBy(g => g.Key).ToList();
			if (clips.Count == 0 || cancelationTokenSource.IsCancellationRequested)
				return (new(), nearMisses.ToList());

			using AudioFrameStore? frameStore = OpenFrameStore();
			// Reading the file is the cost, as in GatherInfos: by the number of clips the estimate was hours off.
			// Taken once: a clip that has been read is in the store from then on.
			var readCost = clips.ToDictionary(c => c.Key, c =>
				frameStore?.Contains(videos[c.Key].AudioFingerprint!) == true ? 0 : Math.Max(1, videos[c.Key].FileSize >> 20));
			int toRead = readCost.Values.Count(cost => cost > 0);
			Logger.Instance.Info($"Partial clip detection: {nearMisses.Count} pair(s) just below the threshold, comparing their {clips.Count} clip(s) at sub-second offsets, the audio of {toRead} has to be read again...");
			InitProgress(clips.Count, T("Scan.Stage.PartialNearMiss"), readCost.Values.Sum());
			void SaveChecked() {
				frameStore?.Flush();
				// The checked pairs first: a match is added before its pair counts as checked, so no
				// pair is saved as settled without the match it led to.
				var open = nearMisses.Except(checkedPairs).ToList();
				if (open.Count < nearMisses.Count)
					save(found, open);
			}
			Action progressSaves = BeginProgressSaves(SaveChecked);
			try {
				// Reads files, so the media-read degree applies, as in RunPartialClipVisualGate.
				Parallel.ForEach(clips, new ParallelOptions {
					CancellationToken = cancelationTokenSource.Token,
					MaxDegreeOfParallelism = ParallelDegree
				}, sources => {
					if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
						return; // canceled while paused — the loop's token ends the remaining iterations

					FileEntry clip = videos[sources.Key];
					uint[][]? shifted;
					ScanCrashJournal.Begin(ScanCrashJournal.PhaseAudio, clip.Path);
					try {
						shifted = GetShiftedFingerprints(clip, frameStore, cancelationTokenSource.Token);
					}
					finally {
						ScanCrashJournal.End();
					}
					if (shifted != null) {
						bool complete = IsCompleteRead(shifted, clip);
						foreach (int sourceIdx in sources) {
							var (sim, offsetSec) = CompareShiftedFingerprints(shifted, videos[sourceIdx].AudioFingerprint!, simThreshold);
							if (sim >= simThreshold)
								found.Add((sourceIdx, sources.Key, sim, offsetSec));
							if (complete)
								checkedPairs.Add((sourceIdx, sources.Key));
						}
					}
					IncrementProgress(Path.GetFileName(clip.Path), readCost[sources.Key]);
				});
			}
			catch (OperationCanceledException) { }
			FinishProgressSaves(progressSaves, SaveChecked);
			Logger.Instance.Info($"Partial clip detection: {found.Count} of these pair(s) match at a sub-second offset.");
			return (found.ToList(), nearMisses.Except(checkedPairs).ToList());
		}

		/// <summary>
		/// Best match of a clip's shifted fingerprints (<see cref="ChromaprintEngine.ShiftedFingerprints"/>)
		/// in a source. The offset is where the clip's own start lies in the source, never negative.
		/// </summary>
		internal static (float similarity, double offsetSec) CompareShiftedFingerprints(uint[][] shifted, uint[] source, float minSim = 0f) {
			float bestSim = 0f;
			double bestOffset = 0;
			for (int k = 0; k < shifted.Length; k++) {
				if (shifted[k].Length < 2) continue;
				var (sim, block) = SlidingWindowCompare(shifted[k], source, Math.Max(bestSim, minSim));
				if (sim > bestSim) {
					bestSim = sim;
					bestOffset = Math.Max(0, block - (k + 1) / (double)ChromaprintEngine.SubSecondSteps);
				}
			}
			return (bestSim, bestOffset);
		}

		static StringComparer PathComparer => CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

		/// <summary>
		/// Leaves one file of every group an earlier pass formed and drops the group's other
		/// files: they hold the same footage, so comparing one tells about all of them. Leaving
		/// all of them out made a copy with an added intro unfindable as soon as its original had
		/// an ordinary copy too (#975). Expects <paramref name="eligible"/> sorted longest first
		/// and keeps the longest, so that a file the pass cannot use never stands for its group.
		/// </summary>
		internal List<FileEntry> KeepOneFilePerGroup(IEnumerable<FileEntry> eligible) {
			var groupOf = GroupIdsByPath();
			var kept = new Dictionary<Guid, List<FileEntry>>();
			var result = new List<FileEntry>();
			foreach (FileEntry entry in eligible) {
				if (groupOf.TryGetValue(entry.Path, out Guid groupId)) {
					if (!kept.TryGetValue(groupId, out var keptOfGroup))
						kept[groupId] = keptOfGroup = new List<FileEntry>();
					// "Different folders only": the kept file may share its folder with the clip while
					// another copy does not, so one file per folder has to stay.
					else if (Settings.FolderMatchMode != FolderMatchMode.DifferentFolderOnly ||
							keptOfGroup.Any(k => !PassesFolderMatchGate(k, entry)))
						continue;
					keptOfGroup.Add(entry);
				}
				result.Add(entry);
			}
			return result;
		}

		Dictionary<string, Guid> GroupIdsByPath() {
			var groupOf = new Dictionary<string, Guid>(PathComparer);
			foreach (DuplicateItem item in Duplicates)
				groupOf.TryAdd(item.Path, item.GroupId);
			return groupOf;
		}

		/// <summary>
		/// Drops matches that tell nothing new: both files are in one group already, or they are
		/// hard links of each other and those are excluded. Applied to the finished matches
		/// rather than to the pairs, because the pair cache must not depend on the groups.
		/// </summary>
		internal List<(int sourceIdx, int clipIdx, float sim, double offsetSec)> DropKnownPairs(
			List<FileEntry> videos, IEnumerable<(int sourceIdx, int clipIdx, float sim, double offsetSec)> matches) {
			var groupOf = GroupIdsByPath();
			return matches.Where(m => {
				FileEntry source = videos[m.sourceIdx], clip = videos[m.clipIdx];
				if (groupOf.TryGetValue(source.Path, out Guid a) && groupOf.TryGetValue(clip.Path, out Guid b) && a == b)
					return false;
				return !(Settings.ExcludeHardLinks &&
					source.FileSize == clip.FileSize &&
					source.mediaInfo?.Duration == clip.mediaInfo?.Duration &&
					HardLinkUtils.AreSameFile(source.Path, clip.Path));
			}).ToList();
		}

		/// <summary>
		/// Each source row's expected cost in the audio partial pass, for the time-remaining
		/// estimate. Rows are far from equal: sorted longest first, the first sources slide the
		/// most and longest clips, the last ones almost none, so counting rows made the estimate
		/// far too high early on. A pair costs about (source blocks − clip blocks + 1) × clip blocks
		/// (offsets × blocks per offset); the candidates of a row are a contiguous run of the
		/// duration-sorted list (the duration-ratio window of CollectPartialMatchCandidates), so
		/// prefix sums give each row's total without visiting its pairs. Pairs the cache answers
		/// (both videos covered) cost next to nothing and are left out. The folder gate and the
		/// block-length prefilter are ignored: this only steers an estimate.
		/// </summary>
		internal static long[] EstimatePartialRowWork(List<FileEntry> videos, double minRatio, Func<int, bool> isCovered) {
			int n = videos.Count;
			var seconds = new double[n];
			// Prefix sums of L and L² over all videos and over the ones the cache doesn't cover.
			var sumL = new double[n + 1];
			var sumL2 = new double[n + 1];
			var sumLOpen = new double[n + 1];
			var sumL2Open = new double[n + 1];
			for (int k = 0; k < n; k++) {
				seconds[k] = (videos[k].mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
				double len = videos[k].AudioFingerprint?.Length ?? 0;
				bool open = !isCovered(k);
				sumL[k + 1] = sumL[k] + len;
				sumL2[k + 1] = sumL2[k] + len * len;
				sumLOpen[k + 1] = sumLOpen[k] + (open ? len : 0);
				sumL2Open[k + 1] = sumL2Open[k] + (open ? len * len : 0);
			}
			// First index after `from` whose duration is below `limit` (durations are sorted descending).
			int FirstBelow(int from, double limit) {
				int lo = from, hi = n;
				while (lo < hi) {
					int mid = (lo + hi) >>> 1;
					if (seconds[mid] < limit) hi = mid; else lo = mid + 1;
				}
				return lo;
			}
			var work = new long[n];
			for (int i = 0; i < n - 1; i++) {
				if (seconds[i] < 1.0)
					continue;
				int start = i + 1;
				int end = FirstBelow(start, minRatio * seconds[i]);
				if (end <= start)
					continue;
				bool covered = isCovered(i);
				double l = videos[i].AudioFingerprint?.Length ?? 0;
				double sL = covered ? sumLOpen[end] - sumLOpen[start] : sumL[end] - sumL[start];
				double sL2 = covered ? sumL2Open[end] - sumL2Open[start] : sumL2[end] - sumL2[start];
				// Scaled down: only ratios matter, and unscaled totals of a huge library could overflow a long.
				work[i] = (long)(Math.Max(0, (l + 1) * sL - sL2) / 1024);
			}
			return work;
		}

		/// <summary>
		/// The candidate pair loop both partial passes (audio fingerprint and visual/AI)
		/// share: an upper-triangular parallel sweep over duration-descending videos with
		/// the common duration prefilter — the clip must be at least
		/// <see cref="Settings.PartialClipMinRatio"/> of the source. The list is sorted by
		/// duration descending, so the ratio only shrinks as j grows: once below the
		/// minimum nothing further in the row can qualify.
		/// There is no upper limit: pairs above 95% used to be left to the visual duplicate
		/// scan, but that one compares the same relative positions, so a copy shifted by a
		/// short intro was found by neither (#975).
		/// Progress counts a source as done only once its whole row of pairs has been
		/// checked (counting at the loop head reported work that had not happened yet).
		/// <paramref name="pairPrefilter"/> runs before a pair counts as checked;
		/// <paramref name="tryMatchPair"/> returns similarity+offset for a match, null otherwise.
		/// <paramref name="rowDone"/> runs once all pairs of a source have been checked and its matches
		/// are in <paramref name="collectInto"/>; a source that Stop interrupted is not reported.
		/// </summary>
		(ConcurrentBag<(int sourceIdx, int clipIdx, float sim, double offsetSec)> Matches, long PairsChecked)
			CollectPartialMatchCandidates(
				List<FileEntry> videos,
				Func<int, int, bool>? pairPrefilter,
				Func<int, int, (float sim, double offsetSec)?> tryMatchPair,
				Func<int, long>? rowWork = null,
				ConcurrentBag<(int sourceIdx, int clipIdx, float sim, double offsetSec)>? collectInto = null,
				Action<int>? rowDone = null) {
			var matches = collectInto ?? new();
			long pairsChecked = 0; // long: 162k videos are ~13 billion pairs - an int wrapped negative in the summary log (#865)
			try {
				Parallel.For(0, videos.Count - 1,
					new ParallelOptions {
						CancellationToken = cancelationTokenSource.Token,
						MaxDegreeOfParallelism = MatchingParallelDegree
					},
					i => {
						if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
							return; // canceled while paused — the loop's token ends the remaining iterations

						double sourceSec = (videos[i].mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
						if (sourceSec >= 1.0) {
							// Added once per row: bumped for every cached pair, the shared counter is what limits the loop.
							long rowPairs = 0;
							for (int j = i + 1; j < videos.Count; j++) {
								if (cancelationTokenSource.IsCancellationRequested) return;
								double clipSec = (videos[j].mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
								double ratio = clipSec / sourceSec;
								if (ratio < Settings.PartialClipMinRatio) break;
								// Centrally, so the audio AND the AI partial pass honor it (#870).
								if (!PassesFolderMatchGate(videos[i], videos[j])) continue;
								if (pairPrefilter != null && !pairPrefilter(i, j)) continue;
								rowPairs++;
								if (tryMatchPair(i, j) is { } match)
									matches.Add((i, j, match.sim, match.offsetSec));
							}
							Interlocked.Add(ref pairsChecked, rowPairs);
						}
						rowDone?.Invoke(i);
						IncrementProgress(Path.GetFileName(videos[i].Path), rowWork?.Invoke(i) ?? 0);
					});
			}
			catch (OperationCanceledException) { }
			return (matches, pairsChecked);
		}

		/// <summary>
		/// The visual check with its results kept between scans (<see cref="PartialClipVisualCache"/>):
		/// a pair whose similarity is stored for the current decoding path is answered without
		/// decoding; one that is decoded is stored when the result is reusable.
		/// </summary>
		List<(int sourceIdx, int clipIdx, float sim, double offsetSec, Guid groupId)> AssignAndVerifyPartialClipsCached(
			List<FileEntry> videos, PartialClipCache.Identity[] audioIdentities,
			IEnumerable<(int sourceIdx, int clipIdx, float sim, double offsetSec)> matches) {
			if (!matches.Any())
				return AssignPartialClipGroups(matches); // nothing to check: skip asking FFmpeg for its version
			string? build = GrayFrameDecoderBuild();
			if (build == null) {
				// Keying on a placeholder would not match the stored key, so the final save would
				// overwrite a good cache with one for "unavailable".
				Logger.Instance.Info("Partial clip detection: visual check cache not used (FFmpeg's version could not be read), and the cache file is left as it is.");
				return AssignAndVerifyPartialClips(videos, matches, (source, clip, offsetSec, clipFrames) => {
					bool pass = VerifyPartialClipVisually(source, clip, offsetSec, out float visualSim, out _, clipFrames, stopWhenHopeless: true);
					return (pass, visualSim);
				});
			}
			string file = PartialClipVisualCache.FilePath;
			var key = new PartialClipVisualCache.SettingsKey(Settings.UsePHashing, build);
			var identities = PartialClipVisualCache.BuildIdentities(videos, audioIdentities);
			var indexOf = new Dictionary<FileEntry, int>(videos.Count, ReferenceEqualityComparer.Instance);
			for (int i = 0; i < videos.Count; i++)
				indexOf[videos[i]] = i;
			var cache = PartialClipVisualCache.Load(file, key, out string status);
			// The visual check can run for an hour on a cold cache; a crash must not lose it (#865).
			Action progressSaves = BeginProgressSaves(() => cache.Save(file, key, keepOnly: null));
			long asked = 0, reused = 0;

			var assignments = AssignAndVerifyPartialClips(videos, matches, (source, clip, offsetSec, clipFrames) => {
				Interlocked.Increment(ref asked);
				var pair = new PartialClipVisualCache.PairKey(identities[indexOf[source]], identities[indexOf[clip]], offsetSec, CurrentGrayFrameSource());
				if (cache.TryGet(pair, Settings.PartialClipVisualThreshold, out float cachedSim)) {
					Interlocked.Increment(ref reused);
					return (cachedSim >= Settings.PartialClipVisualThreshold, cachedSim);
				}
				bool pass = VerifyPartialClipVisually(source, clip, offsetSec, out float visualSim, out var decodedBy, clipFrames, stopWhenHopeless: true);
				if (decodedBy is { } path)
					cache.Put(pair with { Decoder = path }, visualSim);
				return (pass, visualSim);
			});

			var currentByPath = new Dictionary<string, PartialClipVisualCache.Identity>(
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
			foreach (var id in identities)
				currentByPath.TryAdd(id.Audio.Path, id);
			// Also after a cancel: every stored result is complete on its own.
			FinishProgressSaves(progressSaves, () => cache.Save(file, key, AllDatabasePaths(), currentByPath));
			Logger.Instance.Info(status == "loaded"
				? $"Partial clip detection: visual check reused {reused} of {asked} pair result(s) from its cache, decoded {asked - reused}."
				: $"Partial clip detection: visual check cache not used ({status}).");
			return assignments;
		}

		/// <summary>
		/// Adds the verified clip→source assignments to <see cref="Duplicates"/>: a source and
		/// its clips share one group, each clip flagged with <paramref name="clipFlags"/> and
		/// where it starts in the group's longest video. A file that is in a group already brings
		/// that group along instead of being listed a second time: two groups holding the same
		/// file could each keep "the other" copy and lose both.
		/// </summary>
		internal void EmitPartialClipAssignments(
			List<FileEntry> videos,
			List<(int sourceIdx, int clipIdx, float sim, double offsetSec, Guid groupId)> assignments,
			DuplicateFlags clipFlags,
			Action<FileEntry, FileEntry, float, double> logMatch) {
			var itemOf = new Dictionary<string, DuplicateItem>(PathComparer);
			var groupMembers = new Dictionary<Guid, List<DuplicateItem>>();
			void Register(DuplicateItem item) {
				itemOf.TryAdd(item.Path, item);
				if (!groupMembers.TryGetValue(item.GroupId, out var members))
					groupMembers[item.GroupId] = members = new List<DuplicateItem>();
				members.Add(item);
			}
			foreach (DuplicateItem item in Duplicates)
				Register(item);

			foreach (var (si, ci, sim, offsetSec, newGroupId) in assignments) {
				FileEntry source = videos[si];
				FileEntry clip = videos[ci];

				if (Settings.ExtendedFFToolsLogging)
					logMatch(source, clip, sim, offsetSec);

				itemOf.TryGetValue(clip.Path, out DuplicateItem? clipItem);
				if (!itemOf.TryGetValue(source.Path, out DuplicateItem? sourceItem)) {
					sourceItem = new DuplicateItem(source, 0f, newGroupId, DuplicateFlags.None);
					Duplicates.Add(sourceItem);
					Register(sourceItem);
				}
				TimeSpan clipStart = sourceItem.PartialClipOffset + TimeSpan.FromSeconds(offsetSec);

				if (clipItem == null) {
					clipItem = new DuplicateItem(clip, 1f - sim, sourceItem.GroupId, clipFlags) { PartialClipOffset = clipStart };
					Duplicates.Add(clipItem);
					Register(clipItem);
					continue;
				}
				if (clipItem.GroupId == sourceItem.GroupId)
					continue;

				// The clip's whole group moves in. Its files hold the same footage as the clip, so
				// they are clips of the source just as well, shifted by the same amount, and none
				// of them resembles the source more than the match that brought them here.
				TimeSpan shift = clipStart - clipItem.PartialClipOffset;
				groupMembers.Remove(clipItem.GroupId, out var moving);
				clipItem.Flags |= clipFlags;
				foreach (DuplicateItem item in moving!) {
					item.GroupId = sourceItem.GroupId;
					item.Flags |= DuplicateFlags.PartialClip;
					item.PartialClipOffset = item.PartialClipOffset + shift is var start && start > TimeSpan.Zero ? start : TimeSpan.Zero;
					item.Similarity = Math.Min(item.Similarity, sim * 100);
					groupMembers[sourceItem.GroupId].Add(item);
				}
			}
		}

		/// <summary>
		/// Assigns every clip to a source and confirms the pair visually, giving a clip whose
		/// pair the gate drops to its next candidate source. Assigning first and verifying
		/// afterwards (the old order) lost the clip altogether when its first (longest) source
		/// failed the visual check, even with a correct source further down its candidate list;
		/// lowering the audio threshold made that more likely, since more wrong long sources
		/// come first (#925). Verifying every candidate up front would decode frames for all of
		/// them (17k candidates in that report, 5 survived), so the gate walks each clip's
		/// candidates in source order and stops at the first that passes. A clip's final source
		/// depends only on its own candidates, so one pass over the clips gives the same result
		/// as assigning and re-verifying in rounds, without the long thinly-parallel tail of
		/// rounds that each had only the previous round's rejects left to do. The assignment and
		/// group ids are then built once from the pairs that passed.
		/// </summary>
		internal List<(int sourceIdx, int clipIdx, float sim, double offsetSec, Guid groupId)> AssignAndVerifyPartialClips(
			List<FileEntry> videos,
			IEnumerable<(int sourceIdx, int clipIdx, float sim, double offsetSec)> matches,
			Func<FileEntry, FileEntry, double, PartialClipFrameCache, (bool pass, float visualSim)> verify) =>
			AssignPartialClipGroups(RunPartialClipVisualGate(videos, matches.ToList(), verify));

		/// <summary>
		/// The clip's decoded gray frames for one sample-time list, reused across the candidate
		/// sources of a single clip (they usually sample the same times). Used by one worker at
		/// a time, so it needs no locking.
		/// </summary>
		internal sealed class PartialClipFrameCache {
			internal List<double>? Times;
			internal byte[]?[]? Frames;
			internal FfmpegEngine.GrayFrameSource DecodedBy;
		}

		/// <summary>
		/// Decodes gray frames; replaceable so tests can count decodes without FFmpeg.
		/// </summary>
		internal GrayFrameDecoder DecodeGrayFrames { get; set; } = FfmpegEngine.GetGrayFrames;

		internal delegate byte[]?[] GrayFrameDecoder(string path, IReadOnlyList<double> positionsSeconds, bool extendedLogging, out FfmpegEngine.GrayFrameSource decodedBy,
			Func<int, byte[], bool>? keepDecoding = null);

		/// <summary>
		/// The decoding path a decode would take now, and the FFmpeg build (null when it cannot be
		/// identified); replaceable for tests.
		/// </summary>
		internal Func<FfmpegEngine.GrayFrameSource> CurrentGrayFrameSource { get; set; } = () => FfmpegEngine.CurrentGrayFrameSource;
		internal Func<string?> GrayFrameDecoderBuild { get; set; } = FfmpegEngine.GrayFrameDecoderBuild;

		/// <summary>
		/// For every clip, verifies its candidate sources in ascending source order until one
		/// passes, and returns the passing pairs ordered deterministically. Its own progress
		/// phase (counting clips): the gate decodes frames off disk and can outlast the audio
		/// pass that produced the candidates, so leaving it silent left the UI showing that
		/// pass's completed counters for minutes on end (#831).
		/// <paramref name="verify"/> is injected so tests can drive the phase without FFmpeg.
		/// </summary>
		internal List<(int sourceIdx, int clipIdx, float sim, double offsetSec)> RunPartialClipVisualGate(
			List<FileEntry> videos,
			List<(int sourceIdx, int clipIdx, float sim, double offsetSec)> candidates,
			Func<FileEntry, FileEntry, double, PartialClipFrameCache, (bool pass, float visualSim)> verify,
			bool aiPass = false) {

			string name = aiPass ? "AI partial detection" : "Partial clip detection";
			var byClip = candidates
				.GroupBy(m => m.clipIdx)
				.Select(g => g.OrderBy(m => m.sourceIdx).ToList())
				.ToList();
			InitProgress(byClip.Count, T(aiPass ? "Scan.Stage.AiPartialVerify" : "Scan.Stage.PartialVisualVerify"));

			int pairsVerified = 0;
			int dropped = 0;
			var verified = new ConcurrentBag<(int, int, float, double)>();
			try {
				// Storage-tuned degree, NOT MatchingParallelDegree: unlike the audio
				// fingerprint pass above (pure CPU over in-memory fingerprints), the visual
				// gate decodes frames live off disk via GetGrayFrames, so it must respect the
				// media-read cap that HDD users lower to avoid seek-thrash.
				Parallel.ForEach(byClip, new ParallelOptions {
					CancellationToken = cancelationTokenSource.Token,
					MaxDegreeOfParallelism = ParallelDegree
				}, clipCandidates => {
					var clip = videos[clipCandidates[0].clipIdx];
					var frames = new PartialClipFrameCache();
					foreach (var a in clipCandidates) {
						if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token)
							|| cancelationTokenSource.IsCancellationRequested)
							return; // canceled: the clip is unfinished, so it contributes no pass

						var source = videos[a.sourceIdx];
						// Files whose frame decoding previously failed - or took the whole process
						// down (#863: quarantined via the crash journal) - must not be decoded
						// again. Keep the assignment: exactly like the no-frames case inside
						// VerifyPartialClipVisually, the audio match alone decides. The AI pass has no
						// audio to fall back on, and decodes in a process of its own that cannot
						// take VDF down.
						if (!aiPass && PartialVerifyDecodeBlocked(source, clip)) {
							verified.Add(a);
							break;
						}

						Interlocked.Increment(ref pairsVerified);
						var (pass, visualSim) = verify(source, clip, a.offsetSec, frames);
						if (pass) {
							verified.Add(a);
							break;
						}
						Interlocked.Increment(ref dropped);
						if (Settings.ExtendedFFToolsLogging && !aiPass)
							Logger.Instance.Info($"[Partial] Visual gate dropped {System.IO.Path.GetFileName(clip.Path)} in {System.IO.Path.GetFileName(source.Path)}: visualSim={(visualSim < 0f ? "at most " : "")}{Math.Abs(visualSim):P1} (threshold {Settings.PartialClipVisualThreshold:P0})");
					}
					IncrementProgress(System.IO.Path.GetFileName(clip.Path));
				});
			}
			catch (OperationCanceledException) { }
			var kept = verified.OrderBy(a => a.Item1).ThenBy(a => a.Item2).ToList();
			Logger.Instance.Info($"{name}: visual gate checked {byClip.Count} clip(s), verified {pairsVerified} pair(s), kept {kept.Count}, dropped {dropped}");
			return kept;
		}

		/// <summary>
		/// Clip-local times the visual check of a partial-clip match samples. The audio matched
		/// clip seconds [0, fingerprint length) against source seconds [offset, offset + that
		/// length), so the frames are taken inside that window, where the two videos are claimed
		/// to show the same thing. Sampling across the clip's whole video duration instead put
		/// every sample past the end of the source when the clip's audio is shorter than its
		/// video (#908). Avoids the window's very edges so intros/outros (often black or
		/// text-only) don't dominate the result. Empty when no video overlaps the window.
		/// </summary>
		internal static List<double> PartialClipVisualSampleTimes(double sourceSec, double clipSec, int clipFingerprintSeconds, double offsetSec) {
			double window = Math.Min(clipSec, sourceSec - offsetSec);
			if (clipFingerprintSeconds > 0)
				window = Math.Min(window, clipFingerprintSeconds);
			var times = new List<double>(3);
			if (window <= 0) return times;

			double[] fractions = window >= 9.0 ? new[] { 0.25, 0.50, 0.75 }
				: window >= 3.0 ? new[] { 0.33, 0.66 }
				: new[] { 0.5 };
			foreach (double f in fractions) {
				double t = window * f;
				if (t >= clipSec - 0.1 || offsetSec + t >= sourceSec - 0.1) continue;
				times.Add(t);
			}
			return times;
		}

		/// <summary>
		/// On-demand visual check for a partial-clip candidate. Decodes 1-3 frames from the
		/// clip and the source at the matched audio offset and compares them. Returns true
		/// when the average similarity meets <see cref="Settings.PartialClipVisualThreshold"/>,
		/// or when no frames could be sampled (in which case audio alone decides). Uses pHash
		/// when <see cref="Settings.UsePHashing"/> is enabled, otherwise grayscale percent diff.
		/// <paramref name="clipFrames"/> lets a caller checking one clip against several sources
		/// decode the clip's frames once: they are reused while the sample times match.
		/// </summary>
		internal bool VerifyPartialClipVisually(FileEntry source, FileEntry clip, double offsetSec, out float visualSim, PartialClipFrameCache? clipFrames = null) =>
			VerifyPartialClipVisually(source, clip, offsetSec, out visualSim, out _, clipFrames);

		/// <param name="decodedBy">Set when <paramref name="visualSim"/> depends on nothing but the
		/// two files, the offset and the decoding path: every sampled frame was decoded on both
		/// sides, all on that one path. An upper bound allows for any frame that was not compared, so
		/// it only needs the one path. Null otherwise, and then the result must not be reused.</param>
		/// <param name="stopWhenHopeless">Stop decoding the source once the average can no longer
		/// reach the threshold. The verdict is the same, but <paramref name="visualSim"/> is then
		/// the most the similarity can be, as a negative number (-0.62: at most 62%).</param>
		internal bool VerifyPartialClipVisually(FileEntry source, FileEntry clip, double offsetSec, out float visualSim,
			out FfmpegEngine.GrayFrameSource? decodedBy, PartialClipFrameCache? clipFrames = null, bool stopWhenHopeless = false) {
			visualSim = 0f;
			decodedBy = null;
			double sourceSec = (source.mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
			double clipSec = (clip.mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
			if (sourceSec <= 0 || clipSec <= 0) return true;

			List<double> clipTimes = PartialClipVisualSampleTimes(sourceSec, clipSec, clip.AudioFingerprint?.Length ?? 0, offsetSec);
			// No video overlaps the stretch the audio matched: there is nothing that could
			// confirm the match, so it is not confirmed. This used to fall through to "audio
			// alone decides" and passed pairs whose frames were never looked at (#908).
			if (clipTimes.Count == 0) return false;

			bool useP = Settings.UsePHashing;
			double threshold = Settings.PartialClipVisualThreshold;
			int comparisons = 0;
			float simSum = 0f;

			// Collect the usable sample times first so each file is decoded in a single
			// batched session instead of one decoder open per frame.
			var srcSampleTimes = clipTimes.Select(t => offsetSec + t).ToList();
			var clipSampleTimes = clipTimes;

			// Breadcrumbs around each decode: if the decoder takes the process down (#863),
			// the next scan quarantines the file that was in flight instead of dying on it
			// again. Same mechanism as the sampling phase (#861).
			// The clip comes first, so that the source's frames can be judged as they are decoded.
			byte[]?[] clipDecoded;
			FfmpegEngine.GrayFrameSource clipDecodedBy;
			if (clipFrames?.Frames != null && clipFrames.Times!.SequenceEqual(clipSampleTimes)) {
				clipDecoded = clipFrames.Frames;
				clipDecodedBy = clipFrames.DecodedBy;
			}
			else {
				ScanCrashJournal.Begin(ScanCrashJournal.PhasePartialVerify, clip.Path);
				clipDecoded = DecodeGrayFrames(clip.Path, clipSampleTimes, Settings.ExtendedFFToolsLogging, out clipDecodedBy);
				ScanCrashJournal.End();
				if (clipFrames != null) {
					clipFrames.Times = clipSampleTimes;
					clipFrames.Frames = clipDecoded;
					clipFrames.DecodedBy = clipDecodedBy;
				}
			}

			float FrameSimilarity(byte[] srcFrame, byte[] clipFrame) {
				float pairSim;
				if (useP) {
					ulong hSrc = pHash.PerceptualHash.ComputePHashFromGray32x32(srcFrame);
					ulong hClip = pHash.PerceptualHash.ComputePHashFromGray32x32(clipFrame);
					pHash.PHashCompare.IsDuplicateByPercent(hSrc, hClip, out pairSim, threshold, strict: true);
				}
				else {
					float diff = GrayBytesUtils.PercentageDifference(srcFrame, clipFrame);
					pairSim = 1f - diff;
				}
				return pairSim;
			}

			int judged = 0;
			float judgedSum = 0f;
			float? hopelessBound = null;
			bool KeepDecoding(int i, byte[] srcFrame) {
				if (clipDecoded[i] is not { } clipFrame) return true;
				judgedSum += FrameSimilarity(srcFrame, clipFrame);
				judged++;
				int open = srcSampleTimes.Count - judged;
				if (open == 0) return true;
				// Counting every open frame as identical is the highest the average can get: one that
				// fails to decode leaves the average, which a 100% frame would only have raised. The
				// margin is far above the rounding error of the float average below.
				float bound = (float)(((double)judgedSum + open) / srcSampleTimes.Count + 1e-6);
				if (bound >= threshold) return true;
				hopelessBound = bound;
				return false;
			}

			ScanCrashJournal.Begin(ScanCrashJournal.PhasePartialVerify, source.Path);
			byte[]?[] srcFrames = DecodeGrayFrames(source.Path, srcSampleTimes, Settings.ExtendedFFToolsLogging, out var srcDecodedBy,
				stopWhenHopeless ? KeepDecoding : null);
			ScanCrashJournal.End();
			bool onePath = srcDecodedBy == clipDecodedBy && srcDecodedBy != FfmpegEngine.GrayFrameSource.Mixed;
			if (hopelessBound is { } atMost) {
				visualSim = -atMost;
				if (onePath)
					decodedBy = srcDecodedBy;
				return false;
			}

			for (int i = 0; i < srcSampleTimes.Count; i++) {
				byte[]? srcFrame = srcFrames[i];
				byte[]? clipFrame = clipDecoded[i];
				if (srcFrame == null || clipFrame == null) continue;

				simSum += FrameSimilarity(srcFrame, clipFrame);
				comparisons++;
			}

			if (comparisons == 0) return true;
			visualSim = simSum / comparisons;
			if (comparisons == srcSampleTimes.Count && onePath)
				decodedBy = srcDecodedBy;
			return visualSim >= threshold;
		}

		/// <summary>
		/// Resolves overlapping partial-clip matches into deterministic group assignments.
		/// Matches are processed in (sourceIdx ASC, clipIdx ASC) order - since callers sort
		/// videos by duration descending, this means each clip is bound to the longest
		/// source that contains it. Subsequent matches for an already-assigned clip are
		/// dropped, and their would-be source is omitted unless it has unclaimed clips of
		/// its own. This prevents singleton groups in the output.
		/// </summary>
		internal static List<(int sourceIdx, int clipIdx, float sim, double offsetSec, Guid groupId)>
			AssignPartialClipGroups(IEnumerable<(int sourceIdx, int clipIdx, float sim, double offsetSec)> matches) {
			var sourceGroupId = new Dictionary<int, Guid>();
			var assignedClips = new HashSet<int>();
			var assignments = new List<(int, int, float, double, Guid)>();

			foreach (var (si, ci, sim, offsetSec) in matches.OrderBy(m => m.sourceIdx).ThenBy(m => m.clipIdx)) {
				if (!assignedClips.Add(ci)) continue;

				if (!sourceGroupId.TryGetValue(si, out Guid groupId)) {
					groupId = Guid.NewGuid();
					sourceGroupId[si] = groupId;
				}
				assignments.Add((si, ci, sim, offsetSec, groupId));
			}
			return assignments;
		}

		/// <summary>
		/// Slides <paramref name="shorter"/> over <paramref name="longer"/> and returns the
		/// best average Hamming similarity (0–1) and the offset (in seconds / blocks) at which
		/// it occurs.  Uses SIMD-accelerated XOR where available and skips offsets early when
		/// the accumulated Hamming distance already exceeds what could beat the current best.
		/// </summary>
		/// <param name="minSim">Minimum similarity the caller cares about (e.g. the user threshold).
		/// Offsets that cannot reach this value are skipped via early exit.</param>
		// Changing this, the pair prefilters in ScanForPartialDuplicates / CollectPartialMatchCandidates,
		// PartialClipNearMissSimilarity or the near-miss comparison (CompareShiftedFingerprints)
		// changes the results PartialClipCache stores: bump PartialClipCache.FormatVersion.
		internal static (float similarity, int offsetBlocks) SlidingWindowCompare(uint[] shorter, uint[] longer, float minSim = 0f) {
			int lenS = shorter.Length;
			int lenL = longer.Length;
			int maxOffset = lenL - lenS;
			int totalBitsCapacity = lenS * 32;

			float bestSim = 0f;
			int bestOffset = 0;

			for (int offset = 0; offset <= maxOffset; offset++) {
				// The maximum number of differing bits we can tolerate and still
				// beat the current best (or the caller's minimum threshold).
				int maxAllowedBits = (int)((1f - Math.Max(bestSim, minSim)) * totalBitsCapacity);

				int totalBits = HammingDistance(shorter, longer, offset, lenS, maxAllowedBits);

				if (totalBits > maxAllowedBits)
					continue; // early exit triggered inside HammingDistance

				float sim = 1f - (float)totalBits / totalBitsCapacity;
				if (sim > bestSim) {
					bestSim = sim;
					bestOffset = offset;
				}
			}

			return (bestSim, bestOffset);
		}

		/// <summary>
		/// Computes the Hamming distance (total differing bits) between
		/// <paramref name="a"/>[0..len) and <paramref name="b"/>[offset..offset+len).
		/// Uses 256-bit or 128-bit SIMD for the XOR when hardware support is available.
		/// Returns early (with a value &gt; <paramref name="maxAllowedBits"/>) when the
		/// running total exceeds the budget, avoiding unnecessary work on non-matching offsets.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static int HammingDistance(uint[] a, uint[] b, int offset, int len, int maxAllowedBits) {
			int totalBits = 0;
			int k = 0;

			// --- ARM64 NEON path (32 × uint per iteration) ---
			// Counts bits per byte in vector registers and reduces once per 32 blocks: moving each
			// 64-bit lane out to a general register for PopCount made the partial-clip pass about
			// 3.4x slower on Apple Silicon. Eight byte-wise counts sum to at most 64 per lane, so
			// nothing overflows. The budget check runs less often, which can't change the result:
			// the total only grows, and callers only test it against the budget.
			if (AdvSimd.Arm64.IsSupported && len >= 32) {
				ref uint aRef = ref MemoryMarshal.GetArrayDataReference(a);
				ref uint bRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(b), offset);

				for (; k + 32 <= len; k += 32) {
					var s0 = XorPopCount(ref aRef, ref bRef, (nuint)k) + XorPopCount(ref aRef, ref bRef, (nuint)k + 4)
						   + XorPopCount(ref aRef, ref bRef, (nuint)k + 8) + XorPopCount(ref aRef, ref bRef, (nuint)k + 12);
					var s1 = XorPopCount(ref aRef, ref bRef, (nuint)k + 16) + XorPopCount(ref aRef, ref bRef, (nuint)k + 20)
						   + XorPopCount(ref aRef, ref bRef, (nuint)k + 24) + XorPopCount(ref aRef, ref bRef, (nuint)k + 28);
					totalBits += AdvSimd.Arm64.AddAcrossWidening(s0 + s1).ToScalar();
					if (totalBits > maxAllowedBits) return totalBits;
				}
				for (; k + 4 <= len; k += 4)
					totalBits += AdvSimd.Arm64.AddAcross(XorPopCount(ref aRef, ref bRef, (nuint)k)).ToScalar();
			}
			// --- Vector256 path (8 × uint per iteration) ---
			else if (Vector256.IsHardwareAccelerated && len >= 8) {
				ref uint aRef = ref MemoryMarshal.GetArrayDataReference(a);
				ref uint bRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(b), offset);

				for (; k + 8 <= len; k += 8) {
					var va = Vector256.LoadUnsafe(ref aRef, (nuint)k);
					var vb = Vector256.LoadUnsafe(ref bRef, (nuint)k);
					// Popcount over 64-bit lanes: half the PopCount calls of per-uint
					// counting. (Vector256.PopCount still has no hardware path here.)
					var xored = (va ^ vb).AsUInt64();

					totalBits += BitOperations.PopCount(xored.GetElement(0))
							   + BitOperations.PopCount(xored.GetElement(1))
							   + BitOperations.PopCount(xored.GetElement(2))
							   + BitOperations.PopCount(xored.GetElement(3));

					if (totalBits > maxAllowedBits) return totalBits;
				}
			}
			// --- Vector128 path (4 × uint per iteration, e.g. ARM NEON) ---
			else if (Vector128.IsHardwareAccelerated && len >= 4) {
				ref uint aRef = ref MemoryMarshal.GetArrayDataReference(a);
				ref uint bRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(b), offset);

				for (; k + 4 <= len; k += 4) {
					var va = Vector128.LoadUnsafe(ref aRef, (nuint)k);
					var vb = Vector128.LoadUnsafe(ref bRef, (nuint)k);
					var xored = (va ^ vb).AsUInt64();

					totalBits += BitOperations.PopCount(xored.GetElement(0))
							   + BitOperations.PopCount(xored.GetElement(1));

					if (totalBits > maxAllowedBits) return totalBits;
				}
			}

			// --- Scalar remainder ---
			for (; k < len; k++) {
				totalBits += BitOperations.PopCount(a[k] ^ b[offset + k]);
			}

			return totalBits;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static Vector128<byte> XorPopCount(ref uint a, ref uint b, nuint k) =>
			AdvSimd.PopCount((Vector128.LoadUnsafe(ref a, k) ^ Vector128.LoadUnsafe(ref b, k)).AsByte());

		/// <summary>
		/// Ceiling for one group's pairwise similarity matrix in <see cref="SplitDaisyChainGroups"/>;
		/// groups whose matrix would exceed it are kept as found. Tests lower it to
		/// exercise the skip path without building a six-figure group.
		/// </summary>
		internal long daisyChainMatrixBudgetBytes = DaisyChainSplitter.DefaultMatrixBudgetBytes;

		/// <summary>
		/// Post-processes duplicate groups to break apart "daisy chains" where transitive
		/// merging created groups containing items that aren't actually similar to each other.
		/// For each group with 3+ members, builds a pairwise similarity graph, then
		/// iteratively prunes members that are similar to fewer than half the group.
		/// Pruned items are re-clustered into their own groups if they still have matches.
		/// The graph work lives in <see cref="DaisyChainSplitter"/>: a bit-packed triangle
		/// filled in parallel, so a group of tens of thousands of members (a loose threshold
		/// on a homogeneous image library, #901) is validated in seconds instead of
		/// aborting the scan on a <c>bool[n, n]</c> that could not be allocated at all.
		/// </summary>
		internal void SplitDaisyChainGroups() {
			// Build a fast lookup from path -> FileEntry for re-comparing pairs.
			var dbLookup = new Dictionary<string, FileEntry>(
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
			foreach (FileEntry fe in DatabaseUtils.Database)
				dbLookup[fe.Path] = fe;

			// Group duplicates by GroupId; only process groups with 3+ members.
			var groups = Duplicates
				.GroupBy(d => d.GroupId)
				.Select(g => g.ToList())
				.Where(g => g.Count >= 3)
				.ToList();

			if (groups.Count == 0) return;

			// Progress: one step per filled matrix row. A single huge group would
			// otherwise sit at "100% comparing duplicates" for minutes with no sign of
			// life, which is how #901 looked to its reporter right before the abort.
			int rowTotal = 0;
			foreach (var g in groups)
				rowTotal += g.Count - 1;
			InitProgress(rowTotal, T("Scan.Stage.ValidatingGroups"));

			int groupsSplit = 0;
			int itemsRemoved = 0;
			int groupsSkipped = 0;
			int parallelism = MatchingParallelDegree;
			CancellationToken cancellationToken = cancelationTokenSource.Token;

			try {
				foreach (var members in groups) {
					int n = members.Count;

					// Resolve FileEntry for each member; skip group if any entry is missing
					// or lacks a compare snapshot (defensive — all visual duplicates stem
					// from the snapshot-validated scan list).
					var entries = new FileEntry[n];
					bool allFound = true;
					for (int i = 0; i < n; i++) {
						if (!dbLookup.TryGetValue(members[i].Path, out var fe) || fe.compareGray == null) {
							allFound = false;
							break;
						}
						entries[i] = fe;
					}
					if (!allFound) continue;

					string progressPath = members[0].Path;
					if (n >= 1000)
						Logger.Instance.Info($"Daisy-chain validation: checking a group of {n:N0} items ({(long)n * (n - 1) / 2:N0} pairs, {PairBitMatrix.EstimateBytes(n) / (1024 * 1024):N0} MB pair matrix)");

					// A worker fills one row (one i) after the other, so remembering the last mirrored
					// member is enough; mirroring all of a six-figure group would cost as much memory
					// as its frames.
					using var lastFlipped = new ThreadLocal<(int Index, FlippedSnapshot Snapshot)>(() => (-1, default));
					FlippedSnapshot Flipped(int i) {
						if (lastFlipped.Value.Index != i)
							lastFlipped.Value = (i, CreateFlippedSnapshot(entries[i]));
						return lastFlipped.Value.Snapshot;
					}

					var result = DaisyChainSplitter.Split(
						n,
						(i, j) => CheckIfDuplicate(entries[i], null, null, entries[j], out _) ||
							(Settings.CompareHorizontallyFlipped && MatchesMirrored(entries[i], Flipped(i), entries[j])),
						parallelism,
						daisyChainMatrixBudgetBytes,
						cancellationToken,
						onRowDone: () => {
							IncrementProgress(progressPath);
							// Per row, not per pair: a row is short, and the pair check is the hot path.
							// Canceled while paused: the matrix build's own token ends the loop.
							pauseTokenSource.TryWaitWhilePaused(cancellationToken);
						});

					if (result.Skipped) {
						groupsSkipped++;
						Logger.Instance.Warn($"Daisy-chain validation: a group of {n:N0} items was kept as found because its pair matrix ({result.MatrixBytes / (1024 * 1024):N0} MB) exceeds the {daisyChainMatrixBudgetBytes / (1024 * 1024):N0} MB budget. A group this large usually means the similarity threshold ({Settings.Percent}%) admits most of the library; raise it and compare again.");
						for (int i = 0; i < n - 1; i++)
							IncrementProgress(progressPath);
						continue;
					}
					if (!result.Changed) continue;

					groupsSplit++;
					foreach (int[] group in result.Groups) {
						var groupId = Guid.NewGuid();
						foreach (int idx in group)
							members[idx].GroupId = groupId;
					}
					foreach (int idx in result.Removed) {
						Duplicates.Remove(members[idx]);
						itemsRemoved++;
					}
				}
			}
			catch (OperationCanceledException) {
				// Stop pressed mid-validation: StartCompare sees the cancelled token and
				// aborts, so the partially validated groups never reach the user.
				return;
			}

			if (groupsSplit > 0 || groupsSkipped > 0)
				Logger.Instance.Info($"Daisy-chain validation: split {groupsSplit} group(s), removed {itemsRemoved} singleton item(s){(groupsSkipped > 0 ? $", skipped {groupsSkipped} oversized group(s)" : string.Empty)}");
		}

		void LogGroupStatistics() {
			var groupSizes = Duplicates
				.GroupBy(d => d.GroupId)
				.Select(g => g.Count())
				.ToList();
			if (groupSizes.Count == 0) return;
			int totalItems = groupSizes.Sum();
			int maxSize = groupSizes.Max();
			double avgSize = groupSizes.Average();
			int groupsOver5 = groupSizes.Count(s => s > 5);
			int groupsOver10 = groupSizes.Count(s => s > 10);
			Logger.Instance.Info($"Group statistics: {groupSizes.Count} groups, {totalItems} items, " +
				$"avg size {avgSize:F1}, max size {maxSize}, " +
				$"groups with >5 items: {groupsOver5}, >10 items: {groupsOver10}");
		}

		public async Task CleanupDatabase(IProgress<(int Checked, int Total)>? progress = null) {
			await Task.Run(() => {
				DatabaseUtils.CleanupDatabase(preserveDeletedContentMemory: Settings.RememberDeletedContent,
					Settings.MaxDegreeOfParallelism, progress);
				if (!isScanning) // a scan writes these files itself, and trims them when it is done
					TrimCacheFiles();
			});
			DatabaseCleaned?.Invoke(this, new EventArgs());
		}
		/// <summary>
		/// Removes what the files next to the database hold about videos that are no longer in it. Scans
		/// do that too, but only for the features that are on.
		/// </summary>
		internal static void TrimCacheFiles() {
			var paths = AllDatabasePaths();
			if (paths.Count == 0) // more likely not loaded than really empty
				return;
			void Trim(string file, Func<int> trim) {
				int removed = trim();
				if (removed > 0)
					Logger.Instance.Info($"Database cleanup removed {removed:N0} outdated records from {Path.GetFileName(file)}");
			}
			Trim(PartialClipCache.FilePath, () => PartialClipCache.Trim(PartialClipCache.FilePath, paths));
			Trim(PartialClipVisualCache.FilePath, () => PartialClipVisualCache.Trim(PartialClipVisualCache.FilePath, paths));
			Trim(AI.UnionEmbeddingStore.StorePath, () => AI.UnionEmbeddingStore.Trim(paths));
			Trim(AI.DenseEmbeddingStore.StorePath, () => AI.DenseEmbeddingStore.Trim(paths));
			Trim(AI.AiPartialVerifyCache.FilePath, () => AI.AiPartialVerifyCache.Trim(AI.AiPartialVerifyCache.FilePath, paths));
		}
		public static void ClearDatabase() => DatabaseUtils.ClearDatabase();

		// A "ghost" is an entry whose file is gone from a currently-MOUNTED drive and that carries
		// no comparable data at all — no usable frame hash and no audio fingerprint. Unlike a
		// tombstone (missing file WITH fingerprints, kept when RememberDeletedContent is on so a
		// re-download is recognized), a ghost can never match anything and can never heal (the
		// file is gone), so it is pure dead weight iterated by every scan. Offline drives are
		// excluded, same discipline as PathIsTombstone: their files may still exist.
		static bool IsGhostEntry(FileEntry e, Dictionary<string, bool> driveReadyCache) {
			if (e.AudioFingerprint != null) return false;
			if (e.grayBytes != null)
				foreach (var v in e.grayBytes.Values)
					if (v != null) return false;   // at least one usable frame hash -> keep as tombstone
			if (File.Exists(e.Path)) return false;
			string root = Path.GetPathRoot(e.Path) ?? string.Empty;
			if (!driveReadyCache.TryGetValue(root, out bool ready))
				driveReadyCache[root] = ready = IsDriveReady(e.Path);
			return ready;
		}
		/// <summary>Counts what <see cref="PruneGhostEntries"/> would remove (read-only preview).</summary>
		public static int CountGhostEntries() {
			var readyCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
			int n = 0;
			foreach (var e in DatabaseUtils.Database)
				if (IsGhostEntry(e, readyCache)) n++;
			return n;
		}
		/// <summary>Removes ghost entries and saves the database. Do not call during a scan.</summary>
		public static int PruneGhostEntries() {
			var readyCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
			var ghosts = new List<FileEntry>();
			foreach (var e in DatabaseUtils.Database)
				if (IsGhostEntry(e, readyCache)) ghosts.Add(e);
			foreach (var g in ghosts)
				DatabaseUtils.Database.Remove(g);
			if (ghosts.Count > 0)
				DatabaseUtils.SaveDatabase();
			Logger.Instance.Info($"Pruned {ghosts.Count:N0} ghost entries (file missing on a mounted drive, no comparable fingerprint data).");
			return ghosts.Count;
		}
		/// <summary>
		/// Number of database entries whose path lies under <paramref name="folderPath"/> —
		/// the "N files known" a setup screen can show instantly, before any folder walk.
		/// </summary>
		public static int CountDatabaseEntriesUnder(string folderPath) {
			if (string.IsNullOrWhiteSpace(folderPath)) return 0;
			string prefix = folderPath.EndsWith(Path.DirectorySeparatorChar) || folderPath.EndsWith(Path.AltDirectorySeparatorChar)
				? folderPath
				: folderPath + Path.DirectorySeparatorChar;
			var comparison = CoreUtils.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			int n = 0;
			foreach (var e in DatabaseUtils.Database)
				if (e.Path.StartsWith(prefix, comparison)) n++;
			return n;
		}
		/// <summary>Total number of entries in the fingerprint database.</summary>
		public static int DatabaseEntryCount => DatabaseUtils.Database.Count;

		public static bool ExportDataBaseToJson(string jsonFile, JsonSerializerOptions options) => DatabaseUtils.ExportDatabaseToJson(jsonFile, options);
		public static bool ImportDataBaseFromJson(string jsonFile, JsonSerializerOptions options) => DatabaseUtils.ImportDatabaseFromJson(jsonFile, options);

		/// <summary>
		/// Extracts a single JPEG thumbnail from a video or image file on demand.
		/// Intended for web endpoints that need higher resolution than the default 100px scan thumbnails.
		/// </summary>
		/// <param name="filePath">Absolute path to the media file.</param>
		/// <param name="position">Seek position (ignored for images).</param>
		/// <param name="maxWidth">Target width in pixels. 0 = original resolution.</param>
		/// <param name="exact">Be at the position in recordings without an index too, which takes longer. The scan is not.</param>
		/// <returns>JPEG bytes, or null on failure.</returns>
		public static byte[]? ExtractThumbnailJpeg(string filePath, TimeSpan position, int maxWidth = 0, int jpegQuality = 0, bool exact = false) {
			if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;

			bool isImage = IsImageExtension(Path.GetExtension(filePath));
			return FfmpegEngine.GetThumbnail(new FfmpegSettings {
				File = filePath,
				Position = isImage ? TimeSpan.Zero : position,
				GrayScale = 0,
				Fullsize = (byte)(maxWidth == 0 ? 1 : 0),
				MaxWidth = maxWidth,
				JpegQuality = jpegQuality,
				SoftwareDecodeOnly = isImage,
				LeadIn = exact && !isImage ? FFToolsUtils.SeekLeadIn(filePath) : TimeSpan.Zero,
			}, false);
		}

		static bool IsImageExtension(string ext) =>
			ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".gif", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".tif", StringComparison.OrdinalIgnoreCase);

		/// <summary>
		/// Whether an item should be (re)processed for thumbnails. Items with no thumbnails
		/// load on first pass; items whose sole image is the NoThumbnailImage placeholder
		/// represent a prior extraction failure and must remain eligible for explicit retry,
		/// otherwise a "Load thumbnails for group" click silently no-ops on the very items
		/// the user is trying to recover (issue #748).
		/// </summary>
		internal static bool ShouldRetryThumbnails(DuplicateItem item, byte[]? placeholder, int requiredWidth = 0) {
			if (item.ImageList == null || item.ImageList.Count == 0) return true;
			if (placeholder != null && item.ImageList.Count == 1 && ReferenceEquals(item.ImageList[0], placeholder)) return true;
			// Explicit reloads also refresh thumbnails extracted at a smaller width than
			// the current setting (issue #777). Width 0 = unknown (older backups) — those
			// stay as-is rather than forcing a re-extract of everything.
			if (requiredWidth > 0 && item.ThumbnailWidth > 0 && item.ThumbnailWidth < requiredWidth) return true;
			return false;
		}

		/// <summary>
		/// The frame sample positions are populated during scan setup. When results are restored
		/// from a saved backup without running a scan, the list is empty, so video thumbnail
		/// re-extraction would sample zero frames and yield placeholders only (issue #775).
		/// Rebuild it on demand from the configured thumbnail count.
		/// </summary>
		internal void EnsureThumbnailPositions() {
			if (positionList.Count > 0) return;
			positionList.AddRange(BuildSamplePositions(Settings.ThumbnailCount));
		}

		public async Task RetrieveThumbnailsForItems(IEnumerable<DuplicateItem> items) {
			// Explicit reloads also refresh thumbnails whose extraction width is below the
			// current setting (issue #777); the automatic post-scan pass does not.
			int requiredWidth = Settings.ThumbnailMaxWidth > 0 ? Settings.ThumbnailMaxWidth : 100;
			var dupList = items.Where(d => ShouldRetryThumbnails(d, NoThumbnailImage, requiredWidth)).ToList();
			if (dupList.Count == 0) {
				Logger.Instance.Info("Explicit thumbnail retry: nothing to do (all selected items already have up-to-date thumbnails).");
				return;
			}
			EnsureThumbnailPositions();
			Logger.Instance.Info($"Explicit thumbnail retry: starting for {dupList.Count} item(s).");
			int loaded = 0, placeholders = 0, skippedMissing = 0;
			try {
				await ForEachResultPerDrive(dupList, CancellationToken.None, (entry, cancellationToken) => {
					List<byte[]>? list = null;
					bool needsThumbnails = !Settings.IncludeMissingFiles || File.Exists(entry.Path);
					List<TimeSpan>? timeStamps = null;
					int maxDim = Settings.ThumbnailMaxWidth > 0 ? Settings.ThumbnailMaxWidth : 100;

					if (!needsThumbnails) {
						// Missing on disk (a deleted or offline entry included via IncludeMissingFiles):
						// nothing can be extracted. Items without any thumbnails get the shared
						// placeholder; items that already have some (width-upgrade retries) keep them.
						// Never fall through — SetThumbnails with null timestamps stored a null list
						// that consumers dereference (and tripped the Debug.Assert below).
						Interlocked.Increment(ref skippedMissing);
						if (entry.ImageList is not { Count: > 0 } && NoThumbnailImage != null) {
							entry.ThumbnailWidth = 0;
							entry.SetThumbnails(new List<byte[]> { NoThumbnailImage }, new List<TimeSpan> { TimeSpan.Zero });
						}
						return ValueTask.CompletedTask;
					}
					if (entry.IsImage) {
						timeStamps = new(0);
						list = new List<byte[]>(1);
						var b = ExtractThumbnailJpeg(entry.Path, TimeSpan.Zero, maxDim);
						if (b == null || b.Length == 0) {
							Logger.Instance.Warn($"Failed loading image from file: '{entry.Path}'.");
							return ValueTask.CompletedTask;
						}
						list.Add(b);
						entry.ThumbnailWidth = maxDim;
						Interlocked.Increment(ref loaded);
					}
					else {
						list = new List<byte[]>(positionList.Count);
						timeStamps = new List<TimeSpan>(positionList.Count);
						int failedPositions = 0;
						using var turn = new FfmpegEngine.ThumbnailTurn(FindDatabaseEntry(entry.Path)?.mediaInfo);
						for (int j = 0; j < positionList.Count; j++) {
							var timestamp = TimeSpan.FromSeconds(entry.Duration.TotalSeconds * positionList[j]);
							var b = turn.Extract(entry.Path, timestamp, maxDim, Settings.ExtendedFFToolsLogging);
							if (b == null || b.Length == 0) {
								failedPositions++;
								Logger.Instance.Warn($"Failed extracting thumbnail at {timestamp} for '{entry.Path}', skipping that position.");
								continue;
							}
							list.Add(b);
							timeStamps.Add(timestamp);
						}
						if (list.Count == 0 && NoThumbnailImage != null) {
							list.Add(NoThumbnailImage);
							timeStamps.Add(TimeSpan.Zero);
							entry.ThumbnailWidth = 0;
							Logger.Instance.Warn($"Using placeholder for '{entry.Path}' — all {positionList.Count} sample position(s) failed.");
							Interlocked.Increment(ref placeholders);
						}
						else if (list.Count > 0 && failedPositions > 0) {
							entry.ThumbnailWidth = maxDim;
							Logger.Instance.Warn($"Loaded {list.Count}/{positionList.Count} thumbnail(s) for '{entry.Path}' ({failedPositions} position(s) failed).");
							Interlocked.Increment(ref loaded);
						}
						else if (list.Count > 0) {
							entry.ThumbnailWidth = maxDim;
							Interlocked.Increment(ref loaded);
						}
					}
					Debug.Assert(timeStamps != null);
					entry.SetThumbnails(list ?? (NoThumbnailImage != null ? new() { NoThumbnailImage } : new()), timeStamps!);

					return ValueTask.CompletedTask;
				});
			}
			catch (OperationCanceledException) { }
			Logger.Instance.Info($"Explicit thumbnail retry complete: {loaded} fully loaded, {placeholders} placeholder, {skippedMissing} skipped (missing on disk).");
		}
		public async void RetrieveThumbnails() {
			var dupList = Duplicates.Where(d => ShouldRetryThumbnails(d, NoThumbnailImage)).ToList();
			int total = dupList.Count;
			int done = 0;
			int lastNotified = 0;
			int loaded = 0, placeholders = 0, skippedMissing = 0;
			Logger.Instance.Info($"Thumbnail loading: starting for {total} item(s).");

			var totalSw = Stopwatch.StartNew();
			var sw = Stopwatch.StartNew();
			try {
				await ForEachResultPerDrive(dupList, cancelationTokenSource.Token, (entry, cancellationToken) => {
					List<byte[]>? list = null;
					bool needsThumbnails = !Settings.IncludeMissingFiles || File.Exists(entry.Path);
					List<TimeSpan>? timeStamps = null;

					int current = Interlocked.Increment(ref done);
					if (sw.ElapsedMilliseconds > 300)
						if (Interlocked.Exchange(ref lastNotified, current) < current) {
							sw.Restart(); // only this thread resets the stopwatch
							ThumbnailProgress?.Invoke(current, total);
						}

					int maxDim = Settings.ThumbnailMaxWidth > 0 ? Settings.ThumbnailMaxWidth : 100;

					if (!needsThumbnails) {
						// Missing on disk (a deleted or offline entry included via IncludeMissingFiles):
						// nothing can be extracted. Items without any thumbnails get the shared
						// placeholder; items that already have some (width-upgrade retries) keep them.
						// Never fall through — SetThumbnails with null timestamps stored a null list
						// that consumers dereference (and tripped the Debug.Assert below).
						Interlocked.Increment(ref skippedMissing);
						if (entry.ImageList is not { Count: > 0 } && NoThumbnailImage != null) {
							entry.ThumbnailWidth = 0;
							entry.SetThumbnails(new List<byte[]> { NoThumbnailImage }, new List<TimeSpan> { TimeSpan.Zero });
						}
						return ValueTask.CompletedTask;
					}
					if (entry.IsImage) {
						//For images it doesn't make sense to load the actual image more than once
						timeStamps = new(0);
						list = new List<byte[]>(1);
						var b = ExtractThumbnailJpeg(entry.Path, TimeSpan.Zero, maxDim);
						if (b == null || b.Length == 0) {
							Logger.Instance.Warn($"Failed loading image from file: '{entry.Path}'.");
							return ValueTask.CompletedTask;
						}
						list.Add(b);
						entry.ThumbnailWidth = maxDim;
						Interlocked.Increment(ref loaded);
					}
					else {
						list = new List<byte[]>(positionList.Count);
						timeStamps = new List<TimeSpan>(positionList.Count);
						int failedPositions = 0;
						using var turn = new FfmpegEngine.ThumbnailTurn(FindDatabaseEntry(entry.Path)?.mediaInfo);
						for (int j = 0; j < positionList.Count; j++) {
							var timestamp = TimeSpan.FromSeconds(entry.Duration.TotalSeconds * positionList[j]);
							var b = turn.Extract(entry.Path, timestamp, maxDim, Settings.ExtendedFFToolsLogging);
							if (b == null || b.Length == 0) {
								failedPositions++;
								Logger.Instance.Warn($"Failed extracting thumbnail at {timestamp} for '{entry.Path}', skipping that position.");
								continue;
							}
							list.Add(b);
							timeStamps.Add(timestamp);
						}
						if (list.Count == 0 && NoThumbnailImage != null) {
							list.Add(NoThumbnailImage);
							timeStamps.Add(TimeSpan.Zero);
							entry.ThumbnailWidth = 0;
							Logger.Instance.Warn($"Using placeholder for '{entry.Path}' — all {positionList.Count} sample position(s) failed.");
							Interlocked.Increment(ref placeholders);
						}
						else if (list.Count > 0 && failedPositions > 0) {
							entry.ThumbnailWidth = maxDim;
							Logger.Instance.Warn($"Loaded {list.Count}/{positionList.Count} thumbnail(s) for '{entry.Path}' ({failedPositions} position(s) failed).");
							Interlocked.Increment(ref loaded);
						}
						else if (list.Count > 0) {
							entry.ThumbnailWidth = maxDim;
							Interlocked.Increment(ref loaded);
						}
					}
					Debug.Assert(timeStamps != null);
					entry.SetThumbnails(list ?? (NoThumbnailImage != null ? new() { NoThumbnailImage } : new()), timeStamps!);

					return ValueTask.CompletedTask;
				});
			}
			catch (OperationCanceledException) { }
			Logger.Instance.Info($"Thumbnail loading complete: {loaded} fully loaded, {placeholders} placeholder, {skippedMissing} skipped (missing on disk) in {totalSw.Elapsed.TotalSeconds:F1}s.");
			ThumbnailsRetrieved?.Invoke(this, new EventArgs());
		}

		/// <summary>
		/// Fetches the 224x224 RGB frame for an image and queues it for embedding when the
		/// sink still needs it. Failures are non-fatal: the image just stays without an
		/// embedding and the AI pass abstains for it.
		/// </summary>
		static void TryQueueImageEmbeddingFrame(FileEntry imageFile, AI.IEmbeddingFrameSink? embeddingSink, bool extendedLogging) {
			if (embeddingSink?.WantsEmbedding(imageFile, 0) != true)
				return;
			byte[]? rgb = FfmpegEngine.GetThumbnail(new FfmpegSettings {
				File = imageFile.Path,
				Position = TimeSpan.Zero,
				Rgb224 = true,
				SoftwareDecodeOnly = true,
			}, extendedLogging);
			if (rgb != null)
				embeddingSink.SubmitFrame(imageFile, 0, rgb);
		}

		static bool GetGrayBytesFromImage(FileEntry imageFile, bool useExifIfAvailable, bool extendedLogging, AI.IEmbeddingFrameSink? embeddingSink = null) {
			try {
				// Decode through FFmpeg — the same pipeline videos use — so image and video
				// gray bytes share identical grayscale conversion and scaling.
				byte[]? grayBytes;
				// RGB frame from the combined CLI fallback; submitted only after the
				// dark check below, so failed/too-dark images stay without an embedding
				// exactly like on the two-call path.
				byte[]? pendingRgb = null;
				bool rgbFromCombinedCall = false;
				int width, height;
				if (!FfmpegEngine.TryGetImageInfoAndGrayBytes(imageFile.Path, out grayBytes, out width, out height, extendedLogging)) {
					// CLI fallback. Read dimensions straight from the file header first: some
					// PNGs trip FFprobe's demuxer with a bogus "chunk too big" error (#805),
					// and the header carries the dimensions without decoding. Only fall back
					// to FFprobe when the header reader doesn't recognise the format.
					if (!ImageHeader.TryGetDimensions(imageFile.Path, out width, out height)) {
						MediaInfo? info = FFProbeEngine.GetMediaInfo(imageFile.Path, extendedLogging);
						// Largest stream, not the first: tiled HEIFs expose dozens of streams
						// (grid tiles, previews, aux maps) and the first is a single tile,
						// whose aspect ratio has nothing to do with the photo's (#869).
						var stream = info?.Streams?.Where(s => s.Width > 0 && s.Height > 0)
							.OrderByDescending(s => (long)s.Width * s.Height).FirstOrDefault();
						width = stream?.Width ?? 0;
						height = stream?.Height ?? 0;
					}
					if (embeddingSink?.WantsEmbedding(imageFile, 0) == true &&
						string.IsNullOrWhiteSpace(FfmpegEngine.CustomFFArguments)) {
						// Embedding wanted too: fetch gray + RGB in one decode instead of two.
						(grayBytes, pendingRgb) = FfmpegEngine.GetGrayAndRgb224Cli(imageFile.Path, TimeSpan.Zero, softwareDecodeOnly: true, extendedLogging);
						rgbFromCombinedCall = true;
					}
					else {
						grayBytes = FfmpegEngine.GetThumbnail(new FfmpegSettings {
							File = imageFile.Path,
							Position = TimeSpan.Zero,
							GrayScale = 1,
							SoftwareDecodeOnly = true,
						}, extendedLogging);
					}
				}

				if (grayBytes == null) {
					imageFile.Flags.Set(EntryFlags.ThumbnailError);
					return false;
				}

				imageFile.mediaInfo = new MediaInfo {
					Streams = new[] {
							new MediaInfo.StreamInfo {Height = height, Width = width}
						}
				};

				// Extract EXIF capture date if enabled
				if (useExifIfAvailable) {
					if (ExifReader.TryGetDateTaken(imageFile.Path, out DateTime exifDate)) {
						imageFile.DateCreated = exifDate;
					}
					else {
						// HEIC/HEIF carry the date in the container instead; read it via FFprobe.
						string ext = Path.GetExtension(imageFile.Path);
						if (ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
							ext.Equals(".heif", StringComparison.OrdinalIgnoreCase)) {
							var creationTime = FFProbeEngine.GetCreationTime(imageFile.Path);
							if (creationTime.HasValue)
								imageFile.DateCreated = creationTime.Value;
						}
					}
				}

				if (!GrayBytesUtils.VerifyGrayScaleValues(grayBytes)) {
					imageFile.Flags.Set(EntryFlags.TooDark);
					Logger.Instance.Warn($"Graybytes too dark of: {imageFile.Path}");
					return false;
				}

				imageFile.grayBytes.Add(0, grayBytes);
				if (rgbFromCombinedCall) {
					// The RGB frame came out of the same decode; a null here means the RGB
					// branch failed — non-fatal, the AI pass abstains (no second attempt:
					// the native path already failed for this file and the CLI just ran).
					if (pendingRgb != null && embeddingSink?.WantsEmbedding(imageFile, 0) == true)
						embeddingSink.SubmitFrame(imageFile, 0, pendingRgb);
				}
				else {
					TryQueueImageEmbeddingFrame(imageFile, embeddingSink, extendedLogging);
				}
				return true;
			}
			catch (Exception ex) {
				Logger.Instance.Error(
					$"Exception, file: {imageFile.Path}, reason: {ex.Message}, stacktrace {ex.StackTrace}");
				imageFile.Flags.Set(EntryFlags.ThumbnailError);
				return false;
			}
		}

		internal void HighlightBestMatches() {
			// One pass per group: find the best value per metric and mark every item
			// that ties it. Equivalent to the previous sort-and-walk-ties logic, but
			// without re-filtering the whole duplicate set per item and re-sorting per
			// metric, which was quadratic in the number of results.
			foreach (var group in Duplicates.GroupBy(d => d.GroupId)) {
				List<DuplicateItem> items = group.ToList();
				// Groups are homogeneous: images are only ever compared with images.
				bool isImage = items[0].IsImage;

				if (!isImage) {
					TimeSpan bestDuration = items.Max(d => d.Duration);
					foreach (DuplicateItem d in items)
						if (d.Duration == bestDuration) d.IsBestDuration = true;
				}

				long bestSize = items.Min(d => d.SizeLong);
				foreach (DuplicateItem d in items)
					if (d.SizeLong == bestSize) d.IsBestSize = true;

				if (!isImage) {
					float bestFps = items.Max(d => d.Fps);
					foreach (DuplicateItem d in items)
						if (d.Fps == bestFps) d.IsBestFps = true;

					decimal bestBitRate = items.Max(d => d.BitRateKbs);
					foreach (DuplicateItem d in items)
						if (d.BitRateKbs == bestBitRate) d.IsBestBitRateKbs = true;

					int bestAudioSampleRate = items.Max(d => d.AudioSampleRate);
					foreach (DuplicateItem d in items)
						if (d.AudioSampleRate == bestAudioSampleRate) d.IsBestAudioSampleRate = true;

					decimal bestAudioBitRate = items.Max(d => d.AudioBitRateKbs);
					foreach (DuplicateItem d in items)
						if (d.AudioBitRateKbs == bestAudioBitRate) d.IsBestAudioBitRateKbs = true;

					int bestHdrRank = items.Max(d => d.HdrFormatRank);
					foreach (DuplicateItem d in items)
						if (d.HdrFormatRank == bestHdrRank) d.IsBestHdrFormat = true;
				}

				int bestFrameSize = items.Max(d => d.FrameSizeInt);
				foreach (DuplicateItem d in items)
					if (d.FrameSizeInt == bestFrameSize) d.IsBestFrameSize = true;
			}
		}

		public void Pause() {
			if (!isScanning || pauseTokenSource.IsPaused) return;
			Logger.Instance.Info("Scan paused by user");
			ElapsedTimer.Stop();
			SearchTimer.Stop();
			processedFilesSaved = -1;
			pauseTokenSource.IsPaused = true;
			// Safe suspend point: flush completed work off the caller's (UI) thread so closing
			// the app while paused loses nothing. Files that were mid-processing when the pause
			// hit finish first (workers park at WaitWhilePaused between files); TryCheckpoint
			// saves again when they are done.
			Task.Run(TryCheckpoint);
		}

		public void Resume() {
			if (!isScanning || pauseTokenSource.IsPaused != true) return;
			Logger.Instance.Info("Scan resumed by user");
			ElapsedTimer.Start();
			SearchTimer.Start();
			pauseTokenSource.IsPaused = false;
		}

		public void Stop() {
			Logger.Instance.Info("Scan stopped by user");
			if (isScanning)
				cancelationTokenSource.Cancel();
			// Cancel before resuming: workers parked in WaitWhilePaused observe the
			// cancelled token and throw instead of waking up and fully processing one
			// more file each (with a dead token that would poison its results).
			if (pauseTokenSource.IsPaused)
				Resume();
			else
				// No scan task is alive to observe the cancellation, so nothing would ever
				// raise ScanAborted. A frontend that still believes a scan is running (its
				// Stop was clickable) would otherwise wait on its busy overlay forever (#821)
				// — tell it the scan is over so it can reset.
				ScanAborted?.Invoke(this, new EventArgs());
		}
	}
}
