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

using VDF.Core.Utils;

namespace VDF.Core.Tests;

/// <summary>#999: inside a Mac app, the program's own folder is what an upgrade replaces.</summary>
public class MacAppFolderTests {
	[Theory]
	[InlineData("/Applications/Video Duplicate Finder.app/Contents/MacOS/", "/Applications/Video Duplicate Finder.app")]
	[InlineData("/Applications/Video Duplicate Finder.app/Contents/MacOS", "/Applications/Video Duplicate Finder.app")]
	[InlineData("/Users/me/Downloads/VDF 2.APP/Contents/MacOS/", "/Users/me/Downloads/VDF 2.APP")]
	[InlineData("/Users/me/vdf/", null)] // the CLI, the Web UI, or a build from source
	[InlineData("/Users/me/Old.app/vdf/", null)]
	[InlineData("/Users/me/vdf/Contents/MacOS/", null)]
	[InlineData("/", null)]
	public void MacAppOf_IsTheAppTheProgramRunsIn(string programFolder, string? expected) {
		if (OperatingSystem.IsWindows()) return; // paths of another system
		Assert.Equal(expected, CoreUtils.MacAppOf(programFolder));
	}

	[Theory]
	[InlineData(true, false, false, false, true)] // unzipped anywhere else: as ever
	[InlineData(false, false, false, false, false)]
	[InlineData(true, true, false, false, false)] // container
	[InlineData(true, false, true, false, false)] // Mac app
	[InlineData(true, false, true, true, true)] // ... whose data could not be copied out
	[InlineData(false, false, true, true, false)]
	public void DataStaysNextToTheProgram(bool writable, bool container, bool macApp, bool keepInApp, bool expected) =>
		Assert.Equal(expected, CoreUtils.IsPortable(writable, container, macApp, keepInApp));
}
