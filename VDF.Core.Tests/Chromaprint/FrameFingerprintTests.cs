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

using VDF.Core.Chromaprint;
using VDF.Core.FFTools;

namespace VDF.Core.Tests.Chromaprint;

public class FrameFingerprintTests {
	const int SampleRate = 11025;

	/// <summary>Two voices of random square-wave notes; integers only, so it is the same on every platform.</summary>
	static short[] Melody(int seconds) {
		var random = new Random(935);
		var samples = new short[seconds * SampleRate];
		for (int voice = 0; voice < 2; voice++)
			for (int pos = 0; pos < samples.Length;) {
				int length = random.Next(2200, 6600), halfPeriod = random.Next(6, 50);
				for (int i = 0; i < length && pos < samples.Length; i++, pos++)
					samples[pos] += (short)(i / halfPeriod % 2 == 0 ? 6000 : -6000);
			}
		return samples;
	}

	static ChromaContext Fingerprint(ReadOnlySpan<short> samples) {
		var context = new ChromaContext();
		context.Start();
		context.Feed(samples);
		context.Finish();
		return context;
	}

	/// <summary>These values are in users' databases: a change here makes every stored fingerprint incomparable.</summary>
	[Fact]
	public void PerSecondFingerprint_IsTheOneEarlierVersionsStored() {
		uint[] expected = {
			0x468C70DD, 0xD4624894, 0x1718F127, 0xBD4E94AD, 0xD40D4B94, 0xAD4284B9,
			0x99C798E3, 0xAD52942D, 0x2970A529, 0x6E2664DC, 0x950E32C5, 0x8D48C699,
		};
		ChromaContext context = Fingerprint(Melody(12));

		Assert.Equal(expected, context.GetRawFingerprint());
		Assert.Equal(expected, ChromaContext.AggregateSeconds(context.GetFrameFingerprints()));
	}

	/// <summary>Leaving out frames stands in for skipping samples and fingerprinting the rest of the audio.</summary>
	[Fact]
	public void ShiftedFingerprints_MatchThoseOfTheAudioStartedLater() {
		short[] melody = Melody(120);
		uint[][] derived = ChromaprintEngine.ShiftedFingerprints(Fingerprint(melody).GetFrameFingerprints());
		Assert.Equal(ChromaprintEngine.SubSecondSteps - 1, derived.Length);

		for (int k = 1; k < ChromaprintEngine.SubSecondSteps; k++) {
			uint[] direct = Fingerprint(melody.AsSpan(k * SampleRate / ChromaprintEngine.SubSecondSteps)).GetRawFingerprint()[..^1];
			Assert.InRange(derived[k - 1].Length, direct.Length - 1, direct.Length + 1);
			int length = Math.Min(derived[k - 1].Length, direct.Length);
			float similarity = ScanEngine.SlidingWindowCompare(derived[k - 1][..length], direct[..length]).similarity;
			Assert.True(similarity > 0.98f, $"shift {k}/8: {similarity}");
		}
	}

	[Theory]
	[InlineData(0)]
	[InlineData(3)]
	public void ShiftedFingerprints_OfHardlyAnyFrames_AreEmpty(int frames) =>
		Assert.All(ChromaprintEngine.ShiftedFingerprints(new uint[frames]), Assert.Empty);
}
