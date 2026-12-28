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

using VDF.Core.Utils;

namespace VDF.Core.Tests;

public class AudioFrameStoreTests : IDisposable {
	readonly string folder = Path.Combine(Path.GetTempPath(), "vdf-frames-" + Guid.NewGuid().ToString("N"));
	string StoreFile => Path.Combine(folder, AudioFrameStore.FileName);

	public AudioFrameStoreTests() => Directory.CreateDirectory(folder);
	public void Dispose() {
		try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
	}

	static uint[] Values(int seed, int count) {
		var random = new Random(seed);
		return Enumerable.Range(0, count).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray();
	}
	static uint[] Fingerprint(int seed) => Values(seed, 20);
	static uint[] Frames(int seed, int count = 160) => Values(1000 + seed, count);

	AudioFrameStore Open() {
		AudioFrameStore? store = AudioFrameStore.Open(StoreFile);
		Assert.NotNull(store);
		return store;
	}

	void Fill(params int[] seeds) {
		using var store = Open();
		foreach (int seed in seeds)
			store.Put(Fingerprint(seed), Frames(seed));
	}

	[Fact]
	public void RoundTrip_AcrossSessions() {
		Fill(1, 2);
		Fill(3);

		using var store = Open();
		Assert.Equal(3, store.Count);
		foreach (int seed in new[] { 1, 2, 3 })
			Assert.Equal(Frames(seed), store.TryGet(Fingerprint(seed)));
	}

	/// <summary>More headers than one read of the index fits, and records longer than it.</summary>
	[Fact]
	public void Index_IsReadWhateverTheRecordSizes() {
		int[] counts = Enumerable.Range(0, 300).Select(i => i % 50 == 0 ? 40_000 : 1 + i * 7).ToArray();
		using (var store = Open())
			for (int i = 0; i < counts.Length; i++)
				store.Put(Fingerprint(i), Frames(i, counts[i]));

		using var reopened = Open();
		Assert.Equal(counts.Length, reopened.Count);
		for (int i = 0; i < counts.Length; i++)
			Assert.Equal(Frames(i, counts[i]), reopened.TryGet(Fingerprint(i)));
	}

	[Fact]
	public void ChangedFingerprint_DoesNotFindTheOldFrames() {
		Fill(1);
		using var store = Open();
		uint[] changed = Fingerprint(1);
		changed[7] ^= 1;

		Assert.False(store.Contains(changed));
		Assert.Null(store.TryGet(changed));
	}

	/// <summary>A killed process runs neither Flush nor Dispose.</summary>
	[Fact]
	public void Put_IsInTheFileAtOnce() {
		using var store = Open();
		long before = new FileInfo(StoreFile).Length;
		store.Put(Fingerprint(1), Frames(1));
		Assert.True(new FileInfo(StoreFile).Length >= before + 160 * sizeof(uint));
	}

	[Theory]
	[InlineData(1)]   // all but the last byte written
	[InlineData(640)] // only the header
	[InlineData(660)] // not even that
	public void TornLastRecord_CostsOnlyThatRecord(int missingBytes) {
		Fill(1, 2, 3);
		using (var stream = new FileStream(StoreFile, FileMode.Open))
			stream.SetLength(stream.Length - missingBytes);

		using (var store = Open()) {
			Assert.Equal(2, store.Count);
			Assert.Null(store.TryGet(Fingerprint(3)));
			store.Put(Fingerprint(4), Frames(4)); // must not land behind the remains
		}
		using var reopened = Open();
		foreach (int seed in new[] { 1, 2, 4 })
			Assert.Equal(Frames(seed), reopened.TryGet(Fingerprint(seed)));
	}

	[Fact]
	public void DamagedFrames_AreNotUsed_AndCanBeStoredAgain() {
		Fill(1, 2);
		using (var stream = new FileStream(StoreFile, FileMode.Open)) {
			stream.Position = 200; // inside the first record's frames
			int value = stream.ReadByte();
			stream.Position = 200;
			stream.WriteByte((byte)~value);
		}

		using (var store = Open()) {
			Assert.Null(store.TryGet(Fingerprint(1)));
			Assert.Equal(Frames(2), store.TryGet(Fingerprint(2)));
			store.Put(Fingerprint(1), Frames(1));
		}
		using var reopened = Open();
		Assert.Equal(Frames(1), reopened.TryGet(Fingerprint(1)));
	}

	[Fact]
	public void ForeignFile_IsStartedOver() {
		File.WriteAllBytes(StoreFile, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
		Fill(1);
		using var store = Open();
		Assert.Equal(Frames(1), store.TryGet(Fingerprint(1)));
	}

	[Fact]
	public void SecondOpen_IsRefused() {
		using var store = Open();
		Assert.Null(AudioFrameStore.Open(StoreFile));
	}

	[Fact]
	public void Prune_RemovesWhatLeftTheDatabase_AndTheStoreStaysUsable() {
		Fill(1, 2, 3, 4);
		long before = new FileInfo(StoreFile).Length;
		using (var store = Open()) {
			store.Prune(new[] { Fingerprint(2), Fingerprint(4), Fingerprint(99) });
			Assert.Equal(2, store.Count);
			Assert.True(new FileInfo(StoreFile).Length < before * 0.6);
			Assert.Equal(Frames(4), store.TryGet(Fingerprint(4)));
			store.Put(Fingerprint(5), Frames(5));
		}
		using var reopened = Open();
		Assert.Equal(3, reopened.Count);
		Assert.Null(reopened.TryGet(Fingerprint(1)));
		foreach (int seed in new[] { 2, 4, 5 })
			Assert.Equal(Frames(seed), reopened.TryGet(Fingerprint(seed)));
		Assert.Equal(new[] { StoreFile }, Directory.GetFiles(folder));
	}

	/// <summary>A large library's file is not rewritten because of one deleted video.</summary>
	[Fact]
	public void Prune_WaitsUntilItIsWorthRewritingTheFile() {
		int[] seeds = Enumerable.Range(0, 20).ToArray();
		Fill(seeds);
		long before = new FileInfo(StoreFile).Length;
		using var store = Open();
		store.Prune(seeds.Skip(1).Select(Fingerprint));
		Assert.Equal(before, new FileInfo(StoreFile).Length);
	}

	[Fact]
	public void AfterDispose_NothingThrows() {
		var store = Open();
		store.Put(Fingerprint(1), Frames(1));
		store.Dispose();
		store.Flush();
		store.Put(Fingerprint(2), Frames(2));
		store.Prune(Array.Empty<uint[]>());
		Assert.Null(store.TryGet(Fingerprint(1)));
		store.Dispose();
	}
}
