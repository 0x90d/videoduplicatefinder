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

using System.Collections.Concurrent;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

/// <summary>
/// #945: loading thumbnails ignored the "parallel files per hard disk" setting and gave every
/// drive the full number of parallel files. The drive type is pinned through the override
/// setting, so no test depends on the disk it runs on.
/// </summary>
public class ThumbnailDriveConcurrencyTests {
	static readonly string Folder = Path.Combine(Path.GetTempPath(), "vdf-thumbnail-drives");
	static readonly string Root = DriveScanPlanner.GetRootKey(Folder, DriveScanPlanner.SnapshotMountRoots());

	static ScanEngine Engine(string driveType, int all, int perHardDisk) {
		var engine = new ScanEngine();
		engine.Settings.MaxDegreeOfParallelism = all;
		engine.Settings.HddMaxDegreeOfParallelism = perHardDisk;
		engine.Settings.DriveTypeOverrides[Root] = driveType;
		engine.Settings.RememberDeletedContent = true; // the files don't exist: nothing is decoded
		engine.NoThumbnailImage = [9, 9, 9];
		return engine;
	}

	static List<DuplicateItem> Items(int count) => Enumerable.Range(0, count)
		.Select(i => new DuplicateItem { Path = Path.Combine(Folder, $"{i}.mp4"), Folder = Folder, GroupId = Guid.NewGuid() })
		.ToList();

	/// <summary>Peak number of files loading at once, with every load long enough to overlap.</summary>
	static async Task<int> Peak(ScanEngine engine, List<DuplicateItem> items) {
		int now = 0, peak = 0;
		var seen = new ConcurrentBag<DuplicateItem>();
		await engine.ForEachResultPerDrive(items, CancellationToken.None, async (item, token) => {
			int n = Interlocked.Increment(ref now);
			int old;
			while (n > (old = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, n, old) != old) { }
			await Task.Delay(20, token);
			seen.Add(item);
			Interlocked.Decrement(ref now);
		});
		Assert.Equal(items.Select(i => i.Path).Order(), seen.Select(i => i.Path).Order()); // each exactly once
		return peak;
	}

	[Theory]
	[InlineData("HDD", 8, 2, 2)]
	[InlineData("HDD", 8, 3, 3)]
	[InlineData("HDD", -1, 1, 1)]
	[InlineData("SSD", 8, 2, 8)]
	[InlineData("SSD", 1, 2, 1)] // 1 = strictly one file at a time
	public async Task EachDriveGetsItsOwnLimit(string driveType, int all, int perHardDisk, int expectedPeak) =>
		Assert.Equal(expectedPeak, await Peak(Engine(driveType, all, perHardDisk), Items(40)));

	[Fact]
	public async Task OneFileAtATime_KeepsTheOrderOfTheResults() {
		var items = Items(20);
		var order = new List<DuplicateItem>();
		await Engine("SSD", 1, 2).ForEachResultPerDrive(items, CancellationToken.None, (item, _) => {
			order.Add(item);
			return ValueTask.CompletedTask;
		});
		Assert.Equal(items, order);
	}

	[Fact]
	public async Task Stop_EndsLoading() {
		using var stop = new CancellationTokenSource();
		int started = 0;
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
			Engine("HDD", 8, 2).ForEachResultPerDrive(Items(200), stop.Token, async (_, token) => {
				if (Interlocked.Increment(ref started) == 4)
					stop.Cancel();
				await Task.Delay(5, token);
			}));
		Assert.InRange(started, 4, 20);
	}

	/// <summary>Both ways thumbnails are loaded: by themselves after a scan, and reloaded by the user.</summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task LoadingThumbnails_UsesTheHardDiskLimit(bool afterScan) {
		var engine = Engine("HDD", 8, 2);
		var items = Items(6);
		var log = new ConcurrentQueue<string>();
		void Collect(LogEntry entry) => log.Enqueue(entry.Message);
		Logger.Instance.LogEntryAdded += Collect;
		try {
			if (afterScan) {
				var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				engine.ThumbnailsRetrieved += (_, _) => done.TrySetResult();
				foreach (var item in items)
					engine.Duplicates.Add(item);
				engine.RetrieveThumbnails();
				await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
			}
			else
				await engine.RetrieveThumbnailsForItems(items);
		}
		finally {
			Logger.Instance.LogEntryAdded -= Collect;
		}

		Assert.Contains($"Thumbnails: drive '{Root}': 6 file(s), concurrency 2 (slow, user override)", log);
		Assert.All(items, item => Assert.Same(engine.NoThumbnailImage, Assert.Single(item.ImageList)));
	}
}
