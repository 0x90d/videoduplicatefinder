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
using VDF.TestSupport;

namespace VDF.Core.Tests;

/// <summary>
/// Replacing a duplicate with a link used to delete the file first, so every link that could not
/// be made cost the file. Whatever goes wrong, the file has to be there afterwards.
/// </summary>
public class LinkReplacementTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-linkreplace").FullName;
	public void Dispose() => Directory.Delete(dir, true);

	string NewFile(string name, string content) {
		string path = Path.Combine(dir, name);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, content);
		return path;
	}

	/// <summary>False where the user may not create symbolic links (Windows without developer mode).</summary>
	static bool TrySymlink(string path, string target) {
		try { File.CreateSymbolicLink(path, target); return true; }
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
	}

	string[] Files() => Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).Order().ToArray();

	[Fact]
	public void HardLink_ReplacesTheFile_AndLeavesNothingBehind() {
		string keep = NewFile("keep.mp4", "keep"), dup = NewFile("dup.mp4", "duplicate");

		Assert.True(LinkReplacement.ReplaceWithLink(dup, keep, hardLink: true));

		Assert.True(HardLinkUtils.AreSameFile(dup, keep));
		Assert.Equal("keep", File.ReadAllText(dup));
		Assert.Equal(["dup.mp4", "keep.mp4"], Files());
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void MissingTarget_KeepsTheFile(bool hardLink) {
		string dup = NewFile("dup.mp4", "duplicate");

		Assert.ThrowsAny<Exception>(() => LinkReplacement.ReplaceWithLink(dup, Path.Combine(dir, "gone.mp4"), hardLink));

		Assert.Equal("duplicate", File.ReadAllText(dup));
		Assert.Equal(["dup.mp4"], Files());
	}

	[Fact]
	public void LinkThatCannotBeMade_KeepsTheFile() {
		string dup = NewFile("dup.mp4", "duplicate");
		if (UnlinkableFile.Create(dir, "keep") is not var (keep, cleanup)) return;
		using (cleanup)
			Assert.Throws<IOException>(() => LinkReplacement.ReplaceWithLink(dup, keep, hardLink: true));

		Assert.Equal("duplicate", File.ReadAllText(dup));
		Assert.Equal(["dup.mp4"], Files());
	}

	[Fact]
	public void AlreadyTheSameFile_ChangesNothing() {
		string keep = NewFile("keep.mp4", "keep"), dup = Path.Combine(dir, "dup.mp4");
		HardLinkUtils.CreateHardLink(dup, keep);

		Assert.False(LinkReplacement.ReplaceWithLink(dup, keep, hardLink: true));
		Assert.False(LinkReplacement.ReplaceWithLink(keep, keep, hardLink: true));

		Assert.Equal("keep", File.ReadAllText(dup));
		Assert.Equal(["dup.mp4", "keep.mp4"], Files());
	}

	[Fact]
	public void SymbolicLink_ReplacesTheFile() {
		string keep = NewFile("a/keep.mp4", "keep"), dup = NewFile("b/dup.mp4", "duplicate");
		if (!TrySymlink(Path.Combine(dir, "probe"), keep)) return;
		File.Delete(Path.Combine(dir, "probe"));

		Assert.True(LinkReplacement.ReplaceWithLink(dup, keep, hardLink: false));

		Assert.Equal(Path.GetFullPath(keep), new FileInfo(dup).LinkTarget); // "a/keep.mp4" has the other separator on Windows
		Assert.Equal("keep", File.ReadAllText(dup));
		Assert.Equal(["a/keep.mp4", "b/dup.mp4"], Files());
	}

	// Replacing the real file with a link to its own link would leave two links and no video.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void TargetIsALinkToTheFile_KeepsTheFile(bool hardLink) {
		string real = NewFile("real.mp4", "the only copy"), link = Path.Combine(dir, "link.mp4");
		if (!TrySymlink(link, real)) return;

		Assert.False(LinkReplacement.ReplaceWithLink(real, link, hardLink));

		Assert.Null(new FileInfo(real).LinkTarget);
		Assert.Equal("the only copy", File.ReadAllText(real));
	}

	// A hard link to a symbolic link is another symbolic link: a relative one leads nowhere from another folder.
	[Fact]
	public void HardLinkToARelativeSymlink_KeepsTheFile() {
		NewFile("a/real.mp4", "keep");
		string dup = NewFile("b/dup.mp4", "duplicate"), keep = Path.Combine(dir, "a", "keep.mp4");
		if (!TrySymlink(keep, "real.mp4")) return;

		try { LinkReplacement.ReplaceWithLink(dup, keep, hardLink: true); }
		catch (IOException) { }

		// Systems that follow the link make a proper hard link; the others must refuse.
		Assert.Contains(File.ReadAllText(dup), new[] { "keep", "duplicate" });
		Assert.Equal(["a/keep.mp4", "a/real.mp4", "b/dup.mp4"], Files());
	}
}
