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


using VDF.CLI.Commands;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Tests.Commands;

/// <summary>--delete means the trash: a file that has none is kept, not deleted for good.</summary>
public sealed class DeletionTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-cli-delete").FullName;
	public void Dispose() => Directory.Delete(dir, true);

	DuplicateItem NewItem(string name, bool create = true) {
		string path = Path.Combine(dir, name);
		if (create) File.WriteAllText(path, name);
		return new DuplicateItem { Path = path };
	}

	static Task<int> Delete(bool permanent, Func<string, bool>? trash, params DuplicateItem[] items) =>
		MarkCommand.ExecuteDeletion(items, dryRun: false, permanent, trash, TimeSpan.Zero);

	[Fact]
	public async Task NoTrash_KeepsTheFile_CountsIt_AndGoesOnWithTheRest() {
		var share = NewItem("share.mp4");
		var local = NewItem("local.mp4");
		bool Trash(string path) {
			if (path == share.Path) return false;
			File.Delete(path);
			return true;
		}

		Assert.Equal(1, await Delete(permanent: false, Trash, share, local));

		Assert.Equal("share.mp4", File.ReadAllText(share.Path));
		Assert.False(File.Exists(local.Path));
	}

	[Fact]
	public async Task Permanent_NeverAsksForATrash() {
		var share = NewItem("share.mp4");

		Assert.Equal(0, await Delete(permanent: true, _ => throw new InvalidOperationException(), share));

		Assert.False(File.Exists(share.Path));
	}

	[Fact]
	public async Task MissingFile_IsAFailure() =>
		Assert.Equal(1, await Delete(permanent: false, _ => true, NewItem("gone.mp4", create: false)));

	// The real thing: Windows deletes for good over a network path and calls it a success.
	[Fact]
	public async Task WindowsNetworkPath_IsKept() {
		if (!OperatingSystem.IsWindows()) return;
		string local = NewItem("share.mp4").Path;
		string share = @"\\localhost\" + local[0] + "$" + local[2..];
		if (!File.Exists(share)) return; // no administrative shares here

		Assert.Equal(1, await Delete(permanent: false, trash: null, new DuplicateItem { Path = share }));

		Assert.True(File.Exists(local));
		Assert.False(FileUtils.HasNoRecycleBin(local));
	}
}
