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

using System.Globalization;
using System.Runtime.InteropServices;
using VDF.Core.Utils;

namespace VDF.Core.AI {
	/// <summary>
	/// What the files with saved AI data have in common when they are loaded. They hold hours of
	/// work, so only a damaged one may be replaced. One that cannot be loaded right now (too little
	/// memory, locked by another program, a share that dropped out) is fine and has to stay: it used
	/// to be treated as damaged too, and the next save wrote an almost empty file over it.
	/// </summary>
	static partial class AiDataFile {
		const int ManagedIoError = unchecked((int)0x80131620); // COR_E_IO: no error code of the system in it

		/// <summary>Test hook: stands in for the memory that is available.</summary>
		internal static Func<long?>? TestOverrideAvailableMemory;

		/// <summary>
		/// Whether <paramref name="e"/> says that the content is wrong, rather than that it could not be
		/// read. An <see cref="IOException"/> of the system carries its error code; the ones thrown for
		/// content (by the stores, and by BinaryReader for an impossible text length) do not.
		/// </summary>
		internal static bool IsDamage(Exception e) =>
			e is InvalidDataException or EndOfStreamException or FormatException or ArgumentException ||
			e is IOException && e.HResult == ManagedIoError;

		/// <summary>
		/// Logs why loading failed and returns whether the file has to be left alone.
		/// </summary>
		internal static bool HasToStay(Exception e, string path) {
			if (IsDamage(e)) {
				Logger.Instance.Warn($"Saved AI data is damaged, rebuilding ({e.Message}): {path}");
				return false;
			}
			Logger.Instance.Warn($"Saved AI data could not be loaded, the file is left as it is ({e.Message}): {path}");
			return true;
		}

		/// <summary>
		/// Throws when loading the file would take more memory than there is. Finding that out by
		/// trying slows the whole computer down first, and other parts of the app run out of memory
		/// along with this one.
		/// </summary>
		/// <param name="memoryPerByte">How much memory the loaded data takes for each byte of the file.</param>
		internal static void EnsureFitsInMemory(string path, double memoryPerByte) {
			double needed = new FileInfo(path).Length * memoryPerByte;
			if (AvailableMemory() is { } available && needed > available)
				throw new InsufficientMemoryException(FormattableString.Invariant(
					$"it needs about {needed / (1 << 30):0.0} GB of memory, {available / (double)(1 << 30):0.0} GB are available"));
		}

		/// <summary>
		/// The memory this process can still get, page file and swap included, or null when unknown.
		/// Never more than its limit, which is the installed memory or that of the container.
		/// </summary>
		internal static long? AvailableMemory() {
			if (TestOverrideAvailableMemory != null)
				return TestOverrideAvailableMemory();
			long? system = null;
			try {
				if (OperatingSystem.IsWindows()) {
					var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
					if (GlobalMemoryStatusEx(ref status))
						system = (long)Math.Min(status.AvailablePageFile, long.MaxValue);
				}
				else if (OperatingSystem.IsLinux())
					system = ParseMemInfo(File.ReadLines("/proc/meminfo"));
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
			long limit = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
			if (limit <= 0)
				return system;
			long left = Math.Max(0, limit - GC.GetTotalMemory(forceFullCollection: false));
			return system is { } free ? Math.Min(free, left) : left;
		}

		/// <summary>MemAvailable plus SwapFree of Linux' /proc/meminfo, in bytes.</summary>
		internal static long? ParseMemInfo(IEnumerable<string> lines) {
			long? available = null;
			long swap = 0;
			foreach (string line in lines) {
				string[] parts = line.Split((char[])[' ', ':', '\t'], StringSplitOptions.RemoveEmptyEntries);
				if (parts.Length < 2 || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long kilobytes))
					continue;
				if (parts[0] == "MemAvailable")
					available = kilobytes * 1024;
				else if (parts[0] == "SwapFree")
					swap = kilobytes * 1024;
			}
			return available + swap;
		}

		/// <summary>MEMORYSTATUSEX</summary>
		[StructLayout(LayoutKind.Sequential)]
		struct MemoryStatus {
			public uint Length;
			public uint MemoryLoad;
			public ulong TotalPhysical;
			public ulong AvailablePhysical;
			public ulong TotalPageFile;
			public ulong AvailablePageFile;
			public ulong TotalVirtual;
			public ulong AvailableVirtual;
			public ulong AvailableExtendedVirtual;
		}

		[LibraryImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);
	}
}
