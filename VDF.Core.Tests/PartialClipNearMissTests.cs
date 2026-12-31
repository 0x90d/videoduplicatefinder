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
/// #935: an excerpt cut between two one-second blocks of its source scores just below the
/// threshold. The scan gives such a clip a second look at sub-second offsets.
/// </summary>
[Collection("DatabaseUtils")] // reads the shared static database and redirects the database folder
public class PartialClipNearMissTests : IDisposable {
	const int ClipSeconds = 20;
	const int NearMissBits = 8;   // 75%
	const int UnrelatedBits = 12; // 62.5%
	const int MatchingBits = 3;   // 90.6%

	readonly List<FileEntry> added = new();
	readonly ConcurrentQueue<string> reads = new();
	readonly string folder = Path.Combine(Path.GetTempPath(), "vdf-nearmiss-" + Guid.NewGuid().ToString("N"));
	readonly string dbFolder = Path.Combine(Path.GetTempPath(), "vdf-nearmiss-db-" + Guid.NewGuid().ToString("N"));
	readonly Random random = new(935);

	public PartialClipNearMissTests() {
		// The pair cache lives next to the database.
		Directory.CreateDirectory(dbFolder);
		DatabaseUtils.CustomDatabaseFolder = dbFolder;
		DatabaseUtils.InvalidateDatabaseFolder();
	}

	public void Dispose() {
		foreach (var e in added)
			DatabaseUtils.Database.Remove(e);
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		try { Directory.Delete(dbFolder, recursive: true); } catch (Exception) { }
	}

	FileEntry Add(string name, uint[] fingerprint) {
		var entry = new FileEntry {
			_Path = Path.Combine(folder, name),
			Folder = folder,
			FileSize = 1,
			invalid = false,
			AudioFingerprint = fingerprint,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(fingerprint.Length) },
		};
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	uint[] RandomBlocks(int count) => Enumerable.Range(0, count).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray();

	/// <summary>The source's blocks from <paramref name="start"/> on, with some of every 32 bits flipped.</summary>
	static uint[] Excerpt(uint[] source, int start, int wrongBits, int count = ClipSeconds) =>
		source.Skip(start).Take(count).Select(block => block ^ (uint)((1L << wrongBits) - 1)).ToArray();

	/// <summary>What a second read yields for a clip cut half a second before <paramref name="block"/>.</summary>
	uint[][] ShiftedByHalfASecond(uint[] source, int block) {
		uint[][] shifted = Enumerable.Range(1, 7).Select(_ => RandomBlocks(ClipSeconds - 1)).ToArray();
		shifted[3] = Excerpt(source, block, wrongBits: 1, count: ClipSeconds - 1); // index 3 = 4/8 of a second
		return shifted;
	}

	ScanEngine NewEngine(Func<FileEntry, uint[][]?> read) {
		var engine = new ScanEngine();
		engine.Settings.EnablePartialClipDetection = true;
		engine.Settings.PartialClipSimilarityThreshold = 0.8;
		engine.Settings.PartialClipRequireVisualMatch = false; // no frame decoding in this test
		engine.extractShiftedFingerprints = (entry, _) => {
			reads.Enqueue(Path.GetFileName(entry.Path));
			return read(entry);
		};
		engine.ElapsedTimer.Start();
		return engine;
	}

	[Fact]
	public void ClipCutBetweenTwoBlocks_IsFoundAtItsSubSecondOffset() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		var clip = Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		var engine = NewEngine(_ => ShiftedByHalfASecond(source, 11));

		engine.ScanForPartialDuplicates();

		Assert.Equal(2, engine.Duplicates.Count);
		DuplicateItem found = Assert.Single(engine.Duplicates, d => d.Path == clip.Path);
		Assert.True(found.Flags.HasFlag(DuplicateFlags.PartialClip));
		Assert.Equal(10.5, found.PartialClipOffset.TotalSeconds, 6);
		Assert.Equal(96.9f, found.Similarity, 0.1f);
	}

	[Fact]
	public void OnlyNearMissesAreReadAgain() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("matching.mp4", Excerpt(source, 5, MatchingBits, 21));
		Add("near.mp4", Excerpt(source, 10, NearMissBits, 22));
		Add("unrelated.mp4", Excerpt(source, 15, UnrelatedBits, 23));

		NewEngine(_ => null).ScanForPartialDuplicates();

		Assert.Equal("near.mp4", Assert.Single(reads));
	}

	[Fact]
	public void ClipNearSeveralSources_IsReadOnce_AndGoesToTheOneThatMatches() {
		uint[] right = RandomBlocks(60);
		uint[] wrong = RandomBlocks(80);
		uint[] clipBlocks = Excerpt(right, 10, NearMissBits);
		for (int i = 0; i < clipBlocks.Length; i++)
			wrong[30 + i] = clipBlocks[i] ^ 0xFF000000; // also 75%, but not at any sub-second offset
		Add("wrong.mp4", wrong);
		var source = Add("right.mp4", right);
		var clip = Add("clip.mp4", clipBlocks);
		var engine = NewEngine(_ => ShiftedByHalfASecond(right, 11));

		engine.ScanForPartialDuplicates();

		Assert.Single(reads);
		Assert.Equal(new[] { clip.Path, source.Path }.Order(), engine.Duplicates.Select(d => d.Path).Order());
	}

	[Fact]
	public void FailedRead_LeavesTheEntryAsItWas() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		var clip = Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		uint[] before = clip.AudioFingerprint!;
		var flags = clip.Flags;
		var engine = NewEngine(_ => null);

		engine.ScanForPartialDuplicates();

		Assert.Single(reads);
		Assert.Empty(engine.Duplicates);
		Assert.Same(before, clip.AudioFingerprint);
		Assert.Equal(flags, clip.Flags);
	}

	[Fact]
	public void ClipWhoseAudioCrashedTheProcess_IsNotReadAgain() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		// What the crash journal leaves behind: the flag, next to the fingerprint it had.
		Add("clip.mp4", Excerpt(source, 10, NearMissBits)).Flags.Set(EntryFlags.AudioFingerprintError);

		NewEngine(_ => ShiftedByHalfASecond(source, 11)).ScanForPartialDuplicates();

		Assert.Empty(reads);
	}

	[Fact]
	public void ThresholdAtOrBelowTheNearMissLimit_ReadsNothingAgain() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("clip.mp4", Excerpt(source, 10, UnrelatedBits));
		var engine = NewEngine(_ => null);
		engine.Settings.PartialClipSimilarityThreshold = 0.65;

		engine.ScanForPartialDuplicates();

		Assert.Empty(reads);
	}

	[Fact]
	public void Recheck_IsItsOwnProgressStage() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("a.mp4", Excerpt(source, 10, NearMissBits, 20));
		Add("b.mp4", Excerpt(source, 15, NearMissBits, 21));
		var engine = NewEngine(_ => null);
		var events = new ConcurrentQueue<ScanProgressSnapshot>();
		engine.Progress += (_, e) => events.Enqueue(e);

		engine.ScanForPartialDuplicates();

		var stage = events.Where(e => e.CurrentStage == "re-checking near-miss clips").ToList();
		Assert.Equal(0, stage.First().CurrentPosition);
		Assert.Equal(2, stage.Last().CurrentPosition);
		Assert.All(stage, e => Assert.Equal(2, e.MaxPosition));
	}

	[Fact]
	public void Recheck_EstimatesTheTimeLeftByFileSize_NotByClipCount() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		// The longer clip is read first.
		Add("small.mp4", Excerpt(source, 10, NearMissBits, 21)).FileSize = 1L << 20;
		Add("large.mp4", Excerpt(source, 30, NearMissBits, 20)).FileSize = 1000L << 20;
		var remaining = TimeSpan.Zero;
		ScanEngine engine = null!;
		engine = NewEngine(clip => {
			if (Path.GetFileName(clip.Path) == "small.mp4")
				Thread.Sleep(20);
			else
				remaining = engine.EstimateRemaining(1, 2);
			return null;
		});
		engine.Settings.MaxDegreeOfParallelism = 1;

		engine.ScanForPartialDuplicates();

		// 1000 times what the small one took. By the number of clips nothing would be left.
		Assert.True(remaining > TimeSpan.FromSeconds(10), $"remaining {remaining}");
		Assert.Equal(new[] { "small.mp4", "large.mp4" }, reads);
	}

	[Fact]
	public async Task Recheck_HonorsPause() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		var engine = NewEngine(_ => ShiftedByHalfASecond(source, 11));
		// Pause as soon as the re-check starts; the pair comparison before it honors pause too.
		engine.Progress += (_, e) => {
			if (e.CurrentStage == "re-checking near-miss clips" && e.CurrentPosition == 0)
				engine.pauseTokenSource.IsPaused = true;
		};

		var scan = Task.Run(engine.ScanForPartialDuplicates);
		var early = await Task.WhenAny(scan, Task.Delay(TimeSpan.FromMilliseconds(400)));
		Assert.NotSame(scan, early);
		Assert.Empty(reads);

		engine.pauseTokenSource.IsPaused = false;
		await scan.WaitAsync(TimeSpan.FromSeconds(30));
		Assert.Equal(2, engine.Duplicates.Count);
	}

	(ScanEngine engine, string[] read) Scan(Func<FileEntry, uint[][]?> read) {
		reads.Clear();
		var engine = NewEngine(read);
		engine.ScanForPartialDuplicates();
		return (engine, reads.ToArray());
	}

	[Fact]
	public void SecondScan_KeepsTheSubSecondMatch_WithoutReadingTheClipAgain() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		var clip = Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		Assert.Equal(2, Scan(_ => ShiftedByHalfASecond(source, 11)).engine.Duplicates.Count);

		var (engine, read) = Scan(_ => null);

		Assert.Empty(read);
		Assert.Equal(0, engine.PartialPairsComputed);
		Assert.Equal(2, engine.Duplicates.Count);
		Assert.Equal(10.5, Assert.Single(engine.Duplicates, d => d.Path == clip.Path).PartialClipOffset.TotalSeconds, 6);
	}

	[Fact]
	public void SecondScan_DoesNotReadASettledNonMatchAgain() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		uint[][] noMatch = Enumerable.Range(1, 7).Select(_ => RandomBlocks(ClipSeconds - 1)).ToArray();
		Assert.Single(Scan(_ => noMatch).read);

		var (engine, read) = Scan(_ => ShiftedByHalfASecond(source, 11));

		Assert.Empty(read);
		Assert.Empty(engine.Duplicates);
	}

	[Theory]
	[InlineData(null)] // could not be read (share offline)
	[InlineData(0)]    // read, but without any audio
	[InlineData(3)]    // the share went away a little later
	public void ClipThatCouldNotBeRead_GetsItsSecondLookOnTheNextScan(int? blocksRead) {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		uint[][]? incomplete = blocksRead is { } blocks ? Enumerable.Range(1, 7).Select(_ => RandomBlocks(blocks)).ToArray() : null;
		Assert.Empty(Scan(_ => incomplete).engine.Duplicates);

		var (engine, read) = Scan(_ => ShiftedByHalfASecond(source, 11));

		Assert.Single(read);
		Assert.Equal(0, engine.PartialPairsComputed); // only the second look is repeated, not the comparison
		Assert.Equal(2, engine.Duplicates.Count);
	}

	[Fact]
	public void StopDuringTheRecheck_KeepsWhatWasDone_AndTheNextScanDoesTheRest() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("a.mp4", Excerpt(source, 10, NearMissBits, 20));
		Add("b.mp4", Excerpt(source, 30, NearMissBits, 21));
		uint[][] ReadClip(FileEntry e) => ShiftedByHalfASecond(source, Path.GetFileName(e.Path) == "a.mp4" ? 11 : 31);

		reads.Clear();
		ScanEngine stopped = null!;
		stopped = NewEngine(e => {
			var shifted = ReadClip(e);
			stopped.cancelationTokenSource.Cancel(); // like a real read: what was being read when Stop came is thrown away
			return reads.Count == 1 ? shifted : null;
		});
		stopped.Settings.MaxDegreeOfParallelism = 1;
		stopped.ScanForPartialDuplicates();
		string done = Assert.Single(reads);

		var (engine, read) = Scan(ReadClip);

		Assert.Equal(0, engine.PartialPairsComputed);
		Assert.Equal(done == "a.mp4" ? "b.mp4" : "a.mp4", Assert.Single(read));
		Assert.Equal(new[] { "a.mp4", "b.mp4", "source.mp4" }, engine.Duplicates.Select(d => Path.GetFileName(d.Path)).Order());
	}

	/// <summary>Stop reports the end at once, so the next scan can start while the stopped one is still finishing.</summary>
	[Fact]
	public void NextScanStartedRightAfterAStop_DoesNotMakeTheStoppedOneLookComplete() {
		uint[] first = RandomBlocks(80), second = RandomBlocks(60);
		Add("first.mp4", first);
		Add("second.mp4", second);
		Add("near.mp4", Excerpt(first, 10, NearMissBits, 20));
		var match = Add("match.mp4", Excerpt(second, 5, MatchingBits, 21));
		var stopped = NewEngine(_ => ShiftedByHalfASecond(first, 11));
		stopped.Settings.MatchingMaxDegreeOfParallelism = 1;
		stopped.PartialSourceDone = i => {
			if (i != 0)
				return;
			stopped.cancelationTokenSource.Cancel();
			stopped.cancelationTokenSource = new CancellationTokenSource(); // what the next scan starts with
		};

		stopped.ScanForPartialDuplicates();

		Assert.Empty(reads);
		Assert.Empty(stopped.Duplicates); // they are the next scan's by now
		Assert.False(File.Exists(PartialClipCache.FilePath), "the comparison was not complete");
		var (engine, _) = Scan(_ => ShiftedByHalfASecond(first, 11));
		Assert.Contains(engine.Duplicates, d => d.Path == match.Path);
	}

	[Fact]
	public void KilledDuringTheRecheck_KeepsWhatTheLastCheckpointHad() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("a.mp4", Excerpt(source, 10, NearMissBits, 20));
		Add("b.mp4", Excerpt(source, 30, NearMissBits, 21));
		uint[][] ReadClip(FileEntry e) => ShiftedByHalfASecond(source, Path.GetFileName(e.Path) == "a.mp4" ? 11 : 31);
		byte[]? atTheKill = null;
		ScanEngine killed = null!;
		killed = NewEngine(e => {
			if (reads.Count == 1)
				killed.lastCheckpointTime = DateTime.UtcNow - TimeSpan.FromHours(1);
			else
				atTheKill = File.ReadAllBytes(PartialClipCache.FilePath);
			return ReadClip(e);
		});
		killed.Settings.MaxDegreeOfParallelism = 1;
		killed.ScanForPartialDuplicates();
		string done = reads.First();
		File.WriteAllBytes(PartialClipCache.FilePath, atTheKill!);

		var (engine, read) = Scan(ReadClip);

		Assert.Equal(0, engine.PartialPairsComputed);
		Assert.Equal(done == "a.mp4" ? "b.mp4" : "a.mp4", Assert.Single(read));
		Assert.Equal(new[] { "a.mp4", "b.mp4", "source.mp4" }, engine.Duplicates.Select(d => Path.GetFileName(d.Path)).Order());
	}

	[Fact]
	public void StopDuringThePairComparison_SavesNothing() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		var stopped = NewEngine(_ => null);
		stopped.cancelationTokenSource.Cancel();
		stopped.ScanForPartialDuplicates();

		Assert.False(File.Exists(PartialClipCache.FilePath));
		Assert.False(File.Exists(PartialClipCache.InterruptedFilePath));
		Assert.Equal(2, Scan(_ => ShiftedByHalfASecond(source, 11)).engine.Duplicates.Count);
	}

	/// <summary>Per-frame fingerprints of a clip cut half a second before <paramref name="block"/> of the source.</summary>
	static uint[] FramesFromHalfASecondBefore(uint[] source, int block, int frames = 158) =>
		// Without its first 4 frames the clip starts at the block; frames are 1365 samples apart at 11025 Hz.
		// All frames of a second are alike here, so a shift next to the right one scores the same.
		Enumerable.Range(0, frames).Select(i => i < 4 ? 0u : source[block + i * 1365 / 11025]).ToArray();

	(ScanEngine engine, string[] read) ScanWithFrames(Func<FileEntry, uint[]?> read) {
		reads.Clear();
		var engine = new ScanEngine();
		engine.Settings.EnablePartialClipDetection = true;
		engine.Settings.PartialClipSimilarityThreshold = 0.8;
		engine.Settings.PartialClipRequireVisualMatch = false; // no frame decoding in this test
		engine.extractFrameFingerprints = (entry, _) => {
			reads.Enqueue(Path.GetFileName(entry.Path));
			return read(entry);
		};
		engine.ElapsedTimer.Start();
		engine.ScanForPartialDuplicates();
		return (engine, reads.ToArray());
	}

	/// <summary>Another source that <paramref name="clip"/> just misses, at 40.5 seconds.</summary>
	FileEntry AddSourceOf(FileEntry clip, uint[] source, string name) {
		uint[] blocks = RandomBlocks(90);
		Array.Copy(source, 11, blocks, 41, ClipSeconds);
		for (int i = 0; i < ClipSeconds; i++)
			blocks[70 + i] = clip.AudioFingerprint![i] ^ 0xFF000000;
		return Add(name, blocks);
	}

	[Fact]
	public void NewSource_IsComparedWithoutReadingTheClipAgain_AlsoAfterTheClipWasRenamed() {
		uint[] source = RandomBlocks(60);
		var first = Add("source.mp4", source);
		var clip = Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		var (engine, read) = ScanWithFrames(_ => FramesFromHalfASecondBefore(source, 11));
		Assert.Equal("clip.mp4", Assert.Single(read));
		Assert.Equal(10.5, Assert.Single(engine.Duplicates, d => d.Path == clip.Path).PartialClipOffset.TotalSeconds, tolerance: 0.3);

		DatabaseUtils.Database.Remove(first);
		DatabaseUtils.Database.Remove(clip);
		clip.Path = Path.Combine(folder, "renamed.mp4");
		DatabaseUtils.Database.Add(clip);
		AddSourceOf(clip, source, "new source.mp4");
		(engine, read) = ScanWithFrames(_ => null);

		Assert.Empty(read);
		Assert.Equal(40.5, Assert.Single(engine.Duplicates, d => d.Path == clip.Path).PartialClipOffset.TotalSeconds, tolerance: 0.3);
	}

	/// <summary>
	/// The next scan runs while the stopped one still reads a clip: it stores the audio it reads all the
	/// same, and neither leaves the file open.
	/// </summary>
	[Fact]
	public void ScanStartedWhileAStoppedOneStillReads_StoresTheAudio() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		var clip = Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		var engine = new ScanEngine();
		engine.Settings.EnablePartialClipDetection = true;
		engine.Settings.PartialClipSimilarityThreshold = 0.8;
		engine.Settings.PartialClipRequireVisualMatch = false;
		int read = 0;
		engine.extractFrameFingerprints = (_, _) => {
			if (Interlocked.Increment(ref read) > 1)
				return FramesFromHalfASecondBefore(source, 11);
			engine.cancelationTokenSource.Cancel();
			engine.cancelationTokenSource = new CancellationTokenSource(); // what the next scan starts with
			engine.ScanForPartialDuplicates();
			return null; // the stopped read ends after it
		};
		engine.ElapsedTimer.Start();
		engine.ScanForPartialDuplicates();

		Assert.Equal(2, read);
		Assert.Contains(engine.Duplicates, d => d.Path == clip.Path);
		using (File.OpenHandle(AudioFrameStore.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
		using var store = AudioFrameStore.Open(AudioFrameStore.FilePath)!;
		Assert.True(store.Contains(clip.AudioFingerprint!));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void OpeningALargeStore_ShowsAsAStage(bool large) {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		using (AudioFrameStore.Open(AudioFrameStore.FilePath)) { }
		var engine = NewEngine(_ => null);
		if (large)
			engine.frameStoreSizeWorthAStage = 1;
		var stages = new ConcurrentQueue<string>();
		engine.Progress += (_, p) => stages.Enqueue(p.CurrentStage);

		engine.ScanForPartialDuplicates();

		Assert.Equal(large, stages.Contains("preparing the stored audio fingerprints"));
	}

	[Fact]
	public void ChangedClip_IsReadAgain() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		var clip = Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		ScanWithFrames(_ => RandomBlocks(158));

		clip.AudioFingerprint = Excerpt(source, 30, NearMissBits);
		var (engine, read) = ScanWithFrames(_ => FramesFromHalfASecondBefore(source, 31));

		Assert.Single(read);
		Assert.Equal(30.5, Assert.Single(engine.Duplicates, d => d.Path == clip.Path).PartialClipOffset.TotalSeconds, tolerance: 0.3);
	}

	[Fact]
	public void ReadCutShort_IsNotStored() {
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("clip.mp4", Excerpt(source, 10, NearMissBits));
		ScanWithFrames(_ => FramesFromHalfASecondBefore(source, 11, frames: 60));

		Assert.Single(ScanWithFrames(_ => FramesFromHalfASecondBefore(source, 11)).read);
		using var store = AudioFrameStore.Open(AudioFrameStore.FilePath);
		Assert.Equal(1, store!.Count);
	}

	[Fact]
	public void StoreThatCannotBeOpened_FallsBackToReadingTheClip() {
		Directory.CreateDirectory(AudioFrameStore.FilePath); // a folder in the file's place
		uint[] source = RandomBlocks(60);
		Add("source.mp4", source);
		Add("clip.mp4", Excerpt(source, 10, NearMissBits));

		var (engine, read) = ScanWithFrames(_ => FramesFromHalfASecondBefore(source, 11));

		Assert.Single(read);
		Assert.Equal(2, engine.Duplicates.Count);
	}

	[Fact]
	public void OffsetIsNeverNegative() {
		uint[] source = RandomBlocks(60);
		var (sim, offset) = ScanEngine.CompareShiftedFingerprints(ShiftedByHalfASecond(source, 0), source);
		Assert.True(sim > 0.9f);
		Assert.Equal(0, offset);
	}
}
