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

using VDF.Core.Utils;

namespace VDF.Core.Tests;

/// <summary>
/// #952: renaming a result rewrote the whole database before the window reacted again. The save
/// now runs in the background, and must neither lose a change nor bring back an older state.
/// </summary>
[Collection("DatabaseUtils")] // redirects the process-wide database folder
public class BackgroundDatabaseSaveTests : IDisposable {
	static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
	readonly string dir = Directory.CreateTempSubdirectory("vdf-background-save").FullName;

	public BackgroundDatabaseSaveTests() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = dir;
		DatabaseUtils.InvalidateDatabaseFolder();
	}

	public void Dispose() {
		DatabaseUtils.FinishPendingSave();
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		if (Directory.Exists(dir)) Directory.Delete(dir, true);
	}

	string PathOf(string name) => Path.Combine(dir, name);

	FileEntry Add(string name, long size = 1) {
		var entry = new FileEntry { Path = PathOf(name), FileSize = size };
		DatabaseUtils.Database.Add(entry);
		return entry;
	}

	/// <summary>What the next start of VDF would find.</summary>
	static string[] NamesOnDisk() {
		DatabaseUtils.Database.Clear();
		Assert.True(DatabaseUtils.LoadDatabase());
		return DatabaseUtils.Database.Select(e => Path.GetFileName(e.Path)).Order().ToArray();
	}

	[Fact]
	public void SeveralChanges_TheNewestStateIsOnDisk() {
		var entry = Add("0.mp4");
		for (int i = 1; i <= 20; i++) {
			DatabaseUtils.UpdateFilePath(PathOf($"{i}.mp4"), entry);
			DatabaseUtils.SaveDatabaseInBackground();
		}
		// Loading waits for the save, otherwise a scan started right after a rename would undo it.
		Assert.Equal(["20.mp4"], NamesOnDisk());
	}

	[Fact]
	public async Task AnOlderBackgroundSave_DoesNotReplaceANewerOne() {
		var entry = Add("old.mp4");
		Task background;
		lock (DatabaseUtils.saveLock) {
			background = DatabaseUtils.SaveDatabaseInBackground(); // has the old name, waits for the lock
			DatabaseUtils.UpdateFilePath(PathOf("new.mp4"), entry);
			DatabaseUtils.SaveDatabase();
		}
		await background.WaitAsync(Timeout);
		Assert.Equal(["new.mp4"], NamesOnDisk());
	}

	[Fact]
	public async Task ChangingTheDatabaseWhileItIsSaved_IsSafe() {
		for (int i = 0; i < 2000; i++) Add($"{i}.mp4");
		Task save = DatabaseUtils.SaveDatabaseInBackground();
		foreach (var entry in DatabaseUtils.Database.ToArray())
			DatabaseUtils.UpdateFilePath(entry.Path + ".renamed.mp4", entry);
		await save.WaitAsync(Timeout);
		await DatabaseUtils.SaveDatabaseInBackground().WaitAsync(Timeout);
		var names = NamesOnDisk();
		Assert.Equal(2000, names.Length);
		Assert.All(names, n => Assert.EndsWith(".renamed.mp4", n));
	}

	[Fact]
	public async Task AFailedSave_IsReportedAndTheNextOneWorks() {
		Add("a.mp4");
		DatabaseUtils.SaveDatabase(); // the folder is known from here on
		Directory.Delete(dir, true);
		await Assert.ThrowsAnyAsync<IOException>(() => DatabaseUtils.SaveDatabaseInBackground().WaitAsync(Timeout));
		Directory.CreateDirectory(dir);
		await DatabaseUtils.SaveDatabaseInBackground().WaitAsync(Timeout);
		Assert.Equal(["a.mp4"], NamesOnDisk());
	}

	[Fact]
	public void RenamingOverAnotherEntry_KeepsTheRenamedFilesData() {
		Add("discarded.mp4", size: 1);
		var kept = Add("kept.mp4", size: 2);

		DatabaseUtils.UpdateFilePath(PathOf("discarded.mp4"), kept);

		Assert.Same(kept, Assert.Single(DatabaseUtils.Database));
	}
}
