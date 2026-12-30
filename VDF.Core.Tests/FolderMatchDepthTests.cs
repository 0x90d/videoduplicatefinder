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

using System.Text.Json;
using VDF.Core.Utils;

namespace VDF.Core.Tests;

/// <summary>
/// "Same folder" compared folder names only: a photo in D:\Photos\2020 and its copy in
/// E:\Backup\2020 counted as being in one folder.
/// </summary>
public class FolderMatchDepthTests {
	static readonly string Root = Path.GetPathRoot(Path.GetTempPath())!;

	static bool Same(string a, string b, int depth) =>
		ScanEngine.SameFolderAtDepth(Path.Combine(Root, Path.Combine(a.Split('/'))), Path.Combine(Root, Path.Combine(b.Split('/'))), depth);

	[Theory]
	[InlineData("Photos/2020", "Photos/2020", 1, true)]
	[InlineData("Photos/2020", "Backup/2020", 1, false)] // same name, another place
	[InlineData("Photos/2020", "Photos/2021", 1, false)]
	[InlineData("Photos/2020", "Photos/2021", 2, true)] // one level up both are in Photos
	[InlineData("Photos/2020", "Backup/2020", 2, false)]
	[InlineData("A/Photos/2020", "B/Photos/2020", 2, false)]
	[InlineData("A/Photos/2020", "A/Music/2020", 3, true)]
	[InlineData("Photos/2020", "Photos/2020/Trip", 1, false)]
	[InlineData("Photos", "Photos2", 1, false)]
	[InlineData("Photos/2020", "Music", 20, true)] // stops at the root both share
	public void Depth_ClimbsFromTheFileToTheRoot(string a, string b, int depth, bool expected) {
		Assert.Equal(expected, Same(a, b, depth));
		Assert.Equal(expected, Same(b, a, depth));
	}

	[Fact]
	public void TrailingSeparator_DoesNotMatter() =>
		Assert.True(ScanEngine.SameFolderAtDepth(Path.Combine(Root, "a"), Path.Combine(Root, "a") + Path.DirectorySeparatorChar, 1));

	[SkippableFact]
	public void DifferentDrives_AreNeverTheSameFolder() {
		Skip.IfNot(OperatingSystem.IsWindows());
		for (int depth = 1; depth <= 20; depth++)
			Assert.False(ScanEngine.SameFolderAtDepth(@"D:\Photos\2020", @"E:\Photos\2020", depth));
	}

	[Fact]
	public void CaseMatters_OnlyWhereTheFileSystemSaysSo() =>
		Assert.Equal(CoreUtils.IsWindows, Same("Photos", "photos", 1));

	[Fact]
	public void DepthSavedUnderTheOldMeaning_IsNotTakenOver() {
		var old = JsonSerializer.Deserialize("""{"FolderMatchMode":2,"SameFolderDepth":3}""", CoreJsonContext.Default.Settings)!;
		Assert.Equal(FolderMatchMode.DifferentFolderOnly, old.FolderMatchMode);
		Assert.Equal(1, old.SameFolderDepth);

		old.SameFolderDepth = 2;
		string json = JsonSerializer.Serialize(old, CoreJsonContext.Default.Settings);
		Assert.Equal(2, JsonSerializer.Deserialize(json, CoreJsonContext.Default.Settings)!.SameFolderDepth);
	}
}
