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


using Avalonia.Controls;
using Avalonia.VisualTree;
using System.Reactive.Linq;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;
using VDF.TestSupport;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// An idle window must not ask for new frames (#976, #946). An animation keeps running on a
/// control that is merely hidden, and without a GPU that costs up to a full CPU core around
/// the clock. So an indeterminate bar may only be indeterminate while it can be seen, and the
/// thumbnail placeholders only pulse while thumbnails are being loaded.
/// </summary>
public class IdleAnimationTests {

	static void AssertNoHiddenBarRuns(Control root) {
		HeadlessUi.Pump();
		var bars = root.GetVisualDescendants().OfType<ProgressBar>().ToList();
		Assert.NotEmpty(bars);
		var running = bars.Where(b => b.IsIndeterminate && !b.IsEffectivelyVisible).ToList();
		Assert.True(running.Count == 0, $"{running.Count} of {bars.Count} progress bar(s) animate while hidden: "
			+ string.Join(", ", running.Select(b => $"{b.Width}x{b.Height} in {b.FindAncestorOfType<UserControl>()?.GetType().Name ?? "window"}")));
	}

	[Fact]
	public Task SetupView_FolderBar_RunsOnlyWhileCounting() => HeadlessUi.Run(() => {
		var vm = new MainWindowVM();
		var folder = new SetupFolderVM(TestPaths.Local(@"D:\Videos\Holiday"), isExcluded: false) { MetaText = "1,204 files" };
		vm.SetupFolders.Clear();
		vm.SetupFolders.Add(folder);
		var window = HeadlessUi.Show(new SetupView { DataContext = vm });
		try {
			AssertNoHiddenBarRuns(window);

			folder.IsCounting = true;
			HeadlessUi.Pump();
			var bar = Assert.Single(window.GetVisualDescendants().OfType<ProgressBar>());
			Assert.True(bar.IsEffectivelyVisible && bar.IsIndeterminate, "the bar has to run while the folder is counted");

			folder.IsCounting = false;
			AssertNoHiddenBarRuns(window);
		}
		finally { window.Close(); }
	});

	[Fact]
	public Task SettingsView_FileTestBar_RunsOnlyDuringTheTest() => HeadlessUi.Run(() => {
		var vm = new MainWindowVM();
		var view = new SettingsView { DataContext = vm };
		var window = HeadlessUi.Show(view);
		try {
			foreach (var panel in view.FindControl<StackPanel>("SectionsHost")!.Children.OfType<StackPanel>())
				panel.IsVisible = true;
			AssertNoHiddenBarRuns(window);

			vm.IsFilePairTestRunning = true;
			HeadlessUi.Pump();
			Assert.Contains(window.GetVisualDescendants().OfType<ProgressBar>(), b => b.IsEffectivelyVisible && b.IsIndeterminate);

			vm.IsFilePairTestRunning = false;
			AssertNoHiddenBarRuns(window);
		}
		finally { window.Close(); }
	});

	[Fact]
	public Task ResultsView_ThumbnailBar_StopsWhenLoadingIsDone() => HeadlessUi.Run(() => {
		var vm = ResultsFixture.CreatePopulatedViewModel();
		var window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
		try {
			AssertNoHiddenBarRuns(window);

			// Started, total not known yet: indeterminate, and it may move.
			vm.ThumbnailRetrievalProgressText = "Starting";
			HeadlessUi.Pump();
			Assert.Contains(window.GetVisualDescendants().OfType<ProgressBar>(), b => b.IsEffectivelyVisible && b.IsIndeterminate);

			vm.ThumbnailProgressMax = 40;
			HeadlessUi.Pump();
			Assert.DoesNotContain(window.GetVisualDescendants().OfType<ProgressBar>(), b => b.IsIndeterminate);

			// The state every finished scan ends in: total back to zero, text gone.
			vm.ThumbnailRetrievalProgressText = string.Empty;
			vm.ThumbnailProgressMax = 0;
			AssertNoHiddenBarRuns(window);
		}
		finally { window.Close(); }
	});

	[Fact]
	public Task MainWindow_BusyBar_DoesNotRunBehindAScan() => HeadlessUi.Run(() => {
		var (window, vm) = HeadlessUi.Shell();
		try {
			AssertNoHiddenBarRuns(window);

			vm.IsBusy = true;
			HeadlessUi.Pump();
			Assert.Contains(window.GetVisualDescendants().OfType<ProgressBar>(), b => b.IsEffectivelyVisible && b.IsIndeterminate);

			// A scan sets both flags, and the curtain with the bar stays hidden for all of it.
			vm.IsScanning = true;
			AssertNoHiddenBarRuns(window);
		}
		finally {
			vm.IsScanning = false;
			vm.IsBusy = false;
			HeadlessUi.Pump();
		}
	});

	[Fact]
	public Task Placeholders_PulseOnlyWhileThumbnailsLoad() => HeadlessUi.Run(async () => {
		bool generateBefore = Data.SettingsFile.Instance.GeneratePreviewThumbnails;
		Data.SettingsFile.Instance.GeneratePreviewThumbnails = true;
		// The rows have no thumbnail and, as with a file no preview can be made of, never get one.
		var vm = ResultsFixture.CreatePopulatedViewModel();
		var window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
		window.Classes.Set("reduce-motion", false);
		try {
			var placeholder = window.GetVisualDescendants().OfType<Border>()
				.First(b => b.Classes.Contains("skeleton-shimmer") && b.IsEffectivelyVisible);

			Assert.Single((await OpacitiesOverTime(placeholder)).Distinct());

			vm.ShowThumbnailRetrievalProgressBar = true;
			Assert.True((await OpacitiesOverTime(placeholder)).Distinct().Count() > 3, "the placeholder has to pulse while thumbnails load");

			vm.ShowThumbnailRetrievalProgressBar = false;
			Assert.Equal([0.5], (await OpacitiesOverTime(placeholder)).Distinct());
		}
		finally {
			window.Close();
			Data.SettingsFile.Instance.GeneratePreviewThumbnails = generateBefore;
		}
	});

	[Fact]
	public Task LoadingAGroupsThumbnailsOnRequest_CountsAsLoading_UntilItIsDone() => HeadlessUi.Run(async () => {
		var vm = ResultsFixture.CreatePopulatedViewModel();
		var header = vm.ResultsRows.OfType<ResultsGroupHeader>().First();
		var seen = new List<bool>();
		vm.PropertyChanged += (_, e) => {
			if (e.PropertyName == nameof(MainWindowVM.IsLoadingThumbnails)) seen.Add(vm.IsLoadingThumbnails);
		};

		await vm.LoadThumbnailsForGroupHeaderCommand.Execute(header);

		Assert.Equal([true, false], seen);
	});

	static async Task<List<double>> OpacitiesOverTime(Border border) {
		HeadlessUi.Pump();
		var seen = new List<double>();
		for (int i = 0; i < 12; i++) {
			await Task.Delay(40);
			Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
			seen.Add(Math.Round(border.Opacity, 3));
		}
		return seen;
	}
}
