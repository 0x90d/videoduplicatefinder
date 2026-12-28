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
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.TestSupport;
using VDF.Web.Services;

namespace VDF.Web.Tests.Services;

/// <summary>
/// The results outlive the scan: they come back after a restart, a stopped scan does not wipe
/// them, and working on them never costs the scan database.
/// </summary>
[Collection("WebSettingsOverride")]
public sealed class SavedResultsTests : IDisposable {
	readonly WebTestFolder folder = new();
	ScanService scan;

	public SavedResultsTests() => (scan, _) = folder.NewScan();
	public void Dispose() => folder.Dispose();

	DuplicateItem Add(string name, Guid group, long size = 100) {
		string path = folder.In(name);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, name);
		return scan.Seed(new DuplicateItem(ScanServiceTests.MakeEntry("x.mp4"), 0.01f, group, DuplicateFlags.None) { Path = path, SizeLong = size, Duration = TimeSpan.FromSeconds(60) });
	}
	/// <summary>Three groups; the first has the most to free.</summary>
	void AddThreeGroups() {
		for (int g = 1; g <= 3; g++) {
			Guid group = Guid.NewGuid();
			foreach (char file in "abc") Add($"{g}{file}.mp4", group, 1000 / g);
		}
	}
	static string[] Names(IEnumerable<DuplicateItem> files) => files.Select(f => Path.GetFileName(f.Path)).Order(StringComparer.Ordinal).ToArray();
	DuplicateItem Find(string name) => scan.Duplicates.Single(f => Path.GetFileName(f.Path) == name);
	async Task Restart() => (scan, _) = await folder.Restart();

	[Fact]
	public async Task Restart_BringsBackGroupsNumbersTicksAndHiddenFiles() {
		AddThreeGroups();
		Find("2a.mp4").Fps = float.NaN; // happens with broken headers, and plain JSON cannot write it
		scan.Results.Remove([Find("1a.mp4"), Find("1b.mp4")]);
		scan.Results.Select(s => s.Add(Find("2b.mp4")));
		scan.Results.Hide(Find("3c.mp4"));
		var finished = scan.Results.Finished;

		await Restart();

		Assert.Equal([2, 3], scan.Results.Groups.Select(g => g.Number));
		Assert.Equal(["2a.mp4", "2b.mp4", "2c.mp4", "3a.mp4", "3b.mp4", "3c.mp4"], Names(scan.Duplicates));
		Assert.Equal(["2b.mp4"], Names(scan.Results.Selected));
		Assert.Equal(["3c.mp4"], Names(scan.Results.Hidden));
		Assert.True(float.IsNaN(Find("2a.mp4").Fps));
		Assert.Equal((500L, TimeSpan.FromSeconds(60)), (Find("2a.mp4").SizeLong, Find("2a.mp4").Duration));
		Assert.Equal(new RestoredResults(finished, 0, 0), scan.Restored);
		Assert.True(scan.Results.TryGetFile(folder.In("2a.mp4"), out _)); // the previews ask for it
	}

	[Fact]
	public async Task Restart_LeavesOutFilesThatAreGone_ButNotThoseOnADriveThatIsNotThere() {
		string disk = Directory.CreateDirectory(folder.In("disk")).FullName, share = Directory.CreateDirectory(folder.In("share")).FullName;
		scan.Settings.IncludeList.Clear();
		scan.Settings.IncludeList.Add(disk);
		scan.Settings.IncludeList.Add(share);
		scan.SaveSettings();
		Guid one = Guid.NewGuid(), two = Guid.NewGuid();
		foreach (string name in new[] { "disk/keep.mp4", "disk/gone.mp4", "share/copy.mp4" }) Add(name, one);
		foreach (string name in new[] { "disk/left.mp4", "disk/deleted.mp4" }) Add(name, two);
		File.Delete(folder.In("disk/gone.mp4"));
		File.Delete(folder.In("disk/deleted.mp4"));
		Directory.Move(share, folder.In("not mounted"));

		await Restart();

		// The second group has only one file left.
		Assert.Equal(["copy.mp4", "keep.mp4"], Names(scan.Duplicates));
		Assert.Equal((2, 1), (scan.Restored!.Missing, scan.Restored.Unreachable));

		// Nor does deleting take the unreachable file for one that is gone.
		var result = await scan.DeleteItemsAsync([Find("copy.mp4")], permanent: true);
		Assert.Equal((0, 1), (result.Done, result.Failed));
		Assert.Contains("cannot be reached", Assert.Single(result.Errors));
		Assert.Equal(2, scan.Duplicates.Count);
	}

	[Theory]
	[InlineData("delete")]
	[InlineData("move")]
	[InlineData("link")]
	public async Task WorkingOnRestoredResults_KeepsTheDatabase(string operation) {
		Guid group = Guid.NewGuid();
		foreach (string name in new[] { "keep.mp4", "drop.mp4" }) {
			Add(name, group);
			DatabaseUtils.Database.Add(new FileEntry(folder.In(name)));
		}
		File.WriteAllText(folder.In("unrelated.mp4"), "");
		DatabaseUtils.Database.Add(new FileEntry(folder.In("unrelated.mp4")));
		ScanEngine.SaveDatabase();
		await Restart();
		Assert.Equal(0, scan.DatabaseEntryCount); // nothing has read it yet

		var drop = Find("drop.mp4");
		var result = operation switch {
			"delete" => await scan.DeleteItemsAsync([drop], permanent: true),
			"move" => await scan.MoveItemsAsync([drop], folder.In("moved")),
			_ => await scan.CreateLinksAsync([drop], hardLinks: true)
		};
		Assert.Equal((1, 0), (result.Done, result.Failed));

		await Restart();
		Assert.True(await ScanEngine.LoadDatabase(folder.Database));
		string[] expected = operation == "move" ? ["keep.mp4", "moved/drop.mp4", "unrelated.mp4"] : ["keep.mp4", "unrelated.mp4"];
		Assert.Equal(expected, DatabaseUtils.Database.Select(e => Path.GetRelativePath(folder.Root, e.Path).Replace('\\', '/')).Order(StringComparer.Ordinal));
		Assert.Empty(scan.Duplicates); // the group is done, and stays that way
	}

	[Fact]
	public async Task UnreadableFile_StartsEmptyAndTheNextScanIsSavedAgain() {
		AddThreeGroups();
		await Restart();
		Assert.Equal(9, scan.Duplicates.Count);
		scan.SaveResults(); // or the restart does it, over the broken file
		File.WriteAllText(Path.Combine(folder.Database, ResultStore.ResultsFile), "{ \"Groups\": [ {");

		await Restart();
		Assert.Empty(scan.Duplicates);
		Assert.False(scan.IsRestoring);
		Assert.Null(scan.Restored);

		AddThreeGroups();
		await Restart();
		Assert.Equal(9, scan.Duplicates.Count);
	}

	[Fact]
	public async Task TicksOfAnotherScan_AreNotRestored() {
		AddThreeGroups();
		scan.Results.Select(s => s.Add(Find("1a.mp4")));
		await Restart();
		string review = Path.Combine(folder.Database, ResultStore.ReviewFile);
		string old = File.ReadAllText(review);
		scan.Results.Set(scan.Duplicates.ToList(), DateTimeOffset.Now); // a new scan finds the same
		scan.SaveResults();
		File.WriteAllText(review, old); // VDF ended between the two files

		await Restart();

		Assert.Equal(9, scan.Duplicates.Count);
		Assert.Empty(scan.Results.Selected);
	}

	[Fact]
	public async Task AListWorkedOffCompletely_LeavesNothingBehind() {
		AddThreeGroups();
		await Restart();
		scan.Results.Remove(scan.Duplicates.ToList());
		await Restart();

		Assert.Empty(scan.Duplicates);
		Assert.Empty(Directory.GetFiles(folder.Database, "web-results*"));
	}

	// === A scan replaces the results when it ends ===

	void EngineFinds(params string[] names) {
		Guid group = Guid.NewGuid();
		scan.Engine.Duplicates.Clear();
		foreach (string name in names)
			scan.Engine.Duplicates.Add(new DuplicateItem(ScanServiceTests.MakeEntry(name), 0, group, DuplicateFlags.None));
	}

	[Fact]
	public void StoppedScanWithoutResults_AndErrors_KeepTheList() {
		AddThreeGroups();

		scan.Engine.Raise("ScanAborted");
		Assert.Equal((ScanState.Aborted, 9), (scan.State, scan.Duplicates.Count));
		scan.Reset();
		Assert.Equal((ScanState.Idle, 9), (scan.State, scan.Duplicates.Count));

		scan.SetError(new IOException("disk full"));
		Assert.Equal((ScanState.Error, 9), (scan.State, scan.Duplicates.Count));
	}

	[Fact]
	public void ScanStoppedWhileComparing_ShowsWhatItHasFound() {
		AddThreeGroups();
		EngineFinds("n1.mp4", "n2.mp4");

		scan.Engine.Raise("ScanAborted");

		Assert.Equal(["n1.mp4", "n2.mp4"], Names(scan.Duplicates));
	}

	// === "Not a match" ===

	[Fact]
	public async Task NotAMatch_IsLeftOutOfTheNextScan_OfTheRestoredList_AndReadByTheDesktopApp() {
		AddThreeGroups();
		var marked = scan.Results.Groups[0];
		scan.MarkAsNotAMatch([marked]);
		Assert.Equal([2, 3], scan.Results.Groups.Select(g => g.Number));

		var read = BlacklistStore.Load(Path.Combine(folder.Database, "BlacklistedGroups.json"), _ => Assert.Fail("unreadable"));
		Assert.True(Assert.Single(read).SetEquals(marked.Files.Select(f => f.Path)));

		// Found again, alone and next to another pair.
		scan.Engine.Duplicates.Clear();
		foreach (var file in marked.Files) scan.Engine.Duplicates.Add(file);
		Guid other = Guid.NewGuid();
		foreach (string name in new[] { "n1.mp4", "n2.mp4" })
			scan.Engine.Duplicates.Add(new DuplicateItem(ScanServiceTests.MakeEntry(name), 0, other, DuplicateFlags.None));
		scan.Engine.Raise("ScanDone");
		Assert.Equal(["n1.mp4", "n2.mp4"], Names(scan.Duplicates));

		// Marked in the desktop app while the Web UI was not running.
		scan.Results.Clear();
		AddThreeGroups();
		scan.SaveResults();
		await Restart();
		Assert.Equal(6, scan.Duplicates.Count);
	}

	[Fact]
	public void TakingAMarkBack_BringsTheGroupBack_UntilTheNextScan() {
		AddThreeGroups();
		var group = scan.Results.Groups[1];
		var paths = NotAMatchList.PathsOf(group);
		scan.Results.Select(s => s.Add(group.Files[0]));

		scan.MarkAsNotAMatch([group]);
		Assert.Equal((1, 0), (scan.NotAMatch.Count, scan.Results.Selected.Count));
		Assert.True(scan.TakeBackMarks([paths]));
		Assert.Equal([1, 2, 3], scan.Results.Groups.Select(g => g.Number));
		Assert.Equal((0, 1), (scan.NotAMatch.Count, scan.Results.Selected.Count));

		scan.MarkAsNotAMatch([group]);
		EngineFinds("n1.mp4", "n2.mp4");
		scan.Engine.Raise("ScanDone");
		Assert.False(scan.TakeBackMarks([paths])); // the list is another one by now
		Assert.Equal((0, 2), (scan.NotAMatch.Count, scan.Duplicates.Count));
	}

	[Fact]
	public void MarkThatCannotBeSaved_LeavesTheGroupOnTheList() {
		AddThreeGroups();
		Directory.CreateDirectory(Path.Combine(folder.Database, "BlacklistedGroups.json")); // in the way

		Assert.ThrowsAny<Exception>(() => scan.MarkAsNotAMatch([scan.Results.Groups[0]]));

		Assert.Equal(3, scan.Results.Groups.Count);
	}
}
