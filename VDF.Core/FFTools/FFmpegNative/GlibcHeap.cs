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

namespace VDF.Core.FFTools.FFmpegNative {
	/// <summary>
	/// Makes glibc give the memory of decoded frames back to the system.
	/// <para>
	/// Large blocks normally get a mapping of their own that disappears when they are freed.
	/// But glibc raises the size it considers large each time such a block is freed, up to
	/// 32 MB, so after a few frames every further one comes from the heaps it keeps per
	/// thread, and those hold on to it. FFmpeg decodes with a thread per core: comparing 4K
	/// videos grew to over 4 GB and kept most of it after the window was closed (#931).
	/// Setting the size, even to a value in its normal range, switches the raising off.
	/// </para>
	/// </summary>
	static partial class GlibcHeap {
		/// <summary>Below any video frame worth the name, above the many small blocks where a mapping each would be slow.</summary>
		internal const int LargeBlockBytes = 1 << 20;
		const int M_MMAP_THRESHOLD = -3;

		// By its versioned name, which only glibc has: other C libraries (musl) don't have the problem.
		[LibraryImport("libc.so.6")]
		private static partial int mallopt(int param, int value);

		/// <summary>False where there is nothing to do: not glibc, or the user has set the size.</summary>
		internal static bool ReturnFreedFrames() {
			if (!OperatingSystem.IsLinux() || IsSetByUser(Environment.GetEnvironmentVariable))
				return false;
			try {
				return mallopt(M_MMAP_THRESHOLD, LargeBlockBytes) == 1;
			}
			catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) {
				return false;
			}
		}

		internal static bool IsSetByUser(Func<string, string?> environment) =>
			!string.IsNullOrEmpty(environment("MALLOC_MMAP_THRESHOLD_")) ||
			environment("GLIBC_TUNABLES")?.Contains("glibc.malloc.mmap_threshold=", StringComparison.Ordinal) == true;
	}
}
