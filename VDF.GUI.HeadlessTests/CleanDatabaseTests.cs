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
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

public class CleanDatabaseTests {
	/// <summary>
	/// The engine starts with its own defaults, one file at a time among them, and only a scan
	/// gave it the user's settings.
	/// </summary>
	[Fact]
	public Task CleanupBeforeTheFirstScan_UsesTheSettings() => Cleanup(files: 0, (vm, _) =>
		Assert.Equal(3, vm.Scanner.Settings.MaxDegreeOfParallelism));

	/// <summary>Nothing is removed while the files are counted through, so the text must not say so.</summary>
	[Fact]
	public Task Counter_SaysFilesAreChecked_AndCleaningOnlyAfterwards() => Cleanup(files: 250, (_, texts) =>
		Assert.Equal([
			"Checking which files still exist... 100/250",
			"Checking which files still exist... 200/250",
			"Cleaning database..."], texts.SkipWhile(t => !t.Contains('/'))));

	static Task Cleanup(int files, Action<MainWindowVM, List<string>> check) => HeadlessUi.Run(async () => {
		HeadlessUi.Shell();
		string dir = Directory.CreateTempSubdirectory("vdf-cleanup").FullName;
		string? folder = DatabaseUtils.CustomDatabaseFolder;
		int parallelism = SettingsFile.Instance.MaxDegreeOfParallelism;
		var entries = DatabaseUtils.Database.ToList();
		MessageBoxView[] Dialogs() => HeadlessUi.Shell().Window.OwnedWindows.OfType<MessageBoxView>().ToArray();
		try {
			DatabaseUtils.Database.Clear();
			DatabaseUtils.CustomDatabaseFolder = dir;
			DatabaseUtils.InvalidateDatabaseFolder();
			SettingsFile.Instance.MaxDegreeOfParallelism = 3;
			for (int i = 0; i < files; i++)
				DatabaseUtils.Database.Add(new FileEntry { Path = Path.Combine(dir, $"{i}.mp4") });
			var vm = new MainWindowVM();
			var texts = new List<string>();
			vm.PropertyChanged += (_, e) => {
				if (e.PropertyName == nameof(vm.IsBusyOverlayText) && !string.IsNullOrEmpty(vm.IsBusyOverlayText))
					texts.Add(vm.IsBusyOverlayText);
			};

			vm.CleanDatabaseCommand.Execute().Subscribe();
			for (int i = 0; i < 250 && Dialogs().Length == 0; i++)
				await Task.Delay(20);

			Assert.Single(Dialogs()); // "done"
			check(vm, texts);
		}
		finally {
			foreach (var dialog in Dialogs()) dialog.Close();
			SettingsFile.Instance.MaxDegreeOfParallelism = parallelism;
			DatabaseUtils.FinishPendingSave();
			DatabaseUtils.Database.Clear();
			foreach (var entry in entries) DatabaseUtils.Database.Add(entry);
			DatabaseUtils.CustomDatabaseFolder = folder;
			DatabaseUtils.InvalidateDatabaseFolder();
			Directory.Delete(dir, true);
		}
	});
}
