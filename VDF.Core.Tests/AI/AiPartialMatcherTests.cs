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

/// <summary>
/// The offset-consistency matcher behind visual partial detection: several frame hits
/// must agree on ONE time offset — high per-frame similarity alone is not enough
/// (calibrated on real footage where same-scene noise reaches the hit threshold).
/// </summary>
public class AiPartialMatcherTests {

	static byte[][] RandomEmbeddings(int count, int seed) {
		var rng = new Random(seed);
		var frames = new byte[count][];
		for (int i = 0; i < count; i++)
			frames[i] = EmbeddingMath.QuantizeUnitVector(EmbeddingMathTests.RandomUnitVector(rng));
		return frames;
	}

	[Fact]
	public void ClipCutFromSource_IsFoundAtCorrectOffset() {
		byte[][] sourceFrames = RandomEmbeddings(40, 42);
		// Clip = source content from frame 12 onward (60 s at 5 s cadence), 15 frames long.
		byte[][] clipFrames = sourceFrames.Skip(12).Take(15).ToArray();
		var source = new DenseEmbeddingStore.DenseRecord(0, 0, 5f, sourceFrames);
		var clip = new DenseEmbeddingStore.DenseRecord(0, 0, 5f, clipFrames);

		Assert.True(ScanEngine.TryMatchDenseFrames(source, clip, hitThreshold: 0.89f, out float sim, out int offset));
		Assert.Equal(1f, sim, 0.03f);
		Assert.Equal(60, offset);
	}

	[Fact]
	public void UnrelatedContent_DoesNotMatch() {
		var source = new DenseEmbeddingStore.DenseRecord(0, 0, 5f, RandomEmbeddings(40, 1));
		var clip = new DenseEmbeddingStore.DenseRecord(0, 0, 5f, RandomEmbeddings(15, 2));

		Assert.False(ScanEngine.TryMatchDenseFrames(source, clip, hitThreshold: 0.89f, out _, out _));
	}

	[Fact]
	public void FewerHitsThanQuorum_DoesNotMatch() {
		byte[][] sourceFrames = RandomEmbeddings(40, 3);
		// Only 2 matching frames — one below the required 3 consistent hits.
		byte[][] clipFrames = sourceFrames.Skip(10).Take(2).ToArray();
		var source = new DenseEmbeddingStore.DenseRecord(0, 0, 5f, sourceFrames);
		var clip = new DenseEmbeddingStore.DenseRecord(0, 0, 5f, clipFrames);

		Assert.False(ScanEngine.TryMatchDenseFrames(source, clip, hitThreshold: 0.89f, out _, out _));
	}

	[Fact]
	public void InconsistentOffsets_DoNotMatch() {
		byte[][] sourceFrames = RandomEmbeddings(60, 4);
		// Clip frames present in the source but scattered — no single offset explains them.
		byte[][] clipFrames = { sourceFrames[2], sourceFrames[40], sourceFrames[11], sourceFrames[55], sourceFrames[25], sourceFrames[33] };
		var source = new DenseEmbeddingStore.DenseRecord(0, 0, 15f, sourceFrames);
		var clip = new DenseEmbeddingStore.DenseRecord(0, 0, 15f, clipFrames);

		Assert.False(ScanEngine.TryMatchDenseFrames(source, clip, hitThreshold: 0.89f, out _, out _));
	}

	[Fact]
	public void InvalidFrameSlots_AreNeverMatched() {
		// A would-be match whose matching source region consists of invalid slots
		// (dark/duplicated frames, stored as empty arrays) must yield no hits.
		byte[][] sourceFrames = RandomEmbeddings(40, 42);
		byte[][] clipFrames = sourceFrames.Skip(12).Take(15).ToArray();
		for (int i = 12; i < 27; i++)
			sourceFrames[i] = Array.Empty<byte>();
		var source = new DenseEmbeddingStore.DenseRecord(0, 0, 5f, sourceFrames);
		var clip = new DenseEmbeddingStore.DenseRecord(0, 0, 5f, clipFrames);

		Assert.False(ScanEngine.TryMatchDenseFrames(source, clip, hitThreshold: 0.89f, out _, out _));
	}

	/// <summary>
	/// #947: one clip frame that looks like a whole stretch of the source (a set, a title card) used
	/// to count once per source frame and filled the quorum alone.
	/// </summary>
	[Fact]
	public void OneRepetitiveScene_IsOneHit() {
		byte[][] sourceFrames = RandomEmbeddings(40, 6);
		byte[][] clipFrames = RandomEmbeddings(15, 7);
		for (int i = 10; i < 20; i++)
			sourceFrames[i] = clipFrames[5];

		Assert.False(Match(5f, sourceFrames, clipFrames, out _));
	}

	/// <summary>The clip has to fit into the source: no hits before its start or past its end.</summary>
	[Fact]
	public void AClipThatWouldRunPastTheSource_DoesNotMatch() {
		byte[][] sourceFrames = RandomEmbeddings(40, 8);
		byte[][] clipFrames = RandomEmbeddings(30, 9);
		// The first five clip frames look like the last five of the source.
		for (int i = 0; i < 5; i++)
			clipFrames[i] = sourceFrames[35 + i];

		Assert.False(Match(5f, sourceFrames, clipFrames, out _));
	}

	/// <summary>A few frames of a long clip are chance: at least a tenth of them has to agree.</summary>
	[Theory]
	[InlineData(60, 4, false)]
	[InlineData(60, 6, true)]
	[InlineData(10, 3, true)]
	[InlineData(10, 2, false)]
	public void AShareOfTheClipHasToAgree(int clipLength, int agreeing, bool expected) {
		byte[][] sourceFrames = RandomEmbeddings(200, 10);
		byte[][] clipFrames = RandomEmbeddings(clipLength, 11);
		for (int i = 0; i < agreeing; i++)
			clipFrames[i * (clipLength / agreeing)] = sourceFrames[50 + i * (clipLength / agreeing)];

		Assert.Equal(expected, Match(5f, sourceFrames, clipFrames, out int offset));
		if (expected)
			Assert.Equal(250, offset);
	}

	/// <summary>A few look-alikes elsewhere must not pull the position away from where most frames agree.</summary>
	[Fact]
	public void ThePositionMostFramesAgreeOn_Wins() {
		byte[][] sourceFrames = RandomEmbeddings(100, 12);
		byte[][] clipFrames = sourceFrames.Skip(70).Take(12).ToArray();
		for (int i = 0; i < 5; i++)
			sourceFrames[10 + i] = clipFrames[i];

		Assert.True(Match(5f, sourceFrames, clipFrames, out int offset));
		Assert.Equal(350, offset);
	}

	static bool Match(float interval, byte[][] source, byte[][] clip, out int offset) {
		var s = new DenseEmbeddingStore.DenseRecord(0, 0, interval, source);
		var c = new DenseEmbeddingStore.DenseRecord(0, 0, interval, clip);
		return ScanEngine.TryMatchDenseFrames(s, c, ScanEngine.ComputeDenseSignatures(s), ScanEngine.ComputeDenseSignatures(c),
			0.89f, EmbeddingMath.SignatureHammingBound(0.89f), out _, out offset);
	}

	const int RgbFrameBytes = 224 * 224 * 3;

	static byte[] RgbFrame(byte value) {
		var f = new byte[RgbFrameBytes];
		Array.Fill(f, value);
		return f;
	}

	[Fact]
	public void DenseFrameFilter_ExcludesDarkAndDuplicatedFrames() {
		// Dark frames embed near-identically regardless of content, and the fps
		// round=up filter duplicates the previous keyframe across gaps — either would
		// multiply one coincidental hit into a full false-positive evidence quorum.
		byte[] black = RgbFrame(0x00);
		byte[] bright = RgbFrame(0x80);
		byte[] brightDuplicate = (byte[])bright.Clone();
		byte[] other = RgbFrame(0xC0);

		var filter = new DenseFrameFilter();
		bool[] usable = new[] { black, bright, brightDuplicate, other, (byte[])black.Clone() }
			.Select(filter.IsUsable).ToArray();

		Assert.Equal(new[] { false, true, false, true, false }, usable);
	}

	[Fact]
	public void DenseFrameFilter_KeepsDistinctBrightFrames() {
		var rng = new Random(11);
		var filter = new DenseFrameFilter();
		for (int i = 0; i < 6; i++) {
			var frame = new byte[RgbFrameBytes];
			rng.NextBytes(frame);
			Assert.True(filter.IsUsable(frame));
		}
	}

	[Fact]
	public void DenseFrameFilter_ComparesAgainstItsOwnCopy_SoBuffersMayBeRecycled() {
		// The streaming pass recycles frame buffers (#878): after IsUsable returns, the
		// caller may overwrite the array. The duplicate compare must therefore work
		// against the filter's own copy of the previous frame, not the caller's buffer.
		var filter = new DenseFrameFilter();
		byte[] buffer = RgbFrame(0x80);
		Assert.True(filter.IsUsable(buffer));

		Array.Fill(buffer, (byte)0xC0); // caller recycles the same buffer for the next frame
		Assert.True(filter.IsUsable(buffer), "a distinct bright frame in a reused buffer must stay usable");

		Array.Fill(buffer, (byte)0xC0); // identical to the previous frame's CONTENT
		Assert.False(filter.IsUsable(buffer), "a duplicate must be detected even though the caller reused the buffer");
	}

	[Fact]
	public void MixedIntervals_StillAlignByTime() {
		// Source sampled at 15 s, clip at 5 s — the offset math works in seconds, not indices.
		byte[][] sourceFrames = RandomEmbeddings(40, 5);
		// Clip covers source frames 8..12 (= 120 s..180 s): clip frame k at 5k s equals
		// source content when 5k ≡ 0 (mod 15) relative to the 120 s start.
		var clipFrames = new byte[13][];
		var rng = new Random(99);
		for (int k = 0; k < clipFrames.Length; k++) {
			clipFrames[k] = (5 * k) % 15 == 0
				? sourceFrames[8 + (5 * k) / 15]
				: EmbeddingMath.QuantizeUnitVector(EmbeddingMathTests.RandomUnitVector(rng));
		}
		var source = new DenseEmbeddingStore.DenseRecord(0, 0, 15f, sourceFrames);
		var clip = new DenseEmbeddingStore.DenseRecord(0, 0, 5f, clipFrames);

		Assert.True(ScanEngine.TryMatchDenseFrames(source, clip, hitThreshold: 0.89f, out _, out int offset));
		Assert.Equal(120, offset);
	}
}
