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

using VDF.Core.ViewModels;
using VDF.Web.Services;

namespace VDF.Web.Tests.Services;

/// <summary>
/// #839 on the web page: "Keep best", the "Best" mark and "Lowest quality" had a list of criteria of
/// their own, which never got the tolerances and the real audio bitrate the desktop app uses.
/// </summary>
public class AutoSelectionQualityTests {
	static readonly Guid Group = Guid.NewGuid();

	static DuplicateItem Video(string name, double seconds = 3600, int width = 1920, int height = 1080, decimal bitrate = 5000,
			float fps = 25, decimal audioBitrate = 128, int sampleRate = 48000, long size = 1000) => new() {
				Path = name, GroupId = Group, Duration = TimeSpan.FromSeconds(seconds), FrameSize = $"{width}x{height}",
				FrameSizeInt = width + height, BitRateKbs = bitrate, Fps = fps, AudioBitRateKbs = audioBitrate,
				AudioSampleRate = sampleRate, SizeLong = size, Format = "h264",
			};

	static void AssertKeeps(DuplicateItem expected, DuplicateItem other) {
		foreach (var items in new List<DuplicateItem>[] { [expected, other], [other, expected] }) {
			Assert.Same(expected, AutoSelection.PickBest(items));
			var selected = new HashSet<DuplicateItem>();
			AutoSelection.Apply(items, AutoSelectMode.LowestQuality, AutoSelection.PickBest, selected);
			Assert.Equal([other], selected);
		}
	}

	[Fact]
	public void AFractionOfASecondMore_DoesNotBeatTheResolution() =>
		AssertKeeps(Video("4k", 3600.0, 3840, 2160, 20000, size: 9000), Video("480p, longer", 3600.2, 854, 480, 900));

	[Fact]
	public void AudioIsJudgedByItsBitrate_NotByTheSampleRate() =>
		AssertKeeps(Video("320 kbps", audioBitrate: 320, sampleRate: 44100, size: 2000), Video("64 kbps", audioBitrate: 64));

	[Fact]
	public void ATinyBitrateLead_DoesNotBeatTwiceTheFrameRate() =>
		AssertKeeps(Video("50 fps", bitrate: 5000, fps: 50, size: 2000), Video("25 fps", bitrate: 5010, fps: 25));

	[Fact]
	public void ATrimmedCopy_StillLosesToTheFullVideo() =>
		AssertKeeps(Video("full", 3600, 1280, 720, 1500), Video("trimmed", 1800, bitrate: 9000));

	[Fact]
	public void OtherwiseEqualFiles_TheSmallerOneIsKept() =>
		AssertKeeps(Video("small", size: 900), Video("large", size: 1000));
}
