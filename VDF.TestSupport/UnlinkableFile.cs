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

using System.Runtime.InteropServices;

namespace VDF.TestSupport;

/// <summary>A real file that no hard link can be made to from a given folder.</summary>
public static class UnlinkableFile {
	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	[return: MarshalAs(UnmanagedType.Bool)]
	static extern bool CreateHardLinkW(string linkPath, string existingPath, IntPtr securityAttributes);

	/// <summary>
	/// Windows: a file that has used up the links NTFS allows (1024). Linux: a file on another
	/// file system. Null where neither can be had, and the test has nothing to check.
	/// </summary>
	public static (string Path, IDisposable Cleanup)? Create(string scratch, string content) {
		if (OperatingSystem.IsWindows()) {
			string links = Directory.CreateDirectory(Path.Combine(scratch, "links")).FullName;
			string file = Path.Combine(links, "keep.mp4");
			File.WriteAllText(file, content);
			for (int i = 0; i < 2000; i++)
				if (!CreateHardLinkW(Path.Combine(links, $"{i}.lnk"), file, IntPtr.Zero))
					return (file, new Folder(links));
			return null;
		}
		if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm")) return null;
		string other = Directory.CreateDirectory($"/dev/shm/vdf-{Guid.NewGuid():N}").FullName;
		string path = Path.Combine(other, "keep.mp4");
		File.WriteAllText(path, content);
		return (path, new Folder(other));
	}

	sealed class Folder(string path) : IDisposable {
		public void Dispose() => Directory.Delete(path, true);
	}
}
