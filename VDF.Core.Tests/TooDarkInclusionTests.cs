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
