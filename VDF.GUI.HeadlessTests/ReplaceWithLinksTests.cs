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
using VDF.TestSupport;

namespace VDF.GUI.HeadlessTests;

/// <summary>"Replace with hard links" keeps every file it cannot make a link for.</summary>
public class ReplaceWithLinksTests {
	static List<MessageBoxView> Dialogs() => HeadlessUi.Shell().Window.OwnedWindows.OfType<MessageBoxView>().ToList();

	static async Task<string> Answer(MessageBoxButtons button) {
		for (int i = 0; i < 500 && Dialogs().Count == 0; i++) {
			await Task.Delay(20);
			HeadlessUi.Pump();
		}
		var dialog = Assert.Single(Dialogs());
		string message = ((MessageBoxVM)dialog.DataContext!).Message;
		dialog.Close(button);
		HeadlessUi.Pump();
		return message;
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public Task CheckedFile_IsReplaced_OrStaysWhenNoLinkCanBeMade(bool linkable) => HeadlessUi.Run(async () => {
		HeadlessUi.Shell();
		string dir = Directory.CreateTempSubdirectory("vdf-links").FullName;
		string? folder = DatabaseUtils.CustomDatabaseFolder;
		var entries = DatabaseUtils.Database.ToList();
		IDisposable? cleanup = null;
		try {
			DatabaseUtils.Database.Clear();
			DatabaseUtils.CustomDatabaseFolder = Directory.CreateDirectory(Path.Combine(dir, "db")).FullName;
			DatabaseUtils.InvalidateDatabaseFolder();
			string keep = Path.Combine(dir, "keep.mp4"), dup = Path.Combine(dir, "dup.mp4");
			if (linkable) File.WriteAllText(keep, "keep");
			else if (UnlinkableFile.Create(dir, "keep") is var (path, c)) (keep, cleanup) = (path, c);
			else return;
			File.WriteAllText(dup, "duplicate");
			var vm = new MainWindowVM();
			Guid group = Guid.NewGuid();
			foreach (string file in new[] { keep, dup })
				vm.Duplicates.Add(new DuplicateItemVM(new DuplicateItem(new FileEntry(file) { mediaInfo = new MediaInfo() }, 0f, group, DuplicateFlags.None)));
			vm.Duplicates[1].Checked = true;
			vm.RebuildResultsList();

			vm.CreateHardLinksForCheckedItemsCommand.Execute().Subscribe();
			Assert.StartsWith(App.Lang["Message.ReplaceWithLinksConfirm"], await Answer(MessageBoxButtons.Yes));

			if (linkable) {
				for (int i = 0; i < 500 && vm.Duplicates.Count > 0; i++) {
					await Task.Delay(20);
					HeadlessUi.Pump();
				}
				Assert.Empty(vm.Duplicates);
				Assert.True(HardLinkUtils.AreSameFile(keep, dup));
			}
			else {
				Assert.Equal(string.Format(App.Lang["Message.DeleteCompletedWithFailures"], 0, 1, 1), await Answer(MessageBoxButtons.Ok));
				Assert.Equal("duplicate", File.ReadAllText(dup));
				Assert.Equal(2, vm.Duplicates.Count);
			}
		}
		finally {
			foreach (var dialog in Dialogs()) dialog.Close();
			DatabaseUtils.FinishPendingSave();
			DatabaseUtils.Database.Clear();
			foreach (var entry in entries) DatabaseUtils.Database.Add(entry);
			DatabaseUtils.CustomDatabaseFolder = folder;
			DatabaseUtils.InvalidateDatabaseFolder();
			cleanup?.Dispose();
			Directory.Delete(dir, true);
		}
	});
}
