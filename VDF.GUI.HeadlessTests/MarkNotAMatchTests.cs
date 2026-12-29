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
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// "Not a match" for many groups at once (#866). It took one group at a time: with many rows
/// highlighted, only the group of the first one was marked.
/// </summary>
public class MarkNotAMatchTests {

	static async Task WithResults(int groups, Func<MainWindowVM, Window, ListBox, Task> body) {
		HeadlessUi.Shell();
		var settings = SettingsFile.Instance;
		var (folder, backup) = (settings.CustomDatabaseFolder, settings.BackupAfterListChanged);
		string dir = Directory.CreateTempSubdirectory("vdf-notamatch").FullName;
		Window? window = null;
		try {
			settings.CustomDatabaseFolder = dir;
			settings.BackupAfterListChanged = false;
			var vm = new MainWindowVM();
			vm.AddDuplicatesInBulk(Enumerable.Range(0, groups).SelectMany(g => {
				var id = Guid.NewGuid();
				return new[] { File(id, $"g{g}_a.mp4", image: false), File(id, $"g{g}_b.{(g % 2 == 0 ? "mp4" : "jpg")}", image: g % 2 != 0) };
			}));
			vm.RebuildResultsList();
			window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
			await body(vm, window, window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "ResultsList"));
		}
		finally {
			foreach (var dialog in Dialogs()) dialog.Close();
			window?.Close();
			(settings.CustomDatabaseFolder, settings.BackupAfterListChanged) = (folder, backup);
			Directory.Delete(dir, true);
		}
	}

	static DuplicateItemVM File(Guid group, string name, bool image) => new(new DuplicateItem {
		Path = Path.Combine(Path.GetTempPath(), "vdf-nowhere", name), GroupId = group, Similarity = 99, IsImage = image,
		SizeLong = 1000, Folder = Path.GetTempPath(), FrameSize = "1920x1080", FrameSizeInt = 1920 * 1080,
	});

	static List<MessageBoxView> Dialogs() => HeadlessUi.Shell().Window.OwnedWindows.OfType<MessageBoxView>().ToList();

	static async Task WaitFor(Func<bool> condition, string what) {
		for (int i = 0; i < 500 && !condition(); i++) {
			await Task.Delay(10);
			HeadlessUi.Pump();
		}
		Assert.True(condition(), what);
	}

	static async Task Answer(MessageBoxButtons button, string expectedText) {
		await WaitFor(() => Dialogs().Count > 0, "No question came up.");
		var dialog = Assert.Single(Dialogs());
		Assert.StartsWith(expectedText, ((MessageBoxVM)dialog.DataContext!).Message);
		dialog.Close(button);
		await WaitFor(() => Dialogs().Count == 0, "The question stayed open.");
	}

	static List<HashSet<string>> Saved(MainWindowVM vm) => BlacklistStore.Load(vm.BlacklistedGroupsFile);
	static IEnumerable<string> Names(MainWindowVM vm) => vm.Duplicates.Select(d => Path.GetFileName(d.ItemInfo.Path));
	static IEnumerable<string> Names(IEnumerable<string> mark) => mark.Select(p => Path.GetFileName(p)!).Order();

	static void SelectAllWithTheKeyboard(Window window, ListBox list) {
		list.ContainerFromIndex(1)!.Focus(NavigationMethod.Tab);
		// Asked for as the app does: the headless platform keeps Ctrl+A on macOS too.
		var selectAll = Avalonia.Application.Current!.PlatformSettings!.HotkeyConfiguration.SelectAll[0];
		window.KeyPressQwerty(PhysicalKey.A, (RawInputModifiers)selectAll.KeyModifiers);
		HeadlessUi.Pump();
	}

	[Fact]
	public Task HighlightedRows_MarkAllTheirGroups() => HeadlessUi.Run(() => WithResults(4, async (vm, window, list) => {
		var said = new List<string>();
		vm.Announced += (text, _) => said.Add(text);
		foreach (int group in new[] { 0, 2 })
			list.SelectedItems!.Add(vm.ResultsRows.OfType<ResultsItemRow>().First(r => r.Item == vm.Duplicates[group * 2]));

		vm.MarkGroupAsNotAMatchCommand.Execute().Subscribe();
		await Answer(MessageBoxButtons.Yes, "Groups to mark as 'Not a match': 2");
		await WaitFor(() => vm.Duplicates.Count == 4, "The groups stayed in the list.");

		Assert.Equal(["g1_a.mp4", "g1_b.jpg", "g3_a.mp4", "g3_b.jpg"], Names(vm));
		Assert.Equal([["g0_a.mp4", "g0_b.mp4"], ["g2_a.mp4", "g2_b.mp4"]], Saved(vm).Select(Names));
		Assert.Contains("Groups marked as 'Not a match': 2", said);
	}));

	[Fact]
	public Task FilterThenSelectAll_MarksWhatIsShown_AndTheWholeGroups() => HeadlessUi.Run(() => WithResults(4, async (vm, window, list) => {
		vm.Duplicates.Add(File(vm.Duplicates[2].ItemInfo.GroupId, "other.mp4", image: false));
		vm.FilterByPath = "g1_";
		vm.RebuildResultsList();
		HeadlessUi.Pump();
		SelectAllWithTheKeyboard(window, list);
		Assert.Equal(["g1_a.mp4", "g1_b.jpg"], list.SelectedItems!.Cast<ResultsItemRow>().Select(r => Path.GetFileName(r.Item.ItemInfo.Path)));

		vm.MarkGroupAsNotAMatchCommand.Execute().Subscribe();
		await WaitFor(() => vm.Duplicates.Count == 6, "The group stayed in the list."); // one group: no question

		Assert.Equal(["g1_a.mp4", "g1_b.jpg", "other.mp4"], Names(Assert.Single(Saved(vm))));
	}));

	[Fact]
	public Task No_ChangesNothing() => HeadlessUi.Run(() => WithResults(3, async (vm, window, list) => {
		SelectAllWithTheKeyboard(window, list);
		Assert.Equal(6, list.SelectedItems!.Count);

		var command = vm.MarkGroupsAsNotAMatch(vm.Duplicates.Select(d => d.ItemInfo.GroupId));
		await Answer(MessageBoxButtons.No, "Groups to mark as 'Not a match': 3");
		await command;

		Assert.Equal(6, vm.Duplicates.Count);
		Assert.Empty(Saved(vm));
	}));

	static MenuItem RowMenuEntry(ListBox list, int index) {
		var container = list.ContainerFromIndex(index)!;
		var menu = container.GetVisualDescendants().OfType<Border>().First(b => b.ContextMenu != null).ContextMenu!;
		container.RaiseEvent(new ContextRequestedEventArgs());
		HeadlessUi.Pump();
		var entry = menu.Items.OfType<MenuItem>().Single(m => (m.Header as string) == "Mark as 'Not a match'");
		return entry;
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public Task TheRowMenu_TakesTheHighlightedRows_OnlyWhenItsRowIsOneOfThem(bool onHighlighted) => HeadlessUi.Run(() => WithResults(3, async (vm, window, list) => {
		// Rows: header, two files, header, two files, header, two files.
		list.SelectedItems!.Add(vm.ResultsRows[1]);
		list.SelectedItems!.Add(vm.ResultsRows[4]);
		var entry = RowMenuEntry(list, onHighlighted ? 4 : 7);

		entry.Command!.Execute(entry.CommandParameter);
		if (onHighlighted) await Answer(MessageBoxButtons.Yes, "Groups to mark as 'Not a match': 2");
		await WaitFor(() => vm.Duplicates.Count < 6, "Nothing was marked.");

		Assert.Equal(onHighlighted ? ["g2_a.mp4", "g2_b.mp4"] : ["g0_a.mp4", "g0_b.mp4", "g1_a.mp4", "g1_b.jpg"], Names(vm));
	}));

	[Fact]
	public Task CheckedFiles_MarkTheirGroups_ButNotThoseTheFilterHides() => HeadlessUi.Run(() => WithResults(4, async (vm, window, list) => {
		vm.Duplicates[1].Checked = true; // g0_b.mp4
		vm.Duplicates[3].Checked = true; // g1_b.jpg, hidden below
		vm.FileType = vm.TypeFilters[1]; // Videos
		vm.RebuildResultsList();

		vm.MarkCheckedGroupsNotAMatchCommand.Execute().Subscribe();
		await Answer(MessageBoxButtons.Yes, "Groups to mark as 'Not a match': 1");
		await WaitFor(() => vm.Duplicates.Count == 6, "The group stayed in the list.");

		Assert.Equal(["g0_a.mp4", "g0_b.mp4"], Names(Assert.Single(Saved(vm))));
		Assert.Equal(1, vm.DuplicatesCheckedCounter);
	}));

	[Fact]
	public Task NothingChecked_SaysSo() => HeadlessUi.Run(() => WithResults(2, async (vm, window, list) => {
		vm.MarkCheckedGroupsNotAMatchCommand.Execute().Subscribe();
		await Answer(MessageBoxButtons.Ok, App.Lang["Message.NoMatchingDuplicates"]);
		Assert.Equal(4, vm.Duplicates.Count);
	}));

	[Fact]
	public Task WhenTheMarksCannotBeSaved_TheGroupsStay() => HeadlessUi.Run(() => WithResults(3, async (vm, window, list) => {
		Directory.CreateDirectory(vm.BlacklistedGroupsFile); // a folder where the file belongs
		var command = vm.MarkGroupsAsNotAMatch(vm.Duplicates.Select(d => d.ItemInfo.GroupId));
		await Answer(MessageBoxButtons.Yes, "Groups to mark");
		await Answer(MessageBoxButtons.Ok, "");
		await command;
		Assert.Equal(6, vm.Duplicates.Count);

		// And they are not saved along with the next mark.
		Directory.Delete(vm.BlacklistedGroupsFile);
		await vm.MarkGroupAsNotAMatch(vm.Duplicates[0].ItemInfo.GroupId);
		Assert.Equal(["g0_a.mp4", "g0_b.mp4"], Names(Assert.Single(Saved(vm))));
	}));

	[Fact]
	public Task ThousandsOfGroups_AreMarkedQuickly() => HeadlessUi.Run(() => WithResults(10_000, async (vm, window, list) => {
		var clock = Stopwatch.StartNew();
		SelectAllWithTheKeyboard(window, list);
		long selected = clock.ElapsedMilliseconds;
		Assert.Equal(20_000, list.SelectedItems!.Count);

		// Every second group: the worst case for taking rows out of the list.
		clock.Restart();
		var command = vm.MarkGroupsAsNotAMatch(vm.Duplicates.Where((_, i) => i % 4 == 0).Select(d => d.ItemInfo.GroupId));
		await Answer(MessageBoxButtons.Yes, "Groups to mark as 'Not a match': 5000");
		await command;
		Assert.Equal(10_000, vm.Duplicates.Count);
		Assert.Equal(5_000, Saved(vm).Count);
		Assert.True(selected < 5000 && clock.ElapsedMilliseconds < 5000, $"select all: {selected} ms, marking: {clock.ElapsedMilliseconds} ms");
	}));
}
