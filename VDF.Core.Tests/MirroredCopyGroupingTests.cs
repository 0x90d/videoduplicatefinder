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
// #975: with flipped comparison on, a mirrored copy was found when it was alone with its
// original, but dropped again as soon as the original had another copy: the checks a group goes
// through (against its representative, and the daisy-chain validation) only compared the frames
// as they are.

using VDF.Core.Utils;

namespace VDF.Core.Tests;

[Collection("DatabaseUtils")] // ScanForDuplicates reads the shared static database
public class MirroredCopyGroupingTests : IDisposable {

	readonly List<FileEntry> added = new();

	public void Dispose() {
		foreach (var e in added)
			DatabaseUtils.Database.Remove(e);
	}

	/// <summary>A picture that does not look like its own mirror image, in gray values and in its pHash.</summary>
	static byte[] Picture(int seed) {
		var random = new Random(seed);
		int side = GrayBytesUtils.Side;
		var blocks = Enumerable.Range(0, 64).Select(_ => (byte)random.Next(40, 216)).ToArray();
		var frame = new byte[side * side];
		for (int y = 0; y < side; y++)
			for (int x = 0; x < side; x++)
				frame[y * side + x] = blocks[y / 4 * 8 + x / 4];
		return frame;
	}

	static byte[] Mirrored(byte[] frame) => GrayBytesUtils.FlipGrayScale(frame);

	FileEntry Add(string name, byte[] frame, bool image) {
		var entry = new FileEntry {
			_Path = Path.Combine(Path.GetTempPath(), "vdf-mirror-" + Guid.NewGuid().ToString("N"), name + (image ? ".jpg" : ".mp4")),
			FileSize = 1,
			invalid = false,
			IsImage = image,
			mediaInfo = new MediaInfo { Duration = image ? TimeSpan.Zero : TimeSpan.FromSeconds(100) },
		};
		entry.grayBytes[image ? 0 : entry.GetGrayBytesIndex(0.5f)] = frame;
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	static ScanEngine Scan(bool flipped = true, bool pHash = false) {
		var engine = new ScanEngine();
		engine.Settings.ThumbnailCount = 1;
		engine.positionList.Add(0.5f);
		engine.Settings.Percent = 92f;
		engine.Settings.IncludeImages = true;
		engine.Settings.CompareHorizontallyFlipped = flipped;
		engine.Settings.UsePHashing = pHash;
		engine.ElapsedTimer.Start();
		engine.ScanForDuplicates();
		return engine;
	}

	/// <summary>The groups as sorted file names, in a stable order.</summary>
	static string[] Groups(ScanEngine engine) => engine.Duplicates.GroupBy(d => d.GroupId)
		.Select(g => string.Join(" ", g.Select(d => Path.GetFileNameWithoutExtension(d.Path)).Order(StringComparer.Ordinal)))
		.Order(StringComparer.Ordinal).ToArray();

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	public void MirroredCopy_StaysWithAnOriginalThatHasAnotherCopy(bool image, bool pHash) {
		// Every position the mirrored copy can have in the database, since the group is built in that order.
		byte[] picture = Picture(1);
		for (int position = 0; position < 3; position++) {
			var frames = new List<(string, byte[])> { ("a", picture), ("b", picture) };
			frames.Insert(position, ("mirrored", Mirrored(picture)));
			foreach (var (name, frame) in frames)
				Add(name, frame, image);

			var engine = Scan(pHash: pHash);

			Assert.Equal(new[] { "a b mirrored" }, Groups(engine));
			Dispose();
			added.Clear();
		}
	}

	[Fact]
	public void TwoPlainAndTwoMirroredCopies_AreOneGroup() {
		byte[] picture = Picture(1);
		Add("a", picture, false);
		Add("b", picture, false);
		Add("mirrored1", Mirrored(picture), false);
		Add("mirrored2", Mirrored(picture), false);

		Assert.Equal(new[] { "a b mirrored1 mirrored2" }, Groups(Scan()));
	}

	[Fact]
	public void WithoutFlippedComparison_TheMirroredCopyIsNoDuplicate() {
		byte[] picture = Picture(1);
		Add("a", picture, false);
		Add("b", picture, false);
		Add("mirrored", Mirrored(picture), false);

		Assert.Equal(new[] { "a b" }, Groups(Scan(flipped: false)));
	}

	[Fact]
	public void OtherFilms_AreStillKeptApart() {
		Add("a", Picture(1), false);
		Add("b", Picture(1), false);
		Add("a-mirrored", Mirrored(Picture(1)), false);
		Add("x", Picture(2), false);
		Add("y", Picture(2), false);
		Add("x-mirrored", Mirrored(Picture(2)), false);

		Assert.Equal(new[] { "a a-mirrored b", "x x-mirrored y" }, Groups(Scan()));
	}

	/// <summary>The check against the representative exists to stop chains (a like b, b like c, a unlike c); it still has to.</summary>
	[Fact]
	public void Chain_IsStillNotMerged() {
		// a and c differ from b in one half each by 10%, which is within the limit, and from each other by both.
		byte[] b = Picture(1);
		int half = b.Length / 2;
		byte[] a = b.Select((v, i) => i < half ? (byte)(v + 32) : v).ToArray();
		byte[] c = b.Select((v, i) => i >= half ? (byte)(v + 32) : v).ToArray();
		Add("a", a, false);
		Add("b", b, false);
		Add("c", c, false);

		var engine = Scan();

		Assert.Equal(2, engine.Duplicates.Count);
		Assert.Contains(engine.Duplicates, d => Path.GetFileNameWithoutExtension(d.Path) == "b");
	}
}
