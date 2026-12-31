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
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// Renaming a result (#952): the name of the file to discard is given to the better copy. That
/// must not wait for the database, and the discarded file's row must not end up pointing at the
/// file that was kept.
/// </summary>
public class RenameResultTests {
	internal static async Task InOwnFolder(Func<string, Task> body) {
		HeadlessUi.Shell();
		string dir = Directory.CreateTempSubdirectory("vdf-rename").FullName;
		string? folder = DatabaseUtils.CustomDatabaseFolder;
		var entries = DatabaseUtils.Database.ToList();
		try {
			DatabaseUtils.Database.Clear();
			DatabaseUtils.CustomDatabaseFolder = dir;
			DatabaseUtils.InvalidateDatabaseFolder();
			await body(dir);
			Assert.Empty(HeadlessUi.Shell().Window.OwnedWindows.OfType<MessageBoxView>());
		}
		finally {
			foreach (var dialog in HeadlessUi.Shell().Window.OwnedWindows.OfType<MessageBoxView>().ToList()) dialog.Close();
			DatabaseUtils.FinishPendingSave();
			DatabaseUtils.Database.Clear();
			foreach (var entry in entries) DatabaseUtils.Database.Add(entry);
			DatabaseUtils.CustomDatabaseFolder = folder;
			DatabaseUtils.InvalidateDatabaseFolder();
			Directory.Delete(dir, true);
		}
	}

	static DuplicateItemVM Result(MainWindowVM vm, string path, Guid group, bool inDatabase = true) {
		File.WriteAllText(path, Path.GetFileName(path));
		var entry = new FileEntry(path) { mediaInfo = new MediaInfo() };
		if (inDatabase) DatabaseUtils.Database.Add(entry);
		var item = new DuplicateItemVM(new DuplicateItem(entry, 0f, group, DuplicateFlags.None));
		vm.Duplicates.Add(item);
		return item;
	}

	/// <summary>A message box nobody answers would hang the run.</summary>
	static async Task Finish(Task rename) {
		for (int i = 0; i < 250 && !rename.IsCompleted; i++) {
			if (HeadlessUi.Shell().Window.OwnedWindows.OfType<MessageBoxView>().FirstOrDefault() is { } dialog)
				Assert.Fail("Unexpected message box: " + ((MessageBoxVM)dialog.DataContext!).Message);
			await Task.Delay(20);
		}
		Assert.True(rename.IsCompleted, "The rename did not finish.");
		await rename;
	}

	[Fact]
	public Task ARename_DoesNotWaitForTheDatabase() => HeadlessUi.Run(() => InOwnFolder(async dir => {
		var vm = new MainWindowVM();
		var item = Result(vm, Path.Combine(dir, "a.mp4"), Guid.NewGuid());
		string target = Path.Combine(dir, "b.mp4");
		// Stands for a database that takes long to write; lets go after 3 seconds whatever happens.
		using var held = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		var slowDisk = Task.Run(() => {
			lock (DatabaseUtils.saveLock) {
				held.Set();
				release.Wait(TimeSpan.FromSeconds(3));
			}
		});
		held.Wait();

		await Finish(vm.RenameItem(item, target));

		Assert.False(slowDisk.IsCompleted, "The rename waited until the database was written.");
		Assert.True(File.Exists(target));
		Assert.Equal(target, item.ItemInfo.Path);
		release.Set();
		await slowDisk;
		DatabaseUtils.Database.Clear();
		Assert.True(DatabaseUtils.LoadDatabase());
		Assert.Equal(target, Assert.Single(DatabaseUtils.Database).Path);
	}));

	/// <summary>A delete changes the database just like a rename does.</summary>
	[Fact]
	public Task ADelete_DoesNotWaitForTheDatabase() => HeadlessUi.Run(() => InOwnFolder(async dir => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var discarded = Result(vm, Path.Combine(dir, "a.mp4"), group);
		var kept = Result(vm, Path.Combine(dir, "b.mp4"), group);
		var third = Result(vm, Path.Combine(dir, "c.mp4"), group);
		discarded.Checked = true;
		vm.RebuildResultsList();
		// Stands for a database that takes long to write; lets go after 3 seconds whatever happens.
		using var held = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		var slowDisk = Task.Run(() => {
			lock (DatabaseUtils.saveLock) {
				held.Set();
				release.Wait(TimeSpan.FromSeconds(3));
			}
		});
		held.Wait();

		vm.DeleteCheckedItemsPermanentlyCommand.Execute().Subscribe();
		MessageBoxView? Dialog() => HeadlessUi.Shell().Window.OwnedWindows.OfType<MessageBoxView>().SingleOrDefault();
		await HeadlessUi.Until(() => Dialog() != null);
		Dialog()!.Close(MessageBoxButtons.Yes);
		await HeadlessUi.Until(() => vm.Duplicates.Count == 2);

		Assert.False(slowDisk.IsCompleted, "The delete waited until the database was written.");
		Assert.False(File.Exists(discarded.ItemInfo.Path));
		release.Set();
		await slowDisk;
		DatabaseUtils.Database.Clear();
		Assert.True(DatabaseUtils.LoadDatabase());
		Assert.Equal(new[] { kept.ItemInfo.Path, third.ItemInfo.Path }, DatabaseUtils.Database.Select(e => e.Path).Order());
	}));

	[Theory]
	[InlineData(true)]
	[InlineData(false)] // deleted outside VDF, the row is still there
	public Task TakingTheNameOfAnotherResult_RemovesThatRow(bool fileStillExists) => HeadlessUi.Run(() => InOwnFolder(async dir => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var discarded = Result(vm, Path.Combine(dir, "good name.mp4"), group);
		var kept = Result(vm, Path.Combine(dir, "x264-final2.mp4"), group);
		var third = Result(vm, Path.Combine(dir, "third.mp4"), group);
		discarded.Checked = true;
		var keptEntry = DatabaseUtils.Database.Single(e => e.Path == kept.ItemInfo.Path);
		string target = discarded.ItemInfo.Path;
		if (!fileStillExists) File.Delete(target);

		await Finish(vm.RenameItem(kept, target));

		// With the old row left in place, "Delete checked" would delete the file that was kept.
		Assert.Equal([kept, third], vm.Duplicates);
		Assert.DoesNotContain(vm.Duplicates, d => d.Checked);
		Assert.Equal(0, vm.DuplicatesCheckedCounter);
		Assert.Equal("x264-final2.mp4", File.ReadAllText(target));
		Assert.Same(keptEntry, DatabaseUtils.Database.Single(e => e.Path == target));
	}));

	[Fact]
	public Task AFileTheDatabaseDoesNotKnow_IsRenamedInTheListToo() => HeadlessUi.Run(() => InOwnFolder(async dir => {
		var vm = new MainWindowVM();
		var item = Result(vm, Path.Combine(dir, "a.mp4"), Guid.NewGuid(), inDatabase: false);
		string target = Path.Combine(dir, "b.mp4");

		await Finish(vm.RenameItem(item, target));

		Assert.True(File.Exists(target));
		Assert.Equal(target, item.ItemInfo.Path);
	}));
}
