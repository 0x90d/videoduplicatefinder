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

using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VDF.GUI.Data;
using VDF.GUI.Utils;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// #978: ticking files in the results list was saved by nothing, whatever the checkpoint
/// interval said, so a crash after days of review went back to the last deletion. These tests
/// write real files and read them back with a second view model, as the next start would.
/// </summary>
public class ReviewAutosaveScanResultsTests {

	/// <summary>Points the database folder, where the backup lives, at an empty temporary one.</summary>
	static async Task InOwnFolder(Func<string, Task> body) {
		HeadlessUi.Shell(); // first: creating the window loads the settings anew
		var settings = SettingsFile.Instance;
		var (folder, minutes, ask, backup) = (settings.CustomDatabaseFolder, settings.DatabaseCheckpointIntervalMinutes,
			settings.AskToSaveResultsOnExit, settings.BackupAfterListChanged);
		ThumbPack? pack = ThumbCacheHelpers.Provider;
		string dir = Directory.CreateTempSubdirectory("vdf-autosave").FullName;
		try {
			settings.CustomDatabaseFolder = dir;
			settings.DatabaseCheckpointIntervalMinutes = 5;
			await body(dir);
		}
		finally {
			foreach (var dialog in OpenDialogs()) dialog.Close();
			if (!ReferenceEquals(ThumbCacheHelpers.Provider, pack)) ThumbCacheHelpers.Provider?.Dispose();
			ThumbCacheHelpers.Provider = pack;
			(settings.CustomDatabaseFolder, settings.DatabaseCheckpointIntervalMinutes,
				settings.AskToSaveResultsOnExit, settings.BackupAfterListChanged) = (folder, minutes, ask, backup);
			try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
		}
	}

	static MainWindowVM Reviewing(out Clock clock) {
		var vm = new MainWindowVM();
		var time = clock = new Clock();
		vm.reviewAutosave = new ReviewAutosave(() => time.Now);
		var source = ResultsFixture.CreatePopulatedViewModel();
		var items = source.Duplicates.ToList();
		foreach (var item in items) item.ThumbnailKey = "preview"; // or the restore asks to load previews
		vm.AddDuplicatesInBulk(items);
		// Every new view model opens an empty preview pack, so this comes last.
		ThumbCacheHelpers.Provider!.AppendIfMissing("preview", stream => stream.Write(new byte[5000]));
		return vm;
	}

	sealed class Clock {
		internal DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
		internal void Pass(double minutes) => Now += TimeSpan.FromMinutes(minutes);
	}

	static List<MessageBoxView> OpenDialogs() =>
		HeadlessUi.Shell().Window.OwnedWindows.OfType<MessageBoxView>().ToList();

	static async Task<MessageBoxView> WaitForDialog() {
		for (int i = 0; i < 200; i++) {
			if (OpenDialogs() is [var dialog, ..]) return dialog;
			await Task.Delay(20);
		}
		throw new TimeoutException("no message box appeared");
	}

	/// <summary>A message box nobody answers would hang the whole run: fail with its text instead.</summary>
	static async Task WithoutQuestions(Task task) {
		while (await Task.WhenAny(task, Task.Delay(20)) != task)
			if (OpenDialogs() is [var dialog, ..])
				Assert.Fail("Unexpected message box: " + ((MessageBoxVM)dialog.DataContext!).Message);
		await task;
	}

	static async Task<MainWindowVM> NextStart() {
		var vm = new MainWindowVM();
		await WithoutQuestions(vm.RestoreBackupScanResults());
		return vm;
	}

	[Fact]
	public Task TickedFiles_SurviveACrash() => HeadlessUi.Run(() => InOwnFolder(async _ => {
		var vm = Reviewing(out var clock);
		await WithoutQuestions(vm.AutosaveReview()); // the first save, with the previews
		Assert.True(File.Exists(vm.BackupScanResultsFile));
		Assert.False(File.Exists(vm.ReviewProgressFile));
		DateTime full = File.GetLastWriteTimeUtc(vm.BackupScanResultsFile);

		vm.Duplicates[1].Checked = true;
		clock.Pass(4);
		await WithoutQuestions(vm.AutosaveReview());
		Assert.False(File.Exists(vm.ReviewProgressFile), "saved before the interval was over");
		clock.Pass(1);
		await WithoutQuestions(vm.AutosaveReview());

		// Only the list was written: the previews have not changed.
		Assert.True(File.Exists(vm.ReviewProgressFile));
		Assert.Equal(full, File.GetLastWriteTimeUtc(vm.BackupScanResultsFile));
		Assert.False(vm.IsBusy);

		var restarted = await NextStart();
		Assert.Equal([false, true, false, false], restarted.Duplicates.Select(d => d.Checked));
		Assert.Equal(1, restarted.DuplicatesCheckedCounter);
		Assert.True(ThumbCacheHelpers.Provider!.TryGetEntry("preview", out long _, out int length));
		Assert.Equal(5000, length);
	}));

	[Fact]
	public Task IntervalZero_SavesNothing() => HeadlessUi.Run(() => InOwnFolder(async _ => {
		SettingsFile.Instance.DatabaseCheckpointIntervalMinutes = 0;
		var vm = Reviewing(out var clock);
		vm.Duplicates[1].Checked = true;
		clock.Pass(600);
		await WithoutQuestions(vm.AutosaveReview());
		Assert.False(File.Exists(vm.BackupScanResultsFile));
		Assert.False(File.Exists(vm.ReviewProgressFile));
	}));

	[Fact]
	public Task WhilePreviewsLoad_OnlyTheListIsWritten_AndRestoresOnItsOwn() => HeadlessUi.Run(() => InOwnFolder(async _ => {
		var vm = Reviewing(out var _);
		vm.ShowThumbnailRetrievalProgressBar = true;
		vm.Duplicates[2].Checked = true;
		await WithoutQuestions(vm.AutosaveReview());
		Assert.False(File.Exists(vm.BackupScanResultsFile));

		var restored = new MainWindowVM();
		Task restoring = restored.RestoreBackupScanResults();
		(await WaitForDialog()).Close(); // the previews are missing, so it offers to load them
		await restoring;
		Assert.Equal([false, false, true, false], restored.Duplicates.Select(d => d.Checked));
	}));

	[Fact]
	public Task NewPreviews_AreSavedInAFullBackup_WhichReplacesTheList() => HeadlessUi.Run(() => InOwnFolder(async _ => {
		var vm = Reviewing(out var clock);
		await WithoutQuestions(vm.AutosaveReview());
		vm.Duplicates[0].Checked = true;
		clock.Pass(5);
		await WithoutQuestions(vm.AutosaveReview());
		Assert.True(File.Exists(vm.ReviewProgressFile));

		ThumbCacheHelpers.Provider!.AppendIfMissing("another", stream => stream.Write(new byte[70]));
		vm.Duplicates[1].Checked = true;
		clock.Pass(5);
		await WithoutQuestions(vm.AutosaveReview());
		Assert.False(File.Exists(vm.ReviewProgressFile));
		using (var zip = ZipFile.OpenRead(vm.BackupScanResultsFile))
			Assert.Equal(5070, zip.GetEntry("thumbs.pack")!.Length);
		Assert.Equal([true, true, false, false], (await NextStart()).Duplicates.Select(d => d.Checked));
	}));

	[Theory]
	[InlineData(true)]  // damaged
	[InlineData(false)] // left over from before the backup
	public Task AnUnusableList_FallsBackToTheFullBackup(bool damaged) => HeadlessUi.Run(() => InOwnFolder(async _ => {
		var vm = Reviewing(out var clock);
		vm.Duplicates[0].Checked = true;
		await WithoutQuestions(vm.AutosaveReview());
		vm.Duplicates[1].Checked = true;
		clock.Pass(5);
		await WithoutQuestions(vm.AutosaveReview());
		if (damaged)
			File.WriteAllBytes(vm.ReviewProgressFile, new byte[300]);
		else
			File.SetLastWriteTimeUtc(vm.ReviewProgressFile, File.GetLastWriteTimeUtc(vm.BackupScanResultsFile).AddMinutes(-1));
		Assert.Equal([true, false, false, false], (await NextStart()).Duplicates.Select(d => d.Checked));
	}));

	/// <summary>The reporter's drive had vanished half an hour before VDF crashed, and nothing said so.</summary>
	[Fact]
	public Task AFailingSave_IsReportedOnce_AndRecovers() => HeadlessUi.Run(() => InOwnFolder(async dir => {
		var vm = Reviewing(out var clock);
		string backup = vm.BackupScanResultsFile;
		Directory.CreateDirectory(backup); // a folder in its place: the file cannot be written

		Task failing = vm.AutosaveReview();
		var dialog = await WaitForDialog();
		Assert.Contains("could not be saved", ((MessageBoxVM)dialog.DataContext!).Message);
		dialog.Close();
		await failing;

		clock.Pass(5);
		await WithoutQuestions(vm.AutosaveReview());
		Assert.Empty(OpenDialogs());

		Directory.Delete(backup);
		clock.Pass(5);
		await WithoutQuestions(vm.AutosaveReview());
		Assert.True(File.Exists(backup));
	}));

	/// <summary>
	/// The backup was deleted before "Save results?" was asked. Cancel, or Windows ending VDF
	/// while the question was open, left nothing to restore.
	/// </summary>
	[Theory]
	[InlineData(MessageBoxButtons.Yes, true, true)]
	[InlineData(MessageBoxButtons.No, true, false)]
	[InlineData(MessageBoxButtons.Cancel, false, true)]
	public Task Closing_KeepsTheBackupUntilTheAnswer(MessageBoxButtons answer, bool closes, bool kept) => HeadlessUi.Run(() => InOwnFolder(async _ => {
		SettingsFile.Instance.AskToSaveResultsOnExit = true;
		var vm = Reviewing(out var clock);
		await WithoutQuestions(vm.AutosaveReview());
		vm.Duplicates[1].Checked = true;
		clock.Pass(5);
		await WithoutQuestions(vm.AutosaveReview());

		Task<bool> closing = vm.SaveScanResults();
		var dialog = await WaitForDialog();
		Assert.True(File.Exists(vm.BackupScanResultsFile));
		Assert.True(File.Exists(vm.ReviewProgressFile));
		dialog.Close(answer);
		Assert.Equal(closes, await closing);

		Assert.Equal(kept, File.Exists(vm.BackupScanResultsFile));
		if (!kept) Assert.False(File.Exists(vm.ReviewProgressFile));
		// After Cancel the review goes on, and so does saving it. After No nothing may come back.
		vm.Duplicates[2].Checked = true;
		clock.Pass(5);
		await WithoutQuestions(vm.AutosaveReview());
		Assert.Equal(answer == MessageBoxButtons.Cancel, File.Exists(vm.ReviewProgressFile));
	}));
}
