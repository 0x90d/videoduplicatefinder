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
using VDF.Core.FFTools.FFmpegNative;

namespace VDF.Core.Tests.FFTools;

public class GlibcHeapTests {

	[SkippableFact]
	public void FrameSizedBlocks_KeepAMappingOfTheirOwn_AfterLargeOnesWereFreed() {
		Skip.IfNot(HasGlibc(), "needs glibc 2.33 or newer");
		Skip.If(GlibcHeap.IsSetByUser(Environment.GetEnvironmentVariable), "the size is set from outside");
		Assert.True(GlibcHeap.ReturnFreedFrames());

		// What decoding does all the time, and what makes glibc raise the size.
		for (int i = 0; i < 4; i++)
			Marshal.FreeHGlobal(Marshal.AllocHGlobal(24 << 20));

		const int count = 100;
		var blocks = new nint[count];
		nuint before = Mappings();
		for (int i = 0; i < count; i++)
			blocks[i] = Marshal.AllocHGlobal(3 << 20); // a 1080p frame
		nuint during = Mappings();
		foreach (nint block in blocks)
			Marshal.FreeHGlobal(block);

		// Not exactly 100: the other tests of this process allocate as well.
		Assert.True((long)during - (long)before > count / 2, $"{(long)during - (long)before} of {count} blocks have a mapping of their own");
	}

	[Theory]
	[InlineData(null, null, false)]
	[InlineData("", "", false)]
	[InlineData("4194304", null, true)]
	[InlineData(null, "glibc.malloc.arena_max=2:glibc.malloc.mmap_threshold=4194304", true)]
	[InlineData(null, "glibc.malloc.arena_max=2", false)]
	public void ASizeSetByTheUser_IsLeftAlone(string? variable, string? tunables, bool expected) =>
		Assert.Equal(expected, GlibcHeap.IsSetByUser(name => name switch {
			"MALLOC_MMAP_THRESHOLD_" => variable,
			"GLIBC_TUNABLES" => tunables,
			_ => null,
		}));

	[Fact]
	public void OnOtherSystems_NothingHappens() {
		if (OperatingSystem.IsLinux()) return;
		Assert.False(GlibcHeap.ReturnFreedFrames());
	}

	static bool HasGlibc() {
		if (!OperatingSystem.IsLinux()) return false;
		try { Mappings(); return true; }
		catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
	}

	static nuint Mappings() => mallinfo2().Hblks;

	[StructLayout(LayoutKind.Sequential)]
	struct MallInfo2 {
		public nuint Arena, Ordblks, Smblks, Hblks, Hblkhd, Usmblks, Fsmblks, Uordblks, Fordblks, Keepcost;
	}

	[DllImport("libc.so.6")]
	static extern MallInfo2 mallinfo2();
}
