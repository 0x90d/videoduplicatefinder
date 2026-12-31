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
using System.Diagnostics;
using System.Globalization;
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// #935 with real files: excerpts cut between two one-second fingerprint blocks are found, in both
/// FFmpeg modes and after re-encoding, and unrelated audio still is not.
/// </summary>
[Collection("Ffmpeg")]
public sealed class PartialClipNearMissScanTests : IDisposable {
	const int SampleRate = 44100;
	const int SourceSeconds = 64;
	const double CutAt = 10.5;
	const int ClipSeconds = 24;

	readonly FfmpegFixture _fixture;
	readonly FfmpegStaticStateGuard _stateGuard = new();
	readonly List<FileEntry> added = new();
	readonly string dir = Path.Combine(Path.GetTempPath(), $"vdf_nearmiss_{Guid.NewGuid():N}");

	public PartialClipNearMissScanTests(FfmpegFixture fixture) {
		_fixture = fixture;
		Directory.CreateDirectory(dir);
		// The pass saves its caches in the database folder; keep them out of the real one.
		DatabaseUtils.CustomDatabaseFolder = dir;
		DatabaseUtils.InvalidateDatabaseFolder();
	}

	public void Dispose() {
		foreach (var e in added)
			DatabaseUtils.Database.Remove(e);
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		_stateGuard.Dispose();
		try { Directory.Delete(dir, true); } catch { }
	}

	/// <summary>Two voices of random notes, 0.2 to 0.6 seconds each, so every stretch sounds different.</summary>
	static short[] Melody(int seed) {
		var random = new Random(seed);
		var samples = new double[SourceSeconds * SampleRate];
		for (int voice = 0; voice < 2; voice++) {
			for (int pos = 0; pos < samples.Length;) {
				int length = (int)((0.2 + random.NextDouble() * 0.4) * SampleRate);
				double frequency = 220 * Math.Pow(2, random.Next(0, 30) / 12.0);
				for (int i = 0; i < length && pos + i < samples.Length; i++)
					samples[pos + i] += 0.3 * Math.Sin(2 * Math.PI * frequency * i / SampleRate) * Math.Min(1, (length - i) / 2000.0);
				pos += length;
			}
		}
		return Array.ConvertAll(samples, s => (short)(s * short.MaxValue));
	}

	string WriteWav(string name, ReadOnlySpan<short> samples) {
		string path = Path.Combine(dir, name);
		using var w = new BinaryWriter(File.Create(path));
		int bytes = samples.Length * 2;
		w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
		w.Write(SampleRate); w.Write(SampleRate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(bytes);
		foreach (short s in samples)
			w.Write(s);
		return path;
	}

	string RunFfmpeg(string output, params string[] args) {
		string path = Path.Combine(dir, output);
		var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
		foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args).Append(path))
			psi.ArgumentList.Add(a);
		using var p = Process.Start(psi)!;
		string err = p.StandardError.ReadToEnd();
		p.WaitForExit();
		Assert.True(p.ExitCode == 0, $"ffmpeg failed: {err}");
		return path;
	}

	/// <summary>A video of moving pictures starting at <paramref name="from"/>, with the given stretch of the melody.</summary>
	string MakeVideo(string name, short[] melody, double from, int seconds, params string[] audioCodec) {
		string wav = WriteWav(name + ".wav", melody.AsSpan((int)(from * SampleRate), seconds * SampleRate));
		return RunFfmpeg(name, [
			"-f", "lavfi", "-i", $"testsrc2=size=160x120:rate=20:duration={SourceSeconds}", "-i", wav,
			"-filter_complex", string.Create(CultureInfo.InvariantCulture, $"[0:v]trim=start={from}:duration={seconds},setpts=PTS-STARTPTS[v]"),
			"-map", "[v]", "-map", "1:a", "-c:v", "libx264", "-preset", "ultrafast", .. audioCodec]);
	}

	FileEntry Add(string path) {
		var entry = new FileEntry(new FileInfo(path)) { invalid = false, mediaInfo = FFProbeEngine.GetMediaInfo(path, false) };
		ScanEngine.ExtractAudioFingerprint(entry);
		Assert.True(entry.AudioFingerprint!.Length > 10);
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	void UseMode(bool native) {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason ?? "FFmpeg CLI not available");
		Skip.If(native && !_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		FfmpegEngine.UseNativeBinding = native;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.CustomFFArguments = string.Empty;
	}

	static ScanEngine NewEngine(bool native) {
		var engine = new ScanEngine();
		engine.Settings.EnablePartialClipDetection = true;
		engine.Settings.PartialClipRequireVisualMatch = true;
		engine.Settings.UseNativeFfmpegBinding = native;
		return engine;
	}

	[SkippableTheory]
	[InlineData(false, "pcm_s16le", "clip.mkv")]
	[InlineData(true, "pcm_s16le", "clip.mkv")]
	[InlineData(false, "aac", "clip.mp4")]
	[InlineData(true, "aac", "clip.mp4")]
	public void ExcerptCutBetweenTwoBlocks_IsFoundByTheScan_WithVisualConfirmation(bool native, string codec, string clipName) {
		UseMode(native);
		short[] melody = Melody(935);
		var source = Add(MakeVideo("source.mkv", melody, 0, SourceSeconds, "-c:a", "pcm_s16le"));
		var clip = Add(MakeVideo(clipName, melody, CutAt, ClipSeconds, "-c:a", codec, "-b:a", "64k"));
		float coarse = ScanEngine.SlidingWindowCompare(clip.AudioFingerprint!, source.AudioFingerprint!).similarity;
		Assert.InRange(coarse, ScanEngine.PartialClipNearMissSimilarity, 0.7999f); // the case #935 is about

		var engine = NewEngine(native);
		engine.ScanForPartialDuplicates();

		DuplicateItem found = Assert.Single(engine.Duplicates, d => d.Path == clip.Path);
		Assert.True(found.Similarity > 85, $"similarity {found.Similarity}");
		Assert.InRange(found.PartialClipOffset.TotalSeconds, CutAt - 0.15, CutAt + 0.15);

		// The same scan again answers the re-check and the visual confirmation from the caches.
		var rescan = NewEngine(native);
		rescan.extractShiftedFingerprints = (_, _) => throw new InvalidOperationException("audio read again");
		rescan.DecodeGrayFrames = (string _, IReadOnlyList<double> _, bool _, out FfmpegEngine.GrayFrameSource _, Func<int, byte[], bool>? _) => throw new InvalidOperationException("frames decoded again");
		rescan.ScanForPartialDuplicates();
		Assert.Equal(found.PartialClipOffset, Assert.Single(rescan.Duplicates, d => d.Path == clip.Path).PartialClipOffset);
	}

	[SkippableFact]
	public void UnrelatedAudio_IsNotFound() {
		UseMode(native: false);
		Add(MakeVideo("source.mkv", Melody(935), 0, SourceSeconds, "-c:a", "pcm_s16le"));
		Add(MakeVideo("other.mkv", Melody(1), CutAt, ClipSeconds, "-c:a", "pcm_s16le"));

		var engine = NewEngine(native: false);
		engine.Settings.PartialClipRequireVisualMatch = false; // the pictures are the same; the audio has to decide
		engine.ScanForPartialDuplicates();

		Assert.Empty(engine.Duplicates);
	}

	[SkippableFact]
	public async Task PairTest_PassesForAnExcerptTheScanFinds() {
		UseMode(native: false);
		short[] melody = Melody(935);
		string source = MakeVideo("source.mkv", melody, 0, SourceSeconds, "-c:a", "pcm_s16le");
		string clip = MakeVideo("clip.mkv", melody, CutAt, ClipSeconds, "-c:a", "pcm_s16le");

		string report = await NewEngine(native: false).TestFilePairAsync(source, clip);

		Assert.Contains("Best audio match at a sub-second offset: ", report);
		Assert.Contains("PASS — the shorter video would be detected as a partial clip of the longer one (offset 10.", report);
	}

	/// <summary>
	/// #975, a whole scan: once a film had an ordinary copy, a mirrored copy and one that lacks the
	/// first seconds were not reported any more, and the latter was too long for a partial clip.
	/// </summary>
	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task EveryKindOfCopy_EndsUpInOneGroup(bool native) {
		UseMode(native);
		string films = Directory.CreateDirectory(Path.Combine(dir, "films")).FullName;
		short[] melody = Melody(935);
		string original = MakeVideo("original.mkv", melody, 0, SourceSeconds, "-c:a", "pcm_s16le");
		File.Move(original, Path.Combine(films, "original.mkv"));
		original = Path.Combine(films, "original.mkv");
		string Copy(string name, params string[] args) => RunFfmpeg(Path.Combine("films", name), ["-i", original, .. args, "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac"]);
		string copy = Copy("copy.mp4");
		string mirrored = Copy("mirrored.mp4", "-vf", "hflip");
		string cut = Copy("cut.mp4", "-ss", "3");

		var engine = NewEngine(native);
		engine.Settings.CustomDatabaseFolder = dir;
		engine.Settings.IncludeList.Add(films);
		engine.Settings.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		engine.Settings.Percent = 98;
		engine.Settings.CompareHorizontallyFlipped = true;
		var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => finished.TrySetResult(true);
		engine.ScanAborted += (_, _) => finished.TrySetResult(false);
		try {
			engine.StartSearch(searchAndCompare: true);
			Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(60)), "The scan aborted.");
		}
		finally {
			DatabaseUtils.Database.Clear();
		}

		Assert.Equal(new[] { copy, cut, mirrored, original }, engine.Duplicates.Select(d => d.Path).Order(StringComparer.Ordinal));
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		DuplicateItem clip = engine.Duplicates.Single(d => d.Path == cut);
		Assert.True(clip.Flags.HasFlag(DuplicateFlags.PartialClip));
		Assert.InRange(clip.PartialClipOffset.TotalSeconds, 2.8, 3.2);

		// "Test two files" explains the same results: found, and not found where the folder rule forbids it.
		Assert.Contains("PASS — the shorter video would be detected as a partial clip", await engine.TestFilePairAsync(original, cut));
		engine.Settings.FolderMatchMode = FolderMatchMode.DifferentFolderOnly;
		Assert.DoesNotContain("Partial clip detection (audio", await engine.TestFilePairAsync(original, copy));
	}

	/// <summary>A black video with the given stretch of the melody, in the folder <see cref="ScanFilms"/> scans.</summary>
	string MakeDarkVideo(string name, short[] melody, int from, int seconds, string folder = "films") {
		Directory.CreateDirectory(Path.Combine(dir, folder));
		string wav = WriteWav(name + ".wav", melody.AsSpan(from * SampleRate, seconds * SampleRate));
		return RunFfmpeg(Path.Combine(folder, name), ["-f", "lavfi", "-i", $"color=black:size=160x120:rate=20:duration={seconds}",
			"-i", wav, "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "pcm_s16le"]);
	}

	async Task<ScanEngine> ScanFilms(bool partialClips, string folder = "films") {
		var engine = NewEngine(native: false);
		engine.Settings.EnablePartialClipDetection = partialClips;
		engine.Settings.IncludeNonExistingFiles = true;
		engine.Settings.CustomDatabaseFolder = dir;
		engine.Settings.IncludeList.Add(Path.Combine(dir, folder));
		engine.Settings.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => finished.TrySetResult(true);
		engine.ScanAborted += (_, _) => finished.TrySetResult(false);
		engine.StartSearch(searchAndCompare: true);
		Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(60)), "The scan aborted.");
		return engine;
	}

	/// <summary>
	/// Too dark to compare pictures says nothing about the audio: a dark clip is found in its source,
	/// also when an earlier scan marked both, and black pictures alone still match nothing.
	/// </summary>
	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task TooDarkVideos_AreMatchedByTheirAudioOnly(bool markedByAnEarlierScan) {
		UseMode(native: false);
		string source = MakeDarkVideo("source.mkv", Melody(935), 0, SourceSeconds);
		string clip = MakeDarkVideo("clip.mkv", Melody(935), 10, ClipSeconds);
		MakeDarkVideo("other.mkv", Melody(1), 0, SourceSeconds);
		try {
			if (markedByAnEarlierScan) {
				Assert.Empty((await ScanFilms(partialClips: false)).Duplicates);
				Assert.All(DatabaseUtils.Database, e => Assert.True(e.Flags.Has(EntryFlags.TooDark) && e.AudioFingerprint == null));
			}
			Assert.Equal(new[] { clip, source }, (await ScanFilms(partialClips: true)).Duplicates.Select(d => d.Path).Order(StringComparer.Ordinal));
			Assert.All(DatabaseUtils.Database, e => Assert.True(e.Flags.Has(EntryFlags.TooDark)));
		}
		finally {
			DatabaseUtils.Database.Clear();
		}
	}

	/// <summary>A drive that is away during a scan must not leave its files marked as failed.</summary>
	[SkippableFact]
	public async Task TooDarkVideo_WhoseFileIsAway_IsNotMarkedAsAnAudioFailure() {
		UseMode(native: false);
		string video = MakeDarkVideo("source.mkv", Melody(935), 0, ClipSeconds);
		try {
			await ScanFilms(partialClips: false);
			File.Delete(video);
			await ScanFilms(partialClips: true);

			FileEntry entry = Assert.Single(DatabaseUtils.Database);
			Assert.False(entry.Flags.Has(EntryFlags.AudioFingerprintError));
			Assert.Null(entry.AudioFingerprint);
		}
		finally {
			DatabaseUtils.Database.Clear();
		}
	}

	/// <summary>
	/// Two whole scans: the one that fingerprints the clip keeps what the near-miss check needs, so a
	/// source added later is compared without reading the clip again. Not stored when the pass is off.
	/// </summary>
	[SkippableTheory]
	[InlineData(false, true)]
	[InlineData(true, true)]
	[InlineData(false, false)]
	[InlineData(true, false)]
	public async Task SourceAddedLater_IsFoundWithoutReadingTheClipAgain(bool native, bool sampledBefore) {
		UseMode(native);
		string films = Directory.CreateDirectory(Path.Combine(dir, "films")).FullName;
		short[] melody = Melody(935);
		string clip = Path.Combine(films, "clip.mkv"), source = Path.Combine(films, "source.mkv");
		File.Move(MakeVideo("clip.mkv", melody, CutAt, ClipSeconds, "-c:a", "pcm_s16le"), clip);

		async Task<ScanEngine> Scan(bool partialClips) {
			var engine = NewEngine(native);
			engine.Settings.EnablePartialClipDetection = partialClips;
			engine.Settings.CustomDatabaseFolder = dir;
			engine.Settings.IncludeList.Add(films);
			engine.Settings.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
			engine.extractFrameFingerprints = (_, _) => throw new InvalidOperationException("audio read again");
			var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			engine.ScanDone += (_, _) => finished.TrySetResult(true);
			engine.ScanAborted += (_, _) => finished.TrySetResult(false);
			engine.StartSearch(searchAndCompare: true);
			Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(60)), "The scan aborted.");
			return engine;
		}
		try {
			if (sampledBefore) {
				await Scan(partialClips: false);
				Assert.False(File.Exists(AudioFrameStore.FilePath));
			}
			await Scan(partialClips: true);
			File.Move(MakeVideo("source.mkv", melody, 0, SourceSeconds, "-c:a", "pcm_s16le"), source);
			var engine = await Scan(partialClips: true);

			DuplicateItem found = Assert.Single(engine.Duplicates, d => d.Path == clip);
			Assert.InRange(found.PartialClipOffset.TotalSeconds, CutAt - 0.15, CutAt + 0.15);
		}
		finally {
			DatabaseUtils.Database.Clear();
		}
	}

	/// <summary>The file is shared by all folders in the database, also those that are not scanned this time.</summary>
	[SkippableFact]
	public async Task ScanOfAnotherFolder_KeepsTheStoredAudio() {
		UseMode(native: false);
		MakeDarkVideo("film.mkv", Melody(935), 0, ClipSeconds);
		MakeDarkVideo("series.mkv", Melody(1), 0, ClipSeconds, "series");
		try {
			await ScanFilms(partialClips: true);
			await ScanFilms(partialClips: true, "series");

			using var store = AudioFrameStore.Open(AudioFrameStore.FilePath)!;
			Assert.Equal(2, DatabaseUtils.Database.Count);
			Assert.All(DatabaseUtils.Database, e => Assert.True(store.Contains(e.AudioFingerprint!), Path.GetFileName(e.Path)));
		}
		finally {
			DatabaseUtils.Database.Clear();
		}
	}

	/// <summary>A stopped scan that is still finishing has the file open when the next one starts.</summary>
	[SkippableFact]
	public async Task ScanStartedWhileAStoppedOneIsFinishing_StoresTheAudio() {
		UseMode(native: false);
		MakeDarkVideo("film.mkv", Melody(935), 0, ClipSeconds);
		try {
			using (AudioFrameStore.Open(Path.Combine(dir, AudioFrameStore.FileName)))
				await ScanFilms(partialClips: true);

			using var store = AudioFrameStore.Open(AudioFrameStore.FilePath)!;
			Assert.True(store.Contains(Assert.Single(DatabaseUtils.Database).AudioFingerprint!));
		}
		finally {
			DatabaseUtils.Database.Clear();
		}
	}

	/// <summary>Leaving out the first frames of the one read gives what cutting the file there would.</summary>
	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void ShiftedFingerprints_EqualThoseOfAFileCutAtThatPoint(bool native) {
		UseMode(native);
		string whole = WriteWav("whole.wav", Melody(935).AsSpan(0, 20 * SampleRate));
		uint[][] shifted = ChromaprintEngine.ShiftedFingerprints(ChromaprintEngine.ExtractFrameFingerprints(whole, false)!);
		Assert.Equal(ChromaprintEngine.SubSecondSteps - 1, shifted.Length);

		for (int k = 1; k < ChromaprintEngine.SubSecondSteps; k++) {
			string cut = WriteWav($"cut{k}.wav", Melody(935).AsSpan(k * SampleRate / ChromaprintEngine.SubSecondSteps, 20 * SampleRate - k * SampleRate / ChromaprintEngine.SubSecondSteps));
			uint[] expected = ChromaprintEngine.ExtractFingerprint(cut, false)![..^1];
			var (similarity, _) = ScanEngine.SlidingWindowCompare(shifted[k - 1], expected);
			Assert.Equal(expected.Length, shifted[k - 1].Length);
			Assert.True(similarity > 0.98f, $"shift {k}/8: {similarity}"); // resampling differs at the cut
		}
	}
}
