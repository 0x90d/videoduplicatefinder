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
using System.Globalization;
using System.Text;
using VDF.Core.FFTools;

namespace VDF.Core.Tests;

/// <summary>
/// #935: the file pair test reported "Best audio match: 0.0% at offset 0.0s" for every pair
/// below the threshold, because it compared with the scan's early exit.
/// </summary>
[Collection("DatabaseUtils")] // decoding writes crash-journal breadcrumbs, which ScanCrashJournalTests read
public class PartialClipPairTestReportTests {
	const int ClipSeconds = 20;
	const int ClipOffset = 7;

	static FileEntry Video(string name, uint[] fingerprint) => new() {
		_Path = Path.Combine(Path.GetTempPath(), name),
		mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(fingerprint.Length), Streams = Array.Empty<MediaInfo.StreamInfo>() },
		AudioFingerprint = fingerprint,
	};

	/// <summary>A clip found at 7s in the source, with <paramref name="wrongBits"/> of every 32 bits flipped.</summary>
	static (bool Detected, string Report, List<string> Failures, List<string> Hints) Test(
		int wrongBits, Func<uint[], uint[][]?>? read = null) {
		var random = new Random(935);
		uint[] source = Enumerable.Range(0, 60).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray();
		uint mask = (uint)((1L << wrongBits) - 1);
		uint[] clip = source.Skip(ClipOffset).Take(ClipSeconds).Select(block => block ^ mask).ToArray();

		var engine = new ScanEngine();
		engine.Settings.PartialClipSimilarityThreshold = 0.8;
		engine.Settings.PartialClipRequireVisualMatch = false;
		engine.extractShiftedFingerprints = (_, _) => read?.Invoke(source);
		var report = new StringBuilder();
		List<string> failures = new(), hints = new();
		bool detected = engine.TestPartialClipPair(report, Video("source.mp4", source), Video("clip.mp4", clip), failures, hints,
			similarity => (similarity * 100f).ToString("0.0#", CultureInfo.InvariantCulture) + "%",
			seconds => seconds.ToString("0.0##", CultureInfo.InvariantCulture) + "s");
		return (detected, report.ToString(), failures, hints);
	}

	[Fact]
	public void PairBelowTheThreshold_ReportsItsRealScoreAndOffset() {
		var (detected, report, failures, hints) = Test(wrongBits: 8);

		Assert.False(detected);
		Assert.Contains("Best audio match: 75.0% at offset 7.0s", report);
		Assert.Contains("75.0%", Assert.Single(failures));
		Assert.Contains("below 75.0%", Assert.Single(hints));
		Assert.Contains("could not be read again", report);
	}

	[Fact]
	public void VisuallyDifferentPair_ReportsTheFullSimilarity() {
		// A scan stops at the first of these frames, knowing only "at most 83.3%".
		var random = new Random(935);
		uint[] source = Enumerable.Range(0, 60).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray();
		int sourceFrames = 0;
		var engine = new ScanEngine {
			DecodeGrayFrames = (string path, IReadOnlyList<double> times, bool _, out FfmpegEngine.GrayFrameSource decodedBy, Func<int, byte[], bool>? keepDecoding) => {
				decodedBy = FfmpegEngine.GrayFrameSource.Native;
				bool isSource = path.EndsWith("source.mp4");
				var frames = new byte[]?[times.Count];
				for (int i = 0; i < frames.Length; i++) {
					byte[] frame = new byte[1024];
					Array.Fill(frame, isSource ? (byte)128 : (byte)0);
					frames[i] = frame;
					if (isSource) sourceFrames++;
					if (keepDecoding?.Invoke(i, frame) == false) break;
				}
				return frames;
			},
		};
		engine.Settings.UsePHashing = false;
		engine.Settings.PartialClipRequireVisualMatch = true;
		engine.Settings.PartialClipVisualThreshold = 0.85;
		var report = new StringBuilder();
		List<string> failures = new();

		bool detected = engine.TestPartialClipPair(report, Video("source.mp4", source),
			Video("clip.mp4", source.Skip(ClipOffset).Take(ClipSeconds).ToArray()), failures, new(),
			similarity => (similarity * 100f).ToString("0.0#", CultureInfo.InvariantCulture) + "%",
			seconds => seconds.ToString("0.0##", CultureInfo.InvariantCulture) + "s");

		Assert.False(detected);
		Assert.Equal(3, sourceFrames);
		Assert.Contains("Visual confirmation at the matched offset: 50.0% ", report.ToString());
		Assert.Contains("similarity is 50.0% ", Assert.Single(failures));
	}

	[Fact]
	public void PairThatMatchesAtASubSecondOffset_PassesLikeInAScan() {
		var (detected, report, failures, hints) = Test(wrongBits: 8, source => {
			uint[][] shifted = Enumerable.Range(0, 7).Select(_ => new uint[ClipSeconds - 1]).ToArray();
			shifted[3] = source.Skip(ClipOffset + 1).Take(ClipSeconds - 1).ToArray();
			return shifted;
		});

		Assert.True(detected);
		Assert.Contains("Best audio match: 75.0% at offset 7.0s", report);
		Assert.Contains("Best audio match at a sub-second offset: 100.0% at offset 7.5s", report);
		Assert.Contains("PASS", report);
		Assert.Empty(failures);
		Assert.Empty(hints);
	}

	[Fact]
	public void ScoreThatUnrelatedAudioReachesToo_GetsNoAdviceToLowerTheThreshold() {
		var (detected, report, _, hints) = Test(wrongBits: 12);

		Assert.False(detected);
		Assert.Contains("Best audio match: 62.5% at offset 7.0s", report);
		Assert.Empty(hints);
	}

	[Fact]
	public void PairAboveTheThreshold_StillPasses() {
		var (detected, report, failures, hints) = Test(wrongBits: 4);

		Assert.True(detected);
		Assert.Contains("Best audio match: 87.5% at offset 7.0s", report);
		Assert.Contains("PASS", report);
		Assert.Empty(failures);
		Assert.Empty(hints);
	}
}
