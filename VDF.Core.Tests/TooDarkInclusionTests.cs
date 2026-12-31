namespace VDF.Core.Tests;

/// <summary>
/// A video whose sampled frames are all too dark has no picture to compare, but its audio can still
/// be matched: the mark only keeps it out of the scan when no audio is compared.
/// </summary>
public class TooDarkInclusionTests {
	static FileEntry DarkFile(string name) {
		var entry = new FileEntry {
			_Path = Path.Combine(Path.GetTempPath(), name),
			Folder = Path.GetTempPath(),
			FileSize = 1000,
			mediaInfo = new(),
			grayBytes = new() { [1] = null },
		};
		entry.Flags.Set(EntryFlags.TooDark);
		return entry;
	}

	static ScanEngine MakeEngine(FileEntry entry, bool partialClips) {
		var engine = new ScanEngine();
		engine.Settings.IncludeList.Add(entry.Folder);
		engine.Settings.EnablePartialClipDetection = partialClips;
		engine.filesFoundThisScan = new HashSet<string> { entry.Path };
		return engine;
	}

	[Theory]
	[InlineData("dark.mp4", true, false)]
	[InlineData("dark.mp4", false, true)]
	[InlineData("dark.jpg", true, true)]
	public void TooDark_ExcludesOnlyWhatHasNoAudioToCompare(string name, bool partialClips, bool expectExcluded) {
		FileEntry entry = DarkFile(name);
		entry.IsImage = name.EndsWith(".jpg");

		Assert.Equal(expectExcluded, MakeEngine(entry, partialClips).InvalidEntry(entry, out _, out string? reason));
		Assert.Equal(expectExcluded ? "file is marked as too dark" : null, reason);
	}

	[Fact]
	public void TimeEstimate_CountsADarkVideoUntilItsAudioIsRead() {
		FileEntry entry = DarkFile("dark.mp4");

		Assert.True(MakeEngine(entry, partialClips: true).NeedsAnalysis(entry));
		Assert.False(MakeEngine(entry, partialClips: false).NeedsAnalysis(entry));
		entry.AudioFingerprint = new uint[] { 1, 2, 3 };
		Assert.False(MakeEngine(entry, partialClips: true).NeedsAnalysis(entry));
	}
}
