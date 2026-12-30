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

namespace VDF.Core.Tests.AI;

/// <summary>
/// The database follows a moved or renamed file, so its embeddings have to follow too. They were
/// looked up by the old path only, and the next save deleted them.
/// </summary>
[Collection("DatabaseUtils")] // DatabaseUtils is static - serialize with other classes touching it
public sealed class MovedFileEmbeddingsTests : IDisposable {
	readonly string folder = Directory.CreateTempSubdirectory("vdf_moved_embeddings_").FullName;

	public MovedFileEmbeddingsTests() {
		UnionEmbeddingStore.TestOverrideStorePath = Path.Combine(folder, "UnionEmbeddings.db");
		DenseEmbeddingStore.TestOverrideStorePath = Path.Combine(folder, "DenseEmbeddings.db");
		DatabaseUtils.Database.Clear();
	}

	public void Dispose() {
		UnionEmbeddingStore.TestOverrideStorePath = null;
		DenseEmbeddingStore.TestOverrideStorePath = null;
		DatabaseUtils.Database.Clear();
		try { Directory.Delete(folder, true); } catch { }
	}

	const double Position = 5;
	static readonly DateTime Modified = new(2026, 5, 4, 3, 2, 1, DateTimeKind.Utc);

	static byte[] Embedding(int seed) {
		var embedding = new byte[EmbeddingMath.Dimensions];
		new Random(seed).NextBytes(embedding);
		return embedding;
	}

	/// <summary>A file on disk that an earlier scan put into the database.</summary>
	FileEntry AddScanned(string name, int seed) {
		string path = Path.Combine(folder, name);
		var content = new byte[200_000];
		new Random(seed).NextBytes(content);
		File.WriteAllBytes(path, content);
		File.SetLastWriteTimeUtc(path, Modified);
		var entry = new FileEntry(path) { OsHash = OsHashUtils.TryCompute(path) };
		DatabaseUtils.Database.Add(entry);
		return entry;
	}

	/// <summary>Writes both sidecars with a record for each file, as the earlier scan did.</summary>
	static void SaveEmbeddings(params (FileEntry Entry, int Seed)[] files) {
		var union = new UnionEmbeddingStore();
		var dense = new DenseEmbeddingStore();
		foreach (var (entry, seed) in files) {
			union.Put(entry, Position, Embedding(seed));
			dense.Put(entry.Path, new DenseEmbeddingStore.DenseRecord(entry.FileSize, entry.DateModified.Ticks, 5f, new[] { Embedding(seed) }));
		}
		union.Save(keepOnly: null);
		dense.Save(keepOnly: null);
	}

	static HashSet<string> DatabasePaths() => DatabaseUtils.Database.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);

	/// <summary>What the next scan does with the sidecars: load, adopt the database's paths, save.</summary>
	static void NextScan() {
		var union = UnionEmbeddingStore.Load();
		union.RekeyToDatabase(DatabasePaths(), DatabaseUtils.Database);
		union.Save(DatabasePaths());
		var dense = DenseEmbeddingStore.Load();
		dense.RekeyToDatabase(DatabasePaths(), DatabaseUtils.Database);
		dense.Save(DatabasePaths());
	}

	static void AssertEmbeddings(FileEntry entry, int? seed) {
		byte[]? expected = seed is int s ? Embedding(s) : null;
		Assert.Equal(expected, UnionEmbeddingStore.Load().GetEmbedding(entry, Position));
		bool found = DenseEmbeddingStore.Load().TryGet(entry.Path, entry.FileSize, entry.DateModified.Ticks, out var record);
		Assert.Equal(expected, found ? record.Frames[0] : null);
	}

	[Fact]
	public void FileMovedOnDisk_KeepsItsEmbeddings() {
		var entry = AddScanned("a.mp4", 1);
		SaveEmbeddings((entry, 1));
		string newPath = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "sorted")).FullName, "b.mp4");
		File.Move(entry.Path, newPath);

		Assert.True(new ScanEngine().TryRelinkMovedFile(new FileEntry(newPath), ScanEngine.BuildRelinkIndex()));
		NextScan();

		Assert.Equal(newPath, entry.Path);
		AssertEmbeddings(entry, 1);
	}

	[Fact]
	public void FileRenamedInsideVdf_KeepsItsEmbeddings() {
		var entry = AddScanned("a.mp4", 1);
		SaveEmbeddings((entry, 1));
		string newPath = Path.Combine(folder, "renamed.mp4");
		File.Move(entry.Path, newPath);
		ScanEngine.UpdateFilePathInDatabase(newPath, entry);

		NextScan();

		AssertEmbeddings(entry, 1);
	}

	[Fact]
	public void FileMovedOverAnotherOne_ReplacesTheOldRecordThere() {
		var kept = AddScanned("kept.mp4", 1);
		var replaced = AddScanned("replaced.mp4", 2);
		replaced.DateModified = Modified.AddDays(-1);
		SaveEmbeddings((kept, 1), (replaced, 2));
		File.Move(kept.Path, replaced.Path, overwrite: true);
		ScanEngine.UpdateFilePathInDatabase(replaced.Path, kept);

		NextScan();

		AssertEmbeddings(kept, 1);
	}

	[Fact]
	public void IdenticalCopyElsewhere_KeepsItsOwnRecord() {
		var moved = AddScanned("a.mp4", 1);
		var copy = AddScanned("copy.mp4", 1);
		SaveEmbeddings((moved, 1), (copy, 2));
		ScanEngine.UpdateFilePathInDatabase(Path.Combine(folder, "b.mp4"), moved);

		NextScan();

		AssertEmbeddings(moved, 1);
		AssertEmbeddings(copy, 2);
	}

	[Fact]
	public void SeveralFilesWithTheSameSizeAndDate_AreNotGuessed() {
		var one = AddScanned("one.mp4", 1);
		var two = AddScanned("two.mp4", 2);
		SaveEmbeddings((one, 1), (two, 2));
		ScanEngine.UpdateFilePathInDatabase(Path.Combine(folder, "three.mp4"), one);
		ScanEngine.UpdateFilePathInDatabase(Path.Combine(folder, "four.mp4"), two);

		NextScan();

		AssertEmbeddings(one, null);
		AssertEmbeddings(two, null);
	}

	[Fact]
	public void DeletedFile_DoesNotPassItsEmbeddingsToAnother() {
		var gone = AddScanned("gone.mp4", 1);
		var other = AddScanned("other.mp4", 2);
		other.DateModified = Modified.AddDays(1);
		SaveEmbeddings((gone, 1));
		DatabaseUtils.Database.Remove(gone);

		NextScan();

		AssertEmbeddings(other, null);
		Assert.Equal(0, DenseEmbeddingStore.Load().Count);
	}
}
