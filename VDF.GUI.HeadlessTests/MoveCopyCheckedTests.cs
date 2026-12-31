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
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Utils;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// "Move checked" and "Copy checked" leave checked files alone that the results filter hides,
/// as deleting does: nobody sees that they would go along.
/// </summary>
public class MoveCopyCheckedTests {
	static async Task InOwnFolder(Func<string, Task> body) {
		HeadlessUi.Shell();
		string dir = Directory.CreateTempSubdirectory("vdf-move").FullName;
		string? folder = DatabaseUtils.CustomDatabaseFolder;
		var entries = DatabaseUtils.Database.ToList();
		try {
			DatabaseUtils.Database.Clear();
			DatabaseUtils.CustomDatabaseFolder = Directory.CreateDirectory(Path.Combine(dir, "db")).FullName;
			DatabaseUtils.InvalidateDatabaseFolder();
			await body(dir);
		}
		finally {
			PickerDialogUtils.TestFolderPicker = null;
			foreach (var dialog in Dialogs()) dialog.Close();
			DatabaseUtils.FinishPendingSave();
			DatabaseUtils.Database.Clear();
			foreach (var entry in entries) DatabaseUtils.Database.Add(entry);
			DatabaseUtils.CustomDatabaseFolder = folder;
			DatabaseUtils.InvalidateDatabaseFolder();
			Directory.Delete(dir, true);
		}
	}

	static List<MessageBoxView> Dialogs() => HeadlessUi.Shell().Window.OwnedWindows.OfType<MessageBoxView>().ToList();

	static DuplicateItemVM Checked(MainWindowVM vm, string path, bool isImage) {
		File.WriteAllText(path, Path.GetFileName(path));
		var entry = new FileEntry(path) { mediaInfo = new MediaInfo(), IsImage = isImage };
		DatabaseUtils.Database.Add(entry);
		var item = new DuplicateItemVM(new DuplicateItem(entry, 0f, Guid.NewGuid(), DuplicateFlags.None));
		vm.Duplicates.Add(item);
		item.Checked = true;
		return item;
	}

	static Task Start(MainWindowVM vm, bool move) =>
		(move ? vm.MoveCheckedItemsCommand : vm.CopyCheckedItemsCommand).Execute().ToTask();

	static async Task WaitFor(Func<bool> condition, string what) {
		for (int i = 0; i < 250 && !condition(); i++) {
			await Task.Delay(20);
			HeadlessUi.Pump();
		}
		Assert.True(condition(), what);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public Task CheckedFilesTheFilterHides_StayWhereTheyAre(bool move) => HeadlessUi.Run(() => InOwnFolder(async dir => {
		var vm = new MainWindowVM();
		string target = Path.Combine(dir, "target"), shownPath = Path.Combine(dir, "film.mp4"), hiddenPath = Path.Combine(dir, "photo.jpg");
		var shown = Checked(vm, shownPath, isImage: false);
		var hidden = Checked(vm, hiddenPath, isImage: true);
		vm.FileType = vm.TypeFilters[1]; // Videos
		vm.RebuildResultsList();
		PickerDialogUtils.TestFolderPicker = () => [target];

		var command = Start(vm, move);
		await WaitFor(() => command.IsCompleted, "The command did not finish.");
		await command;

		Assert.Equal(["film.mp4"], Directory.GetFiles(target).Select(Path.GetFileName));
		Assert.Equal(!move, File.Exists(shownPath));
		Assert.True(File.Exists(hiddenPath));
		Assert.Equal(hiddenPath, hidden.ItemInfo.Path);
		Assert.Equal(Path.Combine(target, "film.mp4"), shown.ItemInfo.Path);
		Assert.True(hidden.Checked);

		// Without the filter both go.
		vm.FileType = vm.TypeFilters[0];
		vm.RebuildResultsList();
		string second = Path.Combine(dir, "second");
		PickerDialogUtils.TestFolderPicker = () => [second];
		command = Start(vm, move);
		await WaitFor(() => command.IsCompleted, "The command did not finish.");
		await command;
		Assert.Equal(["film.mp4", "photo.jpg"], Directory.GetFiles(second).Select(Path.GetFileName).Order());
	}));

	/// <summary>The rows keep their old paths until all files are moved, and moving does not rebuild the list.</summary>
	[Fact]
	public Task ACheckEndingDuringAMove_DoesNotShowMovedFilesAsDeleted() => HeadlessUi.Run(() => InOwnFolder(async dir => {
		var vm = new MainWindowVM();
		string target = Path.Combine(dir, "target");
		var group = Guid.NewGuid();
		var items = new[] { "a.mp4", "b.mp4" }.Select(name => Checked(vm, Path.Combine(dir, name), isImage: false)).ToList();
		foreach (var item in items) item.ItemInfo.GroupId = group;
		PickerDialogUtils.TestFolderPicker = () => [target];
		vm.RebuildResultsList();
		using var check = new ManualResetEventSlim();
		vm.RememberedFileExists = path => {
			check.Wait(TimeSpan.FromSeconds(30));
			return File.Exists(path);
		};
		vm.RebuildResultsList(); // the check now holds the old paths
		var rows = vm.ResultsRows.OfType<ResultsItemRow>().ToList();
		Assert.Equal(2, rows.Count);
		var best = rows.Single(r => r.IsBest);
		// Saving the database comes after the last file, so this stops the move right there.
		using var held = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		var slowDisk = Task.Run(() => {
			lock (DatabaseUtils.saveLock) {
				held.Set();
				release.Wait(TimeSpan.FromSeconds(30));
			}
		});
		held.Wait();
		try {
			var command = Start(vm, move: true);
			await WaitFor(() => Directory.Exists(target) && Directory.GetFiles(target).Length == 2 && !items.Any(i => File.Exists(i.ItemInfo.Path)),
				"The files were not moved.");
			check.Set();
			await vm.RememberedFilesCheck;
			Assert.False(command.IsCompleted);
			release.Set();
			await WaitFor(() => command.IsCompleted, "The command did not finish.");
			await command;

			Assert.All(items, i => Assert.Equal(target, Path.GetDirectoryName(i.ItemInfo.Path)));
			Assert.Equal(rows, vm.ResultsRows.OfType<ResultsItemRow>());
			Assert.All(rows, r => Assert.False(r.IsTombstone || r.IsOffline));
			Assert.All(rows, r => Assert.DoesNotContain(App.Lang["DupList.AlreadyDeleted"], r.AccessibleName));
			Assert.Same(best, rows.Single(r => r.IsBest));
		}
		finally {
			check.Set();
			release.Set();
			await slowDisk;
		}
	}));

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public Task OnlyHiddenFilesChecked_SaysSoInsteadOfAskingForAFolder(bool move) => HeadlessUi.Run(() => InOwnFolder(async dir => {
		var vm = new MainWindowVM();
		Checked(vm, Path.Combine(dir, "photo.jpg"), isImage: true);
		vm.FileType = vm.TypeFilters[1];
		vm.RebuildResultsList();
		bool asked = false;
		PickerDialogUtils.TestFolderPicker = () => { asked = true; return null; };

		var command = Start(vm, move);
		await WaitFor(() => command.IsCompleted || Dialogs().Count > 0, "Neither a message nor an end.");

		var dialog = Assert.Single(Dialogs());
		Assert.Equal(App.Lang["Message.NoMatchingDuplicates"], ((MessageBoxVM)dialog.DataContext!).Message);
		dialog.Close();
		await WaitFor(() => command.IsCompleted, "The command did not finish.");
		await command;
		Assert.False(asked);
	}));
}
