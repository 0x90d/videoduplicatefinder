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
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ReactiveUI;
using VDF.Core.FFTools;
using VDF.GUI.Data;
using VDF.GUI.Utils;

namespace VDF.GUI.ViewModels {
	// Persisted numerically in Settings.json — append new modes, never reorder.
	public enum CompareMode { Single, Swipe, SideBySide, Stacked }
	public sealed class ThumbnailComparerVM : ReactiveObject {
		public ObservableCollection<LargeThumbnailDuplicateItem> Items { get; }

		LargeThumbnailDuplicateItem? _selectedItemA;
		public LargeThumbnailDuplicateItem? SelectedItemA {
			get => _selectedItemA;
			set {
				if (_selectedItemA == value) return;
				this.RaiseAndSetIfChanged(ref _selectedItemA, value);
				OnSelectionChanged();
			}
		}

		LargeThumbnailDuplicateItem? _selectedItemB;
		public LargeThumbnailDuplicateItem? SelectedItemB {
			get => _selectedItemB;
			set {
				if (_selectedItemB == value) return;
				this.RaiseAndSetIfChanged(ref _selectedItemB, value);
				OnSelectionChanged();
			}
		}

		public Bitmap? ImageA { get; set => this.RaiseAndSetIfChanged(ref field, value); }

		public Bitmap? ImageB { get; set => this.RaiseAndSetIfChanged(ref field, value); }
		/// <summary>Shown under the left file's name, so never the right file's picture while the left one has none.</summary>
		public Bitmap? ImageSingle => SelectedItemA is null ? ImageB : ImageA;

		public ReadOnlyObservableCollection<CompareMode> CompareModes { get; }
		readonly ObservableCollection<CompareMode> compareModes = new();
		CompareMode _selectedCompareMode = SettingsFile.Instance.ThumbnailComparerMode;
		public CompareMode SelectedCompareMode {
			get => _selectedCompareMode;
			set {
				bool forced = false;
				if ((value != CompareMode.Single) && (SelectedItemA is null || SelectedItemB is null)) {
					ShowMessage(App.Lang["ThumbnailComparerDialog.SelectTwoElementsMessage"]);
					value = CompareMode.Single;
					forced = true;
				}
				this.RaiseAndSetIfChanged(ref _selectedCompareMode, value);
				if (!forced)
					SettingsFile.Instance.ThumbnailComparerMode = value;
				this.RaisePropertyChanged(nameof(IsSwipe));
				this.RaisePropertyChanged(nameof(IsSideBySide));
				this.RaisePropertyChanged(nameof(IsStacked));
				this.RaisePropertyChanged(nameof(IsSingle));
				this.RaisePropertyChanged(nameof(IsDualView));
				this.RaisePropertyChanged(nameof(SwipeHintVisible));
				UpdateImages();
			}
		}

		public bool IsLoadingThumbnails { get; set => this.RaiseAndSetIfChanged(ref field, value); }

		public double LoadProgress { get; set => this.RaiseAndSetIfChanged(ref field, value); }
		public string LoadProgressText => $"{Math.Round(LoadProgress * 100)}%";

		public string? UserMessage { get; set => this.RaiseAndSetIfChanged(ref field, value); }

		public bool IsMessageVisible { get; set => this.RaiseAndSetIfChanged(ref field, value); }

		/// <summary>
		/// Every message shown, for the window to say to a screen reader: the toast never takes
		/// focus and is gone after a moment, so "Checked: file" and "No more groups" were
		/// for the eye only.
		/// </summary>
		public event Action<string>? MessageShown;

		CancellationTokenSource? _messageCts;
		public void ShowMessage(string msg, int millis = 3000) {
			_messageCts?.Cancel();
			_messageCts = new CancellationTokenSource();
			UserMessage = msg;
			IsMessageVisible = true;
			MessageShown?.Invoke(msg);
			var token = _messageCts.Token;
			_ = Task.Run(async () => {
				try {
					await Task.Delay(millis, token);
					RxSchedulers.MainThreadScheduler.Schedule(() => IsMessageVisible = false);
				}
				catch { }
			});
		}

		public bool IsSwipe => SelectedCompareMode == CompareMode.Swipe;
		public bool IsSideBySide => SelectedCompareMode == CompareMode.SideBySide;
		public bool IsStacked => SelectedCompareMode == CompareMode.Stacked;
		public bool IsSingle => SelectedCompareMode == CompareMode.Single;
		// True for SideBySide or Stacked (both show two images with labels)
		public bool IsDualView => IsSideBySide || IsStacked;
		public bool SwipeHintVisible => IsSwipe;

		public double ModeSliderValue {
			get;
			set {
				this.RaiseAndSetIfChanged(ref field, value);
				Recalc();
			}
		} = 0.5;

		// --- Highlight differences (red boxes around regions where A and B differ) ---

		public bool HighlightDifferences {
			get;
			set {
				this.RaiseAndSetIfChanged(ref field, value);
				SettingsFile.Instance.ThumbnailComparerHighlightDifferences = value;
			}
		} = SettingsFile.Instance.ThumbnailComparerHighlightDifferences;

		public double DiffSensitivity {
			get;
			set {
				this.RaiseAndSetIfChanged(ref field, value);
				SettingsFile.Instance.ThumbnailComparerDiffSensitivity = value;
			}
		} = SettingsFile.Instance.ThumbnailComparerDiffSensitivity;

		// Transparent bitmap with the region outlines; rendered as a second
		// Stretch=Uniform Image over each pane, so it tracks zoom/pan for free.
		public Bitmap? DiffOverlay { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

		public bool IsComputingDiff { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

		CancellationTokenSource? _diffCts;

		internal static bool ShouldComputeDiff(bool highlightOn, bool hasImageA, bool hasImageB) =>
			highlightOn && hasImageA && hasImageB;

		void UpdateDiffOverlay() {
			_diffCts?.Cancel();
			_diffCts = null;
			var imgA = ImageA;
			var imgB = ImageB;
			if (!ShouldComputeDiff(HighlightDifferences, imgA != null, imgB != null)) {
				DiffOverlay = null;
				IsComputingDiff = false;
				return;
			}
			var sensitivity = DiffSensitivity;
			var cts = new CancellationTokenSource();
			_diffCts = cts;
			IsComputingDiff = true;
			_ = Task.Run(() => {
				Bitmap? overlay = null;
				try {
					overlay = DiffOverlayRenderer.Render(imgA!, imgB!, sensitivity);
				}
				catch { /* unreadable pixels — reported below as unavailable */ }
				if (cts.IsCancellationRequested) return;
				RxSchedulers.MainThreadScheduler.Schedule(() => {
					if (!ReferenceEquals(_diffCts, cts)) return;
					_diffCts = null;
					IsComputingDiff = false;
					DiffOverlay = overlay;
					if (overlay is null && HighlightDifferences)
						ShowMessage(App.Lang["ThumbnailComparerDialog.DiffFailed"]);
				});
			});
		}

		// --- Frame stepping (works in ALL modes) ---

		public bool ShowFrameControls {
			get;
			private set => this.RaiseAndSetIfChanged(ref field, value);
		}

		// Only show position slider when there are multiple base positions to choose from
		public bool ShowPositionControls {
			get;
			private set => this.RaiseAndSetIfChanged(ref field, value);
		}

		// Selects which pre-extracted thumbnail position to start from
		public int BaseThumbnailIndex {
			get;
			set {
				this.RaiseAndSetIfChanged(ref field, Math.Clamp(value, 0, Math.Max(BaseThumbnailIndexMax, 0)));
				StepA = 0;
				StepB = 0;
				UpdateStripCurrent();
			}
		}

		public int BaseThumbnailIndexMax {
			get;
			private set => this.RaiseAndSetIfChanged(ref field, value);
		}

		// Independent frame step for A
		public int StepA {
			get;
			set {
				this.RaiseAndSetIfChanged(ref field, value);
				UpdateFrameImages();
			}
		}

		// Independent frame step for B
		public int StepB {
			get;
			set {
				this.RaiseAndSetIfChanged(ref field, value);
				UpdateFrameImages();
			}
		}

		// Display labels (visible in ALL modes)
		public string FrameLabelA { get; set => this.RaiseAndSetIfChanged(ref field, value); } = string.Empty;

		public string FrameLabelB { get; set => this.RaiseAndSetIfChanged(ref field, value); } = string.Empty;

		public bool IsExtractingFrame { get; set => this.RaiseAndSetIfChanged(ref field, value); }

		public double Zoom { get; set => this.RaiseAndSetIfChanged(ref field, value); } = 1.0;

		public double PanOffsetX { get; set => this.RaiseAndSetIfChanged(ref field, value); }

		public double PanOffsetY { get; set => this.RaiseAndSetIfChanged(ref field, value); }

		public ReactiveCommand<Unit, Unit> FitToViewCommand { get; }
		public ReactiveCommand<Unit, Unit> ResetZoomCommand { get; }
		public ReactiveCommand<Unit, Unit> ZoomInCommand { get; }
		public ReactiveCommand<Unit, Unit> ZoomOutCommand { get; }

		public ReactiveCommand<Unit, Unit> PrevBaseCommand { get; }
		public ReactiveCommand<Unit, Unit> NextBaseCommand { get; }
		public ReactiveCommand<Unit, Unit> StepAMinusCommand { get; }
		public ReactiveCommand<Unit, Unit> StepAPlusCommand { get; }
		public ReactiveCommand<Unit, Unit> StepBMinusCommand { get; }
		public ReactiveCommand<Unit, Unit> StepBPlusCommand { get; }
		public ReactiveCommand<Unit, Unit> ResetStepsCommand { get; }

		public double DisplayWidth { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
		public double DisplayHeight { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
		public double LeftOffset { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
		public double TopOffset { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

		public Geometry? SwipeClip { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

		public Thickness SeparatorMargin => new(SeparatorX, TopOffset, 0, 0);
		public double SeparatorX {
			get;
			private set { this.RaiseAndSetIfChanged(ref field, value); this.RaisePropertyChanged(nameof(SeparatorMargin)); }
		}

		public double SeparatorY {
			get;
			private set => this.RaiseAndSetIfChanged(ref field, value);
		}

		public double ViewportWidth {
			get;
			set { this.RaiseAndSetIfChanged(ref field, value); Recalc(); }
		}

		public double ViewportHeight {
			get;
			set { this.RaiseAndSetIfChanged(ref field, value); Recalc(); }
		}

		CancellationTokenSource? _frameExtractCts;
		CancellationTokenSource? _loadCts;

		readonly Func<Guid, bool, (Guid GroupId, List<LargeThumbnailDuplicateItem> Items)?>? _groupNavigator;
		readonly Func<Guid, (int Index, int Total)?>? _groupPosition;
		Guid? _currentGroupId;
		public bool CanNavigateGroups => _groupNavigator != null && _currentGroupId.HasValue;

		public ReactiveCommand<Unit, Unit>? PreviousGroupCommand { get; }
		public ReactiveCommand<Unit, Unit>? NextGroupCommand { get; }
		public ReactiveCommand<Unit, Unit> CancelThumbnailLoadingCommand { get; }

		/// <summary>
		/// Stops the thumbnail load and any frame extraction. Wired to the loading
		/// overlay's Cancel button and to window close, so an expensive load (many
		/// items, slow disk) can neither trap the user in the overlay nor keep
		/// FFmpeg busy after the window is gone.
		/// </summary>
		public void CancelBackgroundWork() {
			_loadCts?.Cancel();
			_frameExtractCts?.Cancel();
			_diffCts?.Cancel();
		}

		public ThumbnailComparerVM(List<LargeThumbnailDuplicateItem> duplicateItemVMs)
			: this(duplicateItemVMs, null, null, null) { }

		[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = MainWindowVM.WhenAnyValueTrimJustification)]
		public ThumbnailComparerVM(
			List<LargeThumbnailDuplicateItem> duplicateItemVMs,
			Guid? currentGroupId,
			Func<Guid, bool, (Guid GroupId, List<LargeThumbnailDuplicateItem> Items)?>? groupNavigator,
			Func<Guid, (int Index, int Total)?>? groupPosition = null) {
			Items = new(duplicateItemVMs);
			_currentGroupId = currentGroupId;
			_groupNavigator = groupNavigator;
			_groupPosition = groupPosition;

			// A settings file written by a build that had more modes may carry an
			// out-of-range value; fall back instead of showing a blank canvas.
			if ((uint)_selectedCompareMode > (uint)CompareMode.Stacked)
				_selectedCompareMode = CompareMode.SideBySide;

			var modes = new ObservableCollection<CompareMode> {
				CompareMode.Single, CompareMode.Swipe, CompareMode.SideBySide, CompareMode.Stacked
			};
			foreach (var mode in modes)
				compareModes.Add(mode);
			CompareModes = new ReadOnlyObservableCollection<CompareMode>(compareModes);

			this.WhenAnyValue(vm => vm.ModeSliderValue, vm => vm.SelectedCompareMode, vm => vm.ImageA, vm => vm.ImageB)
				.Throttle(TimeSpan.FromMilliseconds(16))
				.ObserveOn(RxSchedulers.MainThreadScheduler)
				.Subscribe(_ => Recalc());

			// Sensitivity drags and frame steps land here throttled, so the pixel work
			// (a background Task per recompute) never queues up behind a slider.
			this.WhenAnyValue(vm => vm.HighlightDifferences, vm => vm.ImageA, vm => vm.ImageB, vm => vm.DiffSensitivity)
				.Throttle(TimeSpan.FromMilliseconds(120))
				.ObserveOn(RxSchedulers.MainThreadScheduler)
				.Subscribe(_ => UpdateDiffOverlay());

			FitToViewCommand = ReactiveCommand.Create(() => { Zoom = 1.0; PanOffsetX = 0; PanOffsetY = 0; });
			ResetZoomCommand = ReactiveCommand.Create(() => { Zoom = 1.0; PanOffsetX = 0; PanOffsetY = 0; });
			ZoomInCommand = ReactiveCommand.Create(() => { Zoom = Math.Min(Zoom * 1.25, 8.0); });
			ZoomOutCommand = ReactiveCommand.Create(() => { Zoom = Math.Max(Zoom / 1.25, 0.1); });

			PrevBaseCommand = ReactiveCommand.Create(() => { if (BaseThumbnailIndex > 0) BaseThumbnailIndex--; });
			NextBaseCommand = ReactiveCommand.Create(() => { if (BaseThumbnailIndex < BaseThumbnailIndexMax) BaseThumbnailIndex++; });
			StepAMinusCommand = ReactiveCommand.Create(() => { StepA--; });
			StepAPlusCommand = ReactiveCommand.Create(() => { StepA++; });
			StepBMinusCommand = ReactiveCommand.Create(() => { StepB--; });
			StepBPlusCommand = ReactiveCommand.Create(() => { StepB++; });
			ResetStepsCommand = ReactiveCommand.Create(() => { StepA = 0; StepB = 0; });

			if (_groupNavigator != null && _currentGroupId.HasValue) {
				PreviousGroupCommand = ReactiveCommand.Create(() => SwitchGroup(forward: false));
				NextGroupCommand = ReactiveCommand.Create(() => SwitchGroup(forward: true));
			}

			KeepLeftCommand = ReactiveCommand.Create(() => ApplyDecision(CullingPairFlow.Decision.KeepLeft));
			KeepRightCommand = ReactiveCommand.Create(() => ApplyDecision(CullingPairFlow.Decision.KeepRight));
			SkipPairCommand = ReactiveCommand.Create(() => ApplyDecision(CullingPairFlow.Decision.Skip));
			NotAMatchCommand = ReactiveCommand.CreateFromTask(NotAMatchAsync);
			ToggleZoomCommand = ReactiveCommand.Create(() => {
				if (Math.Abs(Zoom - 1.0) < 0.01) {
					Zoom = 2.0;
				}
				else {
					Zoom = 1.0;
					PanOffsetX = 0;
					PanOffsetY = 0;
				}
			});
			StepBothMinusCommand = ReactiveCommand.Create(() => StepBoth(-1));
			StepBothPlusCommand = ReactiveCommand.Create(() => StepBoth(1));
			SelectBasePositionCommand = ReactiveCommand.Create<FrameStripEntry>(entry => {
				if (entry != null) BaseThumbnailIndex = entry.Index;
			});
			CancelThumbnailLoadingCommand = ReactiveCommand.Create(CancelBackgroundWork);
			UpdateGroupInfo();
		}

		void SwitchGroup(bool forward) {
			if (_groupNavigator is null || _currentGroupId is null || _isMarking) return;
			var result = _groupNavigator(_currentGroupId.Value, forward);
			if (result is null) return;
			ApplyGroupResult(result.Value);
		}

		void ApplyGroupResult((Guid GroupId, List<LargeThumbnailDuplicateItem> Items) result) {
			// Cancel any in-flight thumbnail / frame work for the previous group
			_loadCts?.Cancel();
			_frameExtractCts?.Cancel();
			IsExtractingFrame = false;

			_suppressSelectionUpdates = true;
			try {
				_selectedItemA = null;
				_selectedItemB = null;
				this.RaisePropertyChanged(nameof(SelectedItemA));
				this.RaisePropertyChanged(nameof(SelectedItemB));

				Items.Clear();
				foreach (var item in result.Items)
					Items.Add(item);
			}
			finally {
				_suppressSelectionUpdates = false;
			}

			_currentGroupId = result.GroupId;
			ImageA = null;
			ImageB = null;
			this.RaisePropertyChanged(nameof(ImageSingle));
			UpdateGroupInfo();

			_ = LoadThumbnailsAsync(); // awaited, it would keep the command running and its button disabled
		}

		// ---------- keyboard-first culling (redesign stage 4) ----------

		public ReactiveCommand<Unit, Unit> KeepLeftCommand { get; }
		public ReactiveCommand<Unit, Unit> KeepRightCommand { get; }
		public ReactiveCommand<Unit, Unit> SkipPairCommand { get; }
		public ReactiveCommand<Unit, Unit> NotAMatchCommand { get; }
		public ReactiveCommand<Unit, Unit> ToggleZoomCommand { get; }
		public ReactiveCommand<Unit, Unit> StepBothMinusCommand { get; }
		public ReactiveCommand<Unit, Unit> StepBothPlusCommand { get; }
		public ReactiveCommand<FrameStripEntry, Unit> SelectBasePositionCommand { get; }

		CullingPairFlow? _pairFlow;

		public string GroupInfoText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = string.Empty;
		public string PairInfoText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = string.Empty;
		public string SimilarityText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = string.Empty;
		public bool HasSimilarity => !string.IsNullOrEmpty(SimilarityText);

		public ObservableCollection<MetaChip> LeftChips { get; } = new();
		public ObservableCollection<MetaChip> RightChips { get; } = new();
		public ObservableCollection<FrameStripEntry> StripA { get; } = new();
		public ObservableCollection<FrameStripEntry> StripB { get; } = new();

		public bool IsLeftBest { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
		public bool IsRightBest { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

		void StepBoth(int frames) {
			if (IsLoadingThumbnails) return; // each step reads the file, next to those being loaded
			StepA += frames;
			StepB += frames;
		}

		void ApplyDecision(CullingPairFlow.Decision decision) {
			if (_pairFlow is null || Items.Count < 2 || _isMarking) return;
			if (decision != CullingPairFlow.Decision.Skip && SelectedItemA != null && SelectedItemA == SelectedItemB) {
				// The walk is still at the pair before: it would check a file that is not shown.
				ShowMessage(App.Lang["Comparer.SameFileMessage"]);
				return;
			}
			var step = _pairFlow.Advance(decision);

			if (step.CheckIndex >= 0 && step.CheckIndex < Items.Count) {
				Items[step.CheckIndex].Item.Checked = true;
				ShowMessage(string.Format(App.Lang["Comparer.CheckedMessage"], Items[step.CheckIndex].FileName), 1600);
			}
			if (step.KeepIndex >= 0 && step.KeepIndex < Items.Count)
				Items[step.KeepIndex].Item.Checked = false;

			if (step.GroupFinished) {
				if (CanNavigateGroups)
					SwitchGroup(forward: true);
				else
					ShowMessage(App.Lang["Comparer.NoMoreGroups"]);
				return;
			}
			SetPairSelection(_pairFlow.LeftIndex, _pairFlow.RightIndex);
		}

		// The marked group leaves the results before the mark is saved: nothing can go on from it until then.
		bool _isMarking;

		async Task NotAMatchAsync() {
			if (_currentGroupId is null || _isMarking) return;
			var gid = _currentGroupId.Value;
			// Capture the neighbor BEFORE the group disappears from the results list.
			var next = _groupNavigator?.Invoke(gid, true);
			_isMarking = true;
			try {
				await ApplicationHelpers.MainWindowDataContext.MarkGroupAsNotAMatch(gid);
			}
			finally {
				_isMarking = false;
			}
			if (next is null || next.Value.GroupId == gid) {
				ShowMessage(App.Lang["Comparer.NoMoreGroups"]);
				return;
			}
			ApplyGroupResult(next.Value);
		}

		void SetPairSelection(int left, int right) {
			if (left < 0 || right < 0 || left >= Items.Count || right >= Items.Count) return;
			_suppressSelectionUpdates = true;
			try {
				SelectedItemA = Items[left];
				SelectedItemB = Items[right];
			}
			finally {
				_suppressSelectionUpdates = false;
			}
			UpdateShowFrameControls();
			UpdateImages();
			UpdateCullingInfo();
		}

		void UpdateGroupInfo() {
			var pos = _currentGroupId is Guid gid ? _groupPosition?.Invoke(gid) : null;
			GroupInfoText = pos is { } p
				? string.Format(App.Lang["Comparer.GroupInfo"], p.Index, p.Total)
				: string.Empty;
		}

		void UpdateCullingInfo() {
			if (_pairFlow is { PairCount: > 0 })
				PairInfoText = string.Format(App.Lang["Comparer.PairInfo"], _pairFlow.PairNumber, _pairFlow.PairCount, Items.Count);
			else
				PairInfoText = string.Empty;

			var sim = SelectedItemB?.Item.ItemInfo.Similarity;
			SimilarityText = sim is float s and > 0 ? ResultsBadgeRules.FormatSimilarity(s, CultureInfo.CurrentCulture) : string.Empty;
			this.RaisePropertyChanged(nameof(HasSimilarity));

			IsLeftBest = SelectedItemA?.IsGroupBest == true;
			IsRightBest = SelectedItemB?.IsGroupBest == true;

			LeftChips.Clear();
			RightChips.Clear();
			var a = SelectedItemA?.Item.ItemInfo;
			var b = SelectedItemB?.Item.ItemInfo;
			if (a != null)
				foreach (var chip in ComparerChips.Build(a, b))
					LeftChips.Add(chip);
			if (b != null)
				foreach (var chip in ComparerChips.Build(b, a))
					RightChips.Add(chip);

			RebuildStrips();
		}

		void RebuildStrips() {
			StripA.Clear();
			StripB.Clear();
			FillStrip(StripA, SelectedItemA);
			FillStrip(StripB, SelectedItemB);
		}

		void FillStrip(ObservableCollection<FrameStripEntry> strip, LargeThumbnailDuplicateItem? item) {
			if (item == null || item.Item.ItemInfo.IsImage || item.Frames is not { Count: >= 2 } frames) return;
			for (int i = 0; i < frames.Count; i++)
				strip.Add(new FrameStripEntry(frames[i], i) { IsCurrent = i == BaseThumbnailIndex });
		}

		void UpdateStripCurrent() {
			foreach (var entry in StripA)
				entry.IsCurrent = entry.Index == BaseThumbnailIndex;
			foreach (var entry in StripB)
				entry.IsCurrent = entry.Index == BaseThumbnailIndex;
		}

		bool _suppressSelectionUpdates;

		public void AssignDefaultSelections() {
			_pairFlow = new CullingPairFlow(Items.Count);
			_suppressSelectionUpdates = true;
			try {
				if (Items.Count >= 2) {
					SelectedItemA = Items[_pairFlow.LeftIndex];
					SelectedItemB = Items[_pairFlow.RightIndex];
				}
				else if (Items.Count == 1) {
					SelectedItemA = Items[0];
				}
			}
			finally {
				_suppressSelectionUpdates = false;
			}
			UpdateShowFrameControls();
			UpdateImages();
			UpdateCullingInfo();
		}

		void OnSelectionChanged() {
			if (_suppressSelectionUpdates) return;
			// A manual pick re-anchors the culling walk at the chosen pair.
			int left = SelectedItemA != null ? Items.IndexOf(SelectedItemA) : -1;
			int right = SelectedItemB != null ? Items.IndexOf(SelectedItemB) : -1;
			_pairFlow?.SetPair(left, right);
			UpdateShowFrameControls();
			UpdateImages();
			UpdateCullingInfo();
		}

		// Dual modes need two SELECTED items, not two loaded bitmaps: thumbnails load
		// asynchronously, so keying off ImageA/ImageB knocked the dropdown back to
		// Single whenever a mode was picked while thumbnails were still loading.
		internal static bool ShouldForceSingleView(CompareMode mode, bool hasSelectionA, bool hasSelectionB) =>
			mode != CompareMode.Single && (!hasSelectionA || !hasSelectionB);

		// Auto-fallback to Single when only one image is available. Must not write to
		// settings — otherwise the persisted user preference gets clobbered on every open.
		void ForceSingleViewWithoutPersist() {
			if (_selectedCompareMode == CompareMode.Single) return;
			this.RaiseAndSetIfChanged(ref _selectedCompareMode, CompareMode.Single, nameof(SelectedCompareMode));
			this.RaisePropertyChanged(nameof(IsSwipe));
			this.RaisePropertyChanged(nameof(IsSideBySide));
			this.RaisePropertyChanged(nameof(IsStacked));
			this.RaisePropertyChanged(nameof(IsSingle));
			this.RaisePropertyChanged(nameof(IsDualView));
			this.RaisePropertyChanged(nameof(SwipeHintVisible));
		}

		void UpdateShowFrameControls() {
			if (IsLoadingThumbnails) {
				// Too few frames so far to go by: the position would be lost on every new group.
				ShowFrameControls = false;
				ShowPositionControls = false;
				return;
			}
			var a = SelectedItemA;
			var b = SelectedItemB;
			bool hasVideoA = a != null && !a.Item.ItemInfo.IsImage && a.Frames.Count > 0;
			bool hasVideoB = b != null && !b.Item.ItemInfo.IsImage && b.Frames.Count > 0;
			ShowFrameControls = hasVideoA || hasVideoB;

			int maxA = hasVideoA ? a!.Frames.Count : 0;
			int maxB = hasVideoB ? b!.Frames.Count : 0;
			if (maxA > 0 && maxB > 0)
				BaseThumbnailIndexMax = Math.Min(maxA, maxB) - 1;
			else if (maxA > 0)
				BaseThumbnailIndexMax = maxA - 1;
			else if (maxB > 0)
				BaseThumbnailIndexMax = maxB - 1;
			else
				BaseThumbnailIndexMax = 0;

			if (BaseThumbnailIndex > BaseThumbnailIndexMax)
				BaseThumbnailIndex = BaseThumbnailIndexMax;

			ShowPositionControls = BaseThumbnailIndexMax > 0;
		}

		void UpdateImages() {
			if (ShowFrameControls) {
				UpdateFrameImages();
			}
			else {
				// While a group loads, the position kept from the one before counts for what is there.
				int index = ShownIndex();
				ImageA = GetItemFrameSync(SelectedItemA, index, 0);
				ImageB = GetItemFrameSync(SelectedItemB, index, 0);
			}

			if (ShouldForceSingleView(SelectedCompareMode, SelectedItemA is not null, SelectedItemB is not null))
				ForceSingleViewWithoutPersist();

			this.RaisePropertyChanged(nameof(ImageSingle));
			UpdateFrameLabels();
			Recalc();
		}

		/// <summary>The position both sides have a frame for: while a group loads, the one kept may be past it.</summary>
		int ShownIndex() {
			int index = BaseThumbnailIndex;
			foreach (var item in new[] { SelectedItemA, SelectedItemB })
				if (item is { Thumbnail: not null, Frames.Count: > 0 })
					index = Math.Min(index, item.Frames.Count - 1);
			return index;
		}

		Bitmap? GetItemFrameSync(LargeThumbnailDuplicateItem? item, int baseIdx, int step) {
			if (item == null) return null;
			if (item.Item.ItemInfo.IsImage || item.Frames.Count == 0)
				return item.Thumbnail;
			if (step == 0)
				return item.GetFrame(baseIdx) ?? item.Thumbnail;
			return item.GetCachedOffsetFrame(baseIdx, step) ?? item.GetFrame(baseIdx) ?? item.Thumbnail;
		}

		void UpdateFrameImages() {
			// Invalidate work started for the previous selection, base frame or offsets.
			// A stale extraction may still complete and populate its cache, but must
			// not touch the UI anymore.
			_frameExtractCts?.Cancel();
			_frameExtractCts = null;
			IsExtractingFrame = false;

			var baseIdx = ShownIndex();
			var itemA = SelectedItemA;
			var itemB = SelectedItemB;
			var stepA = StepA;
			var stepB = StepB;

			bool isVideoA = itemA != null && !itemA.Item.ItemInfo.IsImage && itemA.Frames.Count > 0;
			bool isVideoB = itemB != null && !itemB.Item.ItemInfo.IsImage && itemB.Frames.Count > 0;

			// Show cached/base frames immediately
			ImageA = GetItemFrameSync(itemA, baseIdx, isVideoA ? stepA : 0);
			ImageB = GetItemFrameSync(itemB, baseIdx, isVideoB ? stepB : 0);
			this.RaisePropertyChanged(nameof(ImageSingle));

			bool needExtractA = isVideoA && stepA != 0 && itemA!.GetCachedOffsetFrame(baseIdx, stepA) == null;
			bool needExtractB = isVideoB && stepB != 0 && itemB!.GetCachedOffsetFrame(baseIdx, stepB) == null;

			if (!needExtractA && !needExtractB) {
				UpdateFrameLabels();
				return;
			}

			var cts = new CancellationTokenSource();
			_frameExtractCts = cts;
			IsExtractingFrame = true;

			// Cancellation alone is not enough: a completed extraction that was
			// superseded (new selection, base frame or step) races the UI-thread
			// schedule against the next request, so re-check every input too.
			bool IsStillCurrentRequest() =>
				!cts.IsCancellationRequested &&
				ReferenceEquals(_frameExtractCts, cts) &&
				ReferenceEquals(SelectedItemA, itemA) &&
				ReferenceEquals(SelectedItemB, itemB) &&
				ShownIndex() == baseIdx &&
				StepA == stepA &&
				StepB == stepB;

			_ = Task.Run(() => {
				try {
					Bitmap? bmpA = needExtractA ? itemA!.ExtractFrameAtOffset(baseIdx, stepA) : null;
					if (cts.IsCancellationRequested) return;
					Bitmap? bmpB = needExtractB ? itemB!.ExtractFrameAtOffset(baseIdx, stepB) : null;
					if (cts.IsCancellationRequested) return;

					RxSchedulers.MainThreadScheduler.Schedule(() => {
						if (!IsStillCurrentRequest()) return;
						if (needExtractA && bmpA != null)
							ImageA = bmpA;
						if (needExtractB && bmpB != null)
							ImageB = bmpB;
						this.RaisePropertyChanged(nameof(ImageSingle));
						_frameExtractCts = null;
						IsExtractingFrame = false;
						UpdateFrameLabels();
					});
				}
				catch {
					RxSchedulers.MainThreadScheduler.Schedule(() => {
						if (!ReferenceEquals(_frameExtractCts, cts)) return;
						_frameExtractCts = null;
						IsExtractingFrame = false;
					});
				}
			});

			UpdateFrameLabels();
		}

		string FormatFrameLabel(LargeThumbnailDuplicateItem item, int baseIdx, int step) {
			var name = item.FileName;
			if (item.Item.ItemInfo.IsImage || item.Frames.Count == 0)
				return name;

			var fps = item.Item.ItemInfo.Fps;
			if (fps <= 0) fps = 30;

			if (baseIdx >= 0 && baseIdx < item.Item.ItemInfo.ThumbnailTimestamps.Count) {
				var baseTs = item.Item.ItemInfo.ThumbnailTimestamps[baseIdx];
				var currentTs = baseTs + TimeSpan.FromSeconds(step / (double)fps);
				if (currentTs < TimeSpan.Zero) currentTs = TimeSpan.Zero;
				var approxFrame = (int)Math.Round(currentTs.TotalSeconds * fps);
				var stepStr = step == 0 ? "" : $"  (step {(step > 0 ? "+" : "")}{step})";
				return $"{name}  |  ~Frame {approxFrame}  |  {currentTs:hh\\:mm\\:ss\\.ff}{stepStr}";
			}

			return name;
		}

		void UpdateFrameLabels() {
			if (SelectedItemA != null && ShowFrameControls)
				FrameLabelA = FormatFrameLabel(SelectedItemA, BaseThumbnailIndex, StepA);
			else
				FrameLabelA = SelectedItemA?.FileName ?? string.Empty;

			if (SelectedItemB != null && ShowFrameControls)
				FrameLabelB = FormatFrameLabel(SelectedItemB, BaseThumbnailIndex, StepB);
			else
				FrameLabelB = SelectedItemB?.FileName ?? string.Empty;
		}

		void Recalc() {
			if ((!IsSwipe && !IsStacked) || ImageA is null || ImageB is null || ViewportWidth <= 0 || ViewportHeight <= 0) {
				SwipeClip = null;
				return;
			}

			var wa = ImageA.PixelSize.Width;
			var ha = ImageA.PixelSize.Height;

			var scale = Math.Min(ViewportWidth / wa, ViewportHeight / ha);
			var frameW = wa * scale;
			var frameH = ha * scale;
			var frameLeft = (ViewportWidth - frameW) / 2.0;
			var frameTop = (ViewportHeight - frameH) / 2.0;

			DisplayWidth = frameW;
			DisplayHeight = frameH;
			LeftOffset = frameLeft;
			TopOffset = frameTop;

			if (IsSwipe) {
				var w = frameW * ModeSliderValue;
				SwipeClip = new RectangleGeometry(new Rect(0, 0, w, frameH));
				SeparatorX = frameLeft + Math.Max(0, w - 1);
			}
			else if (IsStacked) {
				var h = frameH * ModeSliderValue;
				SwipeClip = new RectangleGeometry(new Rect(0, 0, frameW, h));
				SeparatorY = frameTop + Math.Max(0, h - 1);
			}
		}

		// Shared by all loads: a file being read when its group is left is still read to the next frame.
		readonly SemaphoreSlim _loadSlots = new(2, 2);

		public async Task LoadThumbnailsAsync() {
			if (Items.Count == 0) return;

			_loadCts?.Cancel();
			var cts = new CancellationTokenSource();
			_loadCts = cts;
			var ct = cts.Token;

			IsLoadingThumbnails = true;
			LoadProgress = 0;
			this.RaisePropertyChanged(nameof(LoadProgressText));
			AssignDefaultSelections(); // a pair can be decided on before its pictures are there

			try {
				await LoadItemsWithRetry(3, ct);

				// Check for still-failed items
				var failed = Items.Where(i => i.Thumbnail == null).ToList();
				if (failed.Count > 0) {
					// Show notification and wait for main window thumbnail retrieval to finish
					ShowMessage(string.Format(App.Lang["ThumbnailComparerDialog.ThumbnailLoadFailed"], failed.Count), 60000);

					while (!ct.IsCancellationRequested) {
						try {
							if (!ApplicationHelpers.MainWindowDataContext.ShowThumbnailRetrievalProgressBar &&
								!ApplicationHelpers.MainWindowDataContext.IsScanning) break;
							await Task.Delay(1000, ct);
						}
						catch { break; }
					}
					ct.ThrowIfCancellationRequested();

					// Final retry now that main window is done
					IsLoadingThumbnails = true;
					LoadProgress = 0;
					this.RaisePropertyChanged(nameof(LoadProgressText));
					IsMessageVisible = false;

					await LoadItemsWithRetry(1, ct, failed);
				}

				IsLoadingThumbnails = false;
				ShowLoadedPair();
			}
			catch (OperationCanceledException) {
				if (_loadCts != cts) return; // another group is loading by now
				IsLoadingThumbnails = false;
				// Panes whose load never ran must not spin forever after a cancel.
				foreach (var item in Items)
					if (item.Thumbnail == null)
						item.IsLoadingThumbnail = false;
				ShowLoadedPair();
			}
		}

		/// <summary>Brings in the pictures without moving away from the pair the user has reached.</summary>
		void ShowLoadedPair() {
			UpdateShowFrameControls();
			UpdateImages();
			UpdateCullingInfo();
		}

		async Task LoadItemsWithRetry(int maxRetries, CancellationToken ct, List<LargeThumbnailDuplicateItem>? subset = null) {
			var itemsToLoad = subset ?? Items.ToList();
			for (int attempt = 0; attempt <= maxRetries; attempt++) {
				if (attempt > 0) {
					itemsToLoad = itemsToLoad.Where(i => i.Thumbnail == null).ToList();
					if (itemsToLoad.Count == 0) break;
				}

				int done = 0;
				// Frame-level progress: one unit per extracted frame, so multi-frame
				// videos move the bar long before a whole item completes (a two-item
				// group used to sit at 0% until the first file finished entirely).
				int total = Math.Max(1, itemsToLoad.Sum(i =>
					i.Item.ItemInfo.IsImage ? 1 : Math.Max(1, i.Item.ItemInfo.ThumbnailTimestamps.Count)));
				void ReportFrame() {
					var finished = Interlocked.Increment(ref done);
					var p = Math.Clamp((double)finished / total, 0, 1);
					if (ct.IsCancellationRequested) return; // stale load must not stomp a newer bar
					RxSchedulers.MainThreadScheduler.Schedule(() => {
						LoadProgress = p;
						this.RaisePropertyChanged(nameof(LoadProgressText));
					});
				}

				var tasks = itemsToLoad.Select(async item => {
					await _loadSlots.WaitAsync(ct).ConfigureAwait(false);
					try {
						var load = Task.Run(() => item.LoadThumbnail(ct, ReportFrame), ct);
						// Reading an image has no timeout: one that hangs must not keep the slot from the next group.
						await (item.Item.ItemInfo.IsImage ? load.WaitAsync(ct) : load).ConfigureAwait(false);
					}
					finally {
						_loadSlots.Release();
					}
				}).ToList();

				// WaitAsync surfaces a cancel IMMEDIATELY. Awaiting WhenAll alone sat
				// behind whatever FFmpeg grab was in flight - with a hung or very slow
				// decode the Cancel button and window close appeared completely dead.
				// The detached tasks stop at the next frame boundary via the token.
				await Task.WhenAll(tasks).WaitAsync(ct);
				ct.ThrowIfCancellationRequested(); // the group may have been left just as its load ended
			}
		}
	}

	/// <summary>One frame of the aligned strip under a comparer pane.</summary>
	public sealed class FrameStripEntry : ReactiveObject {
		public FrameStripEntry(Bitmap frame, int index) {
			Frame = frame;
			Index = index;
		}
		public Bitmap Frame { get; }
		public int Index { get; }
		/// <summary>The strip button shows only the picture; this is what a screen reader announces for it.</summary>
		public string AccessibleName => string.Format(App.Lang["A11y.Comparer.Frame"], Index + 1);
		public bool IsCurrent { get; set => this.RaiseAndSetIfChanged(ref field, value); }
	}

	// Unsealed so tests can stub LoadThumbnail (stuck-grab cancellation regression).
	public class LargeThumbnailDuplicateItem : ReactiveObject {
		public DuplicateItemVM Item { get; }
		/// <summary>Set by MainWindowVM: this item is the group's quality keeper (BEST badge + pane tint).</summary>
		public bool IsGroupBest { get; set; }

		public Bitmap? Thumbnail { get; set; }
		/// <summary>A snapshot: a worker that is still loading replaces the list, it never changes one already handed out.</summary>
		public IReadOnlyList<Bitmap> Frames => _frames;
		volatile Bitmap[] _frames = [];
		// Filled by workers while the UI thread looks frames up.
		readonly ConcurrentDictionary<(int, int), Bitmap?> _offsetFrameCache = new();

		public string FileName => System.IO.Path.GetFileName(Item.ItemInfo.Path);

		public bool IsLoadingThumbnail {
			get;
			set => this.RaiseAndSetIfChanged(ref field, value);
		} = true;

		public LargeThumbnailDuplicateItem(DuplicateItemVM duplicateItem) {
			Item = duplicateItem;
		}

		/// <summary>
		/// Extracts the full-size frames; the first one doubles as the pane's picture. The token
		/// is checked between frame grabs — a single FFmpeg call can't be aborted, but
		/// a cancel stops the item at the next frame boundary instead of grinding
		/// through the rest; whatever was already grabbed still gets shown.
		/// <paramref name="frameLoaded"/> fires once per attempted frame for the
		/// overlay's frame-level progress. Virtual for tests.
		/// </summary>
		public virtual void LoadThumbnail(CancellationToken ct = default, Action? frameLoaded = null) {
			try {
				_frames = [];

				if (Item.ItemInfo.IsImage) {
					_frames = [new Bitmap(Item.ItemInfo.Path)];
					frameLoaded?.Invoke();
				}
				else {
					for (int i = 0; i < Item.ItemInfo.ThumbnailTimestamps.Count; i++) {
						if (ct.IsCancellationRequested) break;
						if (GrabFrame(Item.ItemInfo.ThumbnailTimestamps[i]) is { } bmp)
							_frames = [.. _frames, bmp];
						frameLoaded?.Invoke();
					}
				}

				if (_frames is [var first, ..])
					Thumbnail = first;
			}
			catch { }
			finally {
				IsLoadingThumbnail = false;
				this.RaisePropertyChanged(nameof(Thumbnail));
			}
		}

		/// <summary>One full-size frame of the video, or null when it could not be read. Virtual for tests.</summary>
		protected virtual Bitmap? GrabFrame(TimeSpan position) {
			var b = FfmpegEngine.GetThumbnail(new FfmpegSettings {
				File = Item.ItemInfo.Path,
				Position = position,
				GrayScale = 0,
				Fullsize = 1
			}, SettingsFile.Instance.ExtendedFFToolsLogging);
			if (b == null || b.Length == 0) return null;
			using var byteStream = new MemoryStream(b);
			return new Bitmap(byteStream);
		}

		/// <summary>For <see cref="LoadThumbnail"/> overrides whose frames do not come from FFmpeg.</summary>
		protected void SetFrames(IEnumerable<Bitmap> frames) => _frames = [.. frames];

		public Bitmap? GetFrame(int index) {
			var frames = _frames;
			return index >= 0 && index < frames.Length ? frames[index] : null;
		}

		public Bitmap? GetCachedOffsetFrame(int thumbnailIndex, int offset) {
			if (offset == 0) return GetFrame(thumbnailIndex);
			var key = (thumbnailIndex, offset);
			return _offsetFrameCache.TryGetValue(key, out var cached) ? cached : null;
		}

		public Bitmap? ExtractFrameAtOffset(int thumbnailIndex, int offset) {
			if (offset == 0) return GetFrame(thumbnailIndex);

			var key = (thumbnailIndex, offset);
			if (_offsetFrameCache.TryGetValue(key, out var cached))
				return cached;

			if (Item.ItemInfo.IsImage) return GetFrame(thumbnailIndex);
			if (thumbnailIndex < 0 || thumbnailIndex >= Item.ItemInfo.ThumbnailTimestamps.Count)
				return null;

			var fps = Item.ItemInfo.Fps;
			if (fps <= 0) fps = 30;
			var baseTimestamp = Item.ItemInfo.ThumbnailTimestamps[thumbnailIndex];
			var targetTimestamp = baseTimestamp + TimeSpan.FromSeconds(offset / (double)fps);

			if (targetTimestamp < TimeSpan.Zero) targetTimestamp = TimeSpan.Zero;
			if (Item.ItemInfo.Duration > TimeSpan.Zero && targetTimestamp > Item.ItemInfo.Duration)
				targetTimestamp = Item.ItemInfo.Duration;

			return _offsetFrameCache[key] = GrabFrame(targetTimestamp);
		}
	}
}
