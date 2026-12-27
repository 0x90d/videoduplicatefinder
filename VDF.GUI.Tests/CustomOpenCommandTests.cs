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

using VDF.GUI.Utils;

namespace VDF.GUI.Tests;

public class CustomOpenCommandTests {
	const string Player = @"C:\Program Files\GridPlayer\GridPlayer.exe";
	static readonly string[] Files = [@"D:\Videos\beach.mp4", @"D:\Videos\copy\beach (1).mp4"];

	/// <summary>
	/// Only the quoted program, no option and no %f: a second closing quote used to end up
	/// behind the path, and the program received one garbled argument instead of the files.
	/// </summary>
	[Theory]
	[InlineData("\"" + Player + "\"")]
	[InlineData("'" + Player + "'")]
	[InlineData("\"" + Player + "\" ")]
	[InlineData("  \"" + Player + "\"")]
	public void QuotedProgramAlone_GetsEveryFileAsItsOwnArgument(string commandLine) {
		var psi = CustomOpenCommand.CreateStartInfo(commandLine, Files)!;

		Assert.Equal(Player, psi.FileName);
		Assert.Equal(Files, psi.ArgumentList);
	}

	[Theory]
	[InlineData("\"" + Player + "\" %f")]
	[InlineData("'" + Player + "' %f")]
	public void QuotedProgramWithPlaceholder_GetsEveryFileAsItsOwnArgument(string commandLine) {
		var psi = CustomOpenCommand.CreateStartInfo(commandLine, Files)!;

		Assert.Equal(Player, psi.FileName);
		Assert.Equal(Files, psi.ArgumentList);
	}

	[Fact]
	public void OptionWithoutPlaceholder_ComesBeforeTheFiles() {
		var psi = CustomOpenCommand.CreateStartInfo($"\"{Player}\" --window-fit-display", Files)!;

		Assert.Equal(Player, psi.FileName);
		Assert.Equal(["--window-fit-display", .. Files], psi.ArgumentList);
	}

	[Fact]
	public void PlaceholderInsideAnOption_IsRepeatedPerFile() {
		var psi = CustomOpenCommand.CreateStartInfo("nemo --open=%f", Files)!;

		Assert.Equal("nemo", psi.FileName);
		Assert.Equal(Files.Select(f => "--open=" + f), psi.ArgumentList);
	}

	[Theory]
	[InlineData("vlc")]
	[InlineData("vlc ")]
	public void UnquotedProgramAlone_GetsOnlyTheFiles(string commandLine) {
		var psi = CustomOpenCommand.CreateStartInfo(commandLine, Files)!;

		Assert.Equal("vlc", psi.FileName);
		Assert.Equal(Files, psi.ArgumentList);
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("\"")]
	[InlineData("\"\"")]
	public void LineWithoutAProgram_StartsNothing(string commandLine) =>
		Assert.Null(CustomOpenCommand.CreateStartInfo(commandLine, Files));
}
