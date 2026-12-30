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

using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using VDF.Core;
using VDF.Core.ViewModels;
using VDF.Web.Components.Pages;
using VDF.Web.Services;
using VDF.Web.Tests.Services;
using ScanPage = VDF.Web.Components.Pages.Index;

namespace VDF.Web.Tests.Components;

/// <summary>A long list of results on the page, "Not a match", the questions before files are touched, and the progress of a scan.</summary>
[Collection("WebSettingsOverride")]
public sealed class ResultsReviewTests : BunitContext {
	readonly WebTestFolder folder = new();
	readonly ScanService scan;

	public ResultsReviewTests() {
		(scan, var settings) = folder.NewScan();
		Services.AddSingleton(settings);
		Services.AddSingleton(scan);
		Services.AddSingleton(new FFmpegSetupService(scan));
		JSInterop.Mode = JSRuntimeMode.Loose;
	}

	protected override void Dispose(bool disposing) {
		base.Dispose(disposing);
		folder.Dispose();
	}

	/// <summary>Pairs "001-large", "001-small" and so on, the first with the most to free.</summary>
	void SeedPairs(int count) =>
		scan.Results.Set(Enumerable.Range(1, count).SelectMany(n => {
			Guid group = Guid.NewGuid();
			return new[] { ("large", 2000), ("small", 1000) }.Select(f =>
				new DuplicateItem(ScanServiceTests.MakeEntry("x.mp4"), 0.02f, group, DuplicateFlags.None) {
					Path = folder.In($"{n:000}-{f.Item1}.mp4"), SizeLong = f.Item2 * (count + 1 - n)
				});
		}), new DateTimeOffset(2026, 12, 28, 21, 40, 0, TimeSpan.Zero));

	static void Click(IRenderedComponent<Results> page, string text, string within = "") =>
		page.FindAll(within + " button").First(b => b.TextContent.Trim() == text).Click();
	static string Text(IElement element) => string.Join(' ', element.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
	const string KeepLargest = "Smallest files (keep largest)";

	[Fact]
	public void LongList_LoadsInParts_ButTheMenuActsOnAllOfIt() {
		SeedPairs(120);
		var page = Render<Results>();

		Assert.Equal(50, page.FindAll(".group").Count);
		Assert.Contains("50 of 120 groups loaded", page.Markup);
		Assert.StartsWith("120 groups \u00b7 240 files", Text(page.Find(".tools .count")));

		Click(page, KeepLargest, "#select-menu");
		Assert.StartsWith("120 files selected", Text(page.Find(".action-bar")));

		page.Find("#load-more").Click();
		Assert.Equal(100, page.FindAll(".group").Count);
		page.Find("#load-more").Click();
		Assert.Equal(120, page.FindAll(".group").Count);
		Assert.Empty(page.FindAll("#load-more"));

		page.Find("#filter").Input("-large"); // another list starts at its top
		Assert.Equal(50, page.FindAll(".group").Count);
	}

	[Fact]
	public void TypingInTheFilter_IsNeverOverwrittenByTheServer() {
		SeedPairs(3);
		var page = Render<Results>();
		page.Find("#filter").Input("nothing like it");

		// A value here would replace what was typed while the server was working.
		Assert.False(page.Find("#filter").HasAttribute("value"));
		Assert.Contains("No group matches the filter.", page.Markup);

		string before = page.Find("#filter").OuterHtml;
		Click(page, "Show all groups");
		Assert.Equal(3, page.FindAll(".group").Count);
		Assert.NotEqual(before, page.Find("#filter").OuterHtml); // another field, so an empty one
	}

	[Fact]
	public void MinimumSimilarity_ShowsOnlyTheGroupsThatAreSimilarEnough() {
		// Pairs that are 99%, 95% and 80% alike.
		scan.Results.Set(new[] { 0.01f, 0.05f, 0.2f }.SelectMany((difference, n) => {
			Guid group = Guid.NewGuid();
			return new[] { ("large", 2000), ("small", 1000) }.Select(f =>
				new DuplicateItem(ScanServiceTests.MakeEntry("x.mp4"), difference, group, DuplicateFlags.None) {
					Path = folder.In($"{n:000}-{f.Item1}.mp4"), SizeLong = f.Item2
				});
		}), new DateTimeOffset(2026, 12, 28, 21, 40, 0, TimeSpan.Zero));
		var page = Render<Results>();
		Assert.Equal(3, page.FindAll(".group").Count);

		page.Find("#min-similarity").Input("90");
		Assert.Equal(2, page.FindAll(".group").Count);
		Assert.StartsWith("2 groups \u00b7 4 files", Text(page.Find(".tools .count")));

		// The menu acts on what the filter shows, as it does with the path filter.
		Click(page, KeepLargest, "#select-menu");
		Assert.StartsWith("2 files selected", Text(page.Find(".action-bar")));

		page.Find("#min-similarity").Input("");
		Assert.Equal(3, page.FindAll(".group").Count);

		page.Find("#min-similarity").Input("99.5");
		Assert.False(page.Find("#min-similarity").HasAttribute("value"));
		Assert.Contains("No group matches the filter.", page.Markup);

		string before = page.Find("#min-similarity").OuterHtml;
		Click(page, "Show all groups");
		Assert.Equal(3, page.FindAll(".group").Count);
		Assert.NotEqual(before, page.Find("#min-similarity").OuterHtml); // another field, so an empty one
	}

	[Fact]
	public void PrerenderedCopy_EndsWithoutCallingScripts() {
		// It is made and thrown away before there is a browser, so OnAfterRender never ran.
		var copy = new Results();
		foreach (var property in typeof(Results).GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
			.Where(p => p.IsDefined(typeof(Microsoft.AspNetCore.Components.InjectAttribute), false)))
			property.SetValue(copy, Services.GetService(property.PropertyType));

		copy.Dispose();
		Assert.Empty(JSInterop.Invocations);

		Render<Results>().Instance.Dispose();
		Assert.Contains(JSInterop.Invocations, i => i.Identifier == "vdf.leaveResults");
	}

	[Fact]
	public void SelectedOnly_ShowsWhatWouldBeDeleted() {
		SeedPairs(60);
		scan.Results.Select(s => s.Add(scan.Results.Groups[57].Files[0]));
		var page = Render<Results>();

		Click(page, "Show selected only");
		Assert.Equal("58", Assert.Single(page.FindAll(".group")).GetAttribute("data-number"));
		Click(page, "Show all groups");
		Assert.Equal(50, page.FindAll(".group").Count);

		Click(page, "Show selected only");
		Click(page, "Deselect all", ".action-bar"); // no empty page left behind
		Assert.Equal(50, page.FindAll(".group").Count);
	}

	[Fact]
	public async Task DeleteQuestion_WarnsAboutUnseenFilesAndGroupsWithoutACopy() {
		SeedPairs(60);
		var page = Render<Results>();
		await page.InvokeAsync(() => page.Instance.OnSeen([1, 2, 60])); // 60 is not even loaded
		Click(page, KeepLargest, "#select-menu");
		Click(page, "Delete permanently", "#delete-menu");

		string question = Text(page.Find(".dialog"));
		Assert.Contains("Permanently delete 60 files?", question);
		Assert.Contains("in 60 groups. This cannot be undone.", question);
		Assert.Contains("58 files are further down and have not been on the screen yet.", question);
		Assert.DoesNotContain("No copy would be left", question);

		Click(page, "Show selected first", ".dialog");
		Assert.Empty(page.FindAll(".dialog"));
		page.FindAll(".group-head input")[0].Change(true);
		Click(page, "Delete permanently", "#delete-menu");
		Assert.Contains("In 1 group every file is selected. No copy would be left.", Text(page.Find(".dialog")));

		page.Find(".veil").KeyDown(new KeyboardEventArgs { Key = "Escape" });
		Assert.Empty(page.FindAll(".dialog"));
		Assert.Equal(120, scan.Duplicates.Count);
	}

	[Fact]
	public void Question_IsAboutTheFilesItNamed() {
		SeedPairs(3);
		foreach (var file in scan.Duplicates) File.WriteAllText(file.Path, "");
		var page = Render<Results>();
		page.FindAll(".file-row")[1].Click();
		Click(page, "Delete permanently", "#delete-menu");

		// Another tab, while the question is open.
		page.InvokeAsync(() => scan.Results.Select(s => s.UnionWith(scan.Duplicates))).GetAwaiter().GetResult();
		Click(page, "Delete permanently", ".dialog");

		page.WaitForAssertion(() => Assert.Equal(["002-large.mp4", "002-small.mp4", "003-large.mp4", "003-small.mp4"],
			scan.Duplicates.Select(f => Path.GetFileName(f.Path)).Order()), TimeSpan.FromSeconds(20));
		Assert.True(File.Exists(folder.In("001-large.mp4")));
	}

	[Fact]
	public void RemovedFromTheList_ComesBackWithUndo() {
		SeedPairs(2);
		var page = Render<Results>();
		Click(page, KeepLargest, "#select-menu");
		Click(page, "Remove from list", "#selection-menu");
		Assert.Contains("No duplicates found", page.Markup);

		Click(page, "Undo", ".toast");

		Assert.Equal(["001-small.mp4", "002-small.mp4"], page.FindAll(".file-row.on .file-name").Select(n => n.TextContent));
		Assert.Empty(page.FindAll(".toast"));
	}

	[Fact]
	public void NotAMatch_OneOrAllSelectedGroups_CanBeTakenBack() {
		SeedPairs(4);
		var page = Render<Results>();
		string[] Shown() => page.FindAll(".group").Select(g => g.GetAttribute("data-number")!).ToArray();

		Click(page, "Not a match");
		Assert.Equal(["2", "3", "4"], Shown());
		Click(page, "Undo", ".toast");
		Assert.Equal(["1", "2", "3", "4"], Shown());

		Click(page, "Not a match");
		page.FindAll(".file-row")[0].Click();
		page.FindAll(".file-row")[2].Click();
		Click(page, "Mark 2 groups as not a match", "#selection-menu");
		Assert.Equal(["4"], Shown());

		Click(page, "Not a match list (3)", "#more-menu");
		Assert.Equal(3, page.FindAll(".dialog li").Count);
		Assert.Contains("and 1 other file, marked just now", Text(page.FindAll(".dialog li")[2]));
		Click(page, "Take back", ".dialog li:nth-child(3)"); // newest first
		Assert.Equal(["1", "4"], Shown());
		Assert.Equal(2, page.FindAll(".dialog li").Count);
		Assert.Contains("on the list again", page.Find(".toast").TextContent);
	}

	[Fact]
	public async Task RestoredResults_SaySoUntilConfirmed() {
		SeedPairs(3);
		foreach (var file in scan.Duplicates) File.WriteAllText(file.Path, "");
		File.Delete(folder.In("002-small.mp4"));
		var (restarted, _) = await folder.Restart();
		Services.AddSingleton(restarted);
		var page = Render<Results>();

		Assert.Contains("1 file no longer exists and was taken off the list.", Text(page.Find(".banner")));
		Assert.Equal(["1", "3"], page.FindAll(".group").Select(g => g.GetAttribute("data-number")));

		Click(page, "OK", ".banner");
		Assert.Empty(page.FindAll(".banner"));
	}

	[Fact]
	public void SecondTab_SeesTheSameTicks() {
		SeedPairs(2);
		var one = Render<Results>();
		var two = Render<Results>();

		one.FindAll(".file-row")[1].Click();

		two.WaitForAssertion(() => Assert.Equal("001-small.mp4", two.Find(".file-row.on .file-name").TextContent));
	}

	[Fact]
	public void ATick_DrawsOnlyItsOwnGroupAgain() {
		SeedPairs(50);
		var page = Render<Results>();
		var groups = page.FindComponents<GroupView>();
		int before = groups.Sum(g => g.RenderCount);

		page.FindAll(".file-row")[7].Click();

		Assert.Equal(before + 1, groups.Sum(g => g.RenderCount));
	}

	[Fact]
	public void FilesOfAGroup_CanBeSortedAndFolded() {
		SeedPairs(1);
		scan.Duplicates.Single(f => f.Path.EndsWith("small.mp4")).Duration = TimeSpan.FromMinutes(9);
		var page = Render<Results>();
		string[] Names() => page.FindAll(".file-name").Select(n => n.TextContent).ToArray();
		Assert.Equal(["001-large.mp4", "001-small.mp4"], Names());

		Click(page, "Duration", ".group-head");
		Assert.Equal(["001-small.mp4", "001-large.mp4"], Names());
		Assert.Contains("\u2713 Duration", page.Find(".group-head").TextContent);

		page.Find(".fold").Click();
		Assert.Empty(Names());
		Click(page, "Expand all", "#more-menu");
		Assert.Equal(2, Names().Length);
	}

	[Theory]
	[InlineData(true, false)]
	[InlineData(false, true)]
	public void OpeningFiles_IsOnlyOfferedOnTheComputerVdfRunsOn(bool local, bool hidden) {
		if (FFmpegSetupService.IsRunningInDocker()) return;
		JSInterop.Setup<bool>("vdf.isLocal").SetResult(local);
		SeedPairs(1);
		var page = Render<Results>();

		Assert.Equal(hidden, page.FindAll(".row-menu button").All(b => b.TextContent != "Open file"));
		Assert.Contains(page.FindAll(".row-menu button"), b => b.TextContent == "Copy path");
	}

	[Fact]
	public void CompareWithBest_PutsTheBestFileOnTheLeft() {
		SeedPairs(1);
		scan.Duplicates.First().Duration = TimeSpan.FromMinutes(9);
		string best = Path.GetFileName(scan.Duplicates.First().Path), other = Path.GetFileName(scan.Duplicates.Last().Path);
		var page = Render<Results>();

		page.FindAll(".file-row").Single(r => r.QuerySelector(".file-name")!.TextContent == other)
			.QuerySelectorAll(".row-menu button").Single(b => b.TextContent == "Compare with best").Click();

		Assert.Equal([best, other], page.FindAll(".compare-play .info .n").Select(l => l.TextContent.Trim()));
	}

	// === Progress ===

	void Report(string stage, int current, int max) =>
		((ScanProgress)typeof(ScanEngine).GetField("progress", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(scan.Engine)!)
			.Reset(_ => new ScanProgressSnapshot("film.mp4", current, max, TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(185), stage, 0, 0, null));
	static string[] Steps(IRenderedComponent<ScanPage> page) => page.FindAll(".steps li").Select(Text).ToArray();

	[Theory]
	[InlineData("en")]
	[InlineData("de")]
	public void Progress_CoversTheComparisonToo(string language) {
		string Stage(string key) => LanguageService.Instance.Get(language, key);
		scan.Settings.LanguageCode = language;
		scan.Settings.EnablePartialClipDetection = true;
		scan.ScanBegins();
		var page = Render<ScanPage>();

		Report("", 1240, 4960);
		Assert.Equal("Analyzing", page.Find("h2").TextContent);
		Assert.Equal("25", page.Find(".progress-bar-track").GetAttribute("aria-valuenow"));
		Assert.Contains("1,240 of 4,960 files", page.Find(".numbers").TextContent);
		Assert.Equal(["\u25b8 Analyzing files 25%", "\u00b7 Comparing duplicates next", "\u00b7 Validating duplicate groups later", "\u00b7 Comparing partial clips later"], Steps(page));

		scan.Engine.Raise("BuildingHashesDone");
		Report(Stage("Scan.Stage.ComparingDuplicates"), 30, 60);
		Assert.Equal("Comparing", page.Find("h2").TextContent);
		Assert.EndsWith("50%", Steps(page)[1]);
		Assert.StartsWith("\u2713 Analyzing files", Steps(page)[0]);

		// Nothing to validate, so the engine goes on with the partial clips.
		Report(Stage("Scan.Stage.PartialCompare"), 6, 60);
		Assert.StartsWith("\u2713 Validating duplicate groups not needed", Steps(page)[2]);
		Assert.EndsWith("10%", Steps(page)[3]);
		Assert.Empty(Render<Results>().FindAll(".tools")); // the old list must not be worked on now

		scan.Engine.Raise("ScanDone");
		Assert.Empty(page.FindAll(".steps"));
		Assert.Contains("No duplicates found", page.Find(".done-msg").TextContent);
	}

	/// <summary>Building the file list has no total yet; the page showed nothing at all for as long as it took (#1002).</summary>
	[Fact]
	public void Progress_WhileTheFileListIsBuilt_CountsTheFilesFound() {
		scan.ScanBegins();
		var page = Render<ScanPage>();

		Report("building file list", 1240, 0);
		Assert.Contains("1,240 files found", page.Find(".numbers").TextContent);
		Assert.Equal("film.mp4 (building file list)", page.Find(".file-folder").TextContent);
		Assert.Equal("0", page.Find(".progress-bar-track").GetAttribute("aria-valuenow"));

		Report("", 0, 4960);
		Assert.DoesNotContain("found", page.Find(".numbers").TextContent);
	}

	[Fact]
	public void Progress_PauseAndResumeAreOneButton() {
		scan.ScanBegins();
		var page = Render<ScanPage>();
		IElement Button() => page.FindAll(".scan-progress button")[0];

		Assert.Equal("Pause", Button().TextContent);
		Button().Click();
		Assert.Equal(("Paused", "Resume"), (page.Find("h2").TextContent, Button().TextContent));
		Button().Click();
		Assert.Equal(("Analyzing", "Pause"), (page.Find("h2").TextContent, Button().TextContent));
	}
}
