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

using Bunit;
using Microsoft.Extensions.DependencyInjection;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.TestSupport;
using VDF.Web.Services;

namespace VDF.Web.Tests.Services;

/// <summary>
/// "Replace with links" and "Delete (trash)" must not cost a file: a link that cannot be made
/// leaves the file alone, and a file without a trash to go to is kept instead of deleted for good.
/// </summary>
[Collection("WebSettingsOverride")]
public sealed class FileSafetyTests : BunitContext {
	readonly string folder = Directory.CreateTempSubdirectory("vdf-web-safety-").FullName;
	readonly ScanService scan;

	public FileSafetyTests() {
		WebSettingsService.TestOverrideSettingsPath = Path.Combine(folder, "settings.json");
		// These write the scan database: never the developer's own.
		DatabaseUtils.CustomDatabaseFolder = Directory.CreateDirectory(Path.Combine(folder, "db")).FullName;
		DatabaseUtils.InvalidateDatabaseFolder();
		var settings = new WebSettingsService();
		scan = new ScanService(settings);
		Services.AddSingleton(settings);
		Services.AddSingleton(scan);
		JSInterop.Mode = JSRuntimeMode.Loose;
	}

	protected override void Dispose(bool disposing) {
		base.Dispose(disposing);
		scan.Dispose();
		DatabaseUtils.FinishPendingSave();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		WebSettingsService.TestOverrideSettingsPath = null;
		try { Directory.Delete(folder, true); } catch (IOException) { }
	}

	DuplicateItem Add(string path, Guid group, long size = 100, bool write = true) {
		if (write) File.WriteAllText(path, Path.GetFileName(path));
		var item = new DuplicateItem(ScanServiceTests.MakeEntry("x.mp4"), 0.01f, group, DuplicateFlags.None) { Path = path, SizeLong = size };
		scan.Engine.Duplicates.Add(item);
		return item;
	}
	string In(string name) => Path.Combine(folder, name);

	/// <summary>Both ways a system can be without a trash: Linux/macOS say so afterwards, Windows has to be asked before.</summary>
	void NoTrashFor(string name, bool windows) {
		scan.RecycleInBatches = windows;
		scan.HasNoRecycleBin = path => Path.GetFileName(path) == name;
		scan.MoveToTrash = path => {
			if (Path.GetFileName(path) == name) return false;
			File.Delete(path);
			return true;
		};
	}

	[Fact]
	public async Task LinkThatCannotBeMade_KeepsTheFileAndItsResult() {
		if (UnlinkableFile.Create(folder, "keep") is not var (keep, cleanup)) return;
		using var _ = cleanup;
		Guid group = Guid.NewGuid();
		Add(keep, group, write: false);
		var dup = Add(In("dup.mp4"), group);

		var result = await scan.CreateLinksAsync([dup], hardLinks: true);

		Assert.Equal((0, 1, 0L), (result.Done, result.Failed, result.FreedBytes));
		Assert.Equal("dup.mp4", File.ReadAllText(dup.Path));
		Assert.Contains(dup, scan.Duplicates);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task NoTrash_KeepsTheFile_AndPermanentDeletionStillWorks(bool windows) {
		if (windows && !OperatingSystem.IsWindows()) return;
		NoTrashFor("share.mp4", windows);
		Guid group = Guid.NewGuid();
		Add(In("keep.mp4"), group);
		var share = Add(In("share.mp4"), group);

		var result = await scan.DeleteItemsAsync([share], permanent: false);

		Assert.Equal((0, 0, 0L), (result.Done, result.Failed, result.FreedBytes));
		Assert.Equal([share], result.NotTrashed);
		Assert.True(File.Exists(share.Path));
		Assert.Contains(share, scan.Duplicates);

		result = await scan.DeleteItemsAsync([share], permanent: true);

		Assert.Equal((1, 0, 100L), (result.Done, result.Failed, result.FreedBytes));
		Assert.Empty(result.NotTrashed);
		Assert.False(File.Exists(share.Path));
	}

	[Fact]
	public void Windows_AsksForNetworkPathsOnly() {
		if (!OperatingSystem.IsWindows()) return;
		Assert.True(scan.HasNoRecycleBin(@"\\nas\media\film.mp4"));
		Assert.False(scan.HasNoRecycleBin(In("film.mp4")));
	}

	[Fact]
	public void ResultsPage_SaysWhatWasKept_AndKeepsItSelected() {
		NoTrashFor("share.mp4", windows: false);
		Guid group = Guid.NewGuid();
		foreach (var (name, size) in new[] { ("keep.mp4", 300), ("local.mp4", 200), ("share.mp4", 100) })
			Add(In(name), group, size);
		var page = Render<VDF.Web.Components.Pages.Results>();
		void Click(string text) => page.FindAll("button").First(b => b.TextContent.Trim() == text).Click();
		page.FindAll(".dropdown-wrap > button").First().Click();
		Click("Smallest files (keep largest)");
		Click("Delete (trash)");
		Assert.Contains("Files on a drive without a trash", page.Find(".confirm-panel").TextContent);
		Click("Confirm");

		page.WaitForAssertion(() => Assert.Contains("1 file(s) moved to trash", page.Find(".error-box").TextContent), TimeSpan.FromSeconds(20));

		Assert.Contains("1 file(s) could not be moved to the trash and were kept", page.Find(".error-box").TextContent);
		Assert.False(File.Exists(In("local.mp4")));
		Assert.True(File.Exists(In("share.mp4")));
		page.WaitForAssertion(() => Assert.Equal("share.mp4", Assert.Single(page.FindAll(".dup-card.selected")).QuerySelector(".card-filename")!.TextContent), TimeSpan.FromSeconds(20));
		Click("Dismiss");
		Assert.Empty(page.FindAll(".error-box"));
	}
}
