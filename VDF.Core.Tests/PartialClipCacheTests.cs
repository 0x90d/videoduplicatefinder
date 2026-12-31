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
// The partial-clip comparison cache must be invisible except for speed: every run with a
// (possibly stale or damaged) cache has to give exactly the Duplicates a run without one gives.

using VDF.Core.Utils;

namespace VDF.Core.Tests;

[Collection("DatabaseUtils")] // reads the shared static database and redirects the database folder
public class PartialClipCacheTests : IDisposable {

	readonly List<FileEntry> added = new();
	readonly string dbFolder = Path.Combine(Path.GetTempPath(), "vdf-partialcache-" + Guid.NewGuid().ToString("N"));
	readonly string root = Path.Combine(Path.GetTempPath(), "vdf-pc-" + Guid.NewGuid().ToString("N"));

	public PartialClipCacheTests() {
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

	string CacheFile => Path.Combine(dbFolder, PartialClipCache.FileName);
	string InterruptedFile => Path.Combine(dbFolder, PartialClipCache.InterruptedFileName);

	FileEntry Add(string folder, string name, double durationSeconds, uint[] fingerprint) {
		string dir = Path.Combine(root, folder);
		var entry = new FileEntry {
			_Path = Path.Combine(dir, name),
			Folder = dir,
			FileSize = 1,
			invalid = false,
			IsImage = false,
			AudioFingerprint = fingerprint,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(durationSeconds) },
		};
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	void Remove(FileEntry e) {
		DatabaseUtils.Database.Remove(e);
		added.Remove(e);
	}

	static readonly uint[] SourceFp =
		{ 0x0F0F0F0F, 0x12345678, 0xA5A5A5A5, 0xDEADBEEF, 0xCAFEBABE, 0x11223344, 0x55667788, 0x99AABBCC, 0x0BADF00D, 0xFEEDFACE };

	static uint[] Unrelated(int seed, int length) {
		var rng = new Random(seed);
		return Enumerable.Range(0, length).Select(_ => (uint)rng.NextInt64(1, uint.MaxValue)).ToArray();
	}

	/// <summary>Source, a clip inside it, and an unrelated video.</summary>
	void AddBasicLibrary() {
		Add("a", "source.mp4", 100, SourceFp);
		Add("b", "clip.mp4", 30, SourceFp[2..5]);
		Add("c", "other.mp4", 50, Unrelated(1, 6));
	}

	static ScanEngine NewEngine(Action<Settings>? configure = null) {
		var engine = new ScanEngine();
		engine.Settings.EnablePartialClipDetection = true;
		engine.Settings.PartialClipRequireVisualMatch = false; // no frame decoding in this test
		configure?.Invoke(engine.Settings);
		engine.ElapsedTimer.Start();
		return engine;
	}

	/// <summary>Group ids are random per run, so a group is identified by the paths in it.</summary>
	static List<string> Normalize(ScanEngine engine) {
		var groupPaths = engine.Duplicates.GroupBy(d => d.GroupId)
			.ToDictionary(g => g.Key, g => string.Join("|", g.Select(d => d.Path).OrderBy(p => p, StringComparer.Ordinal)));
		return engine.Duplicates
			.Select(d => $"{d.Path}#{groupPaths[d.GroupId]}#{d.Flags}#{d.PartialClipOffset}#{d.Similarity:R}")
			.OrderBy(s => s, StringComparer.Ordinal).ToList();
	}

	(List<string> result, long computed) Run(Action<Settings>? configure = null) {
		var engine = NewEngine(configure);
		engine.ScanForPartialDuplicates();
		return (Normalize(engine), engine.PartialPairsComputed);
	}

	(List<string> result, long computed) RunWithoutCache(Action<Settings>? configure = null) {
		File.Delete(CacheFile);
		File.Delete(InterruptedFile);
		return Run(configure);
	}

	/// <summary>One source after the other, stopped once <paramref name="lastSource"/> is done. Returns the pairs computed.</summary>
	long RunStoppedAfter(int lastSource, Action<Settings>? configure = null) {
		var engine = NewEngine(configure);
		engine.Settings.MatchingMaxDegreeOfParallelism = 1;
		engine.PartialSourceDone = i => {
			if (i == lastSource)
				engine.cancelationTokenSource.Cancel();
		};
		engine.ScanForPartialDuplicates();
		return engine.PartialPairsComputed;
	}

	/// <summary>Videos of different lengths, many of them clips of a longer one.</summary>
	void AddRandomLibrary(int seed, int count) {
		var rng = new Random(seed);
		uint[] longest = Unrelated(seed, 200);
		for (int k = 0; k < count; k++) {
			int len = 100 - k * 3;
			int start = rng.Next(0, 200 - len);
			Add("f" + rng.Next(3), $"v{k}.mp4", len, k % 2 == 0 ? longest[start..(start + len)] : Unrelated(seed + k, len));
		}
	}

	[Fact]
	public void SecondRunOverSameEntries_GivesSameResultsAndComputesNothing() {
		AddBasicLibrary();

		var first = Run();
		Assert.True(first.computed > 0);
		Assert.True(File.Exists(CacheFile));
		Assert.Equal(2, first.result.Count); // source + clip

		var second = Run();
		Assert.Equal(first.result, second.result);
		Assert.Equal(0, second.computed);
	}

	/// <summary>
	/// A cache that cannot be loaded costs this scan's comparing, but nothing stored: only a complete
	/// comparison replaces the file, and a stopped one leaves it alone.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void FileLockedWhileLoading_IsReplacedOnlyByACompleteComparison(bool stopped) {
		AddBasicLibrary();
		var first = Run();
		byte[] before = File.ReadAllBytes(CacheFile);

		FileStream? cacheLock = new(CacheFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
		var engine = NewEngine();
		engine.Progress += (_, _) => { // the first report comes right after loading
			if (Interlocked.Exchange(ref cacheLock, null) is not { } held) return;
			held.Dispose();
			if (stopped) engine.cancelationTokenSource.Cancel();
		};
		engine.ScanForPartialDuplicates();
		Assert.Null(cacheLock);

		if (stopped)
			Assert.Equal(before, File.ReadAllBytes(CacheFile));
		else
			Assert.Equal(first.computed, engine.PartialPairsComputed);
		var next = Run();
		Assert.Equal(0, next.computed);
		Assert.Equal(first.result, next.result);
	}

	/// <summary>A HashSet hands freed slots out last-in first-out, so this swaps the order the pass sees.</summary>
	static void SwapInDatabase(FileEntry a, FileEntry b) {
		var before = DatabaseUtils.Database.Where(e => e == a || e == b).ToList();
		foreach (var e in before)
			DatabaseUtils.Database.Remove(e);
		foreach (var e in before)
			DatabaseUtils.Database.Add(e);
		Assert.NotEqual(before, DatabaseUtils.Database.Where(e => e == a || e == b).ToList());
	}

	/// <summary>Equally long videos have no natural order, but the cache stores pairs by direction.</summary>
	[Fact]
	public void EqualDurations_KeepTheCachedMatchWhenTheDatabaseOrderChanges() {
		var a = Add("a", "a.mp4", 100, SourceFp);
		var b = Add("b", "b.mp4", 100, SourceFp[..]);
		var first = Run();
		Assert.Equal(2, first.result.Count);

		SwapInDatabase(a, b);

		var second = Run();
		Assert.Equal(0, second.computed);
		Assert.Equal(first.result, second.result);
	}

	/// <summary>Caches written before equally long videos had a fixed order can hold a pair the other way round.</summary>
	[Fact]
	public void EqualDurations_StoredTheOtherWayRound_AreStillFound() {
		var a = Add("a", "a.mp4", 100, SourceFp);
		var b = Add("b", "b.mp4", 100, SourceFp[..]);
		var expected = Run();
		Assert.Equal(2, expected.result.Count);

		var settings = NewEngine().Settings;
		var key = new PartialClipCache.SettingsKey((float)settings.PartialClipSimilarityThreshold, settings.PartialClipMinRatio, (int)settings.FolderMatchMode, settings.SameFolderDepth);
		PartialClipCache.Save(CacheFile, key, PartialClipCache.BuildIdentities([b, a]), [(0, 1, 1f, 0.5)], [(0, 1)]);

		var cache = PartialClipCache.Load(CacheFile, key, PartialClipCache.BuildIdentities([a, b]), out _);
		Assert.True(cache.TryGetMatch(0, 1, out var match));
		Assert.Equal((1f, 0d), match); // a clip that starts later in the other file starts before this one
		Assert.True(cache.IsOpenNearMiss(0, 1));

		PartialClipCache.Save(CacheFile, key, PartialClipCache.BuildIdentities([b, a]), [(0, 1, 1f, 0)], []);
		var rescan = Run();
		Assert.Equal(0, rescan.computed);
		Assert.Equal(expected.result, rescan.result);
	}

	/// <summary>Only the longer fingerprint can be the source, whichever file the database lists first.</summary>
	[Fact]
	public void EqualDurations_WithFingerprintsABlockApart_AreComparedInAnyOrder() {
		var a = Add("a", "a.mp4", 100, SourceFp);
		var b = Add("b", "b.mp4", 100, SourceFp[..^1]);
		var first = RunWithoutCache();

		SwapInDatabase(a, b);

		Assert.Equal(2, first.result.Count);
		Assert.Equal(first.result, RunWithoutCache().result);
	}

	[Fact]
	public void SummaryLog_CountsEveryPair_ComputedOrReused() {
		AddBasicLibrary();
		var messages = new List<string>();
		void Collect(LogEntry entry) {
			lock (messages)
				messages.Add(entry.Message);
		}

		Logger.Instance.LogEntryAdded += Collect;
		try {
			Run();
			lock (messages) {
				Assert.Contains(messages, m => m.Contains("checked 3 pair(s)"));
				messages.Clear();
			}

			Run();
			lock (messages) {
				Assert.Contains(messages, m => m.Contains("reused 3 of 3 pair result(s)"));
				Assert.Contains(messages, m => m.Contains("checked 3 pair(s)"));
				messages.Clear();
			}

			Add("d", "clip2.mp4", 20, SourceFp[5..7]);
			Run();
			lock (messages) {
				Assert.Contains(messages, m => m.Contains("reused 3 of 6 pair result(s)"));
				Assert.Contains(messages, m => m.Contains("checked 6 pair(s)"));
			}
		}
		finally {
			Logger.Instance.LogEntryAdded -= Collect;
		}
	}

	[Fact]
	public void NewEntry_OnlyComparesPairsInvolvingIt() {
		AddBasicLibrary();
		Run();

		Add("d", "clip2.mp4", 20, SourceFp[5..7]);
		var withCache = Run();
		// The new video pairs with the 3 existing ones, none of which pair with each other afresh.
		Assert.Equal(3, withCache.computed);
		Assert.Equal(RunWithoutCache().result, withCache.result);
	}

	[Theory]
	[InlineData("threshold")]
	[InlineData("minRatio")]
	[InlineData("folderMode")]
	[InlineData("folderDepth")]
	public void ChangedSetting_IgnoresTheCache(string which) {
		AddBasicLibrary();
		Run();

		void Change(Settings s) {
			switch (which) {
				case "threshold": s.PartialClipSimilarityThreshold = 0.9; break;
				case "minRatio": s.PartialClipMinRatio = 0.25; break;
				case "folderMode": s.FolderMatchMode = FolderMatchMode.DifferentFolderOnly; break;
				case "folderDepth": s.SameFolderDepth = 2; break;
			}
		}

		var withCache = Run(Change);
		Assert.True(withCache.computed > 0);
		Assert.Equal(RunWithoutCache(Change).result, withCache.result);
	}

	[Fact]
	public void ChangedFingerprint_IsRecomputed() {
		var source = Add("a", "source.mp4", 100, SourceFp);
		var clip = Add("b", "clip.mp4", 30, SourceFp[2..5]);
		Add("c", "other.mp4", 50, Unrelated(1, 6));
		var before = Run();
		Assert.Equal(2, before.result.Count);

		// Same path, different content: the old match must not be served from the cache.
		clip.AudioFingerprint = Unrelated(2, 3);
		var withCache = Run();
		Assert.Equal(2, withCache.computed); // clip vs source and clip vs other
		Assert.Empty(withCache.result);
		Assert.Equal(RunWithoutCache().result, withCache.result);
		Assert.NotNull(source);
	}

	// An over-long 7-bit length makes BinaryReader.ReadString throw FormatException rather than IOException.
	static byte[] WithBadFirstPathLength(byte[] good) {
		using var r = new BinaryReader(new MemoryStream(good));
		// Skip the header written by Save: magic, version, the settings key fields and the identity count.
		r.ReadInt32(); r.ReadInt32(); r.ReadSingle(); r.ReadDouble(); r.ReadInt32(); r.ReadInt32(); r.ReadInt32();
		return good[..(int)r.BaseStream.Position].Concat(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }).ToArray();
	}

	[Theory]
	[InlineData("garbage")]
	[InlineData("truncated")]
	[InlineData("empty")]
	[InlineData("badLengthPrefix")]
	public void DamagedCacheFile_IsIgnored(string kind) {
		AddBasicLibrary();
		var expected = Run().result;
		byte[] good = File.ReadAllBytes(CacheFile);
		File.WriteAllBytes(CacheFile, kind switch {
			"garbage" => Enumerable.Range(0, 200).Select(i => (byte)(i * 37)).ToArray(),
			"truncated" => good[..(good.Length - 9)],
			"badLengthPrefix" => WithBadFirstPathLength(good),
			_ => Array.Empty<byte>(),
		});

		var again = Run();
		Assert.Equal(expected, again.result);
		Assert.True(again.computed > 0);
	}

	[Fact]
	public void Randomized_SecondRunWithCacheEqualsSecondRunWithout() {
		bool anyMatches = false;
		for (int seed = 1; seed <= 25; seed++) {
			foreach (var e in added.ToList())
				Remove(e);
			File.Delete(CacheFile);
			File.Delete(InterruptedFile);
			var rng = new Random(seed);
			var entries = new List<FileEntry>();
			int n = 0;

			FileEntry NewVideo() {
				int len = rng.Next(8, 40);
				uint[] fp;
				var sources = entries.Where(e => e.AudioFingerprint!.Length > len + 2).ToList();
				if (sources.Count > 0 && rng.Next(3) == 0) {
					// Planted partial match: a window of an existing video, with a few flipped bits.
					var src = sources[rng.Next(sources.Count)].AudioFingerprint!;
					int start = rng.Next(0, src.Length - len + 1);
					fp = src[start..(start + len)];
					for (int k = 0; k < len / 4; k++)
						fp[rng.Next(len)] ^= 1u << rng.Next(32);
				}
				else
					fp = Unrelated(rng.Next(), len);
				return Add("f" + rng.Next(3), $"v{n++}.mp4", len * 3 + rng.Next(5), fp);
			}

			for (int k = 0; k < 14; k++)
				entries.Add(NewVideo());
			// Every third library was compared to the end; the others only up to some source.
			if (seed % 3 == 0)
				Run();
			else
				RunStoppedAfter(rng.Next(0, 13));

			for (int k = 0; k < 6; k++) {
				switch (rng.Next(3)) {
					case 0: entries.Add(NewVideo()); break;
					case 1 when entries.Count > 4:
						var gone = entries[rng.Next(entries.Count)];
						entries.Remove(gone);
						Remove(gone);
						break;
					default:
						var changed = entries[rng.Next(entries.Count)];
						changed.AudioFingerprint = Unrelated(rng.Next(), changed.AudioFingerprint!.Length);
						break;
				}
			}

			// And some are interrupted a second time after the changes.
			if (seed % 2 == 0)
				RunStoppedAfter(rng.Next(0, added.Count - 1));

			var withCache = Run();
			Assert.False(File.Exists(InterruptedFile));
			var withoutCache = RunWithoutCache();
			Assert.Equal(withoutCache.result, withCache.result);
			Assert.True(withCache.computed < withoutCache.computed);
			anyMatches |= withCache.result.Count > 0;
		}
		Assert.True(anyMatches, "the planted partial matches never produced a result, so the comparison proves nothing");
	}

	[Theory]
	[InlineData(0)]
	[InlineData(4)]
	[InlineData(12)]
	public void StoppedComparison_GoesOnWhereItStopped(int lastSource) {
		AddRandomLibrary(1, 14);
		var uninterrupted = Run();
		Assert.True(uninterrupted.result.Count > 0);
		File.Delete(CacheFile);

		long before = RunStoppedAfter(lastSource);
		Assert.True(before > 0);
		var resumed = Run();

		Assert.Equal(uninterrupted.computed, before + resumed.computed);
		Assert.Equal(uninterrupted.result, resumed.result);
		Assert.True(File.Exists(CacheFile));
		Assert.False(File.Exists(InterruptedFile)); // the complete cache knows all of it
	}

	[Theory]
	[InlineData("same")]
	[InlineData("added")]
	[InlineData("removed")]
	[InlineData("changed")]
	public void StopRightAfterResuming_KeepsWhatWasDoneBefore(string change) {
		AddRandomLibrary(2, 14);
		RunStoppedAfter(9);
		switch (change) {
			case "added": Add("f0", "new.mp4", 99, Unrelated(50, 99)); break; // near the top: every source has a new partner
			case "removed": Remove(added[3]); break;
			case "changed": added[3].AudioFingerprint = Unrelated(51, added[3].AudioFingerprint!.Length); break;
		}
		byte[] afterFirstStop = File.ReadAllBytes(InterruptedFile);
		long needed = Run().computed;
		File.Delete(CacheFile);
		File.WriteAllBytes(InterruptedFile, afterFirstStop);

		long second = RunStoppedAfter(0);
		var third = Run();

		Assert.Equal(needed, second + third.computed); // no pair twice
		Assert.Equal(RunWithoutCache().result, third.result);
	}

	[Fact]
	public void StoppedComparison_LeavesTheCompleteCacheAlone() {
		AddRandomLibrary(3, 14);
		Run();
		byte[] complete = File.ReadAllBytes(CacheFile);

		// Another library and another setting: neither has anything in the complete cache.
		var library = added.ToList();
		library.ForEach(Remove);
		AddRandomLibrary(4, 14);
		RunStoppedAfter(5);
		RunStoppedAfter(5, s => s.PartialClipSimilarityThreshold = 0.95);
		Assert.Equal(complete, File.ReadAllBytes(CacheFile));

		added.ToList().ForEach(Remove);
		foreach (var e in library) {
			DatabaseUtils.Database.Add(e);
			added.Add(e);
		}
		Assert.Equal(0, Run().computed);
	}

	[Fact]
	public void StoppingWithAnotherSetting_KeepsTheProgressOfTheFirst() {
		AddRandomLibrary(5, 14);
		long all = Run().computed;
		File.Delete(CacheFile);
		long before = RunStoppedAfter(9);

		RunStoppedAfter(0, s => s.PartialClipSimilarityThreshold = 0.95);

		Assert.Equal(all - before, Run().computed);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ProgressIsOnDisk_WithoutTheLastSave(bool paused) {
		AddRandomLibrary(6, 14);
		var uninterrupted = Run();
		File.Delete(CacheFile);
		long firstSources = PairsOfFirstSources(6);

		var engine = NewEngine();
		engine.PrepareCompare(); // Pause only does something while a scan runs
		engine.Settings.MatchingMaxDegreeOfParallelism = 1;
		engine.Settings.DatabaseCheckpointIntervalMinutes = paused ? 0 : 5; // 0 turns off the periodic saves only
		using var reached = new ManualResetEventSlim();
		using var goOn = new ManualResetEventSlim();
		engine.PartialSourceDone = i => {
			if (i == 5 && paused)
				engine.Pause();
			else if (i == 5)
				engine.lastCheckpointTime = DateTime.UtcNow - TimeSpan.FromMinutes(6);
			else if (i == 6 && !paused) {
				reached.Set();
				goOn.Wait(); // here the process would be killed
			}
		};
		var scan = Task.Run(engine.ScanForPartialDuplicates);
		if (!paused)
			Assert.True(reached.Wait(TimeSpan.FromSeconds(30)));
		// A paused scan saves in the background, and again when the source being compared at the click is done.
		Assert.True(SpinWait.SpinUntil(() => File.Exists(InterruptedFile), TimeSpan.FromSeconds(30)));
		await Task.Delay(paused ? 1500 : 0);
		byte[] onDisk = File.ReadAllBytes(InterruptedFile);
		engine.cancelationTokenSource.Cancel();
		goOn.Set();
		await scan.WaitAsync(TimeSpan.FromSeconds(30));

		File.WriteAllBytes(InterruptedFile, onDisk);
		File.Delete(CacheFile);
		var resumed = Run();
		Assert.Equal(uninterrupted.result, resumed.result);
		Assert.Equal(uninterrupted.computed - firstSources, resumed.computed);
		Assert.False(File.Exists(Path.Combine(dbFolder, "ScannedFiles.db")), "The comparison did not change the database, so nothing had to write it.");
	}

	[Fact]
	public async Task ErrorDuringTheComparison_KeepsWhatWasDone() {
		AddRandomLibrary(7, 14);
		long all = Run().computed;
		File.Delete(CacheFile);
		long firstSources = PairsOfFirstSources(6);

		var engine = NewEngine(s => s.CustomDatabaseFolder = dbFolder);
		engine.Settings.MatchingMaxDegreeOfParallelism = 1;
		engine.PartialSourceDone = i => {
			if (i == 5)
				throw new InvalidOperationException("injected");
		};
		var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanAborted += (_, _) => aborted.TrySetResult();
		engine.StartCompare();
		await aborted.Task.WaitAsync(TimeSpan.FromSeconds(30));

		Assert.Equal(all - firstSources, Run().computed);
	}

	/// <summary>
	/// Stop reports the end at once, so the next scan can start while a thread of the stopped one is still
	/// busy. When that one ends, the running scan keeps its saves and nobody is told that it is over.
	/// </summary>
	[Fact]
	public async Task StoppedScanEndingLate_LeavesTheRunningScanAlone() {
		AddRandomLibrary(10, 14);
		var expected = RunWithoutCache();
		File.Delete(CacheFile);

		var engine = NewEngine(s => s.CustomDatabaseFolder = dbFolder);
		engine.Settings.MatchingMaxDegreeOfParallelism = 1;
		using ManualResetEventSlim oldBusy = new(), oldGoesOn = new(), newBusy = new(), newGoesOn = new();
		int calls = 0;
		engine.PartialSourceDone = _ => {
			switch (Interlocked.Increment(ref calls)) {
				case 1: oldBusy.Set(); oldGoesOn.Wait(TimeSpan.FromSeconds(30)); break;
				case 2: newBusy.Set(); newGoesOn.Wait(TimeSpan.FromSeconds(30)); break;
			}
		};
		int aborted = 0, done = 0;
		engine.ScanAborted += (_, _) => Interlocked.Increment(ref aborted);
		engine.ScanDone += (_, _) => Interlocked.Increment(ref done);
		try {
			engine.StartCompare();
			Assert.True(oldBusy.Wait(TimeSpan.FromSeconds(30)));
			engine.Stop();
			engine.StartCompare();
			Assert.True(newBusy.Wait(TimeSpan.FromSeconds(30)));

			oldGoesOn.Set();
			Assert.True(SpinWait.SpinUntil(() => File.Exists(InterruptedFile), TimeSpan.FromSeconds(30))); // it still saves what it did
			await Task.Delay(500);

			Assert.Equal(1, aborted); // by Stop
			Assert.Equal(0, done);
			Assert.True(engine.IsScanRunning);
			File.Delete(InterruptedFile);
			engine.SaveProgress();
			Assert.True(File.Exists(InterruptedFile), "the running scan has nothing registered to save any more");
		}
		finally {
			oldGoesOn.Set();
			newGoesOn.Set();
		}
		Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref done) + Volatile.Read(ref aborted) > 1, TimeSpan.FromSeconds(30)));
		Assert.Equal((1, 1), (aborted, done));
		Assert.Equal(expected.result, Normalize(engine));
	}

	long PairsOfFirstSources(int count) {
		long pairs = RunStoppedAfter(count - 1);
		File.Delete(InterruptedFile);
		return pairs;
	}

	/// <summary>Written byte by byte: the file must load with everything in it, whatever this version writes.</summary>
	[Fact]
	public void CacheFileOfVersion4_LoadsCompletely() {
		AddBasicLibrary();
		var videos = added.OrderByDescending(e => e.mediaInfo!.Duration).ToList(); // source, other, clip
		var settings = NewEngine().Settings;
		using (var w = new BinaryWriter(File.Create(CacheFile))) {
			w.Write(0x43435056);
			w.Write(4);
			w.Write((float)settings.PartialClipSimilarityThreshold);
			w.Write(settings.PartialClipMinRatio);
			w.Write((int)settings.FolderMatchMode);
			w.Write(settings.SameFolderDepth);
			w.Write(videos.Count);
			foreach (var v in videos) {
				w.Write(v.Path);
				w.Write(PartialClipCache.HashFingerprint(v.AudioFingerprint!));
				w.Write(v.AudioFingerprint!.Length);
				w.Write(v.mediaInfo!.Duration.Ticks);
			}
			w.Write(1); // matches
			w.Write(0); w.Write(2); w.Write(0.87f); w.Write(4d); // not what comparing gives, so it must come from the file
			w.Write(1); // open near misses
			w.Write(0); w.Write(1);
		}
		var engine = NewEngine();
		var reread = new List<string>();
		engine.extractShiftedFingerprints = (entry, _) => {
			reread.Add(Path.GetFileName(entry.Path));
			return null;
		};

		engine.ScanForPartialDuplicates();

		Assert.Equal(0, engine.PartialPairsComputed);
		Assert.Equal("other.mp4", Assert.Single(reread));
		Assert.Equal(4, Assert.Single(engine.Duplicates, d => d.Path == videos[2].Path).PartialClipOffset.TotalSeconds);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void DamagedProgressFile_IsIgnored(bool truncated) {
		AddRandomLibrary(8, 14);
		var expected = Run();
		File.Delete(CacheFile);
		RunStoppedAfter(9);
		byte[] good = File.ReadAllBytes(InterruptedFile);
		File.WriteAllBytes(InterruptedFile, truncated ? good[..(good.Length - 9)] : Unrelated(1, 50).Select(v => (byte)v).ToArray());

		var again = Run();

		Assert.Equal(expected.computed, again.computed);
		Assert.Equal(expected.result, again.result);
	}

	[Fact]
	public void ResultsOfAnUnfinishedSource_AreNotSaved() {
		AddRandomLibrary(9, 4);
		var ids = PartialClipCache.BuildIdentities(added);
		var key = new PartialClipCache.SettingsKey(0.8f, 0.1, 0, 1);
		PartialClipCache Fresh() => PartialClipCache.Load(CacheFile, key, ids, out _);

		Fresh().SaveInterrupted(InterruptedFile, key, new[] { true, false, false, true },
			new[] { (0, 2, 0.9f, 1d), (1, 2, 0.9f, 1d) }, new[] { (0, 3), (1, 3) });

		var loaded = Fresh();
		Assert.True(loaded.AddInterrupted(InterruptedFile, key));
		Assert.True(loaded.IsCompared(0, 1) && loaded.IsCompared(0, 2) && loaded.IsCompared(0, 3));
		Assert.True(loaded.TryGetMatch(0, 2, out _) && loaded.IsOpenNearMiss(0, 3));
		Assert.False(loaded.IsCompared(1, 2) || loaded.IsCompared(1, 3));
		Assert.False(loaded.TryGetMatch(1, 2, out _) || loaded.IsOpenNearMiss(1, 3));
	}

	/// <summary>A finished source was only compared with the files after it.</summary>
	[Fact]
	public void InterruptedComparisonInAnotherOrder_IsComparedAgain() {
		var ids = new[] { "a", "b", "c" }.Select(n => new PartialClipCache.Identity(n, 1, 5, n == "c" ? 10 : 20)).ToArray();
		var key = new PartialClipCache.SettingsKey(0.8f, 0.1, 0, 1);
		PartialClipCache.Load(CacheFile, key, ids, out _).SaveInterrupted(InterruptedFile, key, new[] { true, false, true },
			Array.Empty<(int, int, float, double)>(), Array.Empty<(int, int)>());

		var swapped = PartialClipCache.Load(CacheFile, key, new[] { ids[1], ids[0], ids[2] }, out _);
		swapped.AddInterrupted(InterruptedFile, key);

		Assert.False(swapped.IsCompared(0, 1) || swapped.IsCompared(1, 0));
	}
}
