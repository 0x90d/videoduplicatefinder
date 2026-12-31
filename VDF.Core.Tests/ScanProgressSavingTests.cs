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

using VDF.Core.AI;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

/// <summary>
/// The one mechanism every stage of a scan saves its progress with: on the interval the user set
/// (#865, #868), on Pause, when the app closes, and with a last save at the end of the stage.
/// </summary>
[Collection("DatabaseUtils")] // saves the shared static database
public class ScanProgressSavingTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-progress-saving").FullName;

	public ScanProgressSavingTests() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = dir;
		DatabaseUtils.InvalidateDatabaseFolder();
		UnionEmbeddingStore.TestOverrideStorePath = Path.Combine(dir, "UnionEmbeddings.db");
	}

	public void Dispose() {
		UnionEmbeddingStore.TestOverrideStorePath = null;
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		Directory.Delete(dir, true);
	}

	string DatabaseFile => Path.Combine(dir, "ScannedFiles.db");

	static ScanEngine NewEngine(int intervalMinutes = 5) {
		var engine = new ScanEngine();
		engine.Settings.DatabaseCheckpointIntervalMinutes = intervalMinutes;
		engine.InitProgress(1000, "");
		return engine;
	}

	static void LetIntervalElapse(ScanEngine engine) => engine.lastCheckpointTime = DateTime.UtcNow - TimeSpan.FromHours(10);

	[Fact]
	public void RunsOncePerInterval() {
		var engine = NewEngine();
		int saves = 0;
		engine.BeginProgressSaves(() => saves++);

		engine.IncrementProgress("a");
		Assert.Equal(0, saves);
		LetIntervalElapse(engine);
		engine.IncrementProgress("b");
		engine.IncrementProgress("c"); // a second worker arriving right after must not save again
		Assert.Equal(1, saves);
		LetIntervalElapse(engine);
		engine.HeartbeatTick(); // a file that takes long reports nothing; the clock still runs
		Assert.Equal(2, saves);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(-1)]
	public void ZeroOrNegativeInterval_TurnsOffThePeriodicSavesOnly(int minutes) {
		var engine = NewEngine(minutes);
		int saves = 0;
		engine.BeginProgressSaves(() => saves++);
		LetIntervalElapse(engine);
		engine.IncrementProgress("a");
		Assert.Equal(0, saves);

		engine.SaveProgress();
		Assert.Equal(1, saves);
	}

	/// <summary>A write that itself outlasts the interval must not start again the moment it returns.</summary>
	[Fact]
	public void SlowSave_DoesNotImmediatelyRetrigger() {
		var engine = NewEngine();
		int saves = 0;
		engine.BeginProgressSaves(() => {
			saves++;
			LetIntervalElapse(engine);
		});
		LetIntervalElapse(engine);

		engine.IncrementProgress("a");
		engine.IncrementProgress("b");

		Assert.Equal(1, saves);
	}

	/// <summary>Workers must not queue behind a save in flight; the end of the stage and a closing app must.</summary>
	[Fact]
	public async Task OnlyTheEndOfTheStageWaitsForASaveInFlight() {
		var engine = NewEngine();
		using var inSave = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		int saves = 0;
		Action registered = engine.BeginProgressSaves(() => {
			Interlocked.Increment(ref saves);
			inSave.Set();
			release.Wait();
		});
		LetIntervalElapse(engine);
		var saver = Task.Run(() => engine.IncrementProgress("a"));
		Assert.True(inSave.Wait(TimeSpan.FromSeconds(30)));

		await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => engine.IncrementProgress("b")))).WaitAsync(TimeSpan.FromSeconds(30));
		bool finalSaved = false;
		var finish = Task.Run(() => engine.FinishProgressSaves(registered, () => finalSaved = true));
		await Task.WhenAny(finish, Task.Delay(200));
		Assert.False(finalSaved, "two saves of the same file at once");

		release.Set();
		await Task.WhenAll(saver, finish).WaitAsync(TimeSpan.FromSeconds(30));
		Assert.True(finalSaved);
		engine.SaveProgress();
		Assert.Equal(1, saves); // the stage is over
	}

	[Fact]
	public void StoppedScanEndingLate_DoesNotTakeTheNextScansSavesAway() {
		var engine = NewEngine();
		Action old = engine.BeginProgressSaves(() => { });
		int saves = 0;
		engine.BeginProgressSaves(() => saves++);

		engine.FinishProgressSaves(old, () => { });
		engine.SaveProgress();

		Assert.Equal(1, saves);
	}

	[Fact]
	public void Pause_SavesTheRunningStage_AndAgainWhenAnotherItemIsDone() {
		var engine = NewEngine(intervalMinutes: 0);
		engine.PrepareCompare();
		try {
			engine.InitProgress(1000, "");
			int saves = 0;
			engine.BeginProgressSaves(() => Interlocked.Increment(ref saves));
			engine.IncrementProgress("a");
			Assert.Equal(0, saves);

			engine.Pause();
			Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref saves) == 1, TimeSpan.FromSeconds(30)));
			// A worker finishes the file it was on.
			engine.IncrementProgress("b");
			Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref saves) == 2, TimeSpan.FromSeconds(30)));
			Thread.Sleep(1200); // two heartbeats: nothing new, nothing to write
			Assert.Equal(2, Volatile.Read(ref saves));
		}
		finally {
			engine.Stop();
		}
	}

	/// <summary>An empty database not loaded yet must never replace the one on disk.</summary>
	[Fact]
	public void NothingIsSaved_BeforeAStageHasSomethingToSave() {
		File.WriteAllText(DatabaseFile, "the user's database");
		var engine = NewEngine();
		engine.PrepareCompare();
		try {
			engine.Pause();
			LetIntervalElapse(engine);
			engine.IncrementProgress("a");
			engine.SaveProgress();
			Thread.Sleep(200);
		}
		finally {
			engine.Stop();
		}
		Assert.Equal("the user's database", File.ReadAllText(DatabaseFile));
	}

	[Fact]
	public void Gathering_SavesDatabaseAndEmbeddings() {
		var entry = new FileEntry { _Path = Path.Combine(dir, "a.mp4"), Folder = dir, FileSize = 1 };
		DatabaseUtils.Database.Add(entry);
		var engine = NewEngine();
		engine.unionEmbeddingStore = UnionEmbeddingStore.Load();
		engine.BeginProgressSaves(engine.SaveGatheringProgress);
		engine.unionEmbeddingStore.Put(entry, 0.5, new byte[EmbeddingMath.Dimensions]);

		LetIntervalElapse(engine);
		engine.IncrementProgress("a.mp4");

		Assert.True(File.Exists(DatabaseFile));
		Assert.True(UnionEmbeddingStore.Load().HasEmbedding(entry, 0.5));
	}

	/// <summary>Checkpoints run while the embedding worker adds records: none may count as saved unless it was.</summary>
	[Fact]
	public async Task EmbeddingsAddedDuringACheckpoint_AreInTheNextSave() {
		var store = UnionEmbeddingStore.Load();
		int added = 0;
		void Put() => store.Put(new FileEntry { _Path = Path.Combine(dir, $"{added++}.mp4"), Folder = dir, FileSize = 1 }, 0, new byte[EmbeddingMath.Dimensions]);
		while (added < 5_000) // enough that writing them takes a moment
			Put();
		for (int round = 0; round < 10; round++) {
			Put();
			var save = Task.Run(() => store.Save(null));
			SpinWait.SpinUntil(() => save.IsCompleted || File.Exists(UnionEmbeddingStore.StorePath + ".tmp"));
			while (File.Exists(UnionEmbeddingStore.StorePath + ".tmp"))
				Put();
			await save;
			store.Save(null);
			Assert.Equal(added, UnionEmbeddingStore.Load().Count);
		}
	}

	[Fact]
	public void Comparison_WritesTheDatabaseOnlyWhenItChangedIt() {
		var entry = new FileEntry {
			_Path = Path.Combine(dir, "a.mkv"), Folder = dir, FileSize = 1,
			mediaInfo = new MediaInfo { Streams = [new MediaInfo.StreamInfo { Index = "0", CodecType = "audio" }] },
		};
		File.WriteAllBytes(entry.Path, new byte[1]);
		DatabaseUtils.Database.Add(entry);
		var engine = NewEngine();
		LetIntervalElapse(engine);
		engine.IncrementProgress("a");
		Assert.False(File.Exists(DatabaseFile));

		engine.Duplicates.Add(new DuplicateItem(entry, 0f, Guid.NewGuid(), DuplicateFlags.None));
		engine.BackfillTrackLanguages(_ => entry, _ => new MediaInfo {
			Streams = [new MediaInfo.StreamInfo { Index = "0", CodecType = "audio", Language = "deu" }],
		}, CancellationToken.None);
		engine.SaveProgress(); // what a stopped scan ends with

		Assert.True(File.Exists(DatabaseFile));
		DateTime written = File.GetLastWriteTimeUtc(DatabaseFile);
		LetIntervalElapse(engine);
		engine.IncrementProgress("b");
		Assert.Equal(written, File.GetLastWriteTimeUtc(DatabaseFile));
	}

	[Fact]
	public void HashesComputedByTheComparison_AreSaved() {
		var entry = new FileEntry {
			_Path = Path.Combine(dir, "a.mp4"), Folder = dir, FileSize = 1,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(4) },
		};
		entry.grayBytes[2] = new byte[GrayBytesUtils.Side * GrayBytesUtils.Side];
		DatabaseUtils.Database.Add(entry);
		var engine = NewEngine();
		engine.positionList.Add(0.5f);

		Assert.True(engine.TryBuildCompareSnapshot(entry, usePHashing: true));
		engine.SaveProgress();

		Assert.True(File.Exists(DatabaseFile));
	}

	/// <summary>Loading migrates old entries: a comparison stopped right after it must not do that for nothing.</summary>
	[Fact]
	public void DatabaseLoadedByTheComparison_IsSaved() {
		DatabaseUtils.Database.Add(new FileEntry { _Path = Path.Combine(dir, "a.mp4"), Folder = dir, FileSize = 1 });
		DatabaseUtils.SaveDatabase();
		DatabaseUtils.Database.Clear();
		File.SetLastWriteTimeUtc(DatabaseFile, DateTime.UnixEpoch);
		var engine = NewEngine();
		engine.Settings.CustomDatabaseFolder = dir;

		engine.PrepareCompareEntries();
		engine.SaveProgress();

		Assert.NotEqual(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(DatabaseFile));
		Assert.Single(DatabaseUtils.Database);
	}
}
