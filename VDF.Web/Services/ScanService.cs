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

using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Web.Services {
	public enum ScanState { Idle, Scanning, Comparing, Done, Aborted, Error }

	/// <summary>Outcome of a batch file operation (delete / move / link).</summary>
	public sealed class FileOpResult {
		public int Done;
		public int Failed;
		public long FreedBytes;
		public List<string> Errors { get; } = new();
		/// <summary>Files that should have gone to the trash and are still in place, because there is none for them.</summary>
		public List<DuplicateItem> NotTrashed { get; } = new();
	}

	public class ScanProgressArgs {
		public string CurrentFile { get; init; } = string.Empty;
		public int Current { get; init; }
		public int Max { get; init; }
		public TimeSpan Elapsed { get; init; }
		public TimeSpan Remaining { get; init; }
		public string CurrentStage { get; init; } = string.Empty;
		public int StageCurrent { get; init; }
		public int StageMax { get; init; }
	}

	/// <summary>
	/// Singleton service that owns the ScanEngine instance and exposes
	/// scan lifecycle operations to Blazor components via events and state.
	/// </summary>
	public sealed class ScanService : IDisposable {
		readonly ScanEngine _engine = new();
		readonly WebSettingsService _settingsService;
		CancellationTokenSource _cts = new();

		public ScanState State { get; private set; } = ScanState.Idle;
		public string? ErrorMessage { get; private set; }
		public ScanProgressArgs? LastProgress { get; private set; }
		/// <summary>What the results page shows. A scan replaces it when it ends, not when it starts.</summary>
		public ResultList Results { get; } = new();
		public IReadOnlyCollection<DuplicateItem> Duplicates => Results.Files;
		public NotAMatchList NotAMatch { get; }
		public bool IsBusy => State is ScanState.Scanning or ScanState.Comparing;
		public bool IsPaused { get; private set; }
		/// <summary>The steps of the running scan; null when none is running.</summary>
		public ScanSteps? Steps { get; private set; }
		/// <summary>Running time of the scan without pauses.</summary>
		public TimeSpan Elapsed => _engine.ElapsedTimer.Elapsed;
		public Settings Settings => _engine.Settings;
		/// <summary>Test seam: lets tests raise what a scan reports.</summary>
		internal ScanEngine Engine => _engine;

		/// <summary>Caches for the thumbnail endpoints — cleared whenever the results change wholesale.</summary>
		public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> HqThumbCache { get; } = new();
		public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> FullThumbCache { get; } = new();

		void ClearThumbnailCaches() {
			HqThumbCache.Clear();
			FullThumbCache.Clear();
		}

		public event Action? StateChanged;

		public ScanService(WebSettingsService settingsService) {
			_settingsService = settingsService;
			settingsService.Load(_engine.Settings);
			NotAMatch = new NotAMatchList(() => ResultsFolder);
			_saveTimer = new Timer(_ => SaveResults());
			Results.Changed += OnResultsChanged;

			_engine.FilesEnumerated += (_, _) => Notify();
			_engine.BuildingHashesDone += (_, _) => {
				LastProgress = null;
				State = ScanState.Comparing;
				Steps?.ComparisonStarted(Elapsed);
				Notify();
			};
			_engine.Progress += (_, e) => {
				LastProgress = new ScanProgressArgs {
					CurrentFile = e.CurrentFile,
					Current = e.CurrentPosition,
					Max = e.MaxPosition,
					Elapsed = e.Elapsed,
					Remaining = e.Remaining,
					CurrentStage = e.CurrentStage ?? string.Empty,
					StageCurrent = e.StageCurrent,
					StageMax = e.StageMax,
				};
				if (State == ScanState.Comparing)
					Steps?.Report(e.CurrentStage ?? string.Empty, e.Elapsed);
				Notify();
			};
			_engine.ScanDone += (_, _) => {
				// Skip low-res thumbnail retrieval — WebUI loads HQ thumbnails on demand
				// via the /thumbnail/hq endpoint. This makes results available immediately.
				TakeResultsOfEngine();
				ScanEnded(ScanState.Done);
			};
			_engine.ScanAborted += (_, _) => {
				// Stop reports the end at once, and once more when the last thread is done. Only then
				// is the list the engine has so far complete. Without one the previous results stay.
				if (!_engine.IsScanRunning && _engine.Duplicates.Count > 0)
					TakeResultsOfEngine();
				ScanEnded(ScanState.Aborted);
			};
		}

		void ScanEnded(ScanState state) {
			State = state;
			LastProgress = null;
			Steps = null;
			IsPaused = false;
			Notify();
		}

		void TakeResultsOfEngine() {
			var found = _engine.Duplicates.ToList();
			var marked = NotAMatch.Covered(found);
			if (marked.Count > 0)
				Logger.Instance.Info($"Left out {marked.Count} group(s) marked as not a match");
			Restored = null;
			lock (_justMarked) _justMarked.Clear();
			ClearThumbnailCaches();
			Results.Set(found.Where(d => !marked.Contains(d.GroupId)), DateTimeOffset.Now);
		}

		internal void ScanBegins() {
			State = ScanState.Scanning;
			Steps = new ScanSteps(_engine.Settings);
			_engine.ElapsedTimer.Reset();
			ErrorMessage = null;
			LastProgress = null;
			Notify();
		}

		/// <summary>Held by whatever changes the database outside a scan; a scan starts once it is free.</summary>
		internal SemaphoreSlim DatabaseGate { get; } = new(1, 1);

		async Task ChangeDatabase(Action change) {
			await DatabaseGate.WaitAsync();
			try {
				await Task.Run(change);
			}
			finally {
				DatabaseGate.Release();
			}
		}

		/// <summary>
		/// The scan that has begun for the user while the engine is still idle. Whoever takes it out
		/// decides what becomes of it: Stop can come from another page's thread.
		/// </summary>
		CancellationTokenSource? _starting;
		/// <summary>Held until the engine counts as scanning: a Stop before that would find it idle, and the scan would still run.</summary>
		readonly object _startSync = new();

		public async Task StartScanAndCompare() {
			if (IsBusy) return;
			var cts = _starting = _cts = new CancellationTokenSource();
			ScanBegins();
			try {
				await DatabaseGate.WaitAsync(cts.Token);
				DatabaseGate.Release(); // no cleanup starts from here on, the scan counts as running
				if (_starting != cts) return; // stopped just as the wait ended
				// Headless first-use AI component download, like the CLI — PrepareSearch
				// fails fast on missing components otherwise. Must be awaited, never
				// blocked on: this runs on the Blazor circuit's synchronization context,
				// and a sync-over-async wait deadlocks the whole circuit (the download's
				// continuations queue behind the blocked handler forever).
				if (_engine.Settings.NeedsAiComponents &&
					!VDF.Core.AI.AiComponents.IsReady) {
					VDF.Core.Utils.Logger.Instance.Info("Downloading AI components (ONNX Runtime + model, ~35 MB)...");
					await VDF.Core.AI.AiComponents.DownloadAsync(null, cts.Token);
				}
				lock (_startSync) {
					if (_starting != cts) return;
					_starting = null;
					_engine.StartSearch();
				}
			}
			catch (OperationCanceledException) when (cts.IsCancellationRequested) {
				return; // Stop has reported the end
			}
			catch (Exception ex) {
				SetError(ex);
				return;
			}
			Notify();
		}

		/// <summary>Called from global exception handlers to surface post-await async void exceptions.</summary>
		public void SetError(Exception ex) {
			_starting = null;
			ErrorMessage = ex.Message;
			ScanEnded(ScanState.Error);
		}

		public void Pause() {
			if (!IsBusy || _starting != null) return;
			_engine.Pause();
			IsPaused = true;
			Notify();
		}

		public void Resume() {
			_engine.Resume();
			IsPaused = false;
			Notify();
		}

		public void Stop() {
			CancellationTokenSource? starting;
			lock (_startSync) {
				starting = _starting;
				_starting = null;
				// The idle engine would report the end with the list of the scan before.
				if (starting == null && !IsBusy && !_engine.IsScanRunning) return;
				if (starting != null)
					ScanEnded(ScanState.Aborted); // in the lock, or a second Stop would still see a scan
			}
			if (starting != null) {
				starting.Cancel();
				return;
			}
			_engine.Stop();
			_cts.Cancel();
		}

		public bool SaveSettings() => _settingsService.Save(_engine.Settings);

		/// <summary>Back to the start. After a finished scan its results go too; an error or a stopped scan leaves the list alone.</summary>
		public void Reset() {
			if (IsBusy) return;
			if (State == ScanState.Done) {
				Restored = null;
				Results.Clear();
				ClearThumbnailCaches();
			}
			State = ScanState.Idle;
			ErrorMessage = null;
			LastProgress = null;
			// Keep IncludeList/BlackList: resetting scan results should not
			// throw away the paths the user configured.
			Notify();
		}

		// === "Not a match" ===

		/// <summary>Marks made since the last scan and what they took off the list, so that taking one back brings its group back at once.</summary>
		readonly List<(HashSet<string> Paths, RemovedResults Removed)> _justMarked = [];

		/// <summary>Records the groups as "not a match" and takes them off the list. Throws when the marks cannot be saved; then nothing changed.</summary>
		public void MarkAsNotAMatch(IReadOnlyCollection<ResultGroup> groups) {
			var marks = groups.Select(g => (Paths: NotAMatchList.PathsOf(g), Group: g)).ToList();
			NotAMatch.Add(marks.Select(m => m.Paths));
			var removed = Results.Remove(groups.SelectMany(g => g.Files));
			lock (_justMarked)
				_justMarked.AddRange(marks.Select(m => (m.Paths, removed.Of(m.Group))));
		}

		/// <summary>Takes marks back. True when their groups are on the list again, false when only the next scan can find them.</summary>
		public bool TakeBackMarks(IReadOnlyCollection<HashSet<string>> marks) {
			NotAMatch.Remove(marks);
			var removed = new List<RemovedResults>();
			lock (_justMarked)
				foreach (var mark in marks) {
					int i = _justMarked.FindLastIndex(m => m.Paths.SetEquals(mark));
					if (i < 0) continue;
					removed.Add(_justMarked[i].Removed);
					_justMarked.RemoveAt(i);
				}
			bool back = removed.Count > 0 && Results.Undo(removed) && removed.Count == marks.Count;
			Notify(); // other tabs show the number of marks
			return back;
		}

		// === Results on disk ===

		string ResultsFolder => CoreUtils.ResolveDatabaseFolder(_engine.Settings.CustomDatabaseFolder);

		readonly Timer _saveTimer;
		readonly object _saveSync = new(), _writeSync = new();
		bool _saveQueued, _filesChanged, _reviewChanged; // guarded by _saveSync

		public bool IsRestoring { get; private set; }
		/// <summary>Set when the results on the page come from before a restart, until the user has read the notice.</summary>
		public RestoredResults? Restored { get; private set; }

		public void DismissRestored() {
			Restored = null;
			Notify();
		}

		void OnResultsChanged(bool files) {
			lock (_saveSync) {
				_filesChanged |= files;
				_reviewChanged = true;
				// A moment later: ticking ten files is one save.
				if (!_saveQueued) {
					_saveQueued = true;
					_saveTimer.Change(1000, Timeout.Infinite);
				}
			}
			Notify();
		}

		internal void SaveResults() {
			lock (_writeSync) {
				bool files, review;
				lock (_saveSync) {
					(files, review) = (_filesChanged, _reviewChanged);
					_filesChanged = _reviewChanged = _saveQueued = false;
				}
				try {
					if (files) ResultStore.SaveResults(ResultsFolder, Results);
					if (review) ResultStore.SaveReview(ResultsFolder, Results);
				}
				catch (Exception e) {
					Logger.Instance.Warn($"The results could not be saved and would be lost at a restart: {e.Message}");
					lock (_saveSync) { // the next change tries again
						_filesChanged |= files;
						_reviewChanged |= review;
					}
				}
			}
		}

		/// <summary>Brings back the results of the last run. Files that are gone by now and groups marked in the desktop app meanwhile are left out.</summary>
		public async Task RestoreResultsAsync() {
			IsRestoring = true;
			Notify();
			try {
				await Task.Run(() => {
					if (ResultStore.Load(ResultsFolder) is not var (saved, review)) return;
					var files = saved.Groups.SelectMany(g => g.Files).ToList();
					// With this setting the results may list deleted files on purpose.
					var (missing, unreachable) = Settings.IncludeNonExistingFiles ? ([], 0)
						: ResultStore.FindMissing(files, Settings.IncludeList, File.Exists);
					var marked = NotAMatch.Covered(files);
					var groups = saved.Groups.Where(g => g.Files.Count > 0 && !marked.Contains(g.Files[0].GroupId))
						.Select(g => new ResultGroup(g.Files[0].GroupId, g.Number, g.Files.Where(f => !missing.Contains(f))))
						.Where(g => g.Files.Count > 1).ToList();
					// A scan started in the meantime will bring its own.
					if (State != ScanState.Idle || Results.Groups.Count > 0) return;
					if (groups.Count > 0)
						Restored = new RestoredResults(saved.Finished, missing.Count, unreachable);
					Results.Set(groups, saved.Finished, review.Selected, review.Hidden);
				});
			}
			catch (Exception e) {
				Logger.Instance.Warn($"The results of the last run could not be restored: {e.Message}");
			}
			finally {
				IsRestoring = false;
				Notify();
			}
		}

		/// <summary>
		/// The file operations keep the scan database up to date. With results from before a restart
		/// no scan has loaded it yet, and saving the empty one in memory would erase the user's.
		/// False when it cannot be read; then it must not be written either.
		/// </summary>
		bool LoadDatabaseIfNeeded() =>
			DatabaseEntryCount > 0 || ScanEngine.LoadDatabase(Settings.CustomDatabaseFolder).GetAwaiter().GetResult();

		// === Batch file operations (delete / move / link) ===

		/// <summary>True while a delete/move/link batch is running.</summary>
		public bool FileOpRunning { get; private set; }
		public string FileOpVerb { get; private set; } = string.Empty;
		public int FileOpCurrent { get; private set; }
		public int FileOpMax { get; private set; }

		bool TryBeginFileOp(string verb, int max) {
			if (FileOpRunning || max == 0) return false;
			FileOpRunning = true;
			FileOpVerb = verb;
			FileOpCurrent = 0;
			FileOpMax = max;
			Notify();
			return true;
		}

		void EndFileOp() {
			FileOpRunning = false;
			FileOpVerb = string.Empty;
			Notify();
		}

		/// <summary>A file whose folder is missing too is not known to be gone: its drive may not be connected right now.</summary>
		static void RequireFolder(string path) {
			if (Path.GetDirectoryName(path) is { } folder && !Directory.Exists(folder))
				throw new IOException("its folder cannot be reached right now");
		}

		// Test seams: what the operating system does with trashed files.
		internal bool RecycleInBatches = OperatingSystem.IsWindows();
		internal Func<string, bool> MoveToTrash = FileUtils.MoveToTrash;
		internal Func<string, bool> HasNoRecycleBin = FileUtils.HasNoRecycleBin;

		/// <summary>
		/// Deletes files from disk and removes them from results and the scan database. Without
		/// <paramref name="permanent"/> a file that has no trash to go to stays where it is and is
		/// returned in <see cref="FileOpResult.NotTrashed"/>. (Windows itself still deletes a file
		/// for good that is too large for the recycle bin of its drive.)
		/// </summary>
		public async Task<FileOpResult> DeleteItemsAsync(IEnumerable<DuplicateItem> items, bool permanent) {
			var list = items.ToList();
			var result = new FileOpResult();
			if (!TryBeginFileOp(permanent ? "Deleting" : "Moving to trash", list.Count))
				return result;
			var handled = new List<DuplicateItem>();
			try {
				await ChangeDatabase(() => {
					bool database = LoadDatabaseIfNeeded();
					// Windows: recycle the whole batch in one shell call — one
					// SHFileOperation per file pays the full shell round-trip each time.
					var batchRecycled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					if (!permanent && RecycleInBatches) {
						var existing = list.Select(d => d.Path).Where(p => File.Exists(p) && !HasNoRecycleBin(p)).ToList();
						if (existing.Count > 0) {
							var fs = new FileUtils.SHFILEOPSTRUCT {
								wFunc = FileUtils.FileOperationType.FO_DELETE,
								pFrom = string.Join('\0', existing) + "\0\0",
								fFlags = FileUtils.FileOperationFlags.FOF_ALLOWUNDO |
										 FileUtils.FileOperationFlags.FOF_NOCONFIRMATION |
										 FileUtils.FileOperationFlags.FOF_NOERRORUI |
										 FileUtils.FileOperationFlags.FOF_SILENT
							};
							int shResult = FileUtils.SHFileOperation(ref fs);
							if (shResult != 0)
								Logger.Instance.Warn($"SHFileOperation returned {shResult:X} for a batch of {existing.Count} file(s); checking which files were actually recycled.");
							foreach (var p in existing)
								batchRecycled.Add(p);
						}
					}

					var sw = System.Diagnostics.Stopwatch.StartNew();
					foreach (var item in list) {
						try {
							bool exists = File.Exists(item.Path);
							if (!exists) {
								RequireFolder(item.Path);
								if (batchRecycled.Contains(item.Path))
									result.FreedBytes += Math.Max(0, item.SizeLong);
								// Already gone — still remove the entry and database record.
							}
							else if (permanent) {
								File.Delete(item.Path);
								result.FreedBytes += Math.Max(0, item.SizeLong);
							}
							else if (batchRecycled.Contains(item.Path)) {
								// The batch ran but this file is still there.
								throw new IOException("the shell did not move the file to the recycle bin");
							}
							else if (RecycleInBatches || !MoveToTrash(item.Path)) {
								result.NotTrashed.Add(item);
								continue;
							}
							else
								result.FreedBytes += Math.Max(0, item.SizeLong);
							handled.Add(item);
							// Path-only entry — FileEntry(string) stats the file and throws once it's gone.
							ScanEngine.RemoveFromDatabase(new FileEntry { Path = item.Path });
							result.Done++;
						}
						catch (Exception ex) {
							result.Errors.Add($"{Path.GetFileName(item.Path)}: {ex.Message}");
							result.Failed++;
						}
						finally {
							FileOpCurrent++;
							if (sw.ElapsedMilliseconds >= 100) { sw.Restart(); Notify(); }
						}
					}
					if (result.Done > 0 && database)
						ScanEngine.SaveDatabase();
				});
			}
			finally {
				Results.Remove(handled);
				EndFileOp();
			}
			return result;
		}

		/// <summary>Moves files to a destination folder and updates the scan database paths.</summary>
		public async Task<FileOpResult> MoveItemsAsync(IEnumerable<DuplicateItem> items, string destinationFolder) {
			var list = items.ToList();
			var result = new FileOpResult();
			try { Directory.CreateDirectory(destinationFolder); }
			catch (Exception ex) {
				result.Errors.Add($"Cannot create destination folder: {ex.Message}");
				return result;
			}
			if (!TryBeginFileOp("Moving", list.Count))
				return result;
			var handled = new List<DuplicateItem>();
			try {
				await ChangeDatabase(() => {
					bool database = LoadDatabaseIfNeeded();
					var sw = System.Diagnostics.Stopwatch.StartNew();
					foreach (var item in list) {
						try {
							string dest = Path.Combine(destinationFolder, Path.GetFileName(item.Path));
							// Avoid overwriting existing files at destination
							int n = 1;
							string ext = Path.GetExtension(dest);
							string nameNoExt = Path.GetFileNameWithoutExtension(dest);
							while (File.Exists(dest))
								dest = Path.Combine(destinationFolder, $"{nameNoExt}_{n++}{ext}");
							// Looked up first: it only finds files that are there.
							ScanEngine.GetFromDatabase(item.Path, out var dbEntry);
							File.Move(item.Path, dest);
							if (dbEntry != null)
								ScanEngine.UpdateFilePathInDatabase(dest, dbEntry);
							handled.Add(item);
							result.Done++;
						}
						catch (Exception ex) {
							result.Errors.Add($"{Path.GetFileName(item.Path)}: {ex.Message}");
							result.Failed++;
						}
						finally {
							FileOpCurrent++;
							if (sw.ElapsedMilliseconds >= 100) { sw.Restart(); Notify(); }
						}
					}
					if (result.Done > 0 && database)
						ScanEngine.SaveDatabase();
				});
			}
			finally {
				Results.Remove(handled);
				EndFileOp();
			}
			return result;
		}

		/// <summary>
		/// Replaces each selected file with a hardlink or symlink to the kept file of its
		/// group (the highest-similarity unselected member that still exists on disk).
		/// </summary>
		public async Task<FileOpResult> CreateLinksAsync(IEnumerable<DuplicateItem> items, bool hardLinks) {
			var list = items.ToList();
			var result = new FileOpResult();
			if (!TryBeginFileOp(hardLinks ? "Creating hardlinks" : "Creating symlinks", list.Count))
				return result;
			var handled = new List<DuplicateItem>();
			try {
				await ChangeDatabase(() => {
					bool database = LoadDatabaseIfNeeded();
					var selected = list.ToHashSet();
					var keeperByGroup = Results.Files
						.Where(d => !selected.Contains(d))
						.GroupBy(d => d.GroupId)
						.ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.Similarity).FirstOrDefault(d => File.Exists(d.Path)));

					var sw = System.Diagnostics.Stopwatch.StartNew();
					foreach (var item in list) {
						try {
							if (!File.Exists(item.Path)) {
								RequireFolder(item.Path);
								// Already gone — still remove the entry and database record.
							}
							else {
								keeperByGroup.TryGetValue(item.GroupId, out var keeper);
								if (keeper == null)
									throw new IOException("no unselected file is left in this group to link to");
								if (LinkReplacement.ReplaceWithLink(item.Path, keeper.Path, hardLinks))
									result.FreedBytes += Math.Max(0, item.SizeLong);
							}
							handled.Add(item);
							ScanEngine.RemoveFromDatabase(new FileEntry { Path = item.Path });
							result.Done++;
						}
						catch (Exception ex) {
							result.Errors.Add($"{Path.GetFileName(item.Path)}: {ex.Message}");
							result.Failed++;
						}
						finally {
							FileOpCurrent++;
							if (sw.ElapsedMilliseconds >= 100) { sw.Restart(); Notify(); }
						}
					}
					if (result.Done > 0 && database)
						ScanEngine.SaveDatabase();
				});
			}
			finally {
				Results.Remove(handled);
				EndFileOp();
			}
			return result;
		}

		/// <summary>Removes database entries for files that no longer exist or have errors.</summary>
		public async Task<int> CleanDatabaseAsync() {
			await DatabaseGate.WaitAsync();
			try {
				if (IsBusy || _engine.IsScanRunning)
					throw new InvalidOperationException("A scan is running. Wait for it to finish first.");
				// Loading would take the default folder instead, which can hold another library.
				if (!string.IsNullOrWhiteSpace(Settings.CustomDatabaseFolder) && !Directory.Exists(Settings.CustomDatabaseFolder))
					throw new IOException("The database folder could not be found.");
				if (!await ScanEngine.LoadDatabase(Settings.CustomDatabaseFolder))
					throw new IOException("The scan database could not be read.");
				// Without a file, loading leaves in memory what came from the folder used before.
				if (!VDF.Core.Utils.DatabaseUtils.DatabaseFileExists)
					return 0;
				int before = DatabaseEntryCount;
				await _engine.CleanupDatabase();
				return before - DatabaseEntryCount;
			}
			finally {
				DatabaseGate.Release();
			}
		}

		/// <summary>Wipes all entries from the scan database.</summary>
		public async Task ClearDatabaseAsync() {
			await ChangeDatabase(() => {
				ScanEngine.LoadDatabase(Settings.CustomDatabaseFolder).GetAwaiter().GetResult();
				ScanEngine.ClearDatabase();
			});
			Restored = null;
			Results.Clear();
		}

		/// <summary>Number of file entries currently stored in the scan database.</summary>
		public int DatabaseEntryCount => VDF.Core.Utils.DatabaseUtils.Database.Count;

		/// <summary>
		/// Runs the single-pair detection diagnostic with the current settings and
		/// returns the step-by-step report. See <see cref="ScanEngine.TestFilePairAsync"/>.
		/// </summary>
		public Task<string> TestFilePairAsync(string fileA, string fileB) {
			if (IsBusy)
				return Task.FromResult("A scan is currently running. Wait for it to finish before running the file pair test.");
			return _engine.TestFilePairAsync(fileA, fileB);
		}

		void Notify() => StateChanged?.Invoke();

		public void Dispose() {
			_saveTimer.Dispose();
			SaveResults();
			_cts.Dispose();
		}
	}
}
