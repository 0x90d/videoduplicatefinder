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

using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Selection;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Views {
	public partial class DuplicateResultsView : UserControl {
		public DuplicateResultsView() {
			AvaloniaXamlLoader.Load(this);
			DataContextChanged += (_, _) => WireViewModel();
			WireViewModel();
			if (this.FindControl<Button>("AutoSelectButton")?.Flyout is MenuFlyout autoSelectFlyout)
				autoSelectFlyout.Opening += (_, _) => RebuildSavedExpressionItems();
			AddHandler(ContextRequestedEvent, OnRowContextRequestedByKeyboard);
			ResultsListControl.AddHandler(KeyDownEvent, OnResultsSelectAll, RoutingStrategies.Tunnel);
		}

		/// <summary>
		/// Ctrl+A for the files only. The list's own version selects the group headers too, and
		/// each of those is then taken out again on its own. That took 4 seconds with 10,000
		/// groups and grows with the square of their number (#866).
		/// </summary>
		void OnResultsSelectAll(object? sender, KeyEventArgs e) {
			if (Application.Current?.PlatformSettings?.HotkeyConfiguration.SelectAll.Any(g => g.Matches(e)) != true) return;
			e.Handled = true;
			var rows = ResultsListControl.Items;
			var selection = ResultsListControl.Selection;
			using (selection.BatchUpdate()) {
				selection.Clear();
				for (int i = 0, start = -1; i <= rows.Count; i++) {
					bool isFile = i < rows.Count && rows[i] is ResultsItemRow;
					if (isFile && start < 0) start = i;
					if (isFile || start < 0) continue;
					selection.SelectRange(start, i - 1);
					start = -1;
				}
			}
		}

		// A list item is announced by ONE name; by default that is its content's ToString(),
		// here the view model's type name. Set in code, not by a binding in a style: the three
		// row types share no base, and the checked state changes while the row is on screen.
		// Containers are recycled, so the subscription lives exactly as long as the pairing.
		readonly Dictionary<Control, (DuplicateItemVM Item, System.ComponentModel.PropertyChangedEventHandler Handler)> rowNameSubscriptions = new();

		void OnResultsContainerPrepared(object? sender, ContainerPreparedEventArgs e) {
			ReleaseRowName(e.Container);
			switch (e.Container.DataContext ?? ResultsListControl.Items[e.Index]) {
				case ResultsItemRow row:
					var container = e.Container;
					void Update() => Avalonia.Automation.AutomationProperties.SetName(container,
						ResultsAccessibleText.WithCheckedState(row.AccessibleName, row.Item.Checked, App.Lang["Comparer.CheckedTag"]));
					void OnItemChanged(object? s, System.ComponentModel.PropertyChangedEventArgs a) {
						if (a.PropertyName != nameof(DuplicateItemVM.Checked)) return;
						Update();
						// Space toggles the row that has focus, and focus stays on it. A name that
						// changes under the focus raises no event a screen reader would speak, so
						// the new state is said. Only for the row itself: its checkbox reports its
						// own toggle, and "select all" must not talk once per row on screen.
						if (container.IsFocused)
							ViewModel?.Announce(App.Lang[row.Item.Checked ? "Comparer.CheckedTag" : "A11y.Row.Unchecked"]);
					}
					row.Item.PropertyChanged += OnItemChanged;
					rowNameSubscriptions[container] = (row.Item, OnItemChanged);
					Update();
					break;
				case ResultsGroupHeader header:
					Avalonia.Automation.AutomationProperties.SetName(e.Container, header.AccessibleName);
					break;
				case ResultsDetailsRow details:
					Avalonia.Automation.AutomationProperties.SetName(e.Container, details.AccessibleName);
					break;
			}
		}

		void OnResultsContainerClearing(object? sender, ContainerClearingEventArgs e) => ReleaseRowName(e.Container);

		void ReleaseRowName(Control container) {
			if (!rowNameSubscriptions.Remove(container, out var subscription)) return;
			subscription.Item.PropertyChanged -= subscription.Handler;
		}

		/// <summary>
		/// Shift+F10 / the Menu key: Avalonia raises ContextRequested on the FOCUSED element,
		/// which in the list is the row container, and the event bubbles up from there. The
		/// row and group menus are declared on a Border inside the row template, below the
		/// focus, so they never saw it and the keyboard could not open them. Pointer requests
		/// start at the element under the cursor and keep reaching that Border by themselves.
		/// </summary>
		void OnRowContextRequestedByKeyboard(object? sender, ContextRequestedEventArgs e) {
			if (e.Handled || e.Source is not ListBoxItem container) return;
			if (e.TryGetPosition(container, out _)) return;
			var host = container.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.ContextMenu != null);
			if (host?.ContextMenu is not { } menu) return;

			// Opened from code the menu would appear wherever the mouse happens to be.
			var placement = menu.Placement;
			void RestorePlacement(object? s, RoutedEventArgs a) {
				menu.Closed -= RestorePlacement;
				menu.Placement = placement;
			}
			menu.Closed += RestorePlacement;
			menu.Placement = PlacementMode.Bottom;
			menu.Open(host);
			e.Handled = true;
		}

		/// <summary>
		/// Saved Expression Builder presets in the Auto-select menu (#850). Rebuilt each
		/// time the flyout opens so preset adds/renames/deletes show up immediately;
		/// the submenu hides entirely while no presets exist.
		/// </summary>
		void RebuildSavedExpressionItems() {
			var menu = this.FindControl<MenuItem>("SavedExpressionsMenu");
			if (menu == null || ViewModel is not MainWindowVM vm) return;
			var presets = SettingsFile.Instance.ExpressionPresets;
			menu.IsVisible = presets.Count > 0;
			menu.ItemsSource = presets.Select(p => new MenuItem {
				Header = p.Name,
				Command = vm.ApplyExpressionPresetCommand,
				CommandParameter = p,
			}).ToList();
		}

		ListBox ResultsListControl => this.FindControl<ListBox>("ResultsList")!;

		/// <summary>The control keyboard shortcuts are attached to (see ApplyKeyboardShortcuts).</summary>
		internal ListBox ShortcutTarget => ResultsListControl;

		/// <summary>Where keyboard focus belongs when the view comes up: the selected row, else the first one.</summary>
		internal Control FocusTarget =>
			ResultsListControl.ContainerFromIndex(Math.Max(ResultsListControl.SelectedIndex, 0)) ?? ResultsListControl;

		MainWindowVM? ViewModel => DataContext as MainWindowVM;

		void WireViewModel() {
			if (ViewModel is not MainWindowVM vm) return;
			vm.NewResultsSelectionProvider = () =>
				ResultsListControl.SelectedItems?.OfType<ResultsItemRow>().Select(r => r.Item).ToList() ?? new();
			vm.NewResultsSelectAndScrollTo = row => {
				ResultsListControl.SelectedItems?.Clear();
				ResultsListControl.SelectedItem = row;
				ResultsListControl.ScrollIntoView(row);
			};
			vm.ResultsAnchorProvider = CaptureScrollAnchor;
			vm.ResultsScrollToRow = ScrollRowToViewportOffset;
			vm.ResultsFocusedRowProvider = CaptureFocusedRow;
			vm.ResultsFocusRow = FocusRowAfterRebuild;
			vm.ResultsSelectItems = SelectItems;
		}

		void SelectItems(IReadOnlyCollection<DuplicateItemVM> items) {
			var wanted = new HashSet<DuplicateItemVM>(items, ReferenceEqualityComparer.Instance);
			var rows = ResultsListControl.Items;
			var selection = ResultsListControl.Selection;
			using (selection.BatchUpdate())
				for (int i = 0; i < rows.Count; i++)
					if (rows[i] is ResultsItemRow row && wanted.Contains(row.Item))
						selection.Select(i);
		}

		/// <summary>The row whose container (or a control inside it) has keyboard focus, or null.</summary>
		object? CaptureFocusedRow() {
			if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Visual focused) return null;
			var container = focused as ListBoxItem ?? focused.FindAncestorOfType<ListBoxItem>();
			if (container == null) return null;
			int index = ResultsListControl.IndexFromContainer(container);
			return index < 0 ? null : ResultsListControl.Items[index];
		}

		/// <summary>
		/// Gives the rebuilt list's counterpart of the focused row the focus (see
		/// <see cref="ResultsFocusKeeper"/>). Runs after the scroll anchor restore, which is
		/// posted first, and leaves focus alone that the user has put somewhere else meanwhile.
		/// </summary>
		void FocusRowAfterRebuild(object row) {
			// Focus nowhere, or still somewhere in the list (a recycled container), is ours to
			// place; focus the user moved out of the list meanwhile stays where it is.
			bool FocusIsLost() =>
				TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Control { IsEffectivelyVisible: true } current ||
				current == ResultsListControl || current.FindAncestorOfType<ListBox>() == ResultsListControl;
			void TryFocus(bool scrollFirst) {
				int index = ResultsListControl.Items.IndexOf(row);
				if (index < 0 || !FocusIsLost()) return;
				if (ResultsListControl.ContainerFromIndex(index) is { } container) {
					container.Focus(NavigationMethod.Directional);
					return;
				}
				if (!scrollFirst) return;
				ResultsListControl.ScrollIntoView(index);
				Avalonia.Threading.Dispatcher.UIThread.Post(() => TryFocus(false), Avalonia.Threading.DispatcherPriority.Loaded);
			}
			// Twice deferred: the anchor restore aligns its row in a second Loaded pass.
			Avalonia.Threading.Dispatcher.UIThread.Post(() =>
				Avalonia.Threading.Dispatcher.UIThread.Post(() => TryFocus(true), Avalonia.Threading.DispatcherPriority.Loaded),
				Avalonia.Threading.DispatcherPriority.Loaded);
		}

		/// <summary>Row whose realized container is topmost in the viewport (partially visible counts), plus its viewport offset.</summary>
		ResultsScrollAnchor.Capture? CaptureScrollAnchor() {
			if (resultsScrollViewer == null) return null;
			object? best = null;
			double bestTop = double.MaxValue;
			foreach (var container in ResultsListControl.GetRealizedContainers()) {
				if (container.TranslatePoint(new Point(0, 0), resultsScrollViewer) is not { } p) continue;
				if (p.Y + container.Bounds.Height <= 0) continue; // fully above the viewport
				if (p.Y < bestTop) {
					bestTop = p.Y;
					best = container.DataContext;
				}
			}
			return best == null ? null : new ResultsScrollAnchor.Capture(best, bestTop);
		}

		/// <summary>
		/// Scrolls the row back to its captured viewport offset once the rebuilt list has
		/// a layout. ScrollIntoView alone only guarantees visibility (the row lands at
		/// whichever edge is closer), and snapping the row flush to the top still read as
		/// a jump whenever the anchor row had been mid-viewport (#862).
		/// </summary>
		void ScrollRowToViewportOffset(object row, double viewportOffsetY) {
			Avalonia.Threading.Dispatcher.UIThread.Post(() => {
				int index = ResultsListControl.Items.IndexOf(row);
				if (index < 0) return;
				ResultsListControl.ScrollIntoView(index);
				// ScrollIntoView realized the container; align it after layout.
				Avalonia.Threading.Dispatcher.UIThread.Post(() => {
					if (resultsScrollViewer == null) return;
					var container = ResultsListControl.ContainerFromIndex(index);
					if (container?.TranslatePoint(new Point(0, 0), resultsScrollViewer) is not { } p) return;
					resultsScrollViewer.Offset = new Vector(
						resultsScrollViewer.Offset.X,
						Math.Max(0, resultsScrollViewer.Offset.Y + p.Y - viewportOffsetY));
				}, Avalonia.Threading.DispatcherPriority.Loaded);
			}, Avalonia.Threading.DispatcherPriority.Loaded);
		}

		// Group headers are rendered inside the same ListBox as file rows; they must never
		// count as "selected duplicates", so any header that sneaks into the selection
		// (marquee/range selection) is dropped again immediately.
		readonly SelectionHeaderCleanup selectionHeaderCleanup = new();
		void OnResultsSelectionChanged(object? sender, SelectionChangedEventArgs e) {
			selectionHeaderCleanup.Run(ResultsListControl.SelectedItems);
			ViewModel?.OnHighlightedRowsChanged();
		}

		// The DataGrid selected rows on right-click; ListBox doesn't. Mirror that behavior
		// so the context menu acts on the row under the cursor.
		void OnResultsPointerPressed(object? sender, PointerPressedEventArgs e) {
			if (!e.GetCurrentPoint(ResultsListControl).Properties.IsRightButtonPressed) return;
			if (e.Source is not Control source) return;
			var container = source.FindAncestorOfType<ListBoxItem>(includeSelf: true);
			if (container?.DataContext is not ResultsItemRow row) return;
			if (ResultsListControl.SelectedItems?.Contains(row) == true) return;
			ResultsListControl.SelectedItems?.Clear();
			ResultsListControl.SelectedItem = row;
		}

		void OnThumbnailDoubleTapped(object? sender, TappedEventArgs e) {
			ViewModel?.ThumbnailDoubleClickCommand.Execute().Subscribe();
			e.Handled = true;
		}

		// Click on the path line copies the full path (locked design decision 5), but only
		// when the row was already selected — see ResultsInteractionRules (#849). This
		// handler runs on the path element BEFORE the event bubbles up to the ListBoxItem,
		// so SelectedItems still holds the pre-click selection here.
		async void OnPathPointerPressed(object? sender, PointerPressedEventArgs e) {
			if ((sender as Control)?.DataContext is not ResultsItemRow row) return;
			bool rowWasAlreadySelected = ResultsListControl.SelectedItems?.Contains(row) == true;
			if (!ResultsInteractionRules.ShouldCopyPathOnPointerPress(
					e.GetCurrentPoint(this).Properties.IsLeftButtonPressed, rowWasAlreadySelected))
				return;
			if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) {
				await clipboard.SetTextAsync(row.Item.ItemInfo.Path);
				ViewModel?.Announce(App.Lang["Results.Row.PathCopied"]);
				await row.Item.FlashPathCopiedAsync();
			}
		}

		void OnPreviewGripDragDelta(object? sender, VectorEventArgs e) {
			SettingsFile.Instance.ResultsPreviewWidth += e.Vector.X;
		}

		ScrollViewer? resultsScrollViewer;
		bool headerInsetHooked;

		// The header strip sits outside the list's scroll viewport, so whenever the
		// vertical scrollbar reserves width the right-docked row cells end left of
		// their headers (#837). Keep the header's usable width in lockstep with the
		// viewport instead of guessing a scrollbar width.
		void OnResultsListTemplateApplied(object? sender, TemplateAppliedEventArgs e) {
			resultsScrollViewer = e.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
			if (resultsScrollViewer == null) return;
			resultsScrollViewer.PropertyChanged += (_, args) => {
				if (args.Property == ScrollViewer.ViewportProperty)
					SyncHeaderInset();
			};
			if (!headerInsetHooked && this.FindControl<Border>("ColumnHeaderStrip") is { } header) {
				headerInsetHooked = true;
				header.PropertyChanged += (_, args) => {
					if (args.Property == BoundsProperty)
						SyncHeaderInset();
				};
			}
			SyncHeaderInset();
		}

		void SyncHeaderInset() {
			if (resultsScrollViewer == null) return;
			var header = this.FindControl<Border>("ColumnHeaderStrip");
			var columns = this.FindControl<DockPanel>("HeaderColumns");
			if (header == null || columns == null) return;
			double viewport = resultsScrollViewer.Viewport.Width;
			if (viewport <= 0) return;
			// Header strip and ListBox share the same outer width and the same 6px
			// horizontal padding (strip padding vs. row Border padding), so whatever
			// outer width the viewport does NOT get is exactly the scroll chrome.
			double inset = Math.Max(0, header.Bounds.Width - viewport);
			if (Math.Abs(columns.Margin.Right - inset) > 0.5)
				columns.Margin = new Thickness(0, 0, inset, 0);
		}

		// Hover-diff. Tag carries the metric name(s), comma-separated: a two-line cell
		// (Duration·Res) is ONE hover zone activating both its metrics — separate stacked
		// zones made the display flip on tiny vertical mouse moves (#849 gif).
		//
		// Timing: activation waits for the pointer to rest (a raw PointerEntered swap
		// flipped values the instant the cursor crossed a cell on its way elsewhere),
		// and clearing gets a short grace so moving between rows of the same group —
		// whose diffs are identical — doesn't clear and re-flash them. The swap itself
		// fades in via the metric-diff.diffing animation in XAML.
		static readonly TimeSpan HoverActivateDelay = TimeSpan.FromMilliseconds(160);
		static readonly TimeSpan HoverClearGrace = TimeSpan.FromMilliseconds(120);
		Avalonia.Threading.DispatcherTimer? metricHoverTimer;
		Avalonia.Threading.DispatcherTimer? metricClearTimer;
		DuplicateItemVM? activeDiffItem;
		string? activeDiffMetrics;

		void OnMetricPointerEntered(object? sender, PointerEventArgs e) {
			if (sender is not Border { Tag: string metrics, DataContext: ResultsItemRow row }) return;
			metricHoverTimer?.Stop();
			// Same group, same metrics: the shown diffs are already correct — just keep them.
			if (activeDiffItem != null && activeDiffMetrics == metrics &&
				activeDiffItem.ItemInfo.GroupId == row.Item.ItemInfo.GroupId) {
				metricClearTimer?.Stop();
				return;
			}
			metricHoverTimer = RunOnce(HoverActivateDelay, () => {
				if (ViewModel is not { } vm) return;
				metricClearTimer?.Stop();
				if (activeDiffItem != null)
					vm.ClearHoveredMetric(activeDiffItem);
				foreach (var metric in metrics.Split(','))
					vm.SetHoveredMetric(row.Item, metric);
				activeDiffItem = row.Item;
				activeDiffMetrics = metrics;
			});
		}

		void OnMetricPointerExited(object? sender, PointerEventArgs e) {
			metricHoverTimer?.Stop();
			if (activeDiffItem == null) return;
			metricClearTimer?.Stop();
			metricClearTimer = RunOnce(HoverClearGrace, () => {
				if (activeDiffItem != null)
					ViewModel?.ClearHoveredMetric(activeDiffItem);
				activeDiffItem = null;
				activeDiffMetrics = null;
			});
		}

		static Avalonia.Threading.DispatcherTimer RunOnce(TimeSpan delay, Action action) {
			var timer = new Avalonia.Threading.DispatcherTimer { Interval = delay };
			timer.Tick += (_, _) => { timer.Stop(); action(); };
			timer.Start();
			return timer;
		}
	}
}
