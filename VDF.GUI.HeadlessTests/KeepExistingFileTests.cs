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

using System.Reactive.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ReactiveUI;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// The commands that keep one file of a group, run on real files: an "already deleted" entry must
/// not be the one that is kept, or the last real copy is checked for deletion.
/// </summary>
public sealed class KeepExistingFileTests : IDisposable {
	readonly string folder = Directory.CreateTempSubdirectory("vdf-deleted").FullName;
	public void Dispose() => Directory.Delete(folder, true);

	DuplicateItemVM Add(MainWindowVM vm, Guid group, string name, bool exists, int year = 2020, decimal bitrate = 5000) {
		string path = Path.Combine(folder, name);
		if (exists) File.WriteAllText(path, name);
		var item = new DuplicateItemVM(new DuplicateItem {
			Path = path, GroupId = group, Folder = folder, SizeLong = 1000, Similarity = 100f, Duration = TimeSpan.FromHours(1),
			FrameSize = "1920x1080", FrameSizeInt = 3000, Fps = 25, Format = "h264", BitRateKbs = bitrate,
			DateCreated = new DateTime(year, 1, 1), DateModified = new DateTime(year, 1, 1),
		});
		vm.Duplicates.Add(item);
		return item;
	}

	Task KeepsTheCopy(Func<MainWindowVM, Guid, Task> command, int goneYear = 2020, decimal goneBitrate = 5000) => HeadlessUi.Run(async () => {
		HeadlessUi.Shell();
		var vm = new MainWindowVM();
		Guid group = Guid.NewGuid(), normal = Guid.NewGuid();
		var gone = Add(vm, group, "gone.mkv", exists: false, goneYear, goneBitrate);
		var copy = Add(vm, group, "copy.mkv", exists: true);
		var a = Add(vm, normal, "a.mkv", exists: true);
		var b = Add(vm, normal, "b.mkv", exists: true);
		vm.RebuildResultsList();

		await command(vm, group);

		Assert.False(copy.Checked, "The last real copy was checked.");
		Assert.True(gone.Checked);
		Assert.False(a.Checked && b.Checked);
	});

	static Task Run(ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> command) => command.Execute().ToTask();

	[Fact]
	public Task CheckOldest() => KeepsTheCopy((vm, _) => Run(vm.CheckOldestCommand), goneYear: 2025);
	[Fact]
	public Task CheckNewest() => KeepsTheCopy((vm, _) => Run(vm.CheckNewestCommand), goneYear: 2001);
	[Fact]
	public Task CheckIdentical() => KeepsTheCopy((vm, _) => Run(vm.CheckWhenIdenticalCommand));
	[Fact]
	public Task CustomSelection() => KeepsTheCopy((vm, _) => { vm.RunCustomSelection(new CustomSelectionData()); return Task.CompletedTask; });
	[Fact]
	public Task KeepBest() => KeepsTheCopy((vm, group) => { vm.KeepBestInGroup(group); return Task.CompletedTask; }, goneBitrate: 9000);

	[Fact]
	public Task CheckLowestQuality() => KeepsTheCopy(async (vm, _) => {
		var settings = SettingsFile.Instance;
		var (order, disabled, codecs) = (settings.QualityCriteriaOrder, settings.QualityCriteriaDisabled, settings.PreferredCodecs);
		try {
			var done = Run(vm.CheckLowestQualityCommand);
			HeadlessUi.Pump();
			var dialog = Assert.Single(HeadlessUi.Shell().Window.OwnedWindows.OfType<QualityOrderDialog>(), d => d.IsVisible);
			dialog.GetVisualDescendants().OfType<Button>().Single(b => b.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			await done;
		}
		finally {
			(settings.QualityCriteriaOrder, settings.QualityCriteriaDisabled, settings.PreferredCodecs) = (order, disabled, codecs);
		}
	}, goneBitrate: 9000);

	[Fact]
	public Task BestBadge_IsOnAFileThatExists() => HeadlessUi.Run(() => {
		var vm = new MainWindowVM();
		Guid group = Guid.NewGuid(), allGone = Guid.NewGuid();
		Add(vm, group, "gone.mkv", exists: false, bitrate: 9000);
		var better = Add(vm, group, "better.mkv", exists: true, bitrate: 5000);
		Add(vm, group, "worse.mkv", exists: true, bitrate: 1000);
		var only = Guid.NewGuid();
		Add(vm, only, "gone too.mkv", exists: false, bitrate: 9000);
		var last = Add(vm, only, "last.mkv", exists: true, bitrate: 1000);
		var best = Add(vm, allGone, "x.mkv", exists: false, bitrate: 9000);
		Add(vm, allGone, "y.mkv", exists: false, bitrate: 1000);
		vm.RebuildResultsList();

		ResultsItemRow Best(Guid id) => vm.ResultsRows.OfType<ResultsGroupHeader>().Single(h => h.GroupId == id).Rows.Single(r => r.IsBest);
		Assert.Same(better, Best(group).Item);
		Assert.Contains(App.Lang["QualityCriteria.Bitrate"], Best(group).BestTooltip);
		Assert.Same(last, Best(only).Item);
		Assert.Null(Best(only).BestTooltip); // it was not compared with anything
		Assert.Same(best, Best(allGone).Item);
	});
}
