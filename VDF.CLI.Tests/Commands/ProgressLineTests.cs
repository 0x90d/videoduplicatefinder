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

using VDF.CLI.Commands;
using VDF.Core;

namespace VDF.CLI.Tests.Commands;

public class ProgressLineTests {
	static ScanProgressSnapshot Snapshot(int current, int max, string stage) =>
		new("film.mp4", current, max, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(65), stage, 0, 0, null);

	/// <summary>The file list has no total while it is built: "1240/0 [0%]" would read as broken (#1002).</summary>
	[Fact]
	public void WithoutATotal_CountsTheFilesFound() =>
		Assert.Equal("[scan] 1240 files  film.mp4  (building file list)", ScanRunner.FormatProgress(Snapshot(1240, 0, "building file list")));

	[Fact]
	public void WithATotal_ShowsPercentAndTimeLeft() =>
		Assert.Equal("[ 25%] 5/20  ETA 1m05s  film.mp4", ScanRunner.FormatProgress(Snapshot(5, 20, "")));
}
