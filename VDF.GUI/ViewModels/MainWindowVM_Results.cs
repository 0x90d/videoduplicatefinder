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

using System.Collections.Concurrent;
using System.Linq;
using System.Reactive;
using Avalonia.Collections;
using Avalonia.Input.Platform;
using ReactiveUI;
using VDF.Core;
using VDF.Core.Utils;
using VDF.GUI.Data;

namespace VDF.GUI.ViewModels {
	public sealed record ResultsSortOption(string Name, ResultsSortMode Mode);

	// Flattened results view (redesign Stage 1; the classic DataGrid view was retired
	// in Stage 6).
	public partial class MainWindowVM : ReactiveObject {

		/// <summary>Flattened list the results ListBox renders: ResultsGroupHeader + ResultsItemRow.</summary>
		public AvaloniaList<object> ResultsRows { get; } = new();

		readonly HashSet<Guid> collapsedResultsGroups = new();
		readonly HashSet<DuplicateItemVM> expandedResultsDetails = new();
		/// <summary>Groups of the last build, in display order (for navigation).</summary>
		List<ResultsGroupHeader> resultsGroups = new();
		bool resultsHavePartialClips;

		/// <summary>
		/// The Clip offset column only exists when it can carry data: partial-clip
		/// detection is enabled, or the current results (e.g. an imported scan from a
		/// machine where it was enabled) actually contain partial clips.
		/// </summary>
		public bool ResultsShowClipOffsetColumn =>
			SettingsFile.Instance.EnablePartialClipDetection || resultsHavePartialClips;

		// Seams the new results view control wires up when it attaches; the VM stays
		// ignorant of the concrete ListBox.
		internal Func<List<DuplicateItemVM>>? NewResultsSelectionProvider;
		internal Action<ResultsItemRow>? NewResultsSelectAndScrollTo;
		/// <summary>Topmost visible row + its viewport offset before a rebuild (scroll anchor, see <see cref="ResultsScrollAnchor"/>).</summary>
		internal Func<ResultsScrollAnchor.Capture?>? ResultsAnchorProvider;
		/// <summary>Scrolls the given row of the rebuilt list back to the captured viewport offset (#862).</summary>
		internal Action<object, double>? ResultsScrollToRow;
		/// <summary>The row holding keyboard focus before a rebuild, or null (see <see cref="ResultsFocusKeeper"/>).</summary>
		internal Func<object?>? ResultsFocusedRowProvider;
		/// <summary>Moves keyboard focus to the given row of the rebuilt list, unless the user put it elsewhere meanwhile.</summary>
		internal Action<object>? ResultsFocusRow;
		/// <summary>Highlights the rows of the given files in the rebuilt list.</summary>
		internal Action<IReadOnlyCollection<DuplicateItemVM>>? ResultsSelectItems;

		public ResultsSortOption[] ResultsSortOptions { get; } = {
			new(App.Lang["Results.Sort.WastedSpace"], ResultsSortMode.WastedSpace),
			new(App.Lang["Results.Sort.TotalSize"], ResultsSortMode.TotalSize),
			new(App.Lang["Results.Sort.LargestFile"], ResultsSortMode.LargestFile),
			new(App.Lang["Results.Sort.FileCount"], ResultsSortMode.FileCount),
			new(App.Lang["Results.Sort.Similarity"], ResultsSortMode.Similarity),
			new(App.Lang["Results.Sort.DateCreated"], ResultsSortMode.DateCreated),
			new(App.Lang["Results.Sort.Duration"], ResultsSortMode.Duration),
			new(App.Lang["Results.Sort.Resolution"], ResultsSortMode.Resolution),
			new(App.Lang["Results.Sort.FolderPath"], ResultsSortMode.FolderPath),
			new(App.Lang["Results.Sort.GroupsWithChecked"], ResultsSortMode.GroupsWithCheckedItems),
		};

		public ResultsSortOption SelectedResultsSort {
			get => ResultsSortOptions.FirstOrDefault(o => o.Mode == SettingsFile.Instance.ResultsSortMode) ?? ResultsSortOptions[0];
			set {
				if (value == null || value.Mode == SettingsFile.Instance.ResultsSortMode) return;
				SettingsFile.Instance.ResultsSortMode = value.Mode;
				this.RaisePropertyChanged(nameof(SelectedResultsSort));
				RebuildResultsList();
			}
		}

		public bool ResultsSortDescending {
			get => SettingsFile.Instance.ResultsSortDescending;
			set {
				if (value == SettingsFile.Instance.ResultsSortDescending) return;
				SettingsFile.Instance.ResultsSortDescending = value;
				this.RaisePropertyChanged(nameof(ResultsSortDescending));
				RebuildResultsList();
			}
		}

		/// <summary>Shows the BEST-badged file at the top of each group, ahead of the sort order (#846).</summary>
		public bool ResultsBestFirst {
			get => SettingsFile.Instance.ResultsBestFirst;
			set {
				if (value == SettingsFile.Instance.ResultsBestFirst) return;
				SettingsFile.Instance.ResultsBestFirst = value;
				this.RaisePropertyChanged(nameof(ResultsBestFirst));
				RebuildResultsList();
			}
		}

		/// <summary>
		/// BEST badge tooltip: names the criterion that produced the winner — the ranking
		/// looked arbitrary without it (#839) — and points to where the order is configured.
		/// Null criterion = the group stayed effectively tied through every criterion.
		/// </summary>
		internal static string BestBadgeTooltip(VDF.Core.Utils.QualityRanker.Criterion<DuplicateItemVM>? decidedBy) =>
			decidedBy == null
				? App.Lang["Results.Row.BestTipTied"]
				: string.Format(App.Lang["Results.Row.BestTip"], App.Lang[$"QualityCriteria.{decidedBy.Name}"]);

		GroupSummaryFormats BuildGroupSummaryFormats() => new() {
			GroupTitle = App.Lang["Results.GroupTitle"],
			Files = App.Lang["Results.Summary.Files"],
			SingleFile = App.Lang["Results.Summary.SingleFile"],
			SaveUpTo = App.Lang["Results.Summary.SaveUpTo"],
			OnDisk = App.Lang["Results.Summary.OnDisk"],
			PreviouslyDeleted = App.Lang["Results.Summary.PreviouslyDeleted"],
		};

		static RowSpeechWords BuildRowSpeechWords() => new() {
			Best = App.Lang["Results.Row.Best"],
			AlreadyDeleted = App.Lang["DupList.AlreadyDeleted"],
			Offline = App.Lang["DupList.Offline"],
			AiMatched = App.Lang["A11y.Row.AiMatched"],
			Checked = App.Lang["Comparer.CheckedTag"],
			LanguagesLine = App.Lang["Results.Details.LanguagesLine"],
			SubtitlesLine = App.Lang["Results.Details.SubtitlesLine"],
		};

		/// <summary>Counts the builds, so that a rename notices one that came in between.</summary>
		int resultsBuilds;

		/// <summary>Files a background check did not find, and whether their drives are there.</summary>
		internal sealed class MissingFiles {
			readonly Dictionary<string, bool> readyRoots;
			public HashSet<string> Paths { get; }

			public MissingFiles(IEnumerable<string> paths) {
				Paths = paths.ToHashSet(StringComparer.Ordinal);
				readyRoots = Paths.GroupBy(Root, StringComparer.OrdinalIgnoreCase)
					.ToDictionary(g => g.Key, g => VDF.Core.ScanEngine.IsDriveReady(g.First()), StringComparer.OrdinalIgnoreCase);
			}

			static string Root(string path) => Path.GetPathRoot(path) ?? string.Empty;

			public bool IsDriveReady(string path) =>
				readyRoots.TryGetValue(Root(path), out bool ready) ? ready : VDF.Core.ScanEngine.IsDriveReady(path);
		}

		/// <summary>Files the latest build took as existing without looking, still to be checked.</summary>
		List<(DuplicateItemVM Item, string Path, int TimesForgotten)>? filesToCheck;
		/// <summary>The running background check of those files; completed when none is running.</summary>
		internal Task RememberedFilesCheck { get; private set; } = Task.CompletedTask;
		/// <summary>Test seam for the background check.</summary>
		internal Func<string, bool> RememberedFileExists = File.Exists;
		/// <summary>Test seam for the background check.</summary>
		internal Func<string, bool> IsNetworkDrive = DriveScanPlanner.IsNetworkRoot;

		/// <summary>Rebuilds the flattened list from the current duplicates, filter and sort.</summary>
		/// <param name="inBackground">
		/// For a rebuild the user did not ask for: it keeps the highlighted rows, which decide what
		/// "delete checked" applies to, and starts no check, so the one that applies a check cannot loop.
		/// </param>
		/// <param name="found">What a check found out, so that the UI thread does not look again.</param>
		internal void RebuildResultsList(bool inBackground = false, MissingFiles? found = null) {
			resultsBuilds++;
			var highlighted = inBackground ? GetSelectedDuplicates() : new();
			var scope = inBackground ? HighlightedScope() : null;
			ResultsScrollAnchor.Capture? anchor = ResultsAnchorProvider?.Invoke();
			List<Guid> oldGroupOrder = resultsGroups.ConvertAll(g => g.GroupId);
			object? focusedRow = ResultsFocusedRowProvider?.Invoke();
			int focusedIndex = focusedRow == null ? -1 : ResultsRows.IndexOf(focusedRow);
			// Taken before anything below probes: those answers are fresh.
			var remembered = inBackground
				? null
				: Duplicates.Where(d => d.IsSeenOnDisk).Select(d => (d, d.ItemInfo.Path, d.TimesForgotten)).ToList();
			Func<string, bool> fileExists = found == null ? File.Exists : path => !found.Paths.Contains(path) && File.Exists(path);
			Func<string, bool> driveReady = found == null ? VDF.Core.ScanEngine.IsDriveReady : found.IsDriveReady;
			RebuildGroupsWithOneFileLeft(fileExists, driveReady);
			RebuildGroupsWithAiMatch();
			ApplySizePreferenceIfChanged();
			var result = ResultsListBuilder.Build(new ResultsBuildRequest {
				Items = Duplicates.ToList(),
				FileExists = fileExists,
				DriveReady = driveReady,
				Filter = DuplicatesFilterCore,
				SortMode = SettingsFile.Instance.ResultsSortMode,
				SortDescending = SettingsFile.Instance.ResultsSortDescending,
				BestFirst = SettingsFile.Instance.ResultsBestFirst,
				CollapsedGroups = collapsedResultsGroups,
				ExpandedDetails = expandedResultsDetails,
				PickBest = members => {
					var (keep, decidedBy) = VDF.Core.Utils.QualityRanker.PickKeeperWithReason(
						members.ToList(), ActiveQualityCriteria, d => d.ItemInfo.IsImage);
					return (keep, BestBadgeTooltip(decidedBy));
				},
				Formats = BuildGroupSummaryFormats(),
				SpeechWords = BuildRowSpeechWords(),
			});
			resultsGroups = result.Groups;
			resultsHavePartialClips = result.HasPartialClips;
			ResultsRows.Clear();
			ResultsRows.AddRange(result.Rows);
			if (highlighted.Count > 0)
				ResultsSelectItems?.Invoke(highlighted);
			scopeBeforeRowsWereHidden = scope != null && GetSelectedDuplicates() is { Count: < 2 } left ? (scope, left.FirstOrDefault()) : null;
			this.RaisePropertyChanged(nameof(ResultsShowClipOffsetColumn));
			// The rebuild replaced every row object while the ScrollViewer kept its pixel
			// offset — without restoring the anchor, deleting groups dumps the user at a
			// random position in the list. The anchor row returns to its captured viewport
			// offset, not flush to the top, so the viewport appears to stand still (#862).
			if (anchor is { } a && ResultsScrollAnchor.FindRestoreTarget(a.Row, oldGroupOrder, result.Rows) is { } target)
				ResultsScrollToRow?.Invoke(target, a.ViewportOffsetY);
			if (ResultsFocusKeeper.FindFocusTarget(focusedRow, focusedIndex, result.Rows) is { } focusTarget)
				ResultsFocusRow?.Invoke(focusTarget);
			if (remembered == null) return;
			filesToCheck = remembered.Count > 0 ? remembered : null; // results that are gone need no check
			if (filesToCheck != null && RememberedFilesCheck.IsCompleted)
				RememberedFilesCheck = CheckRememberedFilesAsync();
		}

		/// <summary>
		/// Notices files that disappeared outside the app without the UI thread waiting for the
		/// disk, which can take very long on a network share (#952). Rebuilds during a check
		/// only replace <see cref="filesToCheck"/>, so they add one more pass at most.
		/// </summary>
		async Task CheckRememberedFilesAsync() {
			while (filesToCheck is { } files) {
				filesToCheck = null;
				var (missing, found) = await Task.Run(() => {
					var missing = FindMissing(files);
					return (missing, new MissingFiles(missing.Select(f => f.Path)));
				});
				if (missing.Count == 0) continue;
				// A delete, move or rename is under way: rebuilding now could catch its file half-way.
				while (IsBusy) {
					var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
					void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) {
						if (e.PropertyName == nameof(IsBusy) && !IsBusy) idle.TrySetResult();
					}
					PropertyChanged += OnChanged;
					await idle.Task;
					PropertyChanged -= OnChanged;
				}
				// The results may have been replaced, or the file renamed or moved, meanwhile.
				var current = new HashSet<DuplicateItemVM>(Duplicates, ReferenceEqualityComparer<DuplicateItemVM>.Instance);
				var dropped = new HashSet<string>(StringComparer.Ordinal);
				foreach (var (item, path, timesForgotten) in missing)
					if (item.IsSeenOnDisk && item.ItemInfo.Path == path && item.TimesForgotten == timesForgotten && current.Contains(item)) {
						item.ForgetSeenOnDisk();
						dropped.Add(path);
					}
				found.Paths.IntersectWith(dropped); // another file may have been given one of the names since
				if (dropped.Count > 0)
					RebuildResultsList(inBackground: true, found);
			}
		}

		/// <summary>Checks as many files at once as a scan lists folders on the same drive.</summary>
		List<(DuplicateItemVM Item, string Path, int TimesForgotten)> FindMissing(List<(DuplicateItemVM Item, string Path, int TimesForgotten)> files) {
			var missing = new ConcurrentBag<(DuplicateItemVM Item, string Path, int TimesForgotten)>();
			var mountRoots = DriveScanPlanner.SnapshotMountRoots();
			foreach (var drive in files.GroupBy(f => DriveScanPlanner.GetRootKey(f.Path, mountRoots))) {
				int parallelism = ScanEngine.FolderWalkParallelism(IsNetworkDrive(drive.Key), SettingsFile.Instance.MaxDegreeOfParallelism);
				Parallel.ForEach(drive, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, file => {
					if (!RememberedFileExists(file.Path))
						missing.Add(file);
				});
			}
			return missing.ToList();
		}

		/// <summary>Refreshes the results list after filter/sort/list changes.</summary>
		internal void RefreshResultsView() => RebuildResultsList();

		/// <summary>Builds the results list from scratch (scan done, import).</summary>
		void BuildActiveResultsView(bool resetSessionStats = true) {
			RebuildResultsList();
			if (resetSessionStats)
				TotalSizeRemovedInternal = 0;
		}

		public ReactiveCommand<ResultsGroupHeader, Unit> ToggleGroupCollapsedCommand => ReactiveCommand.Create<ResultsGroupHeader>(header => {
			if (header == null) return;
			if (!collapsedResultsGroups.Remove(header.GroupId))
				collapsedResultsGroups.Add(header.GroupId);
			RebuildResultsList();
		});

		/// <summary>Expands/collapses the per-file details panel under a row (Tier 2 metadata).</summary>
		public ReactiveCommand<DuplicateItemVM, Unit> ToggleItemDetailsCommand => ReactiveCommand.Create<DuplicateItemVM>(item => {
			if (item == null) return;
			if (!expandedResultsDetails.Remove(item))
				expandedResultsDetails.Add(item);
			RebuildResultsList();
		});

		public ReactiveCommand<DuplicateItemVM, Unit> CopyItemDetailsCommand => ReactiveCommand.CreateFromTask<DuplicateItemVM>(async item => {
			if (item == null) return;
			if (ApplicationHelpers.MainWindow.Clipboard is { } clipboard)
				await clipboard.SetTextAsync(ResultsBadgeRules.BuildDetailsText(item.ItemInfo));
		});

		public ReactiveCommand<Unit, Unit> DismissResultsHintCommand => ReactiveCommand.Create(() => {
			SettingsFile.Instance.ResultsHintDismissed = true;
		});

		public ReactiveCommand<ResultsGroupHeader, Unit> CompareGroupHeaderCommand => ReactiveCommand.Create<ResultsGroupHeader>(header => {
			if (header != null) CompareGroup(header.GroupId);
		});

		/// <summary>Every metadata tag of the group's files side by side (#926), read on demand.</summary>
		public ReactiveCommand<ResultsGroupHeader, Unit> CompareMetadataOfGroupHeaderCommand => ReactiveCommand.Create<ResultsGroupHeader>(header => {
			if (header == null) return;
			var members = MetadataCompareMembers(header.GroupId);
			if (members.Count == 0) return;
			var vm = new MetadataCompareVM(members, Views.MetadataCompareWindow.LocalizedTexts());
			if (ShowMetadataCompare != null) ShowMetadataCompare(vm);
			else new Views.MetadataCompareWindow(vm).Show();
		});

		/// <summary>Test seam: receives the comparison instead of a window being opened.</summary>
		internal Action<MetadataCompareVM>? ShowMetadataCompare;

		/// <summary>The group's files in the order the results list shows them.</summary>
		internal List<DuplicateItemVM> MetadataCompareMembers(Guid groupId) {
			var shown = ResultsRows.OfType<ResultsItemRow>().Where(r => r.Item.ItemInfo.GroupId == groupId).Select(r => r.Item).ToList();
			return shown.Count > 0 ? shown : Duplicates.Where(d => d.ItemInfo.GroupId == groupId).ToList();
		}

		public ReactiveCommand<ResultsGroupHeader, Unit> KeepBestInGroupHeaderCommand => ReactiveCommand.Create<ResultsGroupHeader>(header => {
			if (header != null) KeepBestInGroup(header.GroupId);
		});

		public ReactiveCommand<ResultsGroupHeader, Unit> CheckAllInGroupHeaderCommand => ReactiveCommand.Create<ResultsGroupHeader>(header => {
			if (header != null) CheckAllInGroup(header.GroupId);
		});

		public ReactiveCommand<ResultsGroupHeader, Unit> MarkGroupHeaderNotAMatchCommand => ReactiveCommand.CreateFromTask<ResultsGroupHeader>(async header => {
			if (header != null) await MarkGroupAsNotAMatch(header.GroupId);
		});

		/// <summary>From the menu of a row: all highlighted groups when the row is one of the highlighted ones, else its own.</summary>
		public ReactiveCommand<ResultsItemRow, Unit> MarkRowNotAMatchCommand => ReactiveCommand.CreateFromTask<ResultsItemRow>(async row => {
			if (row == null) return;
			var selected = GetSelectedDuplicates();
			await MarkGroupsAsNotAMatch(selected.Contains(row.Item)
				? selected.Select(d => d.ItemInfo.GroupId)
				: [row.Item.ItemInfo.GroupId]);
		});

		public ReactiveCommand<ResultsGroupHeader, Unit> LoadThumbnailsForGroupHeaderCommand => ReactiveCommand.CreateFromTask<ResultsGroupHeader>(async header => {
			if (header == null) return;
			var items = Duplicates.Where(d => d.ItemInfo.GroupId == header.GroupId).Select(d => d.ItemInfo).ToList();
			if (items.Count == 0) return;
			SyncCoreSettings();
			await LoadThumbnailsAsync(items);
		});

		public ReactiveCommand<Unit, Unit> ToggleResultsDensityCommand => ReactiveCommand.Create(() => {
			SettingsFile.Instance.ResultsCompactRows = !SettingsFile.Instance.ResultsCompactRows;
		});

		/// <summary>Group navigation for the flattened view.</summary>
		Guid? NavigateGroupNewView(bool forward, Guid? fromGroupId = null) {
			if (resultsGroups.Count == 0) return null;

			Guid? referenceGroupId = fromGroupId ?? GetSelectedDuplicateItem()?.ItemInfo.GroupId;
			int currentIndex = -1;
			if (referenceGroupId.HasValue)
				currentIndex = resultsGroups.FindIndex(g => g.GroupId == referenceGroupId.Value);

			int targetIndex = forward
				? (currentIndex + 1 < resultsGroups.Count ? currentIndex + 1 : 0)
				: (currentIndex - 1 >= 0 ? currentIndex - 1 : resultsGroups.Count - 1);

			var target = resultsGroups[targetIndex];
			if (target.IsCollapsed) {
				collapsedResultsGroups.Remove(target.GroupId);
				RebuildResultsList();
				target = resultsGroups.FirstOrDefault(g => g.GroupId == target.GroupId) ?? target;
			}
			var firstRow = target.Rows.FirstOrDefault();
			if (firstRow == null) return null;
			NewResultsSelectAndScrollTo?.Invoke(firstRow);
			return target.GroupId;
		}
	}
}
