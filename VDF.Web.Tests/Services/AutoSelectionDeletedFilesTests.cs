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
/// Results can list files that were already deleted. A rule that keeps one of those and selects the
/// rest would delete the last real copy.
/// </summary>
public sealed class AutoSelectionDeletedFilesTests : IDisposable {
	readonly string folder = Directory.CreateTempSubdirectory("vdf-deleted").FullName;
	readonly Guid group = Guid.NewGuid();
	public void Dispose() => Directory.Delete(folder, true);

	/// <summary>The middle one of three is what every rule should fall back to when the winner is gone.</summary>
	DuplicateItem Video(string name, int rank, bool exists) {
		string path = Path.Combine(folder, name);
		if (exists) File.WriteAllText(path, name);
		return new DuplicateItem {
			Path = path, GroupId = group, Similarity = 100f, Duration = TimeSpan.FromHours(1), FrameSize = "1920x1080", FrameSizeInt = 3000,
			BitRateKbs = rank * 1000, Fps = 25, SizeLong = rank * 1000, DateCreated = new DateTime(2026, 1, rank), Format = "h264",
		};
	}

	[Theory]
	[InlineData(AutoSelectMode.LowestQuality, true)]
	[InlineData(AutoSelectMode.SmallestFile, true)]
	[InlineData(AutoSelectMode.Oldest, true)]
	[InlineData(AutoSelectMode.Newest, false)]
	[InlineData(AutoSelectMode.LargestFile, false)]
	[InlineData(AutoSelectMode.HundredPercentEqual, true)]
	public void TheBestFileIsGone_TheBestOfTheOthersIsKept(AutoSelectMode mode, bool highestWins) {
		var gone = Video("gone", highestWins ? 9 : 1, exists: false);
		var second = Video("second", 5, exists: true);
		var last = Video("last", highestWins ? 1 : 9, exists: true);

		var selected = new HashSet<DuplicateItem>();
		AutoSelection.Apply([gone, second, last], mode, AutoSelection.PickBest, selected);
		Assert.Equal([gone, last], selected);

		// One real copy left: it is never selected.
		selected = [second];
		AutoSelection.Apply([gone, second], mode, AutoSelection.PickBest, selected);
		Assert.Equal([gone], selected);
	}

	[Fact]
	public void TheBestMark_NamesAFileThatExists_IfThereIsOne() {
		var gone = Video("gone", 9, exists: false);
		var copy = Video("copy", 1, exists: true);
		Assert.Same(copy, AutoSelection.PickBest([gone, copy]));
		Assert.Same(gone, AutoSelection.PickBest([Video("gone too", 1, exists: false), gone]));
	}
}
