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
using VDF.Web.Services;

namespace VDF.Web.Tests.Services;

[Collection("WebSettingsOverride")]
public class DatabaseCleanupTests : IDisposable {
	readonly WebTestFolder folder = new();
	readonly ScanService scan;
	string DatabaseFile => Path.Combine(folder.Database, "ScannedFiles.db");

	public DatabaseCleanupTests() {
		scan = folder.NewScan().Scan;
		DatabaseUtils.Database.Add(new FileEntry { Path = folder.In("gone.mp4"), mediaInfo = new MediaInfo() });
	}

	public void Dispose() => folder.Dispose();

	[Fact]
	public async Task FilesThatAreGone_AreRemoved() {
		DatabaseUtils.SaveDatabase();

		Assert.Equal(1, await scan.CleanDatabaseAsync());
		Assert.Empty(DatabaseUtils.Database);
	}

	/// <summary>VDF ended before the first save got its final name; loading reads that file too.</summary>
	[Fact]
	public async Task ADatabaseThatIsOnlyThereAsTheNewFile_IsCleaned() {
		DatabaseUtils.SaveDatabase();
		File.Move(DatabaseFile, Path.Combine(folder.Database, "ScannedFiles_new.db"));

		Assert.Equal(1, await scan.CleanDatabaseAsync());
	}

	/// <summary>As after choosing another database folder: what is in memory belongs to the previous one.</summary>
	[Fact]
	public async Task AFolderWithoutADatabase_DoesNotGetThePreviousOne() {
		Assert.Equal(0, await scan.CleanDatabaseAsync());
		Assert.Empty(Directory.GetFiles(folder.Database));
	}

	/// <summary>A share that is not mounted: the default folder would be used, which can hold another library.</summary>
	[Fact]
	public async Task AFolderThatIsNotThere_StopsTheCleanup() {
		DatabaseUtils.SaveDatabase();
		scan.Settings.CustomDatabaseFolder = folder.In("not-mounted");

		await Assert.ThrowsAsync<IOException>(scan.CleanDatabaseAsync);
		Assert.Single(DatabaseUtils.Database);
	}

	[Fact]
	public async Task ADatabaseThatCannotBeRead_StopsTheCleanup() {
		File.WriteAllText(DatabaseFile, "not a database");

		await Assert.ThrowsAsync<IOException>(scan.CleanDatabaseAsync);
		Assert.False(File.Exists(DatabaseFile));
		Assert.Single(DatabaseUtils.Database);
	}

	/// <summary>The scan writes the same files.</summary>
	[Fact]
	public async Task WhileAScanRuns_ItIsRefused() {
		DatabaseUtils.SaveDatabase();
		scan.ScanBegins();

		await Assert.ThrowsAsync<InvalidOperationException>(scan.CleanDatabaseAsync);
		Assert.Single(DatabaseUtils.Database);
	}

	/// <summary>Stop reports the end at once, while the scan's threads still finish and save.</summary>
	[Fact]
	public async Task WhileAStoppedScanStillFinishes_ItIsRefused() {
		DatabaseUtils.SaveDatabase();
		var running = typeof(ScanEngine).GetProperty("isScanning", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
		running.SetValue(scan.Engine, true);
		Assert.False(scan.IsBusy);

		await Assert.ThrowsAsync<InvalidOperationException>(scan.CleanDatabaseAsync);
		Assert.Single(DatabaseUtils.Database);
	}

	[Fact]
	public async Task AScanStartedDuringACleanup_WaitsForIt_AndCanBeStopped() {
		await scan.DatabaseGate.WaitAsync(); // as a cleanup does
		var start = scan.StartScanAndCompare();
		await Task.Delay(50);
		Assert.Equal(ScanState.Scanning, scan.State);
		Assert.False(start.IsCompleted);
		scan.Pause(); // the engine would ignore it and run while the page says "Paused"
		Assert.False(scan.IsPaused);

		scan.Stop();
		await start.WaitAsync(TimeSpan.FromSeconds(10));

		Assert.Equal(ScanState.Aborted, scan.State);
		Assert.False(scan.Engine.IsScanRunning);
	}

	/// <summary>The engine still has the list of the scan before, with files that were deleted or moved since.</summary>
	[Fact]
	public async Task StoppingAScanThatWaits_LeavesTheResultsAlone() {
		scan.Engine.Duplicates.Add(new DuplicateItem { Path = folder.In("deleted.mp4"), GroupId = Guid.NewGuid() });
		await scan.DatabaseGate.WaitAsync();
		var start = scan.StartScanAndCompare();

		scan.Stop();
		scan.Stop(); // from another page that still showed the button
		await start.WaitAsync(TimeSpan.FromSeconds(10));

		Assert.Equal(ScanState.Aborted, scan.State);
		Assert.Empty(scan.Results.Files);
	}

	/// <summary>The cleanup had just ended, so the wait was over although the scan had not gone on yet.</summary>
	[Fact]
	public async Task AScanStoppedJustAsItsWaitEnds_DoesNotStart() {
		var page = new OneThread();
		await scan.DatabaseGate.WaitAsync();
		Task start = null!;
		page.Run(() => start = scan.StartScanAndCompare());
		scan.DatabaseGate.Release();
		Assert.True(SpinWait.SpinUntil(() => page.HasWork, TimeSpan.FromSeconds(10)));

		scan.Stop();
		page.RunAll();
		await start.WaitAsync(TimeSpan.FromSeconds(10));

		Assert.Equal(ScanState.Aborted, scan.State);
		Assert.Equal(TimeSpan.Zero, scan.Engine.ElapsedTimer.Elapsed); // the engine starts it first
	}

	/// <summary>Goes on after an await only when told to, as a page that is busy.</summary>
	sealed class OneThread : SynchronizationContext {
		readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> work = new();
		public bool HasWork => !work.IsEmpty;
		public override void Post(SendOrPostCallback d, object? state) => work.Enqueue((d, state));
		public void Run(Action action) {
			var before = Current;
			SetSynchronizationContext(this);
			try { action(); }
			finally { SetSynchronizationContext(before); }
		}
		public void RunAll() => Run(() => { while (work.TryDequeue(out var w)) w.Callback(w.State); });
	}

	[Theory]
	[InlineData("delete")]
	[InlineData("move")]
	[InlineData("link")]
	[InlineData("clear")]
	public async Task WhatChangesTheDatabase_WaitsForACleanup(string what) {
		DatabaseUtils.SaveDatabase();
		var item = new DuplicateItem { Path = folder.In("gone.mp4"), GroupId = Guid.NewGuid() };
		await scan.DatabaseGate.WaitAsync();
		Task change = what switch {
			"delete" => scan.DeleteItemsAsync([item], permanent: true),
			"move" => scan.MoveItemsAsync([item], folder.In("moved")),
			"link" => scan.CreateLinksAsync([item], hardLinks: true),
			_ => scan.ClearDatabaseAsync(),
		};
		await Task.Delay(200);
		Assert.False(change.IsCompleted);
		Assert.Single(DatabaseUtils.Database);

		scan.DatabaseGate.Release();
		await change.WaitAsync(TimeSpan.FromSeconds(10));
		Assert.Equal(1, scan.DatabaseGate.CurrentCount);
	}

	/// <summary>Files can be deleted while a scan runs, and that must not take its Pause away.</summary>
	[Fact]
	public async Task AScanThatRuns_CanBePausedWhileFilesAreDeleted() {
		scan.ScanBegins();
		await scan.DatabaseGate.WaitAsync();

		scan.Pause();

		Assert.True(scan.IsPaused);
		scan.Resume();
	}
}
