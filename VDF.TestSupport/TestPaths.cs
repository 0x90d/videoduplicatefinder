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


namespace VDF.TestSupport;

/// <summary>Paths of files that need not exist, spelled the way the OS running the tests spells them.</summary>
public static class TestPaths {
	/// <summary>
	/// <c>D:\Videos\a.mp4</c> unchanged on Windows, <c>/D/Videos/a.mp4</c> elsewhere: there a
	/// Windows path is not rooted and its backslashes separate nothing, so all of it is one file name.
	/// </summary>
	public static string Local(string windowsPath) =>
		OperatingSystem.IsWindows() ? windowsPath : "/" + windowsPath.Replace(":", "").Replace('\\', '/');
}
