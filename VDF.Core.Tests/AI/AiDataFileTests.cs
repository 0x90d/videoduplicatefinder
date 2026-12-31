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
/// A file with AI data that cannot be loaded right now was treated as damaged: the store came up
/// empty and the next save replaced hours of work with it.
/// </summary>
[Collection("DatabaseUtils")] // the store paths and the memory hook are static
public sealed class AiDataFileTests : IDisposable {
	const string Video = "/videos/a.mp4", Other = "/videos/b.mp4";
	readonly string folder = Directory.CreateTempSubdirectory("vdf_ai_file_").FullName;

	public AiDataFileTests() {
		DenseEmbeddingStore.TestOverrideStorePath = Path.Combine(folder, "DenseEmbeddings.db");
		UnionEmbeddingStore.TestOverrideStorePath = Path.Combine(folder, "UnionEmbeddings.db");
	}

	public void Dispose() {
		AiDataFile.TestOverrideAvailableMemory = null;
		DenseEmbeddingStore.TestOverrideStorePath = null;
		UnionEmbeddingStore.TestOverrideStorePath = null;
		try { Directory.Delete(folder, true); } catch { }
	}

	/// <summary>One of the three files with AI data; <c>Load</c> gives a way to add something and save.</summary>
	sealed record Kind(string File, Func<(int Count, bool Failed, Action AddAndSave)> Load);

	Kind Make(string kind) {
		switch (kind) {
			case "dense":
				return new(DenseEmbeddingStore.StorePath, () => {
					var s = DenseEmbeddingStore.Load();
					return (s.Count, s.LoadFailed, () => {
						s.Put(s.Count == 0 ? Video : Other, new(1, 2, 5f, new[] { new byte[EmbeddingMath.Dimensions] }));
						s.Save(keepOnly: null);
					});
				});
			case "union":
				return new(UnionEmbeddingStore.StorePath, () => {
					var s = UnionEmbeddingStore.Load();
					return (s.Count, s.LoadFailed, () => {
						s.Put(new FileEntry { _Path = s.Count == 0 ? Video : Other, FileSize = 1 }, 0.5, new byte[EmbeddingMath.Dimensions]);
						s.Save(keepOnly: null);
					});
				});
			default:
				string file = Path.Combine(folder, AiPartialVerifyCache.FileName);
				return new(file, () => {
					var c = AiPartialVerifyCache.Load(file);
					return (c.Count, c.LoadFailed, () => {
						c.Put(new(new(Video, 1, 2), new(Other, 1, 2), c.Count, 1), new(1, 1f, 1f, 1f, 1));
						c.Save(file, keepOnly: null);
					});
				});
		}
	}

	[Theory]
	[InlineData("dense")]
	[InlineData("union")]
	[InlineData("verified pairs")]
	public void AFileThatIsLocked_IsNotReplaced_AndLoadsTheNextTime(string kind) {
		var data = Make(kind);
		data.Load().AddAndSave();
		byte[] before = File.ReadAllBytes(data.File);

		(int Count, bool Failed, Action AddAndSave) loaded;
		using (new FileStream(data.File, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
			loaded = data.Load();
		loaded.AddAndSave();

		Assert.Equal((0, true), (loaded.Count, loaded.Failed));
		Assert.Equal(before, File.ReadAllBytes(data.File));

		var next = data.Load();
		Assert.Equal((1, false), (next.Count, next.Failed));
		next.AddAndSave();
		Assert.Equal(2, data.Load().Count);
	}

	[Theory]
	[InlineData("dense")]
	[InlineData("union")]
	public void AFileThatNeedsMoreMemoryThanThereIs_IsNotLoadedAndNotReplaced(string kind) {
		var data = Make(kind);
		data.Load().AddAndSave();
		byte[] before = File.ReadAllBytes(data.File);

		AiDataFile.TestOverrideAvailableMemory = () => before.Length;
		var loaded = data.Load();
		loaded.AddAndSave();
		Assert.Equal((0, true), (loaded.Count, loaded.Failed));
		Assert.Equal(before, File.ReadAllBytes(data.File));

		// Enough, or not known: loaded as before.
		AiDataFile.TestOverrideAvailableMemory = () => before.Length * 2L;
		Assert.Equal(1, data.Load().Count);
		AiDataFile.TestOverrideAvailableMemory = () => null;
		Assert.Equal(1, data.Load().Count);
	}

	/// <summary>Leaving a damaged file alone would switch the feature off for good.</summary>
	[Theory]
	[InlineData("dense", "start")]
	[InlineData("dense", "end")]
	[InlineData("dense", "text length")]
	[InlineData("union", "start")]
	[InlineData("union", "end")]
	[InlineData("union", "text length")]
	[InlineData("verified pairs", "end")]
	[InlineData("verified pairs", "text length")]
	public void ADamagedFile_IsReplaced(string kind, string damage) {
		var data = Make(kind);
		data.Load().AddAndSave();
		byte[] bytes = File.ReadAllBytes(data.File);
		if (damage == "start")
			bytes[0] ^= 0xFF;
		else if (damage == "end")
			bytes = bytes[..^3];
		else // a negative length for the first path, which comes right after the 8 bytes at the start
			new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x0F }.CopyTo(bytes, 8);
		File.WriteAllBytes(data.File, bytes);

		var loaded = data.Load();
		Assert.Equal((0, false), (loaded.Count, loaded.Failed));
		loaded.AddAndSave();

		Assert.Equal(1, data.Load().Count);
	}

	[Fact]
	public void OutOfMemoryAndErrorsOfTheSystem_AreNoDamage() {
		Assert.False(AiDataFile.IsDamage(new OutOfMemoryException()));
		Assert.False(AiDataFile.IsDamage(new InsufficientMemoryException()));
		Assert.False(AiDataFile.IsDamage(new UnauthorizedAccessException()));
		Assert.False(AiDataFile.IsDamage(new IOException("The network name is no longer available", unchecked((int)0x80070040))));
		Assert.False(AiDataFile.IsDamage(new IOException("Input/output error", 5)));
		Assert.True(AiDataFile.IsDamage(new IOException("bad magic")));
		Assert.True(AiDataFile.IsDamage(new EndOfStreamException()));
	}

	/// <summary>A cleanup that cannot load the data must not count it as gone.</summary>
	[Fact]
	public void Trim_OfFilesThatDoNotFit_ChangesNothing() {
		var files = new[] { Make("dense"), Make("union") };
		foreach (var data in files)
			data.Load().AddAndSave();
		var before = files.Select(f => File.ReadAllBytes(f.File)).ToArray();
		AiDataFile.TestOverrideAvailableMemory = () => 0;

		var nothingLeft = new HashSet<string> { "/videos/another.mp4" };
		Assert.Equal(0, DenseEmbeddingStore.Trim(nothingLeft));
		Assert.Equal(0, UnionEmbeddingStore.Trim(nothingLeft));

		Assert.Equal(before, files.Select(f => File.ReadAllBytes(f.File)));
	}

	[Fact]
	public void AvailableMemory_IsKnownAndPlausible() {
		long available = Assert.NotNull(AiDataFile.AvailableMemory());
		Assert.InRange(available, 1L << 20, GC.GetGCMemoryInfo() is { TotalAvailableMemoryBytes: > 0 } gc ? gc.TotalAvailableMemoryBytes : long.MaxValue);
	}

	[Fact]
	public void MemInfo_CountsFreeMemoryAndSwap() {
		Assert.Equal((8_000_000L + 2_000_000L) * 1024, AiDataFile.ParseMemInfo([
			"MemTotal:       16000000 kB", "MemFree:         1000000 kB", "MemAvailable:    8000000 kB",
			"SwapTotal:       4000000 kB", "SwapFree:        2000000 kB", "HugePages_Total:       0"]));
		Assert.Null(AiDataFile.ParseMemInfo(["MemTotal:       16000000 kB", "SwapFree:        2000000 kB"]));
	}
}
