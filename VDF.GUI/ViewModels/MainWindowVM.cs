// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GPLv3 as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU General Public License for more details.
//     You should have received a copy of the GNU General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FFmpeg.AutoGen;
using ReactiveUI;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using Bidi = VDF.GUI.Utils.Bidi;
using VDF.GUI.Views;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM : ReactiveObject {
		public ScanEngine Scanner { get; } = new();
		object? _SelectedLogItem;
		public object? SelectedLogItem {
			get => _SelectedLogItem;
			set => this.RaiseAndSetIfChanged(ref _SelectedLogItem, value);
		}
		List<HashSet<string>> GroupBlacklist = new();
		// Serializes scan-result exports: automatic backups (after deletes, marks,
		// thumbnail retrieval) can overlap a user-triggered export, and both write the
		// same .tmp file next to the target.
		readonly SemaphoreSlim scanResultsExportGate = new(1, 1);
		public string BackupScanResultsFile =>
			Path.Combine(CoreUtils.ResolveDatabaseFolder(SettingsFile.Instance.CustomDatabaseFolder), "backup.scanresults");
		public string BlacklistedGroupsFile =>
			Path.Combine(CoreUtils.ResolveDatabaseFolder(SettingsFile.Instance.CustomDatabaseFolder), "BlacklistedGroups.json");

		// Older builds wrote BlacklistedGroups.json next to the executable; current
		// code keeps it alongside the rest of the per-user database state. Move
		// the file once if a legacy copy is present and the new location is empty.
		void MigrateLegacyBlacklistLocation() {
			try {
				string legacy = Path.Combine(CoreUtils.CurrentFolder, "BlacklistedGroups.json");
				string current = BlacklistedGroupsFile;
				var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
				if (string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(current), cmp)) return;
				if (File.Exists(legacy) && !File.Exists(current)) {
					Directory.CreateDirectory(Path.GetDirectoryName(current)!);
					File.Move(legacy, current);
					Logger.Instance.Info($"Migrated BlacklistedGroups.json from {legacy} to {current}");
				}
			}
			catch (Exception ex) {
				Logger.Instance.Warn($"Failed to migrate BlacklistedGroups.json: {ex.Message}");
			}
		}

		public AvaloniaList<DuplicateItemVM> Duplicates { get; } = new();

		TempDir? TempDirectory;

		static readonly string[] BusyMessages =
		{
			App.Lang["BusyMessages1"],
			App.Lang["BusyMessages2"],
			App.Lang["BusyMessages3"],
			App.Lang["BusyMessages4"],
			App.Lang["BusyMessages5"],
			App.Lang["BusyMessages6"],
			App.Lang["BusyMessages7"],
			App.Lang["BusyMessages8"],
			App.Lang["BusyMessages9"],
			App.Lang["BusyMessages10"],
			App.Lang["BusyMessages11"],
			App.Lang["BusyMessages12"],
			App.Lang["BusyMessages13"],
			App.Lang["BusyMessages14"],
			App.Lang["BusyMessages15"],
			App.Lang["BusyMessages16"],
			App.Lang["BusyMessages17"],
			App.Lang["BusyMessages18"],
			App.Lang["BusyMessages19"],
			App.Lang["BusyMessages20"]
		};

		void ChangeIsBusyMessage() => IsBusyOverlayText = BusyMessages[Random.Shared.Next(BusyMessages.Length)];

		readonly DispatcherTimer scheduledScanTimer = new();
		DateTime lastScheduledScanDate = DateTime.MinValue;
		bool scheduledScanInProgress;
		bool scheduleTimeInvalidNotified;

		bool _IsScanning;
		public bool IsScanning {
			get => _IsScanning;
			set {
				if (value == _IsScanning) return;
				// A pause ends with its scan, or the next one opens as paused while it runs.
				if (!value)
					IsPaused = false;
				this.RaiseAndSetIfChanged(ref _IsScanning, value);
				RaiseScannerStateChanged();
				// Back on the Setup screen (scan aborted/stopped with no results):
				// refresh folder stats — the database may have grown meanwhile.
				if (IsSetupState)
					RebuildSetupFolders();
			}
		}
		string _IsBusyOverlayText = string.Empty;
		public string IsBusyOverlayText {
			get => _IsBusyOverlayText;
			set => this.RaiseAndSetIfChanged(ref _IsBusyOverlayText, value);
		}
		bool _IsReadyToCompare;
		public bool IsReadyToCompare {
			get => _IsReadyToCompare;
			set => this.RaiseAndSetIfChanged(ref _IsReadyToCompare, value);
		}
		bool _IsGathered;
		public bool IsGathered {
			get => _IsGathered;
			set => this.RaiseAndSetIfChanged(ref _IsGathered, value);
		}
		bool _IsPaused;
		public bool IsPaused {
			get => _IsPaused;
			set => this.RaiseAndSetIfChanged(ref _IsPaused, value);
		}
		bool _ShowThumbnailRetrievalProgressBar;
		public bool ShowThumbnailRetrievalProgressBar {
			get => _ShowThumbnailRetrievalProgressBar;
			set {
				this.RaiseAndSetIfChanged(ref _ShowThumbnailRetrievalProgressBar, value);
				this.RaisePropertyChanged(nameof(IsLoadingThumbnails));
			}
		}
		int explicitThumbnailLoads;
		/// <summary>Thumbnails are on their way, after a scan or on request: placeholders pulse only then.</summary>
		public bool IsLoadingThumbnails => ShowThumbnailRetrievalProgressBar || explicitThumbnailLoads > 0;

		/// <summary>Loads thumbnails the user asked for. Call on the UI thread.</summary>
		async Task LoadThumbnailsAsync(IEnumerable<DuplicateItem> items) {
			explicitThumbnailLoads++;
			this.RaisePropertyChanged(nameof(IsLoadingThumbnails));
			try {
				await Scanner.RetrieveThumbnailsForItems(items);
			}
			finally {
				explicitThumbnailLoads--;
				this.RaisePropertyChanged(nameof(IsLoadingThumbnails));
			}
		}
		public bool ShowThumbnailRetrievalProgress => !string.IsNullOrEmpty(ThumbnailRetrievalProgressText);
		string _ThumbnailRetrievalProgressText = string.Empty;
		public string ThumbnailRetrievalProgressText {
			get => _ThumbnailRetrievalProgressText;
			set {
				this.RaiseAndSetIfChanged(ref _ThumbnailRetrievalProgressText, value);
				this.RaisePropertyChanged(nameof(ShowThumbnailRetrievalProgress));
			}
		}
		// Determinate thumbnail-loading progress (GitHub #791). The engine has always
		// reported (current, total); the old UI just rendered an indeterminate bar.
		int _ThumbnailProgressCurrent;
		public int ThumbnailProgressCurrent {
			get => _ThumbnailProgressCurrent;
			set => this.RaiseAndSetIfChanged(ref _ThumbnailProgressCurrent, value);
		}
		int _ThumbnailProgressMax;
		public int ThumbnailProgressMax {
			get => _ThumbnailProgressMax;
			set => this.RaiseAndSetIfChanged(ref _ThumbnailProgressMax, value);
		}
		string _RemainingTime = string.Empty;
		public string RemainingTime {
			get => _RemainingTime;
			set => this.RaiseAndSetIfChanged(ref _RemainingTime, value);
		}

		string _TimeElapsed = string.Empty;
		public string TimeElapsed {
			get => _TimeElapsed;
			set => this.RaiseAndSetIfChanged(ref _TimeElapsed, value);
		}
		int _ScanProgressValue;
		public int ScanProgressValue {
			get => _ScanProgressValue;
			set => this.RaiseAndSetIfChanged(ref _ScanProgressValue, value);
		}
		bool _IsBusy;
		public bool IsBusy {
			get => _IsBusy;
			set {
				this.RaiseAndSetIfChanged(ref _IsBusy, value);
				if (!value)
					BusyProgress = null;
			}
		}
		double? _BusyProgress;
		/// <summary>
		/// How far the current busy-overlay operation is, 0..1. Null (the default, and again
		/// whenever the overlay closes) keeps the bar animating for operations that cannot
		/// measure themselves; moving and copying files report their bytes (#879).
		/// </summary>
		public double? BusyProgress {
			get => _BusyProgress;
			set {
				if (value == _BusyProgress) return;
				this.RaiseAndSetIfChanged(ref _BusyProgress, value);
				this.RaisePropertyChanged(nameof(BusyProgressIsIndeterminate));
				this.RaisePropertyChanged(nameof(BusyProgressPercent));
			}
		}
		public bool BusyProgressIsIndeterminate => BusyProgress == null;
		public double BusyProgressPercent => Math.Round((BusyProgress ?? 0) * 100, 1);
		bool _IsBusyCancelable;
		/// <summary>Shows the busy overlay's Cancel button while a cancelable operation runs.</summary>
		public bool IsBusyCancelable {
			get => _IsBusyCancelable;
			set => this.RaiseAndSetIfChanged(ref _IsBusyCancelable, value);
		}
		CancellationTokenSource? busyCancellation;
		/// <summary>
		/// Registers a cancel source for the current busy-overlay operation and shows the
		/// overlay's Cancel button. Pair with <see cref="EndCancelableBusyOperation"/> in a
		/// finally block. Everything runs on the UI thread (ReactiveCommand + await
		/// continuations), so begin/cancel/end cannot race.
		/// </summary>
		internal CancellationToken BeginCancelableBusyOperation() {
			busyCancellation = new CancellationTokenSource();
			IsBusyCancelable = true;
			return busyCancellation.Token;
		}
		internal void EndCancelableBusyOperation() {
			IsBusyCancelable = false;
			CancellationTokenSource? cts = busyCancellation;
			busyCancellation = null;
			cts?.Dispose();
		}
		public ReactiveCommand<Unit, Unit> CancelBusyCommand => ReactiveCommand.Create(() => {
			busyCancellation?.Cancel();
		});
		int _ScanProgressMaxValue = 100;
		public int ScanProgressMaxValue {
			get => _ScanProgressMaxValue;
			set => this.RaiseAndSetIfChanged(ref _ScanProgressMaxValue, value);
		}
		/// <summary>Per-drive rows of the Scanning state (mockup .drives); rows exist only while the analysis phase reports drive data.</summary>
		public ScanDrivesPresenter ScanDrives { get; } = new(() => App.Lang["Scan.FilesPerSec"]);
		bool _HasScanTotal;
		/// <summary>False while the number of files is still being found out, when there is no time left to show.</summary>
		public bool HasScanTotal {
			get => _HasScanTotal;
			set => this.RaiseAndSetIfChanged(ref _HasScanTotal, value);
		}
		string _ScanProgressCount = string.Empty;
		public string ScanProgressCount {
			get => _ScanProgressCount;
			set => this.RaiseAndSetIfChanged(ref _ScanProgressCount, value);
		}
		int _TotalDuplicates;
		public int TotalDuplicates {
			get => _TotalDuplicates;
			set => this.RaiseAndSetIfChanged(ref _TotalDuplicates, value);
		}
		int _TotalDuplicateGroups;
		public int TotalDuplicateGroups {
			get => _TotalDuplicateGroups;
			set => this.RaiseAndSetIfChanged(ref _TotalDuplicateGroups, value);
		}
		string _TotalDuplicatesSize = string.Empty;
		public string TotalDuplicatesSize {
			get => _TotalDuplicatesSize;
			set => this.RaiseAndSetIfChanged(ref _TotalDuplicatesSize, value);
		}
		string _PotentialSavings = string.Empty;
		/// <summary>Space freed if only the largest file of every group were kept.</summary>
		public string PotentialSavings {
			get => _PotentialSavings;
			set => this.RaiseAndSetIfChanged(ref _PotentialSavings, value);
		}
		long _TotalSizeRemovedInternal;
		long TotalSizeRemovedInternal {
			get => _TotalSizeRemovedInternal;
			set {
				_TotalSizeRemovedInternal = value;
				this.RaisePropertyChanged(nameof(TotalSizeRemoved));
			}
		}
		int _DuplicatesCheckedCounter;
		public int DuplicatesCheckedCounter {
			get => _DuplicatesCheckedCounter;
			set {
				this.RaiseAndSetIfChanged(ref _DuplicatesCheckedCounter, value);
				this.RaisePropertyChanged(nameof(CheckedSummaryText));
			}
		}

		/// <summary>Action-bar label "N checked from M groups" (group count asked for in the #849 thread).</summary>
		public string CheckedSummaryText => FormatCheckedSummary(DuplicatesCheckedCounter, checkedCountByGroup.Count,
			App.Lang["Results.Action.CheckedSummary"], App.Lang["Results.Action.CheckedSummarySingleGroup"]);

		internal static string FormatCheckedSummary(int checkedCount, int groupCount, string pluralFormat, string singleGroupFormat) =>
			string.Format(groupCount == 1 ? singleGroupFormat : pluralFormat, checkedCount, groupCount);
		long _DuplicatesCheckedSizeInternal;
		long DuplicatesCheckedSizeInternal {
			get => _DuplicatesCheckedSizeInternal;
			set {
				_DuplicatesCheckedSizeInternal = value;
				this.RaisePropertyChanged(nameof(DuplicatesCheckedSize));
			}
		}
		public string DuplicatesCheckedSize => Bidi.Isolate(DuplicatesCheckedSizeInternal.BytesToString());
		// SizeLong is -1 when the file no longer exists on disk; don't let those
		// items distort the checked-size total.
		static long CheckedSizeOf(DuplicateItemVM item) => Math.Max(0, item.ItemInfo.SizeLong);

		// ---- Selection undo (Ctrl+Z) ----
		// Each step holds the items whose Checked state changed in one gesture and
		// the value to restore. Bulk selection commands group their changes via
		// BeginSelectionUndoBatch(); ungrouped changes (single checkbox clicks)
		// become one step each.
		const int MaxSelectionUndoSteps = 200;
		readonly List<List<(DuplicateItemVM Item, bool OldChecked)>> selectionUndoStack = new();
		List<(DuplicateItemVM Item, bool OldChecked)>? activeSelectionUndoBatch;
		bool suppressSelectionUndoRecording;

		internal IDisposable BeginSelectionUndoBatch() {
			// Nested scopes (e.g. a preset auto-applied from another command) fold
			// into the outer step so one Ctrl+Z reverts the whole gesture.
			if (activeSelectionUndoBatch != null)
				return System.Reactive.Disposables.Disposable.Empty;
			var batch = activeSelectionUndoBatch = new();
			return System.Reactive.Disposables.Disposable.Create(() => {
				activeSelectionUndoBatch = null;
				if (batch.Count > 0)
					PushSelectionUndoStep(batch);
			});
		}

		void RecordCheckedChangeForUndo(DuplicateItemVM item) {
			if (suppressSelectionUndoRecording) return;
			var entry = (item, !item.Checked); // PropertyChanged fires after the change
			if (activeSelectionUndoBatch != null) {
				activeSelectionUndoBatch.Add(entry);
				return;
			}
			PushSelectionUndoStep(new() { entry });
		}

		void PushSelectionUndoStep(List<(DuplicateItemVM Item, bool OldChecked)> step) {
			selectionUndoStack.Add(step);
			if (selectionUndoStack.Count > MaxSelectionUndoSteps)
				selectionUndoStack.RemoveAt(0);
		}

		public ReactiveCommand<Unit, Unit> UndoSelectionCommand => ReactiveCommand.Create(() => {
			if (selectionUndoStack.Count == 0) return;
			var step = selectionUndoStack[^1];
			selectionUndoStack.RemoveAt(selectionUndoStack.Count - 1);
			suppressSelectionUndoRecording = true;
			try {
				// Restore in reverse so items touched twice in one step end up
				// at their original state.
				for (int i = step.Count - 1; i >= 0; i--)
					step[i].Item.Checked = step[i].OldChecked;
			}
			finally {
				suppressSelectionUndoRecording = false;
			}
		});

		// Live count of checked items per group, maintained alongside the checked
		// counters. The "groups with checked items" filter and sort previously
		// rescanned the whole duplicates list per row, which is quadratic on
		// large result sets.
		readonly Dictionary<Guid, int> checkedCountByGroup = new();
		internal bool GroupHasCheckedItems(Guid groupId) => checkedCountByGroup.ContainsKey(groupId);
		void AdjustCheckedGroupIndex(DuplicateItemVM item, int delta) {
			Guid groupId = item.ItemInfo.GroupId;
			checkedCountByGroup.TryGetValue(groupId, out int count);
			count += delta;
			if (count <= 0)
				checkedCountByGroup.Remove(groupId);
			else
				checkedCountByGroup[groupId] = count;
			this.RaisePropertyChanged(nameof(CheckedSummaryText));
		}
		public bool IsMultiOpenSupported => !string.IsNullOrEmpty(SettingsFile.Instance.CustomCommands.OpenMultiple);
		public bool IsMultiOpenInFolderSupported => !string.IsNullOrEmpty(SettingsFile.Instance.CustomCommands.OpenMultipleInFolder);

		public bool IsWindows => CoreUtils.IsWindows;

		public string TotalSizeRemoved => Bidi.Isolate(TotalSizeRemovedInternal.BytesToString());
#if DEBUG
		public static bool IsDebug => true;
#else
		public static bool IsDebug => false;
#endif

		// ILLink flags every WhenAnyValue call (IL2026): it reflects over the member
		// chain in the expression. All chains here target view-model properties that
		// are also statically referenced (compiled bindings and code), so they are
		// preserved and the warning is a false positive — suppressed per call site.
		internal const string WhenAnyValueTrimJustification =
			"WhenAnyValue reflects over view-model properties that are also statically referenced (compiled bindings and code), so they are preserved.";

		[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueTrimJustification)]
		public MainWindowVM() {
			MigrateLegacyBlacklistLocation();
			GroupBlacklist = BlacklistStore.Load(BlacklistedGroupsFile, msg => Logger.Instance.Info(msg));
			_FileType = TypeFilters[0];
			Scanner.ScanAborted += Scanner_ScanAborted;
			Scanner.ScanDone += Scanner_ScanDone;
			Scanner.Progress += Scanner_Progress;
			Scanner.ThumbnailProgress += Scanner_ThumbnailProgress;
			Scanner.ThumbnailsRetrieved += Scanner_ThumbnailsRetrieved;
			Scanner.DatabaseCleaned += Scanner_DatabaseCleaned;
			Scanner.FilesEnumerated += Scanner_FilesEnumerated;
			using (var assetStream = AssetLoader.Open(new Uri("avares://VDF.GUI/Assets/icon.png")))
			using (var assetMs = new MemoryStream()) {
				assetStream.CopyTo(assetMs);
				Scanner.NoThumbnailImage = assetMs.ToArray();
			}

			try {
				TempDirectory = TempExtractionManager.Register(new("VDF-"));
				// Invalidate thumbnail cache if the configured width has changed
				Utils.ThumbCacheHelpers.InvalidateIfWidthChanged(TempDirectory.Path, SettingsFile.Instance.ThumbnailMaxWidth);
				Utils.ThumbCacheHelpers.Provider = Utils.ThumbPack.Open(TempDirectory.Path);
			}
			catch { Utils.ThumbCacheHelpers.Provider = null; }

			try {
				// Outside of a Mac app, a log in the user's folder may be the Web UI's or the CLI's.
				File.Delete(CoreUtils.MacApp != null ? Logger.LogFilePath : Path.Combine(CoreUtils.CurrentFolder, "log.txt"));
			}
			catch { }
			Logger.Instance.LogEntryAdded += Instance_LogEntryAdded;

			Duplicates.CollectionChanged += Duplicates_CollectionChanged;
			InitAnnouncements();
			InitReviewAutosave();

			scheduledScanTimer.Interval = TimeSpan.FromMinutes(1);
			scheduledScanTimer.Tick += (_, __) => CheckScheduledScan();
			scheduledScanTimer.Start();
			CheckScheduledScan();

			// Skip the initial (empty) value: it rebuilt the list half a second after start,
			// replacing results restored from the backup under the user's keyboard focus.
			this.WhenAnyValue(vm => vm.FilterByPath)
					.Skip(1)
					.Throttle(TimeSpan.FromMilliseconds(500), RxSchedulers.MainThreadScheduler)
						.Subscribe(_ => { RebuildSearchPathIndex(); RefreshResultsView(); });

			PropertyChanged += (_, e) => {
				if (e.PropertyName is nameof(IsScanning) or nameof(IsPaused) or nameof(IsLoadingThumbnails))
					UpdateSleepPrevention();
			};

			SettingsFile.Instance.PropertyChanged += (_, e) => {
				if (e.PropertyName == nameof(SettingsFile.EnablePartialClipDetection))
					this.RaisePropertyChanged(nameof(ResultsShowClipOffsetColumn));
				if (e.PropertyName == nameof(SettingsFile.ResultsShowDateModified))
					RebuildResultsList();
				if (e.PropertyName == nameof(SettingsFile.PreventSleepWhileScanning))
					UpdateSleepPrevention();
				// Editing any profile-managed knob re-derives the Setup screen's selection
				// (switches the card to Custom when values no longer match a bundle).
				if (e.PropertyName is nameof(SettingsFile.Percent)
					or nameof(SettingsFile.CompareHorizontallyFlipped)
					or nameof(SettingsFile.IgnoreBlackPixels)
					or nameof(SettingsFile.IgnoreWhitePixels)
					or nameof(SettingsFile.EnablePartialClipDetection)
					or nameof(SettingsFile.UseAiMatching)
					or nameof(SettingsFile.EnableAiPartialDetection))
					RefreshScanProfileSelection();
			};

			SettingsFile.Instance.Includes.CollectionChanged += (_, __) => RebuildSetupFolders();
			SettingsFile.Instance.Blacklists.CollectionChanged += (_, __) => RebuildSetupFolders();
			RefreshScanProfileSelection();
			RebuildSetupFolders();
		}

		void Duplicates_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) {
			if (e.OldItems != null) {
				foreach (INotifyPropertyChanged item in e.OldItems) {
					item.PropertyChanged -= DuplicateItemVM_PropertyChanged;
					if (((DuplicateItemVM)item).Checked) {
						DuplicatesCheckedCounter--;
						DuplicatesCheckedSizeInternal -= CheckedSizeOf((DuplicateItemVM)item);
						AdjustCheckedGroupIndex((DuplicateItemVM)item, -1);
					}
				}
			}
			if (e.NewItems != null) {
				foreach (INotifyPropertyChanged item in e.NewItems) {
					item.PropertyChanged += DuplicateItemVM_PropertyChanged;
					// Items can arrive already checked (restored backups); count them
					// so the counters and the per-group index stay accurate.
					if (((DuplicateItemVM)item).Checked) {
						DuplicatesCheckedCounter++;
						DuplicatesCheckedSizeInternal += CheckedSizeOf((DuplicateItemVM)item);
						AdjustCheckedGroupIndex((DuplicateItemVM)item, +1);
					}
				}
			}
			if (e.Action == NotifyCollectionChangedAction.Reset) {
				DuplicatesCheckedCounter = 0;
				DuplicatesCheckedSizeInternal = 0;
				checkedCountByGroup.Clear();
				selectionUndoStack.Clear();
			}
			reviewAutosave.MarkChanged();
			RaiseScannerStateChanged();
		}

		/// <summary>
		/// Appends items without the per-add bookkeeping cascade: adding six-digit result
		/// counts one at a time fired CollectionChanged plus a scanner-state raise (four
		/// property changes into live bindings) for every single item (#864). This detaches
		/// the handler, replays its per-item work inline with the counter updates batched,
		/// and raises the state change once at the end.
		/// </summary>
		internal void AddDuplicatesInBulk(IEnumerable<DuplicateItemVM> items) {
			Duplicates.CollectionChanged -= Duplicates_CollectionChanged;
			int addedChecked = 0;
			long addedCheckedSize = 0;
			try {
				foreach (var item in items) {
					item.PropertyChanged += DuplicateItemVM_PropertyChanged;
					Duplicates.Add(item);
					// Items can arrive already checked (restored backups); count them
					// so the counters and the per-group index stay accurate.
					if (item.Checked) {
						addedChecked++;
						addedCheckedSize += CheckedSizeOf(item);
						checkedCountByGroup.TryGetValue(item.ItemInfo.GroupId, out int count);
						checkedCountByGroup[item.ItemInfo.GroupId] = count + 1;
					}
				}
			}
			finally {
				Duplicates.CollectionChanged += Duplicates_CollectionChanged;
			}
			if (addedChecked > 0) {
				DuplicatesCheckedCounter += addedChecked;
				DuplicatesCheckedSizeInternal += addedCheckedSize;
			}
			reviewAutosave.MarkChanged();
			RaiseScannerStateChanged();
		}

		void DuplicateItemVM_PropertyChanged(object? sender, PropertyChangedEventArgs e) {
			if (e.PropertyName != nameof(DuplicateItemVM.Checked) || sender == null) return;
			reviewAutosave.MarkChanged();
			RecordCheckedChangeForUndo((DuplicateItemVM)sender);
			if (((DuplicateItemVM)sender).Checked) {
				DuplicatesCheckedCounter++;
				DuplicatesCheckedSizeInternal += CheckedSizeOf((DuplicateItemVM)sender);
				AdjustCheckedGroupIndex((DuplicateItemVM)sender, +1);
			}
			else {
				DuplicatesCheckedCounter--;
				DuplicatesCheckedSizeInternal -= CheckedSizeOf((DuplicateItemVM)sender);
				AdjustCheckedGroupIndex((DuplicateItemVM)sender, -1);
			}
		}

		public async void Thumbnails_ValueChanged(object? sender, NumericUpDownValueChangedEventArgs e) {
			var (isReadyToCompare, showWarning) = EvaluateThumbnailCountChange(
				IsGathered, Scanner.Settings.ThumbnailCount, e.NewValue, ApplicationHelpers.MainWindowDataContext.IsReadyToCompare);
			// The flag must flip BEFORE the dialog await: it used to be reset only after
			// the box was dismissed, so every further arrow click made in the meantime
			// still saw wasReady == true and stacked another box on top (2026-07-17
			// report - clicking the stepper kept spawning boxes until one OK was hit).
			ApplicationHelpers.MainWindowDataContext.IsReadyToCompare = isReadyToCompare;
			if (showWarning)
				await MessageBoxService.Show(App.Lang["Message.ThumbnailCountFullScan"]);
		}

		/// <summary>
		/// Thumbnail-count change vs. quick-rescan readiness: changing the count away
		/// from what the last scan used forces a full scan (warn once); changing it back
		/// restores quick-rescan readiness silently. Callers must apply the flag before
		/// showing the warning dialog.
		/// </summary>
		internal static (bool IsReadyToCompare, bool ShowWarning) EvaluateThumbnailCountChange(
				bool isGathered, int engineThumbnailCount, decimal? newValue, bool wasReadyToCompare) {
			bool ready = isGathered && engineThumbnailCount == newValue;
			return (ready, !ready && wasReadyToCompare);
		}

		void Scanner_ThumbnailProgress(int arg1, int arg2) => Dispatcher.UIThread.Post(() => {
			ThumbnailRetrievalProgressText = $"Retrieving thumbnails for preview: {arg1}/{arg2}";
			ThumbnailProgressCurrent = arg1;
			ThumbnailProgressMax = arg2;
		});

		void Scanner_ThumbnailsRetrieved(object? sender, EventArgs e) {
			//Reset properties
			RemainingTime = new TimeSpan().Format();
			ScanProgressValue = 0;
			ScanProgressMaxValue = 100;
			ThumbnailRetrievalProgressText = string.Empty;
			ThumbnailProgressCurrent = 0;
			ThumbnailProgressMax = 0;
			ShowThumbnailRetrievalProgressBar = false;
			reviewAutosave.MarkChanged(); // the rows now refer to their previews
#pragma warning disable CS4014
			if (SettingsFile.Instance.BackupAfterListChanged)
				ExportScanResults(BackupScanResultsFile);
#pragma warning restore CS4014
		}

		void Scanner_FilesEnumerated(object? sender, EventArgs e) => ChangeIsBusyMessage();

		async void Scanner_DatabaseCleaned(object? sender, EventArgs e) {
			IsBusy = false;
			await MessageBoxService.Show(App.Lang["Message.DatabaseCleaned"]);
		}

		/// <summary>
		/// Asks whether to keep the results, and returns false when the user would rather not
		/// close. The backup on disk goes only once the answer is known: it used to be deleted
		/// before the question, so Cancel, or Windows ending VDF while it was open, lost it.
		/// </summary>
		public async Task<bool> SaveScanResults() {
			closing = true; // a timed save must not bring back a backup that is deleted here
			try {
				MessageBoxButtons? answer = MessageBoxButtons.No;
				if (Duplicates.Count == 0 || !SettingsFile.Instance.AskToSaveResultsOnExit)
					try { Utils.ThumbCacheHelpers.Provider?.FlushIndex(); } catch { }
				else
					answer = await MessageBoxService.Show(App.Lang["Message.SaveResultsPrompt"],
						MessageBoxButtons.Yes | MessageBoxButtons.No | MessageBoxButtons.Cancel);

				if (answer == MessageBoxButtons.Yes)
					await ExportScanResults(BackupScanResultsFile);
				else if (answer == MessageBoxButtons.No) {
					await scanResultsExportGate.WaitAsync(); // a save already running would write it again
					try { DeleteResultBackups(); }
					finally { scanResultsExportGate.Release(); }
				}
				else {
					closing = false;
					return false;
				}
				return true;
			}
			catch {
				closing = false;
				throw;
			}
		}

		public Task RestoreBackupScanResults() =>
			File.Exists(BackupScanResultsFile) || File.Exists(ReviewProgressFile)
				? ImportScanResultsIncludingThumbnails(BackupScanResultsFile)
				: Task.CompletedTask;

		/// <summary>
		/// Tells the user when startup had to fall back to default settings because the
		/// settings file was unreadable (#830). Logged again here because the constructor
		/// deletes log.txt after the settings were loaded.
		/// </summary>
		public async void NotifyStartupSettingsError() {
			if (SettingsFile.StartupLoadError is not { } error) return;
			Logger.Instance.Error(error);
			// Startup fires before the window is shown; a dialog with a non-visible owner throws.
			while (ApplicationHelpers.MainWindow?.IsVisible != true)
				await Task.Delay(200);
			await MessageBoxService.Show(string.Format(App.Lang["Message.SettingsLoadFailed"], error));
		}

		/// <summary>
		/// Tells what became of the data that was in the Mac app, and warns of a database folder that
		/// is still in one. Logged here because the constructor deletes log.txt.
		/// </summary>
		public async void NotifyMacAppData() {
			var messages = new List<string>(MacAppDataCopy.Messages);
			if (OperatingSystem.IsMacOS() && MacAppData.IsInsideApp(SettingsFile.Instance.CustomDatabaseFolder))
				messages.Add(string.Format(App.Lang["MacData.CustomFolderInApp"], Bidi.Isolate(SettingsFile.Instance.CustomDatabaseFolder)));
			if (MacAppDataCopy.LogText is { } text)
				Logger.Instance.Info(text);
			while (messages.Count > 0 && ApplicationHelpers.MainWindow?.IsVisible != true)
				await Task.Delay(200);
			foreach (string message in messages) {
				Logger.Instance.Warn(message);
				await MessageBoxService.Show(message);
			}
		}

		public async void LoadDatabase() {
			IsBusy = true;
			IsBusyOverlayText = "Loading database...";
			// Pass the configured folder — the parameterless overload loads the DEFAULT
			// location, which is the wrong database when a custom folder is set.
			bool success = await ScanEngine.LoadDatabase(SettingsFile.Instance.CustomDatabaseFolder);
			IsBusy = false;
			if (!success) {
				await MessageBoxService.Show(App.Lang["Message.LoadDatabaseFailed"]);
				Environment.Exit(-1);
			}
			// The Setup screen's DB-known counts were computed against an empty database.
			RebuildSetupFolders();
		}

		void CheckScheduledScan() {
			if (!SettingsFile.Instance.EnableScheduledScan || IsScanning || scheduledScanInProgress)
				return;
			if (!TryParseScheduledTime(SettingsFile.Instance.ScheduledScanTime, out var scheduledTime)) {
				if (!scheduleTimeInvalidNotified) {
					Logger.Instance.Warn(App.Lang["Log.InvalidScheduledScanTime"]);
					scheduleTimeInvalidNotified = true;
				}
				return;
			}
			scheduleTimeInvalidNotified = false;
			var now = DateTime.Now;
			if (lastScheduledScanDate.Date == now.Date)
				return;
			if (now.TimeOfDay < scheduledTime)
				return;
			TryStartScheduledScan();
		}

		static bool TryParseScheduledTime(string value, out TimeSpan time) {
			time = default;
			if (string.IsNullOrWhiteSpace(value)) return false;
			if (TimeSpan.TryParse(value, out time))
				return true;
			return TimeSpan.TryParseExact(value, "hh\\:mm", null, out time);
		}

		void TryStartScheduledScan() {
			if (IsScanning || IsBusy) return;
			if (!string.IsNullOrEmpty(SettingsFile.Instance.CustomDatabaseFolder) && !Directory.Exists(SettingsFile.Instance.CustomDatabaseFolder)) {
				Logger.Instance.Warn(App.Lang["Log.ScheduledScanSkippedMissingDatabaseFolder"]);
				return;
			}
			if (Duplicates.Count > 0) {
				Logger.Instance.Warn(App.Lang["Log.ScheduledScanSkippedWithResults"]);
				return;
			}
			if ((SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.NativeFFmpegExists) ||
				(!SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.FFmpegExists)) {
				Logger.Instance.Warn(App.Lang["Log.ScheduledScanSkippedMissingFfmpeg"]);
				return;
			}
			if (!ScanEngine.FFprobeExists) {
				Logger.Instance.Warn(App.Lang["Log.ScheduledScanSkippedMissingFfprobe"]);
				return;
			}
			if (SettingsFile.Instance.Includes.Count == 0) {
				Logger.Instance.Warn(App.Lang["Log.ScheduledScanSkippedNoFolders"]);
				return;
			}
			scheduledScanInProgress = true;
			lastScheduledScanDate = DateTime.Now.Date;
			Dispatcher.UIThread.Post(() => StartScanCommand.Execute("FullScan").Subscribe());
		}

		void Scanner_Progress(object? sender, ScanProgressSnapshot e) =>
			Dispatcher.UIThread.InvokeAsync(() => {
				// Stage/file properties for the Scanning state's center panel.
				ScanStageText = string.IsNullOrEmpty(e.CurrentStage)
					? string.Empty
					: e.StageMax > 0 ? $"{e.CurrentStage} {e.StageCurrent}/{e.StageMax}" : e.CurrentStage;
				ScanCurrentFile = e.CurrentFile;
				RemainingTime = e.Remaining.Format();
				// While the file list is built nobody knows the total: the files found so far count up.
				HasScanTotal = e.MaxPosition > 0;
				ScanProgressValue = HasScanTotal ? e.CurrentPosition : 0;
				ScanProgressCount = HasScanTotal ? $"{e.CurrentPosition:N0} / {e.MaxPosition:N0}" : $"{e.CurrentPosition:N0}";
				TimeElapsed = e.Elapsed.Format();
				ScanProgressMaxValue = Math.Max(1, e.MaxPosition);
				ScanDrives.Update(e.Drives, DateTime.UtcNow);
				AnnounceScanProgress(e, DateTime.UtcNow);
			});

		void Scanner_ScanAborted(object? sender, EventArgs e) =>
			Dispatcher.UIThread.InvokeAsync(() => {
				IsScanning = false;
				IsBusy = false;
				IsReadyToCompare = false;
				IsGathered = false;
				scheduledScanInProgress = false;
				ScanDrives.Clear();
			});

		void Scanner_ScanDone(object? sender, EventArgs e) =>
			Dispatcher.UIThread.InvokeAsync(() => {
				IsScanning = false;
				IsBusy = false;
				IsReadyToCompare = true;
				IsGathered = true;
				RemainingTime = TimeSpan.Zero.Format();
				ScanProgressValue = 0;
				ScanDrives.Clear();
				var completedScheduledScan = scheduledScanInProgress;
				scheduledScanInProgress = false;

				var blacklistedGids = ComputeBlacklistedGroupIds(
					Scanner.Duplicates.Select(d => (d.GroupId, d.Path)));
				if (blacklistedGids.Count > 0)
					Scanner.Duplicates.RemoveWhere(d => blacklistedGids.Contains(d.GroupId));

				AddDuplicatesInBulk(Scanner.Duplicates.Select(item => new DuplicateItemVM(item)));

				// A completed scan that matched nothing drops back to the Setup screen; flag
				// it so the screen shows a "no duplicates found" notice instead of looking
				// identical to the never-scanned state.
				ShowNoDuplicatesNotice = SetupNotice.ShowAfterScanDone(Duplicates.Count);

				if (SettingsFile.Instance.GeneratePreviewThumbnails) {
					ShowThumbnailRetrievalProgressBar = true;
					ThumbnailRetrievalProgressText = "Starting to retrieve thumbnails for preview";
					Scanner.RetrieveThumbnails();
				}

				BuildActiveResultsView();
				RebuildSearchPathIndex();
				RefreshGroupStats();

				if (SettingsFile.Instance.AutoApplySelectionPresetEnabled &&
					!string.IsNullOrEmpty(SettingsFile.Instance.AutoApplySelectionPreset)) {
					var preset = SettingsFile.Instance.CustomSelectionPresets
						.FirstOrDefault(p => p.Name == SettingsFile.Instance.AutoApplySelectionPreset);
					if (preset != null) {
						RunCustomSelection(preset.Data);
						Logger.Instance.Info(string.Format(App.Lang["Log.AutoAppliedPreset"], preset.Name));
					}
					else {
						Logger.Instance.Warn(string.Format(App.Lang["Log.AutoApplyPresetMissing"], SettingsFile.Instance.AutoApplySelectionPreset));
					}
				}

				if (SettingsFile.Instance.RememberDeletedContent && SettingsFile.Instance.AutoCheckDeletedContentMatches)
					AutoCheckTombstoneMatches();

				AnnounceScanDone();

				if (completedScheduledScan && SettingsFile.Instance.NotifyOnScheduledScanComplete) {
					_ = MessageBoxService.Show(App.Lang["Message.ScheduledScanCompleted"]);
				}

				if (SettingsFile.Instance.NotifyOnScanComplete) {
					VDF.GUI.Utils.DesktopNotificationHelper.Notify(
						App.Lang["Notification.ScanComplete.Title"],
						string.Format(App.Lang["Notification.ScanComplete.Message"], TotalDuplicateGroups));
				}
			});

		// Groups that contain a tombstone (a fingerprint of content the user already deleted) mean
		// any LIVE member is a re-download of rejected content — pre-check it for deletion so the
		// user only has to review and confirm. Offline members (unplugged drive) are shown but
		// never targeted, and actual deletion always still requires the delete button.
		void AutoCheckTombstoneMatches() {
			var tombstoneGroups = Duplicates
				.Where(d => d.IsTombstone)
				.Select(d => d.ItemInfo.GroupId)
				.ToHashSet();
			if (tombstoneGroups.Count == 0)
				return;
			int autoChecked = 0;
			foreach (var d in Duplicates)
				if (!d.IsTombstone && !d.IsOffline &&
					tombstoneGroups.Contains(d.ItemInfo.GroupId) &&
					File.Exists(d.ItemInfo.Path)) {
					d.Checked = true;
					autoChecked++;
				}
			if (autoChecked > 0)
				Logger.Instance.Info($"Auto-checked {autoChecked} re-download(s) matching previously deleted content.");
		}

		void RefreshGroupStats() {
			TotalDuplicates = Duplicates.Count;
			int groupCount = 0;
			long totalSize = 0;
			long savings = 0;
			foreach (var group in Duplicates.GroupBy(x => x.ItemInfo.GroupId)) {
				groupCount++;
				long groupTotal = 0;
				long largest = 0;
				foreach (var item in group) {
					long size = Math.Max(0, item.ItemInfo.SizeLong);
					groupTotal += size;
					if (size > largest) largest = size;
				}
				totalSize += groupTotal;
				savings += groupTotal - largest;
			}
			TotalDuplicatesSize = Bidi.Isolate(totalSize.BytesToString());
			TotalDuplicateGroups = groupCount;
			PotentialSavings = Bidi.Isolate(savings.BytesToString());
		}

		DuplicateItemVM? GetSelectedDuplicateItem() =>
			NewResultsSelectionProvider?.Invoke().FirstOrDefault();

		List<DuplicateItemVM> GetSelectedDuplicates() =>
			NewResultsSelectionProvider?.Invoke() ?? new();

		public static ReactiveCommand<Unit, Unit> AboutCommand => ReactiveCommand.CreateFromTask(async () => {
			if (ApplicationHelpers.MainWindow == null)
				return;
			await new AboutWindow().ShowDialog(ApplicationHelpers.MainWindow);
		});

		public static ReactiveCommand<Unit, Unit> OpenOwnFolderCommand => ReactiveCommand.Create(() => {
			Process.Start(new ProcessStartInfo {
				FileName = CoreUtils.CurrentFolder,
				UseShellExecute = true,
			})?.Dispose();
		});

		public ReactiveCommand<Unit, Unit> CleanDatabaseCommand => ReactiveCommand.CreateFromTask(async () => {
			IsBusy = true;
			IsBusyOverlayText = App.Lang["Busy.CleaningDatabase"];
			SyncCoreSettings();
			await Scanner.CleanupDatabase(new Progress<(int Checked, int Total)>(p =>
				IsBusyOverlayText = p.Checked < p.Total
					? string.Format(App.Lang["Busy.CheckingFilesExist"], p.Checked, p.Total)
					: App.Lang["Busy.CleaningDatabase"]));
		});

		// Removes "ghost" entries: file gone from a MOUNTED drive + no comparable fingerprint data
		// (tombstones — missing files WITH fingerprints — are untouched; offline drives too).
		// Count-first so the confirm dialog shows exactly what would be removed.
		public ReactiveCommand<Unit, Unit> PruneGhostEntriesCommand => ReactiveCommand.CreateFromTask(async () => {
			int count = await Task.Run(ScanEngine.CountGhostEntries);
			if (count == 0) {
				await MessageBoxService.Show(App.Lang["Message.NoGhostEntries"]);
				return;
			}
			MessageBoxButtons? dlgResult = await MessageBoxService.Show(
				string.Format(App.Lang["Message.PruneGhostEntriesConfirm"], count),
				MessageBoxButtons.Yes | MessageBoxButtons.No);
			if (dlgResult != MessageBoxButtons.Yes) return;
			int removed = await Task.Run(ScanEngine.PruneGhostEntries);
			await MessageBoxService.Show(string.Format(App.Lang["Message.PruneGhostEntriesDone"], removed));
		});

		public ReactiveCommand<Unit, Unit> ClearDatabaseCommand => ReactiveCommand.CreateFromTask(async () => {
			MessageBoxButtons? dlgResult = await MessageBoxService.Show(
				App.Lang["Message.ClearDatabaseWarning"],
				MessageBoxButtons.Yes | MessageBoxButtons.No);
			if (dlgResult != MessageBoxButtons.Yes) return;
			ScanEngine.ClearDatabase();
			await MessageBoxService.Show(App.Lang["Message.Done"]);
		});

		public static ReactiveCommand<Unit, Unit> EditDataBaseCommand => ReactiveCommand.CreateFromTask(async () => {
			DatabaseViewer dlg = new();
			bool res = await dlg.ShowDialog<bool>(ApplicationHelpers.MainWindow);
		});
		public static ReactiveCommand<Unit, Unit> ImportDataBaseFromJsonCommand => ReactiveCommand.CreateFromTask(async () => {
			var result = await Utils.PickerDialogUtils.OpenFilePicker(new FilePickerOpenOptions() {
				SuggestedStartLocation = await ApplicationHelpers.MainWindow.StorageProvider.TryGetFolderFromPathAsync(CoreUtils.CurrentFolder),
				FileTypeFilter = [new FilePickerFileType("Json File") { Patterns = ["*.json"] }]
			});
			if (string.IsNullOrEmpty(result)) return;

			bool success = ScanEngine.ImportDataBaseFromJson(result, new JsonSerializerOptions {
				IncludeFields = true,
			});
			if (!success)
				await MessageBoxService.Show(App.Lang["Message.ImportDatabaseFailed"]);
			else
				ScanEngine.SaveDatabase();
		});

		public static ReactiveCommand<Unit, Unit> ExportDataBaseToJsonCommand => ReactiveCommand.Create(() => {
			ExportDbToJson(new JsonSerializerOptions {
				IncludeFields = true,
			});
		});

		public static ReactiveCommand<Unit, Unit> ExportDataBaseToJsonPrettyCommand => ReactiveCommand.Create(() => {
			ExportDbToJson(new JsonSerializerOptions {
				IncludeFields = true,
				WriteIndented = true,
			});
		});

		async static void ExportDbToJson(JsonSerializerOptions options) {
			var result = await Utils.PickerDialogUtils.SaveFilePicker(new FilePickerSaveOptions() {
				DefaultExtension = ".json",
				FileTypeChoices = [new FilePickerFileType("Json Files") { Patterns = ["*.json"] }]
			});
			if (string.IsNullOrEmpty(result)) return;

			if (!ScanEngine.ExportDataBaseToJson(result, options))
				await MessageBoxService.Show(App.Lang["Message.ExportDatabaseFailed"]);
		}

		public ReactiveCommand<Unit, Unit> ExportScanResultsCommand => ReactiveCommand.CreateFromTask(async () => {
			await ExportScanResults();
		});

		public ReactiveCommand<Unit, Unit> ExportScanResultsPrettyCommand => ReactiveCommand.CreateFromTask(async () => {
			await ExportScanResults(envelopeTypeInfo: GuiJsonFieldsPrettyContext.Default.ScanResultsEnvelope);
		});

		public ReactiveCommand<Unit, Unit> ExportScanResultsToFileCommand => ReactiveCommand.CreateFromTask(async () => {
			await ExportScanResults();
		});

		public ReactiveCommand<Unit, Unit> ExportScanResultsToCsvCommand => ReactiveCommand.CreateFromTask(async () => {
			if (Duplicates.Count == 0) return;
			var path = await Utils.PickerDialogUtils.SaveFilePicker(new FilePickerSaveOptions() {
				DefaultExtension = ".csv",
				FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
			});
			if (string.IsNullOrEmpty(path)) return;
			try {
				var snapshot = Duplicates.ToList();
				await Task.Run(() => WriteScanResultsCsv(path, snapshot));
			}
			catch (Exception ex) {
				string error = string.Format(App.Lang["Message.ExportScanResultsFailed"], ex);
				Logger.Instance.Error(error);
				await MessageBoxService.Show(error);
			}
		});

		static void WriteScanResultsCsv(string path, List<DuplicateItemVM> items) {
			static string Escape(string? s) {
				s ??= string.Empty;
				return s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r')
					? "\"" + s.Replace("\"", "\"\"") + "\""
					: s;
			}
			var inv = System.Globalization.CultureInfo.InvariantCulture;
			// UTF-8 BOM so Excel detects the encoding.
			using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
			writer.WriteLine("GroupId,Path,SizeBytes,Duration,Resolution,Fps,BitrateKbs,AudioFormat,AudioSampleRate,Similarity,DateCreated,IsImage,Checked,AudioLanguages,SubtitleLanguages");
			// Keep group members on adjacent rows regardless of list order.
			foreach (var group in items.GroupBy(i => i.ItemInfo.GroupId))
				foreach (var item in group) {
					var info = item.ItemInfo;
					writer.WriteLine(string.Join(',',
						info.GroupId.ToString(),
						Escape(info.Path),
						info.SizeLong.ToString(inv),
						info.Duration.ToString(null, inv),
						Escape(info.FrameSize),
						info.Fps.ToString(inv),
						info.BitRateKbs.ToString(inv),
						Escape(info.AudioFormat),
						info.AudioSampleRate.ToString(inv),
						info.Similarity.ToString(inv),
						info.DateCreated.ToString("yyyy-MM-dd HH:mm:ss", inv),
						info.IsImage.ToString(),
						item.Checked.ToString(),
						Escape(info.AudioLanguages),
						Escape(info.SubtitleLanguages)));
				}
		}

		// Accepts both the v1 envelope ({version, items}) and the legacy raw array
		// shape produced by older builds. Returns the items list.
		static List<DuplicateItemVM> ReadScanResultsItems(JsonElement root) {
			if (root.ValueKind == JsonValueKind.Array)
				return root.Deserialize(GuiJsonFieldsContext.Default.ListDuplicateItemVM) ?? new();

			if (root.ValueKind == JsonValueKind.Object &&
				root.TryGetProperty("items", out var itemsEl) &&
				itemsEl.ValueKind == JsonValueKind.Array) {
				return itemsEl.Deserialize(GuiJsonFieldsContext.Default.ListDuplicateItemVM) ?? new();
			}

			throw new JsonException("Unknown scan results format");
		}

		async Task ExportScanResults(string? path = null, bool includeThumbnails = true, int thumbMaxEdge = 160, System.Text.Json.Serialization.Metadata.JsonTypeInfo<ScanResultsEnvelope>? envelopeTypeInfo = null) {
			path ??= await Utils.PickerDialogUtils.SaveFilePicker(new FilePickerSaveOptions() {
				SuggestedStartLocation = await ApplicationHelpers.MainWindow.StorageProvider.TryGetFolderFromPathAsync(CoreUtils.CurrentFolder),
				DefaultExtension = includeThumbnails ? ".zip" : ".json",
				FileTypeChoices = [new FilePickerFileType("Scan Results") { Patterns = [includeThumbnails ? "*.zip" : ".scanresults"] }]
			});

			if (string.IsNullOrEmpty(path)) return;

			await scanResultsExportGate.WaitAsync();
			IsBusy = true;
			IsBusyOverlayText = App.Lang["Busy.SavingScanResults"];

			try {
				long version = reviewAutosave.Version;
				var snapshot = Duplicates.ToList();
				var envelope = new ScanResultsEnvelope { Version = ScanResultsEnvelope.CurrentVersion, Items = snapshot };
				var typeInfo = envelopeTypeInfo ?? GuiJsonFieldsContext.Default.ScanResultsEnvelope;
				var pack = Utils.ThumbCacheHelpers.Provider;

				// Serialization and the pack copy are heavy file/CPU work; on a large scan
				// the automatic backup used to freeze the GUI for its entire duration
				// (it runs on the UI thread right after "Thumbnail loading complete" and
				// after every deletion batch).
				bool isBackup = path == BackupScanResultsFile;
				await Task.Run(() => {
					long packLength = WriteScanResults(path, envelope, typeInfo, includeThumbnails, pack);
					if (isBackup)
						FullBackupWritten(path, packLength);
				});
				if (isBackup)
					reviewAutosave.MarkSaved(version);
			}
			catch (Exception ex) {
				string error = string.Format(App.Lang["Message.ExportScanResultsFailed"], ex);
				Logger.Instance.Error(error);
				await MessageBoxService.Show(error);
			}
			finally {
				IsBusy = false;
				scanResultsExportGate.Release();
			}
		}

		/// <summary>
		/// Writes the results to a temporary file and then replaces <paramref name="path"/> with
		/// it. Returns the size of the preview pack that went in.
		/// </summary>
		static long WriteScanResults(string path, ScanResultsEnvelope envelope,
				System.Text.Json.Serialization.Metadata.JsonTypeInfo<ScanResultsEnvelope> typeInfo, bool includeThumbnails, Utils.ThumbPack? pack) {
			long packLength = 0;
			string tmp = path + ".tmp";
			try {
				using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024)) {
					if (!includeThumbnails) {
						JsonSerializer.Serialize(fs, envelope, typeInfo);
					}
					else {
						using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
						var jsonEntry = zip.CreateEntry("scan.json", CompressionLevel.NoCompression);
						using (var es = jsonEntry.Open())
							JsonSerializer.Serialize(es, envelope, typeInfo);

						if (pack != null) {
							// Snapshot under the pack lock is cheap (length + index); the
							// multi-GB copy itself runs lock-free so thumbnail loads in
							// the UI stay responsive during a backup.
							(packLength, byte[] indexJson) = pack.SnapshotForExport();
							var packEntry = zip.CreateEntry("thumbs.pack", CompressionLevel.NoCompression);
							using (var es = packEntry.Open())
								pack.CopyPackTo(es, packLength);
							var idxEntry = zip.CreateEntry("thumbs.idx", CompressionLevel.NoCompression);
							using (var es = idxEntry.Open())
								es.Write(indexJson, 0, indexJson.Length);
						}
					}
				}
				File.Move(tmp, path, overwrite: true);
				return packLength;
			}
			finally {
				try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
			}
		}

		public ReactiveCommand<Unit, Unit> ImportScanResultsFromFileCommand => ReactiveCommand.CreateFromTask(async () => {
			var result = await Utils.PickerDialogUtils.OpenFilePicker(new FilePickerOpenOptions {
				SuggestedStartLocation = await ApplicationHelpers.MainWindow.StorageProvider.TryGetFolderFromPathAsync(CoreUtils.CurrentFolder),
				FileTypeFilter = [new FilePickerFileType("Scan Results") { Patterns = ["*.zip"] }]
			});
			if (string.IsNullOrEmpty(result)) return;
			await ImportScanResultsIncludingThumbnails(result);
		});

		internal async Task ImportScanResultsIncludingThumbnails(string? path = null) {
			if (Duplicates.Count > 0) {
				MessageBoxButtons? result = await MessageBoxService.Show(App.Lang["Message.ImportScanResultsClearConfirm"], MessageBoxButtons.Yes | MessageBoxButtons.No);
				if (result != MessageBoxButtons.Yes) return;
			}

			if (path == null) {
				path = await Utils.PickerDialogUtils.OpenFilePicker(new FilePickerOpenOptions() {
					SuggestedStartLocation = await ApplicationHelpers.MainWindow.StorageProvider.TryGetFolderFromPathAsync(CoreUtils.CurrentFolder),
					FileTypeFilter = [new FilePickerFileType("Scan Results") { Patterns = ["*.zip"] }]
				});
			}
			if (string.IsNullOrEmpty(path)) return;

			try {
				bool isBackup = path == BackupScanResultsFile;
				IsBusy = true;
				IsBusyOverlayText = App.Lang["Busy.ImportScanResults"];

				// Our own backup can have a newer list next to it, and right after a scan only that.
				var newerItems = isBackup ? await Task.Run(() => ReadReviewProgress(path)) : null;
				using var zip = newerItems != null && !File.Exists(path) ? null : ZipFile.OpenRead(path);
				// Parse and deserialize on a worker thread — large backups froze the UI (#789).
				List<DuplicateItemVM> items = newerItems ?? await Task.Run(() => {
					var json = zip!.GetEntry("scan.json") ?? throw new Exception("scan.json missing");
					using var js = json.Open();
					using var doc = JsonDocument.Parse(js);
					return ReadScanResultsItems(doc.RootElement);
				});

				int skipped = items.RemoveAll(it => it?.ItemInfo == null);
				if (skipped > 0)
					Logger.Instance.Warn($"Skipped {skipped} corrupt scan result entries (missing ItemInfo)");
				if (items.Count == 0)
					throw new JsonException("All scan result entries were corrupt");

				// Apply not-a-match blacklist; saved results may pre-date marks made just before a crash.
				var importBlacklistedGids = ComputeBlacklistedGroupIds(
					items.Select(i => (i.ItemInfo.GroupId, i.ItemInfo.Path)));
				if (importBlacklistedGids.Count > 0) {
					int removed = items.RemoveAll(i => importBlacklistedGids.Contains(i.ItemInfo.GroupId));
					if (removed > 0)
						Logger.Instance.Info($"Filtered out {removed} items in {importBlacklistedGids.Count} blacklisted groups during import");
				}

				TempDirectory = TempExtractionManager.Register(new("VDF-"));

				// Validate ZIP entry paths to prevent path traversal (Zip Slip)
				foreach (var entryName in new[] { "thumbs.pack", "thumbs.idx" }) {
					var entry = zip?.GetEntry(entryName);
					if (entry == null) continue;
					string dest = Path.GetFullPath(Path.Combine(TempDirectory.Path, entryName));
					if (!dest.StartsWith(Path.GetFullPath(TempDirectory.Path) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
						throw new InvalidOperationException($"ZIP entry '{entryName}' would extract outside target directory");
					entry.ExtractToFile(dest, true);
				}

				Utils.ThumbCacheHelpers.SetActiveProvider(Utils.ThumbPack.Open(TempDirectory.Path));

				Duplicates.Clear();
				AddDuplicatesInBulk(items);

				BuildActiveResultsView();
				RefreshGroupStats();
				if (isBackup) {
					if (zip != null)
						fullBackup = (path, Utils.ThumbCacheHelpers.Provider?.PackLength ?? 0);
					reviewAutosave.MarkSaved(reviewAutosave.Version); // it just came from disk
				}
				IsBusy = false;

				await PromptLoadMissingThumbnails();
			}
			catch (JsonException) {
				IsBusy = false;
				string error = App.Lang["Message.ImportScanResultsCorrupt"];
				Logger.Instance.Error(error);
				await MessageBoxService.Show(error);
			}
			catch (Exception ex) {
				IsBusy = false;
				string error = string.Format(App.Lang["Message.ImportScanResultsFailed"], ex);
				Logger.Instance.Error(error);
				await MessageBoxService.Show(error);
			}
		}

		/// <summary>
		/// A restored item is considered missing its preview when no usable thumbnail is cached
		/// for it — either it never got a key (thumbnails hadn't loaded before the backup was
		/// saved) or the pack has no non-empty entry for that key.
		/// </summary>
		static bool IsThumbnailMissing(DuplicateItemVM item) {
			if (string.IsNullOrEmpty(item.ThumbnailKey)) return true;
			var provider = Utils.ThumbCacheHelpers.Provider;
			if (provider == null) return true;
			return !provider.TryGetEntry(item.ThumbnailKey, out _, out var len) || len <= 0;
		}

		/// <summary>
		/// After restoring a saved scan that was interrupted before all thumbnails loaded, offer
		/// to generate the missing previews in one pass instead of leaving rows blank (issue #775).
		/// </summary>
		async Task PromptLoadMissingThumbnails() {
			var missing = Duplicates.Where(IsThumbnailMissing).ToList();
			if (missing.Count == 0) return;

			MessageBoxButtons? result = await MessageBoxService.Show(
				string.Format(App.Lang["Message.LoadMissingThumbnailsPrompt"], missing.Count),
				MessageBoxButtons.Yes | MessageBoxButtons.No);
			if (result != MessageBoxButtons.Yes) return;

			IsBusy = true;
			IsBusyOverlayText = App.Lang["Busy.LoadMissingThumbnails"];
			try {
				SyncCoreSettings();
				await LoadThumbnailsAsync(missing.Select(d => d.ItemInfo));
			}
			finally {
				IsBusy = false;
			}
		}

		public ReactiveCommand<DuplicateItemVM, Unit> OpenItemCommand => ReactiveCommand.Create<DuplicateItemVM>(currentItem => {
			OpenItems();
		});

		public ReactiveCommand<Unit, Unit> OpenItemsByColIdCommand => ReactiveCommand.Create(() => {
			// The flattened view has no "current column" concept — Enter simply opens.
			OpenItems();
		});

		public ReactiveCommand<Unit, Unit> ThumbnailDoubleClickCommand => ReactiveCommand.Create(() => {
			if (SettingsFile.Instance.ThumbnailDoubleClickAction == Data.ThumbnailDoubleClickAction.OpenThumbnailComparer)
				ShowGroupInThumbnailComparerCommand.Execute().Subscribe();
			else
				OpenItems();
		});

		public Data.ThemeModeOption[] ThemeModeOptions { get; } = {
			new(App.Lang["Settings.Theme.System"], Data.ThemeMode.System),
			new(App.Lang["Settings.Theme.Light"], Data.ThemeMode.Light),
			new(App.Lang["Settings.Theme.Dark"], Data.ThemeMode.Dark),
		};

		// SelectedItem plus a property, like the other settings combos (#829).
		public Data.ThemeModeOption? SelectedThemeModeOption {
			get => ThemeModeOptions.FirstOrDefault(o => o.Value == SettingsFile.Instance.ThemeMode);
			set {
				if (value == null || value.Value == SettingsFile.Instance.ThemeMode) return;
				SettingsFile.Instance.ThemeMode = value.Value;
				this.RaisePropertyChanged();
			}
		}

		public Data.UiScaleOption[] UiScaleOptions { get; } = new[] { 0, 100, 110, 125, 150, 175, 200 }
			.Select(percent => new Data.UiScaleOption(percent == 0 ? App.Lang["Settings.UiScale.System"] : $"{percent} %", percent))
			.ToArray();

		public Data.UiScaleOption? SelectedUiScaleOption {
			get => UiScaleOptions.FirstOrDefault(o => o.Percent == SettingsFile.Instance.UiScalePercent);
			set {
				if (value == null || value.Percent == SettingsFile.Instance.UiScalePercent) return;
				SettingsFile.Instance.UiScalePercent = value.Percent;
				this.RaisePropertyChanged();
			}
		}

		public Data.ThumbnailDoubleClickOption[] ThumbnailDoubleClickOptions { get; } = {
			new(App.Lang["MainWindow.Settings.ThumbnailDoubleClick.OpenFile"], Data.ThumbnailDoubleClickAction.OpenFile),
			new(App.Lang["MainWindow.Settings.ThumbnailDoubleClick.OpenThumbnailComparer"], Data.ThumbnailDoubleClickAction.OpenThumbnailComparer),
		};

		// Bound via SelectedItem (not SelectedValue) so the choice actually persists — see
		// SettingsCombo / issue #829.
		public Data.ThumbnailDoubleClickOption? SelectedThumbnailDoubleClickOption {
			get => Data.SettingsCombo.OptionFor(ThumbnailDoubleClickOptions, SettingsFile.Instance.ThumbnailDoubleClickAction);
			set {
				if (value == null || value.Value == SettingsFile.Instance.ThumbnailDoubleClickAction) return;
				SettingsFile.Instance.ThumbnailDoubleClickAction = value.Value;
				this.RaisePropertyChanged();
			}
		}

		public ReactiveCommand<Unit, Unit> OpenItemInFolderCommand => ReactiveCommand.Create(OpenItemsInFolder);

		public ReactiveCommand<string, Unit> OpenGroupCommand => ReactiveCommand.Create<string>(openInFolder => {
			if (GetSelectedDuplicateItem() is DuplicateItemVM currentItem) {
				List<DuplicateItemVM> items = Duplicates.Where(d => d.ItemInfo.GroupId == currentItem.ItemInfo.GroupId).ToList();
				if (openInFolder == "0")
					AlternativeOpen(String.Empty, SettingsFile.Instance.CustomCommands.OpenMultiple, items);
				else
					AlternativeOpen(String.Empty, SettingsFile.Instance.CustomCommands.OpenMultipleInFolder, items);
			}
		});

		public async void OpenItems() {
			if (AlternativeOpen(SettingsFile.Instance.CustomCommands.OpenItem,
								SettingsFile.Instance.CustomCommands.OpenMultiple))
				return;

			if (GetSelectedDuplicateItem() is not DuplicateItemVM currentItem) return;
			try {
				// Shell execution may hand the file to an already running app and start nothing,
				// so it cannot be fire-and-forget; the Process it may return is not needed.
				if (CoreUtils.IsWindows) {
					Process.Start(new ProcessStartInfo {
						FileName = currentItem.ItemInfo.Path,
						UseShellExecute = true
					})?.Dispose();
				}
				else {
					Process.Start(new ProcessStartInfo {
						FileName = currentItem.ItemInfo.Path,
						UseShellExecute = true,
						Verb = "open"
					})?.Dispose();
				}
			}
			catch (Exception ex) {
				await MessageBoxService.Show(string.Format(App.Lang["Message.OpenFilesFailed"], ex.Message));
				return;
			}
		}

		public async void OpenItemsInFolder() {
			if (AlternativeOpen(SettingsFile.Instance.CustomCommands.OpenItemInFolder,
								SettingsFile.Instance.CustomCommands.OpenMultipleInFolder))
				return;

			if (GetSelectedDuplicateItem() is not DuplicateItemVM currentItem) return;
			await RevealInFileManager(currentItem.ItemInfo.Path);
		}

		// Reveal a single file in the OS file manager, selecting it where the
		// platform supports it. Shared by the results list, the log context menu
		// and the database editor.
		internal static async Task RevealInFileManager(string filePath) {
			try {
				if (OperatingSystem.IsWindows()) {
					try {
						Utils.ShellUtils.ShowInExplorer(filePath);
					}
					catch {
						// Fallback to explorer.exe if shell API fails (Notepad++/Electron pattern)
						var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
						psi.ArgumentList.Add($"/select,{filePath}");
						Process.StartAndForget(psi);
					}
				}
				else if (OperatingSystem.IsMacOS()) {
					var psi = new ProcessStartInfo("open") { UseShellExecute = false };
					psi.ArgumentList.Add("-R");
					psi.ArgumentList.Add(filePath);
					Process.StartAndForget(psi);
				}
				else {
					Process.Start(new ProcessStartInfo {
						FileName = Path.GetDirectoryName(filePath),
						UseShellExecute = true,
						Verb = "open"
					})?.Dispose();
				}
			}
			catch (Exception ex) {
				await MessageBoxService.Show(string.Format(App.Lang["Message.OpenFilesFailed"], ex.Message));
			}
		}

		// Right-click "Open In Folder" on a log line. Log entries are plain text, so
		// pull a file path out of the selected line and reveal it if it still exists.
		public ReactiveCommand<Unit, Unit> OpenLogItemLocationCommand => ReactiveCommand.CreateFromTask(async () => {
			string? path = TryExtractExistingPath((SelectedLogItem as LogMessageRow)?.Message);
			if (path == null) {
				await MessageBoxService.Show(App.Lang["Message.NoFileInLogLine"]);
				return;
			}
			await RevealInFileManager(path);
		});

		// Best-effort extraction of a filesystem path from a free-text log line.
		// Handles the common "... of: <path>", quoted 'path'/"path", and
		// "<drive-or-slash>...<end-of-line>" shapes; only returns a candidate that
		// actually exists on disk so we never open a bogus location.
		internal static string? TryExtractExistingPath(string? logLine) {
			if (string.IsNullOrWhiteSpace(logLine)) return null;

			// Drop the "HH:mm:ss => " timestamp prefix the logger prepends.
			int arrow = logLine.IndexOf("=> ", StringComparison.Ordinal);
			string message = arrow >= 0 ? logLine[(arrow + 3)..] : logLine;

			var candidates = new List<string>();

			// 1) "... of: <path>" — the shape used by the decode / too-dark errors.
			int ofIdx = message.LastIndexOf("of: ", StringComparison.Ordinal);
			if (ofIdx >= 0)
				candidates.Add(message[(ofIdx + 4)..]);

			// 2) Quoted paths, e.g. 'C:\a\b.mp4' or "C:\a\b.mp4".
			foreach (char quote in new[] { '\'', '"' }) {
				int start = message.IndexOf(quote);
				while (start >= 0) {
					int end = message.IndexOf(quote, start + 1);
					if (end < 0) break;
					candidates.Add(message[(start + 1)..end]);
					start = message.IndexOf(quote, end + 1);
				}
			}

			// 3) First path-like root (drive letter or leading slash) through end of line.
			var match = System.Text.RegularExpressions.Regex.Match(message, @"([A-Za-z]:[\\/]|/).*$");
			if (match.Success)
				candidates.Add(match.Value);

			foreach (string candidate in candidates) {
				string trimmed = candidate.Trim().Trim('\'', '"').Trim();
				if (trimmed.Length > 0 && (File.Exists(trimmed) || Directory.Exists(trimmed)))
					return trimmed;
			}
			return null;
		}

		bool AlternativeOpen(string cmdSingle, string cmdMulti, List<DuplicateItemVM>? items = null) {
			if (string.IsNullOrEmpty(cmdSingle) && string.IsNullOrEmpty(cmdMulti))
				return false;

			if (items == null) {
				items = new();
				if (!string.IsNullOrEmpty(cmdMulti)) {
					foreach (var selectedItem in GetSelectedDuplicates())
						if (selectedItem is DuplicateItemVM item)
							items.Add(item);
				}
				else {
					if (GetSelectedDuplicateItem() is DuplicateItemVM duplicateItem)
						items.Add(duplicateItem);
				}
			}

			string command = string.Empty;
			if (!string.IsNullOrEmpty(cmdSingle) && (string.IsNullOrEmpty(cmdMulti) || items.Count == 1))
				command = cmdSingle;
			else if (items.Count > 1)
				command = cmdMulti;

			// Started and let go. Its stderr used to be redirected into a pipe nobody read, so a
			// program that wrote enough to it stalled once the pipe was full; now it goes nowhere.
			var psi = Utils.CustomOpenCommand.CreateStartInfo(command, items.Select(i => i.ItemInfo.Path));
			if (psi == null)
				return false;

			try {
				Process.StartAndForget(psi);
			}
			catch (Exception e) {
				Logger.Instance.Error(string.Format(App.Lang["Log.CustomCommandFailed"], psi.FileName,
					string.Join(" ", psi.ArgumentList), e.Message));
			}

			return true;
		}

		public ReactiveCommand<Unit, Unit> RenameFileCommand => ReactiveCommand.CreateFromTask(async () => {
			if (GetSelectedDuplicateItem() is not DuplicateItemVM currentItem) return;
			if (!File.Exists(currentItem.ItemInfo.Path)) {
				await MessageBoxService.Show(App.Lang["Message.FileNoLongerExists"]);
				return;
			}
			var fi = new FileInfo(currentItem.ItemInfo.Path);
			Debug.Assert(fi.Directory != null, "fi.Directory != null");
			string newName = await InputBoxService.Show("Enter new name", Path.GetFileNameWithoutExtension(fi.FullName), title: "Rename File", readOnlyInfo: fi.FullName);
			if (string.IsNullOrEmpty(newName)) return;
			newName = FileUtils.SafePathCombine(fi.DirectoryName!, newName + fi.Extension);
			while (File.Exists(newName) && !string.Equals(fi.FullName, newName, StringComparison.OrdinalIgnoreCase)) {
				MessageBoxButtons? result = await MessageBoxService.Show($"A file with the name '{Path.GetFileName(newName)}' already exists. Do you want to overwrite this file? Click on 'No' to enter a new name", MessageBoxButtons.Yes | MessageBoxButtons.No | MessageBoxButtons.Cancel);
				if (result == null || result == MessageBoxButtons.Cancel)
					return;
				if (result == MessageBoxButtons.Yes)
					break;
				newName = await InputBoxService.Show("Enter new name", Path.GetFileNameWithoutExtension(newName), title: "Rename File", readOnlyInfo: fi.FullName);
				if (string.IsNullOrEmpty(newName))
					return;
				newName = FileUtils.SafePathCombine(fi.DirectoryName!, newName + fi.Extension);
			}
			await RenameItem(currentItem, newName);
		});

		/// <summary>
		/// Renames a result's file, replacing a file that has the new name. The database is saved in
		/// the background: rewriting all of it took seconds per rename on a large library (#952).
		/// </summary>
		internal async Task RenameItem(DuplicateItemVM item, string newPath) {
			string oldPath = item.ItemInfo.Path;
			if (newPath == oldPath) return;
			item.ForgetSeenOnDisk(); // a running check would show the file as deleted once it has moved
			try {
				await Task.Run(() => File.Move(oldPath, newPath, true));
				if (ScanEngine.FindDatabaseEntry(oldPath) is { } dbEntry)
					ScanEngine.UpdateFilePathInDatabase(newPath, dbEntry);
				else // still, what is stored under the new name describes the replaced file
					ScanEngine.RemoveFromDatabase(new FileEntry { Path = newPath });
				item.ItemInfo.Path = newPath;
				RemoveRowsReplacedBy(item);
				reviewAutosave.MarkChanged();
			}
			catch (Exception e) {
				await MessageBoxService.Show(e.Message);
				return;
			}
			ReportFailedSave(ScanEngine.SaveDatabaseInBackground());
		}

		/// <summary>
		/// Removes the row of a file whose name <paramref name="item"/> has taken. Left in the list it
		/// points at the renamed file, and being the one to discard it is often checked: deleting the
		/// checked files would delete the one that was kept.
		/// </summary>
		void RemoveRowsReplacedBy(DuplicateItemVM item) {
			var comparison = CoreUtils.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			bool removed = false;
			for (int i = Duplicates.Count - 1; i >= 0; i--)
				if (!ReferenceEquals(Duplicates[i], item) && string.Equals(Duplicates[i].ItemInfo.Path, item.ItemInfo.Path, comparison)) {
					Duplicates.RemoveAt(i);
					removed = true;
				}
			if (!removed) return;
			DropSingletonGroups();
			RefreshGroupStats();
			RefreshResultsView();
		}

		Task? reportedSave;
		async void ReportFailedSave(Task save) {
			if (ReferenceEquals(save, reportedSave)) return; // several renames can share one save
			reportedSave = save;
			try {
				await save;
			}
			catch (Exception e) {
				Logger.Instance.Error($"Saving the database failed: {e}");
				await MessageBoxService.Show(e.Message);
			}
		}

		public ReactiveCommand<Unit, Unit> ToggleCheckboxCommand => ReactiveCommand.Create(() => {
			using var _ = BeginSelectionUndoBatch();
			foreach (var item in GetSelectedDuplicates()) {
				if (item is not DuplicateItemVM currentItem) return;
				currentItem.Checked = !currentItem.Checked;
			}
		});

		static int MapToFfmpegMajor(int avcodecMajor, int avformatMajor, int avutilMajor) =>
			Core.FFTools.FfmpegDownloader.MapToFfmpegMajor(avcodecMajor, avformatMajor, avutilMajor);

		static string ArchString(Architecture a) => a switch {
			Architecture.X64 => "x64 (64-bit)",
			Architecture.X86 => "x86 (32-bit)",
			Architecture.Arm64 => "arm64 (64-bit ARM)",
			Architecture.Arm => "arm (32-bit ARM)",
			_ => a.ToString()
		};

		/// <summary>
		/// The files the lookup wants, all of them and under this platform's exact names: with one
		/// missing the binding counts as not found (#932).
		/// </summary>
		static string RequiredLibraryNames =>
			string.Join(", ", Core.FFTools.FFmpegNative.FFmpegHelper.GenerateLibraryFileNames());

		public static string GetRequiredFfmpegPackage(string? vdfFolderPath = null) {
			int avcodec = ffmpeg.LIBAVCODEC_VERSION_MAJOR;
			int avformat = ffmpeg.LIBAVFORMAT_VERSION_MAJOR;
			int avutil = ffmpeg.LIBAVUTIL_VERSION_MAJOR;

			int ffMajor = MapToFfmpegMajor(avcodec, avformat, avutil);

			string platform =
				OperatingSystem.IsWindows() ? "Windows" :
				OperatingSystem.IsMacOS() ? "macOS" :
				OperatingSystem.IsLinux() ? "Linux" : "Unknown";

			var osArch = RuntimeInformation.OSArchitecture;
			var procArch = RuntimeInformation.ProcessArchitecture;
			string versionPart = ffMajor == 0 ? "unknown (old headers?)" : $"{ffMajor}.x";
			string archPart = ArchString(procArch);

			var msg =
$@"FFmpeg was not found.

Which FFmpeg you need:
  • Version: FFmpeg {versionPart}
  • Architecture: {archPart}

Platform/OS:
  • {platform} · OS arch: {ArchString(osArch)} · Process arch: {ArchString(procArch)}

Notes:
  • On ARM64 systems (e.g., Windows/macOS ARM): if your app runs as x64 (emulation/Rosetta), use x64 FFmpeg.
    If it runs natively as ARM64, use ARM64 FFmpeg.";

			if (OperatingSystem.IsWindows()) {
				string target = string.IsNullOrWhiteSpace(vdfFolderPath)
					? @"<YourApp>\VDF\bin"
					: System.IO.Path.Combine(vdfFolderPath, "bin");

				msg +=
	$@"

Windows setup:
  1) Create a folder named 'bin' inside your VDF folder:
       {target}
  2) Download the FFmpeg {versionPart} shared build for {archPart}.
  3) Extract these DLLs into that 'bin' folder:
       {RequiredLibraryNames}";
			}
			else {
				msg +=
	$@"

Non-Windows setup:
  • Recommended: Check Github instructions
  • Use the shared libraries matching the required version/architecture.
  • Make sure the dynamic loader can find them (e.g., alongside your app binary,
    via rpath, or environment variables like LD_LIBRARY_PATH/DYLD_LIBRARY_PATH).
  • Required libraries:
      {RequiredLibraryNames}";
			}

			return msg;
		}

		/// <summary>
		/// Message for the specific case where 'Use native FFmpeg binding' is on and the
		/// FFmpeg/FFprobe executables were found, but the matching shared libraries were not.
		/// The native binding cannot use the executable, so "FFmpeg was not found" is wrong and
		/// confusing here — guide the user to either disable native binding or install the libs.
		/// </summary>
		public static string GetNativeLibrariesMissingMessage() {
			int ffMajor = MapToFfmpegMajor(ffmpeg.LIBAVCODEC_VERSION_MAJOR, ffmpeg.LIBAVFORMAT_VERSION_MAJOR, ffmpeg.LIBAVUTIL_VERSION_MAJOR);
			string versionPart = ffMajor == 0 ? "FFmpeg" : $"FFmpeg {ffMajor}.x";
			string archPart = ArchString(RuntimeInformation.ProcessArchitecture);

			string msg = string.Format(App.Lang["Message.NativeFfmpegLibrariesMissing"], versionPart, archPart, RequiredLibraryNames);
			if (OperatingSystem.IsMacOS())
				msg += $"\n\n{string.Format(App.Lang["Message.NativeFfmpegLibrariesInstallMac"], versionPart)}\n  brew install ffmpeg";
			return msg;
		}

		public ReactiveCommand<string, Unit> StartScanCommand => ReactiveCommand.CreateFromTask(async (string command) => {
			if (!string.IsNullOrEmpty(SettingsFile.Instance.CustomDatabaseFolder) && !Directory.Exists(SettingsFile.Instance.CustomDatabaseFolder)) {
				await MessageBoxService.Show(App.Lang["Message.CustomDatabaseFolderMissing"]);
				return;
			}
			if (Duplicates.Count > 0) {
				if (await MessageBoxService.Show(App.Lang["Message.DiscardResultsPrompt"], MessageBoxButtons.Yes | MessageBoxButtons.No) != MessageBoxButtons.Yes) {
					return;
				}
			}

			bool nativeMissing = SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.NativeFFmpegExists;
			if (nativeMissing && Core.FFTools.FFmpegNative.NativeLibraryVersions.FindMismatch() is { } mismatch) {
				// FFmpeg of another version is there (an update to a newer FFmpeg binding):
				// ask, and say why, instead of replacing it behind the user's back.
				if (!await OfferNativeFfmpegUpdateAsync(mismatch))
					return;
			}
			else if (nativeMissing ||
				(!SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.FFmpegExists) ||
				!ScanEngine.FFprobeExists) {
				// With the executables there and nothing to download on this platform (macOS), only the
				// libraries are missing: the message below says so, a download attempt could not help.
				bool onlyLibrariesMissing = nativeMissing && ScanEngine.FFmpegExists && ScanEngine.FFprobeExists;
				if (!onlyLibrariesMissing || Core.FFTools.FfmpegDownloader.GetDownloadPlans().Count > 0)
					await DownloadSharedFfmpegAsync();
			}
			// Native binding on, shared libraries still missing, but the ffmpeg/ffprobe
			// executables ARE present: don't claim "FFmpeg was not found" — point the user
			// at the actual distinction (native needs shared libs) and the one-click way out
			// (disable native binding to use the executable). See issue #788.
			if (SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.NativeFFmpegExists &&
				ScanEngine.FFmpegExists && ScanEngine.FFprobeExists) {
				await MessageBoxService.Show(GetNativeLibrariesMissingMessage());
				return;
			}
			if ((SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.NativeFFmpegExists) ||
				(!SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.FFmpegExists)) {
				await MessageBoxService.Show(GetRequiredFfmpegPackage(CoreUtils.CurrentFolder));
				return;
			}
			if (!ScanEngine.FFprobeExists) {
				if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
					await MessageBoxService.Show(App.Lang["Message.FFprobeMissingWithHint"]);
				}
				else {
					await MessageBoxService.Show(App.Lang["Message.FFprobeMissing"]);
				}
				return;
			}
			if (!await PrepareAiForScanAsync())
				return;
			if (SettingsFile.Instance.Includes.Count == 0) {
				await MessageBoxService.Show(App.Lang["Message.NoScanFolders"]);
				return;
			}
			if (SettingsFile.Instance.MaxDegreeOfParallelism == 0) {
				await MessageBoxService.Show(App.Lang["Message.MaxDegreeOfParallelismInvalid"]);
				return;
			}
			if (SettingsFile.Instance.FilterByFileSize && SettingsFile.Instance.MaximumFileSize <= SettingsFile.Instance.MinimumFileSize) {
				await MessageBoxService.Show(App.Lang["Message.FileSizeFilterInvalid"]);
				return;
			}
			bool isFreshScan = true;
			switch (command) {
			case "FullScan":
				isFreshScan = true;
				break;
			case "CompareOnly":
				isFreshScan = false;
				if (await MessageBoxService.Show(App.Lang["Message.RescanConfirm"], MessageBoxButtons.Yes | MessageBoxButtons.No) != MessageBoxButtons.Yes)
					return;
				break;
			default:
				await MessageBoxService.Show(App.Lang["Message.CommandNotImplemented"]);
				break;
			}

			Duplicates.Clear();
			ShowNoDuplicatesNotice = false;

			// Folder counting is informational only — never let it compete with the scan for IO.
			folderCounting.CancelAll();

			TempDirectory = TempExtractionManager.Register(new("VDF-"));
			Utils.ThumbCacheHelpers.SetActiveProvider(Utils.ThumbPack.Open(TempDirectory.Path));

			IsScanning = true;
			IsReadyToCompare = false;
			IsGathered = false;
			TotalDuplicateGroups = 0;
			TotalDuplicates = 0;
			TotalDuplicatesSize = string.Empty;

			SettingsFile.SaveSettings();
			SyncCoreSettings();

			ChangeIsBusyMessage();
			IsBusy = true;

			if (isFreshScan) {
				Scanner.StartSearch();
			}
			else {
				Scanner.StartCompare();
			}
		}, CanStartScan);

		IObservable<bool> CanStartScan {
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueTrimJustification)]
			get => this.WhenAnyValue(x => x.IsBusy, busy => !busy);
		}

		/// <summary>
		/// Copies the GUI settings into the Core engine. Must run before any engine
		/// operation that reads <see cref="ScanEngine.Settings"/> — not just scans:
		/// explicit thumbnail loading after a backup restore otherwise runs with Core
		/// defaults (e.g. ThumbnailMaxWidth 100 instead of the configured value),
		/// producing pixelated thumbnails (issue #778).
		/// </summary>
		internal void SyncCoreSettings() {
			Scanner.Settings.IncludeSubDirectories = SettingsFile.Instance.IncludeSubDirectories;
			Scanner.Settings.IncludeImages = SettingsFile.Instance.IncludeImages;
			Scanner.Settings.GeneratePreviewThumbnails = SettingsFile.Instance.GeneratePreviewThumbnails;
			Scanner.Settings.IgnoreReadOnlyFolders = SettingsFile.Instance.IgnoreReadOnlyFolders;
			Scanner.Settings.IgnoreReparsePoints = SettingsFile.Instance.IgnoreReparsePoints;
			Scanner.Settings.ExcludeHardLinks = SettingsFile.Instance.ExcludeHardLinks;
			Scanner.Settings.HardwareAccelerationMode = SettingsFile.Instance.HardwareAccelerationMode;
			Scanner.Settings.Percent = SettingsFile.Instance.Percent;
			Scanner.Settings.PercentDurationDifference = SettingsFile.Instance.PercentDurationDifference;
			Scanner.Settings.DurationDifferenceMinSeconds = SettingsFile.Instance.DurationDifferenceMinSeconds;
			Scanner.Settings.DurationDifferenceMaxSeconds = SettingsFile.Instance.DurationDifferenceMaxSeconds;
			Scanner.Settings.MaxSamplingDurationSeconds = SettingsFile.Instance.MaxSamplingDurationSeconds;
			Scanner.Settings.MaxDegreeOfParallelism = SettingsFile.Instance.MaxDegreeOfParallelism;
			Scanner.Settings.MatchingMaxDegreeOfParallelism = SettingsFile.Instance.MatchingMaxDegreeOfParallelism;
			Scanner.Settings.HddMaxDegreeOfParallelism = SettingsFile.Instance.HddMaxDegreeOfParallelism;
			Scanner.Settings.DriveTypeOverrides = SettingsFile.Instance.DriveTypeOverrides;
			Scanner.Settings.ThumbnailCount = SettingsFile.Instance.Thumbnails;
			Scanner.Settings.ThumbnailMaxWidth = SettingsFile.Instance.ThumbnailMaxWidth;
			Scanner.Settings.ExtendedFFToolsLogging = SettingsFile.Instance.ExtendedFFToolsLogging;
			Scanner.Settings.LogExcludedFiles = SettingsFile.Instance.LogExcludedFiles;
			Scanner.Settings.AlwaysRetryFailedSampling = SettingsFile.Instance.AlwaysRetryFailedSampling;
			Scanner.Settings.CustomFFArguments = SettingsFile.Instance.CustomFFArguments;
			Scanner.Settings.UseNativeFfmpegBinding = SettingsFile.Instance.UseNativeFfmpegBinding;
			Scanner.Settings.IgnoreBlackPixels = SettingsFile.Instance.IgnoreBlackPixels;
			Scanner.Settings.IgnoreWhitePixels = SettingsFile.Instance.IgnoreWhitePixels;
			Scanner.Settings.CompareHorizontallyFlipped = SettingsFile.Instance.CompareHorizontallyFlipped;
			Scanner.Settings.CustomDatabaseFolder = SettingsFile.Instance.CustomDatabaseFolder;
			Scanner.Settings.DatabaseCheckpointIntervalMinutes = SettingsFile.Instance.DatabaseCheckpointIntervalMinutes;
			// The language on screen, not the one in the settings: a new choice applies after a restart.
			Scanner.Settings.LanguageCode = App.Lang.CurrentLanguage;
			Scanner.Settings.IncludeNonExistingFiles = SettingsFile.Instance.IncludeNonExistingFiles;
			Scanner.Settings.RememberDeletedContent = SettingsFile.Instance.RememberDeletedContent;
			Scanner.Settings.FilterByFilePathContains = SettingsFile.Instance.FilterByFilePathContains;
			Scanner.Settings.FilePathContainsTexts = SettingsFile.Instance.FilePathContainsTexts.ToList();
			Scanner.Settings.FilterByFilePathNotContains = SettingsFile.Instance.FilterByFilePathNotContains;
			Scanner.Settings.ScanAgainstEntireDatabase = SettingsFile.Instance.ScanAgainstEntireDatabase;
			Scanner.Settings.FolderMatchMode = SettingsFile.Instance.FolderMatchMode;
			Scanner.Settings.SameFolderDepth = SettingsFile.Instance.SameFolderDepth;
			Scanner.Settings.UsePHashing = SettingsFile.Instance.UsePHash;
			Scanner.Settings.CombineGrayscaleAndPHash = SettingsFile.Instance.CombineGrayPHash;
			Scanner.Settings.PHashRequiredMatchingSampleRatio = SettingsFile.Instance.PHashSampleRatioPercent / 100f;
			Scanner.Settings.UseAiMatching = SettingsFile.Instance.UseAiMatching;
			Scanner.Settings.AiPercent = SettingsFile.Instance.AiPercent;
			Scanner.Settings.EnableAiPartialDetection = SettingsFile.Instance.EnableAiPartialDetection;
			Scanner.Settings.AiPartialHitPercent = SettingsFile.Instance.AiPartialHitPercent;
			Scanner.Settings.UseExifCreationDate = SettingsFile.Instance.UseExifCreationDate;
			Scanner.Settings.FilePathNotContainsTexts = SettingsFile.Instance.FilePathNotContainsTexts.ToList();
			Scanner.Settings.FilterByFileSize = SettingsFile.Instance.FilterByFileSize;
			Scanner.Settings.MaximumFileSize = SettingsFile.Instance.MaximumFileSize;
			Scanner.Settings.MinimumFileSize = SettingsFile.Instance.MinimumFileSize;
			Scanner.Settings.EnablePartialClipDetection = SettingsFile.Instance.EnablePartialClipDetection;
			Scanner.Settings.PartialClipMinRatio = SettingsFile.Instance.PartialClipMinRatioPercent / 100.0;
			Scanner.Settings.PartialClipSimilarityThreshold = SettingsFile.Instance.PartialClipSimilarityThresholdPercent / 100.0;
			Scanner.Settings.PartialClipRequireVisualMatch = SettingsFile.Instance.PartialClipRequireVisualMatch;
			Scanner.Settings.PartialClipVisualThreshold = SettingsFile.Instance.PartialClipVisualThresholdPercent / 100.0;
			Scanner.Settings.IncludeList.Clear();
			foreach (var s in SettingsFile.Instance.Includes)
				Scanner.Settings.IncludeList.Add(s);
			Scanner.Settings.BlackList.Clear();
			foreach (var s in SettingsFile.Instance.Blacklists)
				Scanner.Settings.BlackList.Add(s);

			// Apply the FFmpeg engine statics as well — PrepareSearch does this at scan
			// start, but thumbnail-only flows never reach PrepareSearch.
			VDF.Core.FFTools.FfmpegEngine.HardwareAccelerationMode = Scanner.Settings.HardwareAccelerationMode;
			VDF.Core.FFTools.FfmpegEngine.CustomFFArguments = Scanner.Settings.CustomFFArguments;
			VDF.Core.FFTools.FfmpegEngine.UseNativeBinding = Scanner.Settings.UseNativeFfmpegBinding;
		}

		public ReactiveCommand<Unit, Unit> PauseScanCommand => ReactiveCommand.Create(() => {
			Scanner.Pause();
			IsPaused = true;
		}, CanPauseScan);

		IObservable<bool> CanPauseScan {
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueTrimJustification)]
			get => this.WhenAnyValue(x => x.IsScanning, x => x.IsPaused, (a, b) => a && !b);
		}

		public ReactiveCommand<Unit, Unit> ResumeScanCommand => ReactiveCommand.Create(() => {
			IsPaused = false;
			Scanner.Resume();
		}, CanResumeScan);

		IObservable<bool> CanResumeScan {
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueTrimJustification)]
			get => this.WhenAnyValue(x => x.IsScanning, x => x.IsPaused, (a, b) => a && b);
		}

		public ReactiveCommand<Unit, Unit> StopScanCommand => ReactiveCommand.Create(() => {
			IsPaused = false;
			IsBusy = true;
			IsBusyOverlayText = "Stopping all scan threads...";
			Scanner.Stop();
		}, CanStopScan);

		IObservable<bool> CanStopScan {
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueTrimJustification)]
			get => this.WhenAnyValue(x => x.IsScanning);
		}

		/// <summary>The groups of all highlighted rows (#866).</summary>
		public ReactiveCommand<Unit, Unit> MarkGroupAsNotAMatchCommand => ReactiveCommand.CreateFromTask(() =>
			MarkGroupsAsNotAMatch(GetSelectedDuplicates().Select(d => d.ItemInfo.GroupId)));

		internal Task MarkGroupAsNotAMatch(Guid gid) => MarkGroupsAsNotAMatch([gid]);

		/// <summary>
		/// Marks whole groups, also the files in them that the filter hides: a mark covers a group
		/// only when it names all of its files. Asks first when there is more than one group, or
		/// always with <paramref name="alwaysAsk"/>.
		/// </summary>
		internal async Task MarkGroupsAsNotAMatch(IEnumerable<Guid> groupIds, bool alwaysAsk = false) {
			try {
				var gids = groupIds.ToHashSet();
				if (gids.Count == 0) return;
				if ((alwaysAsk || gids.Count > 1) &&
					await MessageBoxService.Show(string.Format(App.Lang["Message.MarkNotMatchConfirm"], gids.Count),
						MessageBoxButtons.Yes | MessageBoxButtons.No) != MessageBoxButtons.Yes)
					return;

				var items = Duplicates.Where(d => gids.Contains(d.ItemInfo.GroupId)).ToList();
				var marks = items
					.GroupBy(d => d.ItemInfo.GroupId)
					.Select(g => g.Select(d => d.ItemInfo.Path).ToHashSet(PathComparer.ForCurrentPlatform))
					.ToList();
				if (marks.Count == 0) return;
				GroupBlacklist.AddRange(marks);
				try {
					await BlacklistStore.SaveAsync(BlacklistedGroupsFile, GroupBlacklist);
				}
				catch (Exception e) {
					var added = marks.ToHashSet<HashSet<string>>(ReferenceEqualityComparer.Instance);
					GroupBlacklist.RemoveAll(added.Contains);
					await MessageBoxService.Show(e.Message);
					return;
				}

				Duplicates.RemoveAll(items);

				// Drop singleton groups
				DropSingletonGroups();
				RefreshGroupStats();
				RefreshResultsView();
				Announce(string.Format(App.Lang["A11y.Results.MarkedNotMatch"], marks.Count));

				// Mirror the deletion path: keep backup.scanresults in sync so the mark
				// survives a crash before the user gets to a clean exit.
				if (SettingsFile.Instance.BackupAfterListChanged)
					await ExportScanResults(BackupScanResultsFile);
			}
			catch (Exception ex) {
				Logger.Instance.Error($"Marking groups as 'Not a match' failed: {ex}");
			}
		}

		HashSet<Guid> ComputeBlacklistedGroupIds(IEnumerable<(Guid GroupId, string Path)> items) =>
			GroupBlacklistFilter.ComputeBlacklistedGroupIds(items, GroupBlacklist);

		public ReactiveCommand<Unit, Unit> OpenBlacklistManagerCommand => ReactiveCommand.Create(() => {
			var vm = new BlacklistManagerVM(GroupBlacklist,
				() => BlacklistStore.SaveAsync(BlacklistedGroupsFile, GroupBlacklist));
			new BlacklistManagerView(vm).Show();
		});

		public ReactiveCommand<Unit, Unit> ShowGroupInThumbnailComparerCommand => ReactiveCommand.Create(() => {
			if (GetSelectedDuplicateItem() is not DuplicateItemVM data) return;
			List<LargeThumbnailDuplicateItem> items;
			Guid? groupId = null;

			if (GetSelectedDuplicates().Count == 1) {
				items = CreateComparerItems(Duplicates.Where(d => d.ItemInfo.GroupId == data.ItemInfo.GroupId));
				groupId = data.ItemInfo.GroupId;
			}
			else {
				// Arbitrary selection, possibly across groups — no keeper marking.
				items = GetSelectedDuplicates().Select(d => new LargeThumbnailDuplicateItem(d)).ToList();
			}

			ThumbnailComparer thumbnailComparer = new(items, groupId, NavigateGroupForComparer, GetComparerGroupPosition);
			thumbnailComparer.Show();
		});

		public void CompareGroup(Guid groupId) {
			var items = CreateComparerItems(Duplicates.Where(d => d.ItemInfo.GroupId == groupId));
			if (items.Count == 0) return;
			new ThumbnailComparer(items, groupId, NavigateGroupForComparer, GetComparerGroupPosition).Show();
		}

		/// <summary>Comparer items for one group; marks the quality keeper (BEST badge, pane tint).</summary>
		List<LargeThumbnailDuplicateItem> CreateComparerItems(IEnumerable<DuplicateItemVM> groupMembers) {
			var list = groupMembers.Select(d => new LargeThumbnailDuplicateItem(d)).ToList();
			if (list.Count >= 2) {
				var keeper = PickBestExisting(list.Select(l => l.Item).ToList(), ActiveQualityCriteria.ToList(), d => d.IsTombstone);
				foreach (var entry in list)
					entry.IsGroupBest = ReferenceEquals(entry.Item, keeper);
			}
			return list;
		}

		/// <summary>1-based position of a group within the current results view, for "Group X of Y".</summary>
		internal (int Index, int Total)? GetComparerGroupPosition(Guid groupId) {
			var ids = resultsGroups.Select(g => g.GroupId).ToList();
			int idx = ids.IndexOf(groupId);
			return idx < 0 ? null : (idx + 1, ids.Count);
		}

		public void KeepBestInGroup(Guid groupId) {
			var groupItems = Duplicates.Where(d => d.ItemInfo.GroupId == groupId).ToList();
			if (groupItems.Count < 2) return;

			var keep = PickBestExisting(groupItems, ActiveQualityCriteria.ToList(), d => d.IsTombstone);

			using var _ = BeginSelectionUndoBatch();
			keep.Checked = false;
			foreach (var item in groupItems)
				if (item.ItemInfo.Path != keep.ItemInfo.Path)
					item.Checked = true;
		}

		/// <summary>
		/// Checks every member of the group, for groups where no copy is wanted (#894).
		/// "Already deleted" entries are left alone: there is no file behind them to act on.
		/// </summary>
		public void CheckAllInGroup(Guid groupId) {
			var groupItems = Duplicates.Where(d => d.ItemInfo.GroupId == groupId && !d.IsTombstone).ToList();
			if (groupItems.Count == 0) return;

			using var _ = BeginSelectionUndoBatch();
			foreach (var item in groupItems)
				item.Checked = true;
		}

		public ReactiveCommand<Unit, Unit> LoadThumbnailsForCheckedItemsCommand => ReactiveCommand.CreateFromTask(async () => {
			var items = Duplicates.Where(d => d.Checked).Select(vm => vm.ItemInfo).ToList();
			if (items.Count == 0) return;
			SyncCoreSettings();
			await LoadThumbnailsAsync(items);
		});

		public ReactiveCommand<Unit, Unit> LoadThumbnailsForGroupCommand => ReactiveCommand.CreateFromTask(async () => {
			if (GetSelectedDuplicateItem() is not DuplicateItemVM currentItem) return;
			var items = Duplicates.Where(d => d.ItemInfo.GroupId == currentItem.ItemInfo.GroupId).Select(d => d.ItemInfo).ToList();
			SyncCoreSettings();
			await LoadThumbnailsAsync(items);
		});

		List<DuplicateItemVM> CheckedItemsToDelete => ScopedDuplicates().Where(d => d.Checked && d.IsVisibleInFilter).ToList();

		async void DeleteInternal(bool fromDisk,
									List<DuplicateItemVM>? toDelete = null,
									bool blackList = false,
									bool createSymbolLinksInstead = false,
									bool permanently = false,
									bool createHardLinksInstead = false) {
			if (Duplicates.Count == 0) return;
			toDelete ??= CheckedItemsToDelete;
			if (toDelete.Count == 0) return;
			bool createLinks = createSymbolLinksInstead || createHardLinksInstead;

			long totalSizeToDelete = 0;
			foreach (var item in toDelete)
				totalSizeToDelete += CheckedSizeOf(item);

			string confirmMessage = createLinks
					? App.Lang["Message.ReplaceWithLinksConfirm"]
					: fromDisk
					? (!permanently ? App.Lang["Message.DeleteToTrashConfirm"] : App.Lang["Message.DeletePermanentlyConfirm"])
					: (blackList ? App.Lang["Message.DeleteFromListBlacklistConfirm"] : App.Lang["Message.DeleteFromListConfirm"]);
			confirmMessage += Environment.NewLine + Environment.NewLine +
				string.Format(App.Lang["Message.DeleteConfirmStats"], toDelete.Count, Bidi.Isolate(totalSizeToDelete.BytesToString()));

			MessageBoxButtons? dlgResult = await MessageBoxService.Show(confirmMessage,
				MessageBoxButtons.Yes | MessageBoxButtons.No);
			if (dlgResult != MessageBoxButtons.Yes) return;

			var keepByGroup = Duplicates
				   .GroupBy(d => d.ItemInfo.GroupId)
				   .ToDictionary(
					   g => g.Key,
					   g => g.FirstOrDefault(x => !x.Checked)
				   );

			var actuallyDeleted = new HashSet<DuplicateItemVM>(toDelete.Count, ReferenceEqualityComparer<DuplicateItemVM>.Instance);
			// With RememberDeletedContent on, a disk-delete that removes an ENTIRE group (no
			// unchecked survivor) is a content rejection, not a duplicate cleanup: exactly one
			// entry stays in the database as the tombstone so a re-download of this content is
			// caught. This set records the groups that already kept theirs.
			var tombstonedGroups = new HashSet<Guid>();
			long freedBytes = 0;
			int missingOnDisk = 0;
			int total = toDelete.Count;
			Task? databaseSave = null;
			IsBusy = true;
			IsBusyOverlayText = string.Format(App.Lang["Busy.Deleting"], 0, total);

			try {
				// File I/O and database updates run off the UI thread; thousands of
				// deletions previously froze the window for their full duration.
				await Task.Run(() => {
					var progressTimer = Stopwatch.StartNew();
					int done = 0;
					void ReportProgress() {
						if (progressTimer.ElapsedMilliseconds < 300) return;
						progressTimer.Restart();
						int current = done;
						Dispatcher.UIThread.Post(() =>
							IsBusyOverlayText = string.Format(App.Lang["Busy.Deleting"], current, total));
					}

					// Windows recycle-bin deletes go through batched shell operations —
					// one SHFileOperation per file pays the full shell round-trip each
					// time and is dramatically slower for big batches. Batches run per
					// CHUNK, interleaved with the per-file accounting below: recycling
					// the whole selection in one call kept the "Deleting files... 0/N"
					// overlay frozen for the entire operation (#849 report), because the
					// shell call IS the deletion and the counting only ran afterwards.
					// Per-file success is determined by re-checking existence.
					bool batchedRecycle = fromDisk && !permanently && !createLinks && CoreUtils.IsWindows;
					DiskDeletion.RunChunked(toDelete, DiskDeletion.RecycleChunkSize, batchedRecycle,
						d => d.ItemInfo.Path, File.Exists,
						paths => {
							var fs = new FileUtils.SHFILEOPSTRUCT {
								wFunc = FileUtils.FileOperationType.FO_DELETE,
								pFrom = string.Join('\0', paths) + "\0\0",
								fFlags = FileUtils.FileOperationFlags.FOF_ALLOWUNDO |
										 FileUtils.FileOperationFlags.FOF_NOCONFIRMATION |
										 FileUtils.FileOperationFlags.FOF_NOERRORUI |
										 FileUtils.FileOperationFlags.FOF_SILENT
							};
							int result = FileUtils.SHFileOperation(ref fs);
							if (result != 0)
								Logger.Instance.Warn($"SHFileOperation returned {result:X} for a batch of {paths.Count} file(s); checking which files were actually recycled.");
						},
						(dub, wasBatchRecycled) => {
						try {
							// Path-only entry for the database lookup; FileEntry(string)
							// stats the file and throws once it's gone.
							var fe = new FileEntry { Path = dub.ItemInfo.Path };

							if (createLinks) {
								if (!File.Exists(dub.ItemInfo.Path)) {
									missingOnDisk++;
									Logger.Instance.Warn($"'{dub.ItemInfo.Path}' no longer exists on disk; removing entry only.");
								}
								else {
									var keeper = keepByGroup.TryGetValue(dub.ItemInfo.GroupId, out var k) ? k : null;
									if (keeper == null)
										throw new Exception($"Cannot create a link for '{dub.ItemInfo.Path}' because all items in this group are selected");
									if (!File.Exists(keeper.ItemInfo.Path))
										throw new Exception($"Cannot create a link for '{dub.ItemInfo.Path}' because the file to keep ('{keeper.ItemInfo.Path}') does not exist");
									if (LinkReplacement.ReplaceWithLink(dub.ItemInfo.Path, keeper.ItemInfo.Path, createHardLinksInstead))
										freedBytes += CheckedSizeOf(dub);
								}
							}
							else if (fromDisk) {
								switch (DiskDeletion.DeleteOne(dub.ItemInfo.Path, permanently, batchedRecycle,
										wasBatchRecycled, File.Exists, File.Delete, FileUtils.MoveToTrash)) {
									case DiskDeletion.Outcome.Deleted:
									case DiskDeletion.Outcome.AlreadyRecycled:
										freedBytes += CheckedSizeOf(dub);
										break;
									case DiskDeletion.Outcome.MissingEntryOnly:
										// File was already gone; the entry is still removed from the
										// list and database, but the user gets told afterwards.
										missingOnDisk++;
										Logger.Instance.Warn($"'{dub.ItemInfo.Path}' no longer exists on disk; removing entry only.");
										break;
								}
							}

							if (blackList)
								ScanEngine.BlackListFileEntry(dub.ItemInfo.Path);
							else {
								// Only a disk-delete rejects content; remove-from-list/link modes leave
								// the file (or a survivor) in place, so their entries are dropped as before.
								bool keepAsTombstone = fromDisk &&
									SettingsFile.Instance.RememberDeletedContent &&
									(!keepByGroup.TryGetValue(dub.ItemInfo.GroupId, out var survivor) || survivor == null) &&
									tombstonedGroups.Add(dub.ItemInfo.GroupId);
								if (!keepAsTombstone)
									ScanEngine.RemoveFromDatabase(fe);
							}

							actuallyDeleted.Add(dub);
						}
						catch (Exception ex) {
							Logger.Instance.Error($"Failed to delete '{dub.ItemInfo.Path}': {ex.Message}\n{ex.StackTrace}");
						}
						finally {
							done++;
							ReportProgress();
						}
					});

					if (missingOnDisk > 0)
						Logger.Instance.Warn($"{missingOnDisk} of {total} selected files were not found on disk; their entries were removed from the results, but no data was deleted for them.");

					// Requested before the results refresh: an exception there (dispatcher
					// exceptions are swallowed to keep the app alive) could silently skip it.
					// Not waited for: writing a large database takes seconds (#952).
					if (actuallyDeleted.Count > 0)
						databaseSave = ScanEngine.SaveDatabaseInBackground();
				});
			}
			finally {
				IsBusy = false;
				// Also for failed items: whether such a file is still there is not known.
				if (fromDisk || createLinks)
					foreach (var item in toDelete)
						item.ForgetSeenOnDisk();
			}
			if (databaseSave != null)
				ReportFailedSave(databaseSave);

			if (freedBytes > 0)
				TotalSizeRemovedInternal += freedBytes;

			int failedCount = toDelete.Count - actuallyDeleted.Count;
			if (failedCount > 0)
				await MessageBoxService.Show(string.Format(App.Lang["Message.DeleteCompletedWithFailures"],
					actuallyDeleted.Count, toDelete.Count, failedCount));

			// "File not found" is treated as success above so stale entries clean up,
			// but a batch full of them means an unavailable drive, not a deletion -
			// without this notice 2000 entries once vanished while every file
			// silently stayed on disk.
			if (missingOnDisk > 0)
				await MessageBoxService.Show(string.Format(App.Lang["Message.DeleteMissingFilesNotice"], missingOnDisk));

			if (actuallyDeleted.Count == 0)
				return;

			try {
				// Remove deleted items from flat list (single pass; searching the list
				// per deleted item was O(deleted x list) and stalled on big batches)
				for (int i = Duplicates.Count - 1; i >= 0; i--)
					if (actuallyDeleted.Contains(Duplicates[i]))
						Duplicates.RemoveAt(i);

				// When ExcludeHardLinks is enabled, remove items within each group
				// that are hardlinks of another remaining item in the same group.
				if (SettingsFile.Instance.ExcludeHardLinks)
					DropHardLinkDuplicates();

				// Drop groups that have only one item left (no longer duplicates)
				DropSingletonGroups();

				RefreshGroupStats();
				RefreshResultsView();
			}
			catch (Exception ex) {
				// Files and database are already handled; a view-refresh failure must
				// not abort the rest of this method (the backup below).
				Logger.Instance.Error($"Updating the results view after deletion failed: {ex}");
			}

			if (SettingsFile.Instance.BackupAfterListChanged)
				await ExportScanResults(BackupScanResultsFile);
		}

		void DropSingletonGroups() {
			var singletonGroups = Duplicates
				.GroupBy(d => d.ItemInfo.GroupId)
				.Where(g => g.Count() <= 1)
				.Select(g => g.Key)
				.ToHashSet();

			if (singletonGroups.Count == 0) return;

			for (int i = Duplicates.Count - 1; i >= 0; i--)
				if (singletonGroups.Contains(Duplicates[i].ItemInfo.GroupId))
					Duplicates.RemoveAt(i);
		}

		/// <summary>
		/// After deletion, re-check remaining groups for items that are hardlinks
		/// of each other. Within each group, keep only one representative per set
		/// of hardlinked files.
		/// </summary>
		void DropHardLinkDuplicates() {
			var toRemove = new List<DuplicateItemVM>();
			foreach (var group in Duplicates.GroupBy(d => d.ItemInfo.GroupId)) {
				var items = group.ToList();
				if (items.Count <= 1) continue;
				var kept = new List<DuplicateItemVM>();
				foreach (var item in items) {
					bool isHardLinkOfKept = false;
					foreach (var k in kept) {
						if (item.ItemInfo.SizeLong == k.ItemInfo.SizeLong &&
							HardLinkUtils.AreSameFile(item.ItemInfo.Path, k.ItemInfo.Path)) {
							isHardLinkOfKept = true;
							break;
						}
					}
					if (isHardLinkOfKept)
						toRemove.Add(item);
					else
						kept.Add(item);
				}
			}

			foreach (var item in toRemove)
				for (int i = Duplicates.Count - 1; i >= 0; i--)
					if (ReferenceEquals(Duplicates[i], item)) { Duplicates.RemoveAt(i); break; }
		}

		public ReactiveCommand<Unit, Unit> ExpandAllGroupsCommand => ReactiveCommand.Create(() => {
			collapsedResultsGroups.Clear();
			RebuildResultsList();
		});

		public ReactiveCommand<Unit, Unit> CollapseAllGroupsCommand => ReactiveCommand.Create(() => {
			foreach (var group in resultsGroups)
				collapsedResultsGroups.Add(group.GroupId);
			RebuildResultsList();
		});

		public ReactiveCommand<Unit, Unit> NavigateNextGroupCommand => ReactiveCommand.Create(() => {
			NavigateGroup(forward: true);
		});

		// Keyboard triage (Alt+K): keep the highlighted item — check everything
		// else in its group — then advance to the next group.
		public ReactiveCommand<Unit, Unit> KeepHighlightedAndAdvanceCommand => ReactiveCommand.Create(() => {
			if (GetSelectedDuplicateItem() is DuplicateItemVM keeper) {
				using var _ = BeginSelectionUndoBatch();
				keeper.Checked = false;
				foreach (var item in Duplicates)
					if (item.ItemInfo.GroupId == keeper.ItemInfo.GroupId && !ReferenceEquals(item, keeper))
						item.Checked = true;
			}
			NavigateGroup(forward: true);
		});

		public ReactiveCommand<Unit, Unit> NavigatePreviousGroupCommand => ReactiveCommand.Create(() => {
			NavigateGroup(forward: false);
		});

		Guid? NavigateGroup(bool forward, Guid? fromGroupId = null) =>
			NavigateGroupNewView(forward, fromGroupId);

		// Used by ThumbnailComparer to walk to the sibling group without closing the dialog.
		// Also moves the main grid's selection so state stays consistent when the dialog closes.
		internal (Guid GroupId, List<LargeThumbnailDuplicateItem> Items)? NavigateGroupForComparer(Guid currentGroupId, bool forward) {
			var newGroupId = NavigateGroup(forward, currentGroupId);
			if (newGroupId is null) return null;
			var items = CreateComparerItems(Duplicates.Where(d => d.ItemInfo.GroupId == newGroupId.Value));
			if (items.Count == 0) return null;
			return (newGroupId.Value, items);
		}

		public ReactiveCommand<Unit, Unit> CopyPathsToClipboardCommand => ReactiveCommand.CreateFromTask(async () => {
			StringBuilder sb = new();
			foreach (var item in GetSelectedDuplicates()) {
				if (item is not DuplicateItemVM currentItem) return;
				sb.AppendLine($"\"{currentItem.ItemInfo.Path}\"");
			}
			if (ApplicationHelpers.MainWindow.Clipboard is { } clipboard) {
				await clipboard.SetTextAsync(sb.ToString().TrimEnd(new char[2] { '\r', '\n' }));
				Announce(App.Lang["Results.Row.PathCopied"]); // a menu command with nothing to see afterwards
			}
		});

		public ReactiveCommand<Unit, Unit> CopyFilenamesToClipboardCommand => ReactiveCommand.CreateFromTask(async () => {
			StringBuilder sb = new();
			foreach (var item in GetSelectedDuplicates()) {
				if (item is not DuplicateItemVM currentItem) return;
				sb.AppendLine(Path.GetFileName(currentItem.ItemInfo.Path));
			}
			if (ApplicationHelpers.MainWindow.Clipboard is { } clipboard) {
				await clipboard.SetTextAsync(sb.ToString().TrimEnd(new char[2] { '\r', '\n' }));
				Announce(App.Lang["Results.Row.PathCopied"]);
			}
		});

		public ReactiveCommand<Unit, Unit> RelocateDatabaseFilesCommand => ReactiveCommand.Create(() => {
			var dlg = new RelocateFilesDialog();
			dlg.ShowDialog(ApplicationHelpers.MainWindow);
		});
	}
}
