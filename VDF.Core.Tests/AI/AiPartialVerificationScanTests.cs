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
using VDF.Core.AI;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.TestSupport;

namespace VDF.Core.Tests.AI;

/// <summary>
/// #947 at the level of a scan: a recording, a clip cut from it, and another recording of the
/// same room, whose keyframes look just as similar.
/// </summary>
[Collection("DatabaseUtils")] // ScanForPartialDuplicatesVisual reads the shared static database
public sealed class AiPartialVerificationScanTests : IDisposable {
	readonly string folder = Directory.CreateTempSubdirectory("vdf_ai_partial_").FullName;
	readonly List<FileEntry> added = new();
	readonly string? previousModel = AiComponents.TestOverrideModelPath;
	readonly AiPartialVerifierTests.Videos videos = new();
	readonly DenseEmbeddingStore store;
	int reads;

	public AiPartialVerificationScanTests() {
		DenseEmbeddingStore.TestOverrideStorePath = Path.Combine(folder, "DenseEmbeddings.db");
		AiPartialVerifyCache.TestOverridePath = Path.Combine(folder, AiPartialVerifyCache.FileName);
		AiComponents.TestOverrideModelPath = TestModels.TinyEmbedderPath;
		store = DenseEmbeddingStore.Load();
	}

	public void Dispose() {
		lock (DatabaseUtils.Database)
			foreach (var e in added)
				DatabaseUtils.Database.Remove(e);
		DenseEmbeddingStore.TestOverrideStorePath = null;
		AiPartialVerifyCache.TestOverridePath = null;
		AiComponents.TestOverrideModelPath = previousModel;
		try { Directory.Delete(folder, true); } catch { }
	}

	/// <summary>A drawn video whose keyframes are already in the sidecar, so no FFmpeg is needed.</summary>
	FileEntry Add(string name, double seconds, Func<double, byte[]> picture) {
		string path = Path.Combine(folder, name);
		File.WriteAllText(path, name);
		videos.Add(path, seconds, picture);
		var entry = new FileEntry(path) {
			invalid = false,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(seconds), Streams = Array.Empty<MediaInfo.StreamInfo>() },
		};
		const float interval = 5;
		using (var embedder = new OnnxEmbedder(TestModels.TinyEmbedderPath)) {
			var frames = Enumerable.Range(0, (int)(seconds / interval)).Select(i => picture(i * interval)).ToList();
			var info = new FileInfo(path);
			store.Put(entry.Path, new DenseEmbeddingStore.DenseRecord(info.Length, info.LastWriteTimeUtc.Ticks, interval,
				frames.Chunk(OnnxEmbedder.MaxBatch).SelectMany(batch => embedder.EmbedBatchQuantized(batch)).ToArray()));
		}
		lock (DatabaseUtils.Database)
			DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	ScanEngine Scan(bool requireVisualMatch = true, Action<ScanEngine>? prepare = null) {
		store.Save(keepOnly: null);
		reads = 0;
		var engine = new ScanEngine {
			ReadAiPartialFrames = (path, start, count, interval, token) => {
				Interlocked.Increment(ref reads);
				return videos.Read(path, start, count, interval, token);
			},
		};
		engine.Settings.PartialClipRequireVisualMatch = requireVisualMatch;
		prepare?.Invoke(engine);
		engine.ScanForPartialDuplicatesVisual();
		return engine;
	}

	static string[] Clips(ScanEngine engine) =>
		engine.Duplicates.Where(d => d.Flags.HasFlag(DuplicateFlags.PartialClip)).Select(d => Path.GetFileName(d.Path)).Order().ToArray();

	/// <summary>Every episode goes through the same sets at the same times, with other people in them.</summary>
	static byte[] Show(int episode, double time) => AiPartialVerifierTests.Room(1 + (int)(time / 20), episode, time);

	void AddRecordingClipAndOther() {
		Add("source.mp4", 180, t => Show(1, t));
		Add("clip.mp4", 40, t => Show(1, 71.5 + t));
		Add("other.mp4", 30, t => Show(2, 120 + t));
	}

	[Fact]
	public void OnlyTheClipThatShowsTheSameFootage_IsReported() {
		AddRecordingClipAndOther();

		var engine = Scan();

		Assert.Equal(new[] { "clip.mp4" }, Clips(engine));
		var clip = engine.Duplicates.Single(d => d.Flags.HasFlag(DuplicateFlags.PartialClip));
		Assert.Equal(71.5, clip.PartialClipOffset.TotalSeconds, 0.5);
		Assert.True(clip.Flags.HasFlag(DuplicateFlags.AiMatched));
	}

	/// <summary>
	/// #1004: with audio partial clips on, a too-dark video stays in the scan for its audio. This pass
	/// goes by the picture, so it must neither match such a video nor sample its keyframes.
	/// </summary>
	[Fact]
	public void ATooDarkVideo_KeptForItsAudio_IsLeftOut() {
		AddRecordingClipAndOther();
		FileEntry clip = added[1];
		clip.Flags.Set(EntryFlags.TooDark);

		var engine = Scan(prepare: e => {
			e.Settings.IncludeList.Add(folder);
			e.Settings.EnablePartialClipDetection = true;
			clip.invalid = e.InvalidEntry(clip, out _, out _);
		});

		Assert.False(clip.invalid); // or the pass would have skipped it for that reason
		Assert.Empty(engine.Duplicates);
		Assert.Equal(2, engine.LastDenseSamplingCounts.Cached);
	}

	/// <summary>Going on without the saved keyframes would sample every video again and save over them.</summary>
	[Fact]
	public void KeyframesThatDoNotFitInMemory_ArePutOffAndKept() {
		AddRecordingClipAndOther();
		byte[] before = [];
		try {
			var engine = Scan(prepare: _ => {
				before = File.ReadAllBytes(DenseEmbeddingStore.StorePath);
				AiDataFile.TestOverrideAvailableMemory = () => 1000;
			});
			Assert.Empty(engine.Duplicates);
			Assert.Equal(0, reads);
			Assert.Equal(before, File.ReadAllBytes(DenseEmbeddingStore.StorePath));
		}
		finally {
			AiDataFile.TestOverrideAvailableMemory = null;
		}

		Assert.Equal(new[] { "clip.mp4" }, Clips(Scan()));
	}

	/// <summary>#975: a copy that lacks the first seconds, of a recording that has an ordinary copy too.</summary>
	[Fact]
	public void NearlyFullLengthCut_JoinsTheGroupItsSourceIsIn() {
		var source = Add("source.mp4", 180, t => Show(1, t));
		var copy = Add("copy.mp4", 180, t => Show(1, t));
		Add("cut.mp4", 175, t => Show(1, 5 + t));
		var id = Guid.NewGuid();

		var engine = Scan(prepare: e => {
			e.Duplicates.Add(new DuplicateItem(source, 0f, id, DuplicateFlags.None));
			e.Duplicates.Add(new DuplicateItem(copy, 0f, id, DuplicateFlags.None));
		});

		Assert.Equal(new[] { "cut.mp4" }, Clips(engine));
		Assert.Equal(3, engine.Duplicates.Count);
		Assert.All(engine.Duplicates, d => Assert.Equal(id, d.GroupId));
		Assert.Equal(5, engine.Duplicates.Single(d => d.Flags.HasFlag(DuplicateFlags.PartialClip)).PartialClipOffset.TotalSeconds, 0.5);
	}

	/// <summary>Why the check exists: by its keyframes, the other recording fits as well as the clip.</summary>
	[Fact]
	public void TheKeyframesAlone_MatchBoth() {
		AddRecordingClipAndOther();

		Assert.All(added.Skip(1), clip => Assert.True(
			ScanEngine.TryMatchDenseFrames(Record(added[0].Path), Record(clip.Path), 0.89f, out _, out _)));
	}

	/// <summary>"Require visual match" is for audio matches; switching it off must not bring the wrong AI pairs back.</summary>
	[Fact]
	public void TheAudioSetting_DoesNotSwitchTheCheckOff() {
		AddRecordingClipAndOther();

		Assert.Equal(new[] { "clip.mp4" }, Clips(Scan(requireVisualMatch: false)));
	}

	/// <summary>The longest recording is tried first; when it is the wrong one, the clip goes on to the next.</summary>
	[Fact]
	public void AClipWhoseFirstSourceIsWrong_FindsTheRightOne() {
		Add("longer.mp4", 240, t => Show(2, t));
		Add("source.mp4", 180, t => Show(1, t));
		Add("clip.mp4", 40, t => Show(1, 71.5 + t));

		var engine = Scan();

		Assert.Equal(new[] { "clip.mp4" }, Clips(engine));
		Assert.Equal(new[] { "clip.mp4", "source.mp4" }, engine.Duplicates.Select(d => Path.GetFileName(d.Path)).Order());
	}

	[Fact]
	public void TheNextScan_ReadsNoFootageAgain() {
		AddRecordingClipAndOther();
		Assert.Equal(new[] { "clip.mp4" }, Clips(Scan()));
		Assert.NotEqual(0, reads);

		var again = Scan();

		Assert.Equal(0, reads);
		Assert.Equal(new[] { "clip.mp4" }, Clips(again));
		Assert.Equal(71.5, again.Duplicates.Single(d => d.Flags.HasFlag(DuplicateFlags.PartialClip)).PartialClipOffset.TotalSeconds, 0.5);
	}

	/// <summary>The file pair test explains the same decision, for a pair the scan rejects and one it reports.</summary>
	[Fact]
	public void ThePairTest_ReportsBothSteps() {
		AddRecordingClipAndOther();
		var engine = new ScanEngine { ReadAiPartialFrames = videos.Read, SampleAiKeyframes = path => Record(path).Frames };
		(bool Detected, string Report, List<string> Failures) Test(FileEntry clip) {
			var report = new System.Text.StringBuilder();
			var failures = new List<string>();
			bool detected = engine.TestAiPartialPair(report, clip, added[0], failures, new List<string>(),
				f => (f * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%", d => d.ToString("0.0", CultureInfo.InvariantCulture) + "s");
			return (detected, report.ToString(), failures);
		}

		var clip = Test(added[1]);
		Assert.True(clip.Detected, clip.Report);
		Assert.Contains("PASS — the shorter video would be detected as a partial clip of the longer one (offset 71.5s)", clip.Report);
		Assert.Empty(clip.Failures);

		var other = Test(added[2]);
		Assert.False(other.Detected, other.Report);
		Assert.Contains("Keyframes agree on a position near", other.Report);
		Assert.Contains("FAIL — similar scenes, but not the same footage.", other.Report);
		Assert.Single(other.Failures);
	}

	DenseEmbeddingStore.DenseRecord Record(string path) {
		var info = new FileInfo(path);
		Assert.True(store.TryGet(path, info.Length, info.LastWriteTimeUtc.Ticks, out var record));
		return record;
	}

	/// <summary>A file that cannot be read this time (drive gone) must not be remembered as "no clip".</summary>
	[Fact]
	public void FootageThatCannotBeRead_IsTriedAgainNextTime() {
		AddRecordingClipAndOther();
		store.Save(keepOnly: null);
		var offline = new ScanEngine { ReadAiPartialFrames = (_, _, _, _, _) => new List<byte[]>() };
		offline.ScanForPartialDuplicatesVisual();
		Assert.Empty(Clips(offline));

		Assert.Equal(new[] { "clip.mp4" }, Clips(Scan()));
	}

	/// <summary>Comparing the footage can take hours: what is done must be on disk before the last pair is.</summary>
	[Fact]
	public void ComparedPairs_AreSavedWhileTheOthersAreCompared() {
		AddRecordingClipAndOther();
		int saved = 0;

		Scan(prepare: engine => {
			engine.Settings.MaxDegreeOfParallelism = 1;
			var read = engine.ReadAiPartialFrames!;
			engine.ReadAiPartialFrames = (path, start, count, interval, token) => {
				engine.SaveProgress();
				saved = Math.Max(saved, AiPartialVerifyCache.Load(AiPartialVerifyCache.FilePath).Count);
				return read(path, start, count, interval, token);
			};
		});

		Assert.Equal(1, saved); // the first of the two pairs, while the second is read
	}
}
