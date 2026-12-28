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

namespace VDF.Core.Utils {
	/// <summary>Replaces a duplicate with a link to the copy that is kept.</summary>
	internal static class LinkReplacement {
		/// <summary>
		/// Replaces <paramref name="path"/> with a hard link or symbolic link to <paramref name="target"/>.
		/// The link is created under a temporary name in the same folder, checked, and only then renamed
		/// over the file. Links fail for ordinary reasons (another volume, no right to create symbolic
		/// links, a file system without them), and then the file must still be there.
		/// </summary>
		/// <returns>False when both paths already are the same file, so nothing was replaced or freed.</returns>
		/// <exception cref="IOException">The link could not be made. <paramref name="path"/> is untouched.</exception>
		internal static bool ReplaceWithLink(string path, string target, bool hardLink) {
			path = Path.GetFullPath(path);
			target = Path.GetFullPath(target);
			// Also covers a target that is itself a link to path: replacing path would leave two links and no file.
			if (path == target || HardLinkUtils.AreSameFile(path, target))
				return false;

			string temp = Path.Combine(Path.GetDirectoryName(path)!, $".vdf-link-{Guid.NewGuid():N}.tmp");
			try {
				if (hardLink)
					HardLinkUtils.CreateHardLink(temp, target);
				else
					File.CreateSymbolicLink(temp, target);
				// A link can be created and still lead nowhere, for example a hard link to a relative symlink.
				if (LengthThroughLink(temp) != LengthThroughLink(target))
					throw new IOException($"The link to '{target}' does not lead to that file.");
				File.Move(temp, path, overwrite: true);
			}
			catch {
				try { File.Delete(temp); }
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
				throw;
			}
			return true;
		}

		static long LengthThroughLink(string path) {
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
			return stream.Length;
		}
	}
}
