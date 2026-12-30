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

using VDF.CLI.Actions;
using VDF.Core.ViewModels;

namespace VDF.CLI.Tests.Actions;

/// <summary>
/// --include-non-existing lists files that are already gone. A strategy that kept one of those
/// deleted the last real copy, with nobody looking at the list first.
/// </summary>
public sealed class DeletionStrategyDeletedFilesTests : IDisposable {
	readonly string folder = Directory.CreateTempSubdirectory("vdf-deleted").FullName;
	readonly Guid group = Guid.NewGuid();
	public void Dispose() => Directory.Delete(folder, true);

	DuplicateItem Video(string name, int rank, bool exists, bool best = false) {
		string path = Path.Combine(folder, name);
		if (exists) File.WriteAllText(path, name);
		return new DuplicateItem {
			Path = path, GroupId = group, Similarity = 100f, Duration = TimeSpan.FromMinutes(rank), FrameSizeInt = rank * 1000,
			BitRateKbs = rank * 1000, SizeLong = rank * 1000, IsBestBitRateKbs = best, IsBestFrameSize = best,
		};
	}

	[Theory]
	[InlineData(Strategy.LowestQuality)]
	[InlineData(Strategy.SmallestFile)]
	[InlineData(Strategy.ShortestDuration)]
	[InlineData(Strategy.WorstResolution)]
	[InlineData(Strategy.HundredPercentOnly)]
	public void TheBestFileIsGone_TheBestOfTheOthersIsKept(Strategy strategy) {
		var gone = Video("gone", 9, exists: false, best: true);
		var second = Video("second", 5, exists: true);
		var last = Video("last", 1, exists: true);
		Assert.Equal([gone, last], DeletionStrategy.SelectForDeletion([gone, last, second], strategy));
		Assert.Equal([gone], DeletionStrategy.SelectForDeletion([gone, last], strategy));
	}
}
