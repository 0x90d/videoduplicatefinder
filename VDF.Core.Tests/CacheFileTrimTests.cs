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
using VDF.Core.FFTools;
using VDF.Core.Utils;

namespace VDF.Core.Tests;

/// <summary>
/// Database cleanup also removes what the files next to the database hold about videos that are no
/// longer in it, and nothing else: rebuilding those files can take hours of reading.
/// </summary>
[Collection("DatabaseUtils")] // DatabaseUtils is static: serialize with other classes touching it
public class CacheFileTrimTests : IDisposable {
	readonly string dir = Path.Combine(Path.GetTempPath(), "vdf-trim-" + Guid.NewGuid().ToString("N"));
	readonly FileEntry[] files;

	public CacheFileTrimTests() {
		Directory.CreateDirectory(dir);
		DatabaseUtils.CustomDatabaseFolder = dir;
		DatabaseUtils.InvalidateDatabaseFolder();
		DatabaseUtils.Database.Clear();
		files = Enumerable.Range(0, 4).Select(i => new FileEntry {
			_Path = Path.Combine(dir, $"{i}.mp4"),
			Folder = dir,
			FileSize = 100 + i,
			AudioFingerprint = new[] { (uint)i, 7u, 9u },
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(100 - i) },
		}).ToArray();
		foreach (var f in files)
			DatabaseUtils.Database.Add(f);
	}

	public void Dispose() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		try { Directory.Delete(dir, recursive: true); } catch (Exception) { }
	}

	/// <summary>Loading took the database from this folder; the default one can hold another library.</summary>
	[Fact]
	public void AShareThatIsGoneSinceLoading_DoesNotLeadToTheCachesOfAnotherLibrary() {
		Assert.Equal(dir, DatabaseUtils.GetDatabaseFolderPath());
		Directory.Delete(dir, recursive: true);

		Assert.Equal(dir, Path.GetDirectoryName(DenseEmbeddingStore.StorePath));
		Assert.Equal(dir, Path.GetDirectoryName(UnionEmbeddingStore.StorePath));
	}

	static readonly PartialClipCache.SettingsKey PairSettings = new(0.8f, 0.1, 0, 1);
	static readonly PartialClipVisualCache.SettingsKey VisualSettings = new(true, "build");

	static PartialClipCache.Identity[] AudioIds(params FileEntry[] f) => PartialClipCache.BuildIdentities(f.ToList());
	static PartialClipVisualCache.PairKey VisualPair(FileEntry source, FileEntry clip) {
		var ids = PartialClipVisualCache.BuildIdentities(new List<FileEntry> { source, clip }, AudioIds(source, clip));
		return new(ids[0], ids[1], 1.5, FfmpegEngine.GrayFrameSource.Process);
	}
	static AiPartialVerifyCache.PairKey AiPair(FileEntry source, FileEntry clip) =>
		new(new(source.Path, source.FileSize, 0), new(clip.Path, clip.FileSize, 0), 3, 2);

	/// <summary>Every cache file, with a result for the pairs 0-2, 0-1 and 2-3, and a record for every video.</summary>
	void WriteCaches() {
		PartialClipCache.Save(PartialClipCache.FilePath, PairSettings, AudioIds(files),
			new[] { (0, 2, 0.9f, 1.25), (0, 1, 0.85f, 2.0) }, new[] { (2, 3), (1, 3) });

		var visual = PartialClipVisualCache.Empty();
		visual.Put(VisualPair(files[0], files[2]), 0.7f);
		visual.Put(VisualPair(files[0], files[1]), 0.6f);
		visual.Save(PartialClipVisualCache.FilePath, VisualSettings, null);

		var ai = AiPartialVerifyCache.Load(AiPartialVerifyCache.FilePath);
		ai.Put(AiPair(files[0], files[2]), new(3, 0.9f, 0.1f, 0.2f, 5));
		ai.Put(AiPair(files[0], files[1]), new(3, 0.8f, 0.1f, 0.2f, 5));
		ai.Save(AiPartialVerifyCache.FilePath, null);

		var dense = DenseEmbeddingStore.Load();
		var union = UnionEmbeddingStore.Load();
		foreach (var f in files) {
			dense.Put(f.Path, new(f.FileSize, 0, 5f, new[] { new byte[EmbeddingMath.Dimensions] }));
			union.Put(f, 0.5, new byte[EmbeddingMath.Dimensions]);
		}
		dense.Save(null);
		union.Save(null);
	}

	static Dictionary<string, byte[]> CacheFiles(string dir) =>
		Directory.GetFiles(dir).ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes);

	[Fact]
	public void Trim_DropsOnlyWhatInvolvesARemovedVideo() {
		WriteCaches();
		DatabaseUtils.Database.Remove(files[1]);

		ScanEngine.TrimCacheFiles();

		// The removed video is not known any more, the pairs among the others still are.
		var pairs = PartialClipCache.Load(PartialClipCache.FilePath, PairSettings, AudioIds(files), out string status);
		Assert.Equal("loaded", status);
		Assert.Equal(new[] { true, false, true, true }, Enumerable.Range(0, 4).Select(pairs.IsCovered));
		Assert.True(pairs.TryGetMatch(0, 2, out var match));
		Assert.Equal((0.9f, 1.25), match);
		Assert.False(pairs.TryGetMatch(0, 1, out _));
		Assert.True(pairs.IsOpenNearMiss(2, 3));
		Assert.False(pairs.IsOpenNearMiss(1, 3));

		var visual = PartialClipVisualCache.Load(PartialClipVisualCache.FilePath, VisualSettings, out _);
		Assert.True(visual.TryGet(VisualPair(files[0], files[2]), 0.5, out float sim));
		Assert.Equal(0.7f, sim);
		Assert.Equal(1, visual.Count);

		var ai = AiPartialVerifyCache.Load(AiPartialVerifyCache.FilePath);
		Assert.True(ai.TryGet(AiPair(files[0], files[2]), out _));
		Assert.Equal(1, ai.Count);

		var dense = DenseEmbeddingStore.Load();
		var union = UnionEmbeddingStore.Load();
		Assert.Equal(3, dense.Count);
		Assert.Equal(3, union.Count);
		Assert.False(dense.TryGet(files[1].Path, files[1].FileSize, 0, out _));
		Assert.False(union.HasEmbedding(files[1], 0.5));
		Assert.True(union.HasEmbedding(files[3], 0.5));
	}

	/// <summary>A path on a drive that is not connected.</summary>
	static string DisconnectedPath(string name) => CoreUtils.IsWindows
		? Enumerable.Range('A', 26).Select(c => $@"{(char)c}:\").Except(DriveInfo.GetDrives().Select(d => d.Name)).Last() + name
		: "/Volumes/vdf-not-mounted/" + name;

	[Fact]
	public async Task Cleanup_AfterARename_KeepsTheAiDataUnderTheNewPath() {
		WriteCaches();
		string renamed = Path.Combine(dir, "renamed.mp4");
		File.WriteAllBytes(renamed, new byte[] { 1 });
		ScanEngine.UpdateFilePathInDatabase(renamed, files[1]);

		await new ScanEngine().CleanupDatabase();

		Assert.Equal(files[1], Assert.Single(DatabaseUtils.Database));
		Assert.True(DenseEmbeddingStore.Load().TryGet(renamed, files[1].FileSize, 0, out _));
		Assert.True(UnionEmbeddingStore.Load().HasEmbedding(files[1], 0.5));
		Assert.Equal(1, DenseEmbeddingStore.Load().Count);
		Assert.Equal(1, UnionEmbeddingStore.Load().Count);
	}

	/// <summary>The entry goes, but reading a whole library again for its AI data takes hours.</summary>
	[Fact]
	public async Task Cleanup_DriveNotConnected_KeepsItsAiData() {
		File.WriteAllBytes(files[0].Path, new byte[] { 1 });
		DatabaseUtils.Database.Remove(files[1]);
		files[1]._Path = DisconnectedPath("1.mp4");
		DatabaseUtils.Database.Add(files[1]);
		WriteCaches();

		await new ScanEngine().CleanupDatabase();

		Assert.Equal(files[0], Assert.Single(DatabaseUtils.Database));
		Assert.True(DenseEmbeddingStore.Load().TryGet(files[1].Path, files[1].FileSize, 0, out _));
		Assert.True(UnionEmbeddingStore.Load().HasEmbedding(files[1], 0.5));
		Assert.Equal(2, DenseEmbeddingStore.Load().Count);
		Assert.Equal(2, UnionEmbeddingStore.Load().Count);

		// With nothing else to drop, the next cleanup does not write gigabytes for it.
		var written = new[] { DenseEmbeddingStore.StorePath, UnionEmbeddingStore.StorePath };
		foreach (string f in written)
			File.SetLastWriteTimeUtc(f, DateTime.UnixEpoch);
		ScanEngine.TrimCacheFiles();
		Assert.All(written, f => Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(f)));
	}

	[Fact]
	public void DriveNotConnected_IsToldFromADeletedFile() {
		string[] mounts = CoreUtils.IsWindows ? [] : ["/Volumes/Data", "/mnt/usb", "/"];
		Assert.True(ScanEngine.IsOnMissingDrive(DisconnectedPath("a.mp4"), mounts));
		Assert.False(ScanEngine.IsOnMissingDrive(files[0].Path, mounts));
		if (CoreUtils.IsWindows) return;
		Assert.False(ScanEngine.IsOnMissingDrive("/Volumes/Data/a.mp4", mounts));
		Assert.True(ScanEngine.IsOnMissingDrive("/Volumes/Data-1/a.mp4", mounts));
		Assert.True(ScanEngine.IsOnMissingDrive("/media/me/usb/a.mp4", mounts));
	}

	[Fact]
	public void Trim_InterruptedComparisonAndAudioFrames_DropOnlyTheRemovedVideo() {
		// Only the first two sources were finished.
		PartialClipCache.Load(PartialClipCache.FilePath, PairSettings, AudioIds(files), out _).SaveInterrupted(
			PartialClipCache.InterruptedFilePath, PairSettings, new[] { true, true, false, false },
			new[] { (0, 2, 0.9f, 1.25), (1, 2, 0.85f, 2.0) }, new[] { (0, 3) });
		using (var store = AudioFrameStore.Open(AudioFrameStore.FilePath)!)
			foreach (var f in files)
				store.Put(f.AudioFingerprint!, new[] { (uint)f.FileSize, 5u });
		DatabaseUtils.Database.Remove(files[1]);

		ScanEngine.TrimCacheFiles();

		// The remaining files are known without the one that is gone in between.
		var left = new[] { files[0], files[2], files[3] };
		var pairs = PartialClipCache.Load(PartialClipCache.FilePath, PairSettings, AudioIds(left), out _);
		Assert.True(pairs.AddInterrupted(PartialClipCache.InterruptedFilePath, PairSettings));
		Assert.True(pairs.IsCompared(0, 1));
		Assert.True(pairs.IsCompared(0, 2));
		Assert.False(pairs.IsCompared(1, 2));
		Assert.True(pairs.TryGetMatch(0, 1, out var match));
		Assert.Equal((0.9f, 1.25), match);
		Assert.True(pairs.IsOpenNearMiss(0, 2));
		Assert.DoesNotContain("1.mp4", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(PartialClipCache.InterruptedFilePath)));

		// A quarter or less can go too: here nobody waits for a scan.
		using var frames = AudioFrameStore.Open(AudioFrameStore.FilePath)!;
		Assert.Equal(3, frames.Count);
		Assert.Null(frames.TryGet(files[1].AudioFingerprint!));
		Assert.Equal(new[] { 103u, 5u }, frames.TryGet(files[3].AudioFingerprint!));
	}

	[Fact]
	public void Trim_NothingRemoved_LeavesTheFilesAlone() {
		WriteCaches();
		var before = CacheFiles(dir);
		Assert.Equal(5, before.Count);
		foreach (string f in Directory.GetFiles(dir))
			File.SetLastWriteTimeUtc(f, DateTime.UnixEpoch);

		ScanEngine.TrimCacheFiles();

		Assert.Equal(before, CacheFiles(dir));
		Assert.All(Directory.GetFiles(dir), f => Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(f)));
	}

	[Fact]
	public void Trim_EmptyDatabase_LeavesTheFilesAlone() {
		WriteCaches();
		var before = CacheFiles(dir);
		DatabaseUtils.Database.Clear();

		ScanEngine.TrimCacheFiles();

		Assert.Equal(before, CacheFiles(dir));
	}

	[Fact]
	public void Trim_UnreadableOrMissingFiles_AreLeftAlone() {
		ScanEngine.TrimCacheFiles();
		Assert.Empty(Directory.GetFiles(dir));

		WriteCaches();
		foreach (string f in Directory.GetFiles(dir))
			File.WriteAllBytes(f, File.ReadAllBytes(f)[..^3]);
		var before = CacheFiles(dir);
		DatabaseUtils.Database.Remove(files[1]);

		ScanEngine.TrimCacheFiles();

		Assert.Equal(before, CacheFiles(dir));
	}

	[Fact]
	public async Task Cleanup_DeletedVideos_LoseEntriesAndCaches() {
		WriteCaches();
		File.WriteAllBytes(files[0].Path, new byte[] { 1 }); // the others do not exist

		await new ScanEngine().CleanupDatabase();

		Assert.Equal(files[0], Assert.Single(DatabaseUtils.Database));
		Assert.Equal(1, DenseEmbeddingStore.Load().Count);
		Assert.Equal(1, UnionEmbeddingStore.Load().Count);
		Assert.Equal(0, AiPartialVerifyCache.Load(AiPartialVerifyCache.FilePath).Count);
	}
}
