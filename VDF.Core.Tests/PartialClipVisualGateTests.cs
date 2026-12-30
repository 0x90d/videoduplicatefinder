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
// #908: a partial clip passed "visual confirmation" at 0% because none of the sample
// times fell inside the source, and that case meant "audio alone decides".
// #925: a clip whose first (longest) candidate source failed the visual gate was lost,
// although a later candidate source would have passed.

using VDF.Core.FFTools;

namespace VDF.Core.Tests;

[Collection("DatabaseUtils")] // decoding writes crash-journal breadcrumbs, which ScanCrashJournalTests reads
public class PartialClipVisualGateTests {
	static FileEntry Video(string name, double seconds, int fingerprintSeconds = 0) => new() {
		_Path = Path.Combine(Path.GetTempPath(), name),
		mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(seconds), Streams = Array.Empty<MediaInfo.StreamInfo>() },
		AudioFingerprint = fingerprintSeconds > 0 ? new uint[fingerprintSeconds] : null,
	};

	// ── #908: where the frames are sampled ──────────────────────────────

	[Fact]
	public void SampleTimes_StayInsideTheAudioMatchedWindow_WhenTheClipsAudioIsShorterThanItsVideo() {
		// The report's geometry: clip video 1656s, source 1898s, audio matched at 1840s.
		// Only a clip audio track of at most 58s can match there. Sampling at 25/50/75% of
		// the clip's VIDEO put all three samples past the end of the source.
		var times = ScanEngine.PartialClipVisualSampleTimes(sourceSec: 1898, clipSec: 1656, clipFingerprintSeconds: 50, offsetSec: 1840);

		Assert.Equal(3, times.Count);
		Assert.All(times, t => {
			Assert.InRange(t, 0, 50);
			Assert.True(1840 + t < 1898);
		});
	}

	[Fact]
	public void SampleTimes_AreEmpty_WhenNoVideoOverlapsTheMatch() {
		Assert.Empty(ScanEngine.PartialClipVisualSampleTimes(sourceSec: 100, clipSec: 50, clipFingerprintSeconds: 0, offsetSec: 100));
		Assert.Empty(ScanEngine.PartialClipVisualSampleTimes(sourceSec: 100, clipSec: 50, clipFingerprintSeconds: 0, offsetSec: 150));
	}

	[Fact]
	public void SampleTimes_UseTheWholeClip_WhenAudioAndVideoAgree() {
		var times = ScanEngine.PartialClipVisualSampleTimes(sourceSec: 600, clipSec: 120, clipFingerprintSeconds: 120, offsetSec: 60);
		Assert.Equal(new[] { 30.0, 60.0, 90.0 }, times);
	}

	[Fact]
	public void Verify_FailsAPairWhoseMatchedAudioHasNoVideoToCompare() {
		// Before the fix this returned true (and 0% similarity) without decoding anything.
		var engine = new ScanEngine();
		var source = Video("source.mp4", 100);
		var clip = Video("clip.mp4", 50);

		bool pass = engine.VerifyPartialClipVisually(source, clip, offsetSec: 100, out float visualSim);

		Assert.False(pass);
		Assert.Equal(0f, visualSim);
	}

	[Fact]
	public void Verify_StillKeepsPairsWithUnknownDurations() {
		// Unchanged: without durations nothing can be placed, and the audio decides.
		var engine = new ScanEngine();
		var source = new FileEntry { _Path = Path.Combine(Path.GetTempPath(), "s.mp4") };
		var clip = new FileEntry { _Path = Path.Combine(Path.GetTempPath(), "c.mp4") };

		Assert.True(engine.VerifyPartialClipVisually(source, clip, 0, out _));
	}

	// ── #925: a rejected first candidate hands the clip to the next one ──

	static readonly List<FileEntry> Videos = new() {
		Video("wrong_longer_source.mp4", 3000),
		Video("correct_source.mp4", 2000),
		Video("clip.mp4", 300),
		Video("other_clip.mp4", 200),
	};

	[Fact]
	public void ClipRejectedByItsFirstSource_IsGivenToTheNextCandidate() {
		var engine = new ScanEngine();
		var matches = new[] {
			(sourceIdx: 0, clipIdx: 2, sim: 0.95f, offsetSec: 10d),
			(sourceIdx: 1, clipIdx: 2, sim: 0.92f, offsetSec: 0d),
		};

		var assignments = engine.AssignAndVerifyPartialClips(Videos, matches,
			(source, _, _, _) => source == Videos[1] ? (true, 0.9f) : (false, 0.53f));

		var only = Assert.Single(assignments);
		Assert.Equal(1, only.sourceIdx);
		Assert.Equal(2, only.clipIdx);
		Assert.Equal(0, only.offsetSec);
	}

	[Fact]
	public void EveryPairIsVerifiedAtMostOnce_AndPassingPairsKeepTheirGroup() {
		var engine = new ScanEngine();
		var matches = new[] {
			(sourceIdx: 0, clipIdx: 2, sim: 0.95f, offsetSec: 10d),
			(sourceIdx: 0, clipIdx: 3, sim: 0.95f, offsetSec: 20d),
			(sourceIdx: 1, clipIdx: 2, sim: 0.92f, offsetSec: 0d),
		};
		var verified = new List<(FileEntry, FileEntry)>();

		var assignments = engine.AssignAndVerifyPartialClips(Videos, matches, (source, clip, _, _) => {
			lock (verified)
				verified.Add((source, clip));
			return (!(source == Videos[0] && clip == Videos[2]), 0f);
		});

		Assert.Equal(3, verified.Count);
		Assert.Equal(verified.Count, verified.Distinct().Count());
		Assert.Equal(new[] { (0, 3), (1, 2) }, assignments.Select(a => (a.sourceIdx, a.clipIdx)).OrderBy(p => p).ToArray());
		// Source 0 keeps clip 3, source 1 gets clip 2: two groups, not one.
		Assert.Equal(2, assignments.Select(a => a.groupId).Distinct().Count());
	}

	[Fact]
	public void ClipFailingEveryCandidate_IsDropped() {
		var engine = new ScanEngine();
		var matches = new[] {
			(sourceIdx: 0, clipIdx: 2, sim: 0.95f, offsetSec: 10d),
			(sourceIdx: 1, clipIdx: 2, sim: 0.92f, offsetSec: 0d),
		};
		int calls = 0;

		var assignments = engine.AssignAndVerifyPartialClips(Videos, matches, (_, _, _, _) => {
			Interlocked.Increment(ref calls);
			return (false, 0f);
		});

		Assert.Empty(assignments);
		Assert.Equal(2, calls);
	}

	[Fact]
	public void ClipFailingItsFirstTwoSources_EndsUpWithTheThird() {
		var videos = new List<FileEntry> {
			Video("s0.mp4", 3000), Video("s1.mp4", 2500), Video("s2.mp4", 2000), Video("clip.mp4", 300),
		};
		var engine = new ScanEngine();
		var matches = new[] {
			(sourceIdx: 2, clipIdx: 3, sim: 0.90f, offsetSec: 7d),
			(sourceIdx: 0, clipIdx: 3, sim: 0.95f, offsetSec: 10d),
			(sourceIdx: 1, clipIdx: 3, sim: 0.92f, offsetSec: 0d),
		};
		var order = new List<int>();

		var assignments = engine.AssignAndVerifyPartialClips(videos, matches, (source, _, _, _) => {
			order.Add(videos.IndexOf(source));
			return (source == videos[2], 0.5f);
		});

		var only = Assert.Single(assignments);
		Assert.Equal((2, 3, 7), (only.sourceIdx, only.clipIdx, only.offsetSec));
		Assert.Equal(new[] { 0, 1, 2 }, order); // ascending source order, stops at the pass
	}

	[Fact]
	public void ClipFramesAreDecodedOnce_WhenItsCandidatesShareSampleTimes() {
		// Long sources and a 60s clip fingerprint: every candidate samples the same clip times.
		var videos = new List<FileEntry> {
			Video("s0.mp4", 3000), Video("s1.mp4", 2500), Video("s2.mp4", 2000), Video("clip.mp4", 300, fingerprintSeconds: 60),
		};
		var decodes = new List<string>();
		var engine = new ScanEngine {
			DecodeGrayFrames = (string path, IReadOnlyList<double> times, bool _, out FfmpegEngine.GrayFrameSource decodedBy, Func<int, byte[], bool>? _) => {
				decodedBy = FfmpegEngine.GrayFrameSource.Native;
				lock (decodes)
					decodes.Add(Path.GetFileName(path));
				// Only the third source looks like the clip.
				byte value = path.EndsWith("s0.mp4") || path.EndsWith("s1.mp4") ? (byte)255 : (byte)0;
				return times.Select(_ => new byte[1024].Select(_ => value).ToArray()).ToArray();
			},
		};
		engine.Settings.UsePHashing = false;
		var matches = new[] {
			(sourceIdx: 0, clipIdx: 3, sim: 0.95f, offsetSec: 100d),
			(sourceIdx: 1, clipIdx: 3, sim: 0.92f, offsetSec: 200d),
			(sourceIdx: 2, clipIdx: 3, sim: 0.90f, offsetSec: 300d),
		};

		var assignments = engine.AssignAndVerifyPartialClips(videos, matches, (source, clip, offset, frames) => {
			bool pass = engine.VerifyPartialClipVisually(source, clip, offset, out float sim, frames);
			return (pass, sim);
		});

		Assert.Equal(2, Assert.Single(assignments).sourceIdx);
		Assert.Equal(1, decodes.Count(d => d == "clip.mp4"));
		Assert.Equal(new[] { "s0.mp4", "s1.mp4", "s2.mp4" }, decodes.Where(d => d != "clip.mp4").OrderBy(d => d).ToArray());
	}

	[Fact]
	public void ClipFramesAreDecodedAgain_WhenACandidateSamplesDifferentTimes() {
		// The second source ends 70s after the offset, so its window (and the times) is shorter.
		var videos = new List<FileEntry> {
			Video("s0.mp4", 3000), Video("s1.mp4", 1000), Video("clip.mp4", 300, fingerprintSeconds: 100),
		};
		int clipDecodes = 0;
		var engine = new ScanEngine {
			// Source 0 must fail so source 1 is reached: its frames differ from the clip's.
			DecodeGrayFrames = (string path, IReadOnlyList<double> times, bool _, out FfmpegEngine.GrayFrameSource decodedBy, Func<int, byte[], bool>? _) => {
				decodedBy = FfmpegEngine.GrayFrameSource.Native;
				if (path.EndsWith("clip.mp4"))
					Interlocked.Increment(ref clipDecodes);
				byte value = path.EndsWith("s0.mp4") ? (byte)255 : (byte)0;
				return times.Select(_ => new byte[1024].Select(_ => value).ToArray()).ToArray();
			},
		};
		engine.Settings.UsePHashing = false;
		var matches = new[] {
			(sourceIdx: 0, clipIdx: 2, sim: 0.95f, offsetSec: 100d),
			(sourceIdx: 1, clipIdx: 2, sim: 0.92f, offsetSec: 930d),
		};

		var assignments = engine.AssignAndVerifyPartialClips(videos, matches, (source, clip, offset, frames) => {
			bool pass = engine.VerifyPartialClipVisually(source, clip, offset, out float sim, frames);
			return (pass, sim);
		});

		Assert.Equal(1, Assert.Single(assignments).sourceIdx);
		Assert.Equal(2, clipDecodes);
	}

	// ── Stopping once the average cannot reach the threshold any more ──

	const int FramePixels = 1024;

	/// <summary>A frame that differs from an all-zero one by <paramref name="difference"/> (0 to 255 per pixel).</summary>
	static byte[] Frame(int difference) =>
		Enumerable.Range(0, FramePixels).Select(p => (byte)(difference / FramePixels + (p < difference % FramePixels ? 1 : 0))).ToArray();

	/// <summary>
	/// An engine whose decoder hands out the given frames like GetGrayFrames does: one after the
	/// other, asking after each; <paramref name="retried"/> frames fail natively and come last.
	/// </summary>
	static ScanEngine EngineWithFrames(byte[]?[] sourceFrames, byte[]?[] clipFrames, List<string> decoded, bool[]? retried = null) {
		var engine = new ScanEngine {
			DecodeGrayFrames = (string path, IReadOnlyList<double> times, bool _, out FfmpegEngine.GrayFrameSource decodedBy, Func<int, byte[], bool>? keepDecoding) => {
				bool isSource = path.EndsWith("source.mp4");
				var all = isSource ? sourceFrames : clipFrames;
				Assert.Equal(all.Length, times.Count);
				var result = new byte[]?[all.Length];
				decodedBy = FfmpegEngine.GrayFrameSource.Native;
				decoded.Add("open " + Path.GetFileName(path));
				foreach (int i in Enumerable.Range(0, all.Length).OrderBy(i => isSource && retried?[i] == true)) {
					if (isSource && retried?[i] == true) decodedBy = FfmpegEngine.GrayFrameSource.Mixed;
					decoded.Add(Path.GetFileName(path));
					result[i] = all[i];
					if (all[i] is { } frame && keepDecoding?.Invoke(i, frame) == false)
						break;
				}
				return result;
			},
		};
		engine.Settings.UsePHashing = false;
		return engine;
	}

	/// <summary>Clip durations for which 1, 2 and 3 frames are sampled.</summary>
	static double ClipSecondsFor(int samples) => samples switch { 1 => 2, 2 => 6, _ => 60 };

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void StoppingEarly_NeverChangesTheVerdict(bool usePHash) {
		var rng = new Random(85);
		int stopped = 0, passed = 0, undecoded = 0;
		for (int round = 0; round < 20000; round++) {
			int samples = rng.Next(1, 4);
			byte[] AnyFrame() {
				if (!usePHash)
					return Frame(rng.Next(3) == 0 ? rng.Next(FramePixels * 255 + 1) : rng.Next(FramePixels * 100));
				var noise = new byte[FramePixels];
				rng.NextBytes(noise);
				return noise;
			}
			byte[]?[] source = Enumerable.Range(0, samples).Select(_ => rng.Next(6) == 0 ? null : AnyFrame()).ToArray();
			byte[]?[] clip = Enumerable.Range(0, samples).Select(i => rng.Next(8) == 0 ? null
				: usePHash && rng.Next(2) == 0 && source[i] != null ? source[i]
				: usePHash ? AnyFrame() : new byte[FramePixels]).ToArray();
			bool[] retried = Enumerable.Range(0, samples).Select(_ => rng.Next(5) == 0).ToArray();

			// The definition: the average over the frames both sides have, compared with the threshold.
			float sum = 0f;
			int count = 0;
			for (int i = 0; i < samples; i++) {
				if (source[i] == null || clip[i] == null) continue;
				if (usePHash) {
					VDF.Core.pHash.PHashCompare.IsDuplicateByPercent(VDF.Core.pHash.PerceptualHash.ComputePHashFromGray32x32(source[i]!),
						VDF.Core.pHash.PerceptualHash.ComputePHashFromGray32x32(clip[i]!), out float sim);
					sum += sim;
				}
				else
					sum += 1f - VDF.Core.Utils.GrayBytesUtils.PercentageDifference(source[i]!, clip[i]!);
				count++;
			}
			float average = count == 0 ? 0f : sum / count;
			// Also thresholds that are exactly the average, or one float step to either side of it.
			double threshold = Math.Clamp(rng.Next(5) switch {
				0 => average,
				1 => MathF.BitIncrement(average),
				2 => MathF.BitDecrement(average),
				3 => 0.85,
				_ => rng.NextDouble(),
			}, 0, 1);
			bool expected = count == 0 || average >= threshold;

			var decoded = new List<string>();
			var engine = EngineWithFrames(source, clip, decoded, retried);
			engine.Settings.UsePHashing = usePHash;
			engine.Settings.PartialClipVisualThreshold = threshold;
			double seconds = ClipSecondsFor(samples);

			bool actual = engine.VerifyPartialClipVisually(Video("source.mp4", 3000), Video("clip.mp4", seconds), 10, out float visualSim, out _, stopWhenHopeless: true);

			Assert.True(expected == actual, $"round {round}: average {average:R}, threshold {threshold:R}, got {actual} ({visualSim:R})");
			if (visualSim < 0f) {
				stopped++;
				Assert.False(actual);
				Assert.True(-visualSim >= average, $"round {round}: bound {-visualSim:R} is below the average {average:R}");
				Assert.True(-visualSim < threshold);
				if (decoded.Count(d => d == "source.mp4") < samples) undecoded++;
			}
			else
				Assert.Equal(average, visualSim);
			if (actual) passed++;
		}
		Assert.True(stopped > 1000 && passed > 1000 && undecoded > 1000, $"stopped {stopped}, passed {passed}, frames saved in {undecoded}");
	}

	[Fact]
	public void ClearlyDifferentPair_DecodesOneSourceFrame() {
		var decoded = new List<string>();
		var different = Enumerable.Range(0, 3).Select(_ => Frame(FramePixels * 128)).ToArray(); // 50% alike
		var engine = EngineWithFrames(different, new[] { Frame(0), Frame(0), Frame(0) }, decoded);

		bool pass = engine.VerifyPartialClipVisually(Video("source.mp4", 3000), Video("clip.mp4", 60), 10, out float visualSim, out var decodedBy, stopWhenHopeless: true);

		Assert.False(pass);
		Assert.Equal(-2.5f / 3f, visualSim, 0.00001f); // the other two could still have been 100%
		Assert.Equal(FfmpegEngine.GrayFrameSource.Native, decodedBy);
		Assert.Equal(new[] { "open clip.mp4", "clip.mp4", "clip.mp4", "clip.mp4", "open source.mp4", "source.mp4" }, decoded);
	}

	[Fact]
	public void PairThatPasses_DecodesEveryFrameInOneSessionPerFile() {
		var decoded = new List<string>();
		var alike = new[] { Frame(0), Frame(0), Frame(0) };
		var engine = EngineWithFrames(alike, alike, decoded);

		Assert.True(engine.VerifyPartialClipVisually(Video("source.mp4", 3000), Video("clip.mp4", 60), 10, out float visualSim, out _, stopWhenHopeless: true));

		Assert.Equal(1f, visualSim);
		Assert.Equal(3, decoded.Count(d => d == "source.mp4"));
		Assert.Single(decoded, d => d == "open source.mp4");
	}

	[Fact]
	public void BoundFromFramesOfUnknownOrigin_IsNotReusable() {
		var different = Enumerable.Range(0, 3).Select(_ => Frame(FramePixels * 128)).ToArray();
		var engine = EngineWithFrames(different, new[] { Frame(0), Frame(0), Frame(0) }, new(), retried: new[] { true, true, true });

		Assert.False(engine.VerifyPartialClipVisually(Video("source.mp4", 3000), Video("clip.mp4", 60), 10, out float visualSim, out var decodedBy, stopWhenHopeless: true));

		Assert.True(visualSim < 0f);
		Assert.Null(decodedBy);
	}

	/// <summary>The rounds-based algorithm this gate replaced, kept as the reference.</summary>
	static List<(int sourceIdx, int clipIdx, float sim, double offsetSec)> AssignByRounds(
		List<(int sourceIdx, int clipIdx, float sim, double offsetSec)> candidates, Func<int, int, bool> passes) {
		var rejected = new HashSet<(int, int)>();
		while (true) {
			var assignments = ScanEngine.AssignPartialClipGroups(candidates.Where(m => !rejected.Contains((m.sourceIdx, m.clipIdx))));
			var failed = assignments.Where(a => !passes(a.sourceIdx, a.clipIdx)).ToList();
			if (failed.Count == 0)
				return assignments.Select(a => (a.sourceIdx, a.clipIdx, a.sim, a.offsetSec)).ToList();
			foreach (var a in failed)
				rejected.Add((a.sourceIdx, a.clipIdx));
		}
	}

	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	[InlineData(42)]
	public void MatchesTheRoundsAlgorithm_OnRandomCandidatesAndVerdicts(int seed) {
		var rng = new Random(seed);
		var videos = Enumerable.Range(0, 40).Select(i => Video($"v{i}.mp4", 1000 - i)).ToList();
		var candidates = new List<(int sourceIdx, int clipIdx, float sim, double offsetSec)>();
		for (int s = 0; s < 40; s++)
			for (int c = s + 1; c < 40; c++)
				if (rng.NextDouble() < 0.3)
					candidates.Add((s, c, (float)rng.NextDouble(), rng.Next(0, 500)));
		candidates = candidates.OrderBy(_ => rng.Next()).ToList();
		var verdict = new Dictionary<(int, int), bool>();
		foreach (var m in candidates)
			verdict[(m.sourceIdx, m.clipIdx)] = rng.NextDouble() < 0.3;
		var engine = new ScanEngine();

		var actual = engine.AssignAndVerifyPartialClips(videos, candidates,
			(source, clip, _, _) => (verdict[(videos.IndexOf(source), videos.IndexOf(clip))], 0f));
		var expected = AssignByRounds(candidates, (s, c) => verdict[(s, c)]);

		Assert.NotEmpty(expected);
		Assert.Equal(expected, actual.Select(a => (a.sourceIdx, a.clipIdx, a.sim, a.offsetSec)).ToList());
		// Same grouping: one group id per source, shared by exactly that source's clips.
		Assert.Equal(actual.Select(a => a.sourceIdx).Distinct().Count(), actual.Select(a => a.groupId).Distinct().Count());
		Assert.All(actual.GroupBy(a => a.sourceIdx), g => Assert.Single(g.Select(a => a.groupId).Distinct()));
	}
}
