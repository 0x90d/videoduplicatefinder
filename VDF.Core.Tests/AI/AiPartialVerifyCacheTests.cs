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

namespace VDF.Core.Tests.AI;

public sealed class AiPartialVerifyCacheTests : IDisposable {
	readonly string folder = Directory.CreateTempSubdirectory("vdf_verify_cache_").FullName;
	string CacheFile => Path.Combine(folder, "cache.bin");

	static readonly AiPartialVerifyCache.Identity Source = new("/videos/source.mp4", 1000, 5);
	static readonly AiPartialVerifyCache.Identity Clip = new("/videos/clip ü.mp4", 200, 6);
	static readonly AiPartialVerifyCache.PairKey Key = new(Source, Clip, 120, 11);
	static readonly AiPartialVerifier.Measurement Measured = new(118.5, 0.91f, 0.2f, 0.97f, 8);

	public void Dispose() {
		try { Directory.Delete(folder, true); } catch { }
	}

	[Fact]
	public void SavedValuesComeBackUnchanged() {
		var cache = new AiPartialVerifyCache();
		cache.Put(Key, Measured);
		cache.Save(CacheFile, keepOnly: null);

		Assert.True(AiPartialVerifyCache.Load(CacheFile).TryGet(Key, out var loaded));
		Assert.Equal(Measured, loaded);
	}

	[Fact]
	public void AChangedFileOrAnotherPosition_IsMeasuredAgain() {
		var cache = new AiPartialVerifyCache();
		cache.Put(Key, Measured);

		Assert.False(cache.TryGet(Key with { Clip = Clip with { ModifiedTicks = 7 } }, out _));
		Assert.False(cache.TryGet(Key with { Source = Source with { Size = 1001 } }, out _));
		Assert.False(cache.TryGet(Key with { OffsetSeconds = 121 }, out _));
		Assert.False(cache.TryGet(Key with { Reach = 12 }, out _));
	}

	[Fact]
	public void SavingDropsFilesThatLeftTheDatabaseAndOldVersions_ButKeepsOtherLibraries() {
		var gone = Key with { Clip = new("/videos/gone.mp4", 1, 1) };
		var old = Key with { Clip = Clip with { ModifiedTicks = 1 } };
		var otherLibrary = new AiPartialVerifyCache.PairKey(new("/other/a.mp4", 1, 1), new("/other/b.mp4", 1, 1), 0, 10);
		var cache = new AiPartialVerifyCache();
		foreach (var key in new[] { Key, gone, old, otherLibrary })
			cache.Put(key, Measured);

		cache.Save(CacheFile, new HashSet<string> { Source.Path, Clip.Path, "/other/a.mp4", "/other/b.mp4" },
			new Dictionary<string, AiPartialVerifyCache.Identity> { [Source.Path] = Source, [Clip.Path] = Clip });

		var loaded = AiPartialVerifyCache.Load(CacheFile);
		Assert.Equal(2, loaded.Count);
		Assert.True(loaded.TryGet(Key, out _));
		Assert.True(loaded.TryGet(otherLibrary, out _));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ADamagedFile_StartsEmptyInsteadOfFailing(bool rightHeader) {
		var cache = new AiPartialVerifyCache();
		cache.Put(Key, Measured);
		cache.Save(CacheFile, keepOnly: null);
		byte[] bytes = File.ReadAllBytes(CacheFile);
		if (rightHeader)
			bytes = bytes[..^5];
		else
			bytes[0] = 0;
		File.WriteAllBytes(CacheFile, bytes);

		Assert.Equal(0, AiPartialVerifyCache.Load(CacheFile).Count);
	}

	[Fact]
	public void AMissingFile_IsAnEmptyCache() => Assert.Equal(0, AiPartialVerifyCache.Load(CacheFile).Count);
}
