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
using VDF.Core.ViewModels;
using VDF.Web.Services;
using VDF.Web.Tests.Services;

namespace VDF.Web.Tests.Components;

/// <summary>Renders the real Results page over seeded duplicates.</summary>
[Collection("WebSettingsOverride")]
public sealed class ResultsPageTests : BunitContext {
	readonly WebTestFolder folder = new();
	readonly ScanService scan;

	public ResultsPageTests() {
		(scan, var settings) = folder.NewScan();
		Services.AddSingleton(settings);
		Services.AddSingleton(scan);
		JSInterop.Mode = JSRuntimeMode.Loose;
	}

	protected override void Dispose(bool disposing) {
		base.Dispose(disposing);
		folder.Dispose();
	}

	DuplicateItem Seed(string name, Guid group, DuplicateFlags flags = DuplicateFlags.None, float difference = 0.02f) {
		var item = new DuplicateItem(ScanServiceTests.MakeEntry(name), difference, group, flags) {
			PartialClipOffset = flags.HasFlag(DuplicateFlags.PartialClip) ? TimeSpan.FromSeconds(42) : TimeSpan.Zero,
			Duration = TimeSpan.FromSeconds(60), // the stream-less test entry leaves it at zero
		};
		return scan.Seed(item);
	}

	IRenderedComponent<VDF.Web.Components.Pages.Results> RenderPage() =>
		Render<VDF.Web.Components.Pages.Results>();

	static string[] Names(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string selector) =>
		page.FindAll(selector).Select(r => r.QuerySelector(".file-name")!.TextContent).Order(StringComparer.Ordinal).ToArray();
	static AngleSharp.Dom.IElement Row(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string name) =>
		page.FindAll(".file-row").Single(r => r.QuerySelector(".file-name")!.TextContent == name);
	static void Click(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string text, string within = "") =>
		page.FindAll(within + " button").First(b => b.TextContent.Trim() == text).Click();
	static string Text(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string selector) => string.Join(' ', page.Find(selector).TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
	static Task Key(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string key) => page.InvokeAsync(() => page.Instance.OnKey(key));

	[Fact]
	public void NoDuplicates_ShowsTheEmptyStateInsteadOfTheToolbar() {
		var page = RenderPage();

		Assert.Contains("No duplicates found", page.Markup);
		Assert.Empty(page.FindAll(".tools"));
	}

	[Fact]
	public void Duplicates_RenderGroupedWithCountsAndRows() {
		Guid groupA = Guid.NewGuid(), groupB = Guid.NewGuid();
		foreach (string name in new[] { "a1.mp4", "a2.mp4" }) Seed(name, groupA);
		foreach (string name in new[] { "b1.mp4", "b2.mp4", "b3.mp4" }) Seed(name, groupB);

		var page = RenderPage();

		Assert.Equal(2, page.FindAll(".group").Count);
		Assert.Equal(5, page.FindAll(".file-row").Count);
		Assert.StartsWith("2 groups · 5 files", Text(page, ".tools .count"));
		Assert.Contains("That is all: 2 groups.", page.Markup);
	}

	[Fact]
	public void Badges_SayHowAFileWasFound() {
		Guid group = Guid.NewGuid();
		Seed("source.mp4", group);
		Seed("union-ai.mp4", group, DuplicateFlags.AiMatched);
		Seed("clip.mp4", group, DuplicateFlags.PartialClip | DuplicateFlags.AiMatched);
		Seed("both.mp4", group, DuplicateFlags.GrayscaleMatched | DuplicateFlags.PHashMatched);

		var page = RenderPage();

		string[] Tags(string name) => Row(page, name).QuerySelectorAll(".tag").Select(t => t.TextContent).Where(t => t != "Best").ToArray();
		Assert.Empty(Tags("source.mp4"));
		Assert.Equal(["AI match"], Tags("union-ai.mp4"));
		Assert.Equal(["Partial clip at 0:42", "AI match"], Tags("clip.mp4"));
		Assert.Equal(["Grayscale", "pHash"], Tags("both.mp4"));
		Assert.Single(page.FindAll(".tag.best"));
	}

	// #899: a file lists the audio and subtitle languages, and only when there are any.
	[Fact]
	public void Videos_ShowTrackLanguages_WhenTheFileHasThem() {
		Guid group = Guid.NewGuid();
		var tagged = Seed("tagged.mkv", group);
		tagged.AudioLanguages = "GER, ENG";
		tagged.SubtitleLanguages = "GER";
		Seed("plain.mp4", group);

		var page = RenderPage();

		Assert.Contains("Audio GER, ENG", Row(page, "tagged.mkv").TextContent);
		Assert.Contains("Subtitles GER", Row(page, "tagged.mkv").TextContent);
		Assert.DoesNotContain("Audio", Row(page, "plain.mp4").TextContent);
		Assert.DoesNotContain("Subtitles", Row(page, "plain.mp4").TextContent);
	}

	// === #973: the Select menu ===

	DuplicateItem SeedSized(string name, Guid group, long size, int height = 1080, DuplicateFlags flags = DuplicateFlags.None, bool deleted = false) {
		var item = Seed(name, group, flags);
		item.Path = folder.In(name);
		if (!deleted) File.WriteAllText(item.Path, name);
		item.SizeLong = size;
		item.FrameSizeInt = height;
		item.Format = "h264";
		return item;
	}

	/// <summary>Picks entries of the Select menu one after the other; returns the names of the selected files.</summary>
	static string[] Select(IRenderedComponent<VDF.Web.Components.Pages.Results> page, params string[] entries) {
		foreach (string entry in entries) Click(page, entry, "#select-menu");
		return Names(page, ".file-row.on");
	}

	const string KeepLargest = "Smallest files (keep largest)", KeepSmallest = "Largest files (keep smallest)",
		IdenticalKeepSmallest = "100% identical except size (keep smallest)";

	[Theory]
	[InlineData(KeepLargest, "large.mp4")]
	[InlineData(KeepSmallest, "small.mp4")]
	public void SelectMenu_BySize_LeavesTheNamedFileOfEveryGroup(string entry, string kept) {
		Guid a = Guid.NewGuid(), b = Guid.NewGuid();
		SeedSized("medium.mp4", a, 200);
		SeedSized("small.mp4", a, 100);
		SeedSized("large.mp4", a, 300);
		SeedSized("other-large.mp4", b, 30);
		SeedSized("other-small.mp4", b, 10);

		string[] selected = Select(RenderPage(), entry);

		string[] all = ["large.mp4", "medium.mp4", "other-large.mp4", "other-small.mp4", "small.mp4"];
		Assert.Equal(all.Except([kept, "other-" + kept]), selected);
	}

	[Fact]
	public void SelectMenu_KeepLargestThenKeepSmallest_NeverSelectsAWholePair() {
		Guid group = Guid.NewGuid();
		SeedSized("small.mp4", group, 100);
		SeedSized("large.mp4", group, 300);

		Assert.Equal(["large.mp4"], Select(RenderPage(), KeepLargest, KeepSmallest));
	}

	[Fact]
	public void SelectMenu_IdenticalExceptSize_LeavesFilesOfOtherQualityAlone() {
		Guid group = Guid.NewGuid();
		SeedSized("original-4k.mp4", group, 900, height: 2160);
		SeedSized("copy.mp4", group, 200);
		SeedSized("copy-smaller.mp4", group, 190);
		SeedSized("tiny-480p.mp4", group, 50, height: 480);
		Guid different = Guid.NewGuid();
		SeedSized("x-1080p.mp4", different, 200);
		SeedSized("x-480p.mp4", different, 50, height: 480);

		Assert.Equal(["copy.mp4"], Select(RenderPage(), IdenticalKeepSmallest));
	}

	[Fact]
	public void SelectMenu_KeepSmallest_KeepsNoExcerptAndNoEmptyFile() {
		Guid clips = Guid.NewGuid(), broken = Guid.NewGuid();
		SeedSized("film.mp4", clips, 900);
		SeedSized("excerpt.mp4", clips, 50, flags: DuplicateFlags.PartialClip);
		SeedSized("empty.mp4", broken, 0);
		SeedSized("good.mp4", broken, 100);
		SeedSized("bigger.mp4", broken, 200);

		Assert.Equal(["bigger.mp4", "empty.mp4"], Select(RenderPage(), KeepSmallest));
	}

	[Theory]
	[InlineData(KeepSmallest)]
	[InlineData(IdenticalKeepSmallest)]
	public void SelectMenu_KeepSmallest_NeverCountsOnADeletedFile(string entry) {
		Guid group = Guid.NewGuid();
		SeedSized("deleted.mp4", group, 10, deleted: true);
		SeedSized("last-copy.mp4", group, 200);

		Assert.DoesNotContain("last-copy.mp4", Select(RenderPage(), entry));
	}

	// === The path filter limits everything that acts on many files at once ===

	/// <summary>Two groups; the filter "holiday" shows only the first one.</summary>
	(Guid Shown, Guid Hidden) SeedShownAndHiddenGroup() {
		Guid shown = Guid.NewGuid(), hidden = Guid.NewGuid();
		SeedSized("holiday-large.mp4", shown, 300, height: 2160);
		SeedSized("holiday-small.mp4", shown, 100);
		SeedSized("work-large.mp4", hidden, 300, height: 2160);
		SeedSized("work-small.mp4", hidden, 100);
		return (shown, hidden);
	}

	static void Filter(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string text) =>
		page.Find("#filter").Input(text);

	[Theory]
	[InlineData("Lowest quality", 1)]
	[InlineData(KeepLargest, 1)]
	[InlineData(KeepSmallest, 1)]
	[InlineData("Oldest (keep newest)", 1)]
	[InlineData("Newest (keep oldest)", 1)]
	[InlineData("100% equal groups", 1)]
	[InlineData(IdenticalKeepSmallest, 1)]
	[InlineData("Invert selection", 2)]
	public void SelectMenu_LeavesGroupsHiddenByThePathFilterAlone(string entry, int expected) {
		SeedShownAndHiddenGroup();
		foreach (var item in scan.Duplicates) {
			item.Similarity = 100f; // or "100% equal groups" has nothing to select
			item.FrameSizeInt = 1080; // the same for "identical except size"
		}
		var page = RenderPage();

		Filter(page, "holiday");
		Assert.Equal(expected, Select(page, entry).Length);
		Filter(page, "");

		// Same call without an entry: what is selected now that everything shows again.
		string[] selected = Select(page);
		Assert.Equal(expected, selected.Length);
		Assert.All(selected, name => Assert.StartsWith("holiday", name));
	}

	[Fact]
	public void SelectMenu_FilterMatchingOneFile_StillJudgesItsWholeGroup() {
		SeedShownAndHiddenGroup();
		var page = RenderPage();

		Filter(page, "holiday-large");

		Assert.Equal(["holiday-small.mp4"], Select(page, KeepLargest));
	}

	[Fact]
	public void DeselectAll_KeepsTheSelectionTheFilterHides() {
		SeedShownAndHiddenGroup();
		var page = RenderPage();
		Select(page, KeepLargest);

		Filter(page, "holiday");
		Assert.Empty(Select(page, "Deselect all"));
		Assert.StartsWith("0 files selected", Text(page, ".action-bar"));
		Assert.Contains("1 more hidden by the filter", Text(page, ".action-bar"));
		Assert.Empty(page.FindAll("#delete-menu")); // nothing on the page to act on
		Filter(page, "");

		Assert.Equal(["work-small.mp4"], Select(page));
		Assert.DoesNotContain("hidden by the filter", page.Markup);
	}

	[Fact]
	public void RemoveFromList_LeavesSelectedFilesHiddenByTheFilterAlone() {
		var (shown, hidden) = SeedShownAndHiddenGroup();
		var page = RenderPage();
		Select(page, KeepLargest);

		Filter(page, "holiday");
		Click(page, "Remove from list", "#selection-menu");
		Filter(page, "");

		Assert.DoesNotContain(scan.Duplicates, d => d.GroupId == shown);
		Assert.Equal(2, scan.Duplicates.Count(d => d.GroupId == hidden));
		Assert.Equal(["work-small.mp4"], Select(page));
	}

	[Theory]
	[InlineData("delete")]
	[InlineData("move")]
	[InlineData("link")]
	public void FileOperations_LeaveSelectedFilesHiddenByTheFilterAlone(string operation) {
		SeedShownAndHiddenGroup();
		string shownFile = folder.In("holiday-small.mp4"), hiddenFile = folder.In("work-small.mp4");
		string target = folder.In("moved");
		var page = RenderPage();
		Select(page, KeepLargest);
		Filter(page, "holiday");

		switch (operation) {
			case "delete":
				Click(page, "Delete permanently", "#delete-menu");
				Assert.Equal("Permanently delete 1 file?", page.Find(".dialog h3").TextContent);
				Click(page, "Delete permanently", ".dialog");
				break;
			case "move":
				Click(page, "Move to folder…", "#selection-menu");
				page.Find(".dialog input").Input(target);
				Click(page, "Move", ".dialog");
				break;
			case "link":
				Click(page, "Replace with links…", "#selection-menu");
				page.FindAll(".dialog input[type=radio]")[1].Change(true); // symlinks need extra rights on Windows
				Click(page, "Replace", ".dialog");
				break;
		}
		page.WaitForAssertion(() => Assert.StartsWith("1 file ", Text(page, ".toast")), TimeSpan.FromSeconds(20));
		Assert.Empty(page.FindAll(".toast.failed"));

		// The file on the page was handled...
		if (operation == "link") Assert.Equal("holiday-large.mp4", File.ReadAllText(shownFile));
		else Assert.False(File.Exists(shownFile));
		// ...the one the filter hides was not, and is still selected.
		Assert.Equal("work-small.mp4", File.ReadAllText(hiddenFile));
		// Waits: the operation ends on another thread, whose last render can still be running,
		// and then the filter is only applied after it.
		Filter(page, "");
		page.WaitForAssertion(() => Assert.Equal(["work-small.mp4"], Select(page)), TimeSpan.FromSeconds(20));
	}

	// === Hidden files are out of reach as well ===

	static void HideFile(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string name) =>
		Row(page, name).QuerySelectorAll(".row-menu button").Single(b => b.TextContent == "Hide file").Click();

	void SeedThree() {
		Guid group = Guid.NewGuid();
		SeedSized("a-best.mp4", group, 300, height: 2160);
		SeedSized("b-middle.mp4", group, 200);
		SeedSized("c-small.mp4", group, 100, height: 480);
	}

	[Theory]
	[InlineData("menu", 1)]
	[InlineData("invert", 2)]
	[InlineData("group checkbox", 2)]
	[InlineData("Keep best", 1)]
	[InlineData("x key", 1)]
	public async Task HiddenFile_IsNeverSelectedWithItsGroup(string how, int expected) {
		SeedThree();
		var page = RenderPage();
		HideFile(page, "c-small.mp4");
		Assert.Contains("1 file hidden.", page.Find(".hidden-files").TextContent);

		switch (how) {
			case "menu": Select(page, "Lowest quality"); break;
			case "invert": Select(page, "Invert selection"); break;
			case "group checkbox": page.Find(".group-head input").Change(true); break;
			case "Keep best": Click(page, "Keep best"); break;
			case "x key":
				await Key(page, "j");
				await Key(page, "x");
				break;
		}

		Assert.StartsWith(expected == 1 ? "1 file selected" : "2 files selected", Text(page, ".action-bar"));
		page.Find(".hidden-files button").Click();
		Assert.Equal(new[] { "a-best.mp4", "b-middle.mp4" }.TakeLast(expected), Select(page));
	}

	[Fact]
	public void HidingASelectedFile_DeselectsIt() {
		SeedThree();
		var page = RenderPage();
		Select(page, "Lowest quality");

		HideFile(page, "c-small.mp4");
		Assert.StartsWith("1 file selected", Text(page, ".action-bar"));
		Click(page, "Remove from list", "#selection-menu");

		Assert.Equal(["a-best.mp4", "c-small.mp4"], scan.Duplicates.Select(d => Path.GetFileName(d.Path)).Order());
	}

	[Fact]
	public void AllFilesHidden_TheGroupCheckboxIsNotTicked() {
		SeedThree();
		var page = RenderPage();
		foreach (string name in new[] { "a-best.mp4", "b-middle.mp4", "c-small.mp4" }) HideFile(page, name);

		Assert.False(page.Find(".group-head input").HasAttribute("checked"));
		Assert.Contains("3 files hidden", page.Find(".hidden-files").TextContent);
	}

	[Fact]
	public async Task SelectingAHiddenFileInTheMetadataWindow_BringsItBack() {
		// A tag that differs, or the window shows no table.
		MetadataLookup.Reader = path => FakeTags(path.Replace("c-small", "right"));
		try {
			SeedThree();
			var page = RenderPage();
			HideFile(page, "c-small.mp4");

			await OpenMetadata(page);
			page.FindAll(".metadata-table thead input").Single(i => i.GetAttribute("aria-label") == "Select c-small.mp4").Change(true);

			Assert.Contains("on", Row(page, "c-small.mp4").ClassList);
			Assert.Empty(page.FindAll(".hidden-files"));
		}
		finally { MetadataLookup.Reader = VDF.Core.Utils.FileMetadata.Read; }
	}

	[Fact]
	public async Task NumberKeys_FollowTheOrderOfTheRows() {
		SeedThree();
		scan.Duplicates.Single(d => d.Path.EndsWith("a-best.mp4")).SizeLong = 1;
		var page = RenderPage();
		Click(page, "Size", ".group-head"); // b, c, a
		HideFile(page, "b-middle.mp4");
		await Key(page, "j");

		await Key(page, "1");

		Assert.Equal(["c-small.mp4"], Select(page));
	}

	// === #926: Compare metadata ===

	static readonly Func<string, IReadOnlyList<VDF.Core.Utils.MetadataField>?> FakeTags = path => {
		VDF.Core.Utils.MetadataField C(string name, string value) => new(new(VDF.Core.Utils.MetadataSectionKind.Container), name, value);
		if (path.Contains("gone")) return null;
		string date = path.Contains("right") ? "2023-08-15T14:34:56+0200" : "2023-08-15T12:34:56";
		return new[] { C("creation_time", "2023-08-15T12:34:56Z"), C("com.apple.quicktime.creationdate", date) };
	};

	static async Task OpenMetadata(IRenderedComponent<VDF.Web.Components.Pages.Results> page) {
		// Await the click handler itself, not the first sight of the table: OpenMetadata renders
		// the table, then Blazor renders once more when the handler's task completes. A test that
		// finds an input between those two renders and then changes it hits an event handler id
		// the second render dropped (UnknownEventHandlerIdException, only under CPU load).
		await page.FindAll(".group-head button").First(b => b.TextContent == "Compare metadata").ClickAsync(new());
		Assert.NotEmpty(page.FindAll(".metadata-table"));
	}

	async Task<IRenderedComponent<VDF.Web.Components.Pages.Results>> OpenMetadataOfFirstGroup() {
		var page = RenderPage();
		await OpenMetadata(page);
		return page;
	}

	[Fact]
	public async Task Metadata_MarksTheOneCopyWithTheOtherDate() {
		MetadataLookup.Reader = FakeTags;
		try {
			Guid group = Guid.NewGuid();
			Seed("wrong1.mov", group);
			Seed("right.mov", group);
			Seed("wrong2.mov", group);

			var page = await OpenMetadataOfFirstGroup();

			Assert.Contains("1 of 2 fields differ", page.Find(".metadata-summary").TextContent);
			var row = Assert.Single(page.FindAll(".metadata-table tbody tr"), r => r.QuerySelector("th[scope=row]") != null);
			Assert.Equal("com.apple.quicktime.creationdate", row.QuerySelector("th")!.TextContent);
			var odd = Assert.Single(row.QuerySelectorAll("td.metadata-odd"));
			Assert.Contains("2023-08-15T14:34:56+0200", odd.TextContent);
			Assert.Contains("(differs)", odd.TextContent); // said to screen readers, not only colored
			Assert.Equal("Container", page.Find(".metadata-section th").TextContent);

			// Untick the filter: the shared creation_time shows too, unmarked.
			page.Find(".metadata-toolbar input").Change(false);
			Assert.Equal(2, page.FindAll(".metadata-table th[scope=row]").Count);
			Assert.Single(page.FindAll("td.metadata-odd"));
		}
		finally { MetadataLookup.Reader = VDF.Core.Utils.FileMetadata.Read; }
	}

	[Fact]
	public async Task Metadata_ColumnCheckbox_SelectsTheFileOnThePage_AndEscCloses() {
		MetadataLookup.Reader = FakeTags;
		try {
			Guid group = Guid.NewGuid();
			Seed("wrong1.mov", group);
			Seed("right.mov", group);
			Seed("gone.mov", group);

			var page = await OpenMetadataOfFirstGroup();

			var gone = page.FindAll(".metadata-table thead th").Single(th => th.TextContent.Contains("gone.mov"));
			Assert.Contains("file not available", gone.TextContent);
			page.FindAll(".metadata-table thead input").Single(i => i.GetAttribute("aria-label") == "Select wrong1.mov").Change(true);
			Assert.Equal(["wrong1.mov"], Names(page, ".file-row.on"));

			page.Find("#metadata-modal").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
			Assert.Empty(page.FindAll("#metadata-modal"));
		}
		finally { MetadataLookup.Reader = VDF.Core.Utils.FileMetadata.Read; }
	}

	// === Frames: which moment of a file is shown ===
	// Seeded entries are 60 seconds long.

	static string[] PaneFrames(IRenderedComponent<VDF.Web.Components.Pages.Results> page) =>
		page.FindAll(".compare-pane-img img").Select(i => i.GetAttribute("src")!).ToArray();

	[Fact]
	public void Previews_AskForTheMiddleSampledFrame() {
		// Used to be left to the server, which always answered with 10 percent of the file:
		// a frame the scan never looked at.
		scan.Settings.ThumbnailCount = 3;
		Guid group = Guid.NewGuid();
		Seed("a.mp4", group);
		Seed("b.mp4", group);

		var page = RenderPage();

		Assert.All(page.FindAll(".file-pic img"), img => {
			string url = img.GetAttribute("data-src")!;
			Assert.EndsWith("&w=480&q=85&t=30.00", url);
			// Written into the markup as "&amp;w=", the URL reached the browser undecoded:
			// the server saw parameters named "amp;w" and "amp;q" and ignored them.
			Assert.DoesNotContain("amp;", url);
		});
	}

	[Fact]
	public void Compare_StepsThroughTheSampledFrames() {
		scan.Settings.ThumbnailCount = 3;
		Guid group = Guid.NewGuid();
		Seed("a.mp4", group);
		Seed("b.mp4", group);
		var page = RenderPage();

		Click(page, "Compare");

		// Opens on the middle one of the three sampled frames (25/50/75 percent).
		Assert.Equal("Frame 2 / 3", page.Find(".compare-frame-count").TextContent);
		Assert.All(PaneFrames(page), src => Assert.EndsWith("&t=30.00", src));
		Assert.All(page.FindAll(".compare-frame-time"), t => Assert.Equal("00:00:30", t.TextContent));

		page.Find(".compare-frame-next").Click();

		Assert.Equal("Frame 3 / 3", page.Find(".compare-frame-count").TextContent);
		Assert.All(PaneFrames(page), src => Assert.EndsWith("&t=45.00", src));
		Assert.True(page.Find(".compare-frame-next").HasAttribute("disabled"));

		page.Find(".compare-frame-prev").Click();
		page.Find(".compare-frame-prev").Click();

		Assert.Equal("Frame 1 / 3", page.Find(".compare-frame-count").TextContent);
		Assert.All(PaneFrames(page), src => Assert.EndsWith("&t=15.00", src));
		Assert.True(page.Find(".compare-frame-prev").HasAttribute("disabled"));
	}

	[Fact]
	public void Compare_ArrowKeysStepAndEscapeCloses() {
		scan.Settings.ThumbnailCount = 3;
		Guid group = Guid.NewGuid();
		Seed("a.mp4", group);
		Seed("b.mp4", group);
		var page = RenderPage();
		Click(page, "Compare");

		page.Find("#compare-modal").KeyDown("ArrowRight");
		Assert.Equal("Frame 3 / 3", page.Find(".compare-frame-count").TextContent);

		// At the end: stays there instead of running out of the list.
		page.Find("#compare-modal").KeyDown("ArrowRight");
		Assert.Equal("Frame 3 / 3", page.Find(".compare-frame-count").TextContent);

		page.Find("#compare-modal").KeyDown("ArrowLeft");
		Assert.Equal("Frame 2 / 3", page.Find(".compare-frame-count").TextContent);

		page.Find("#compare-modal").KeyDown("Escape");
		Assert.Empty(page.FindAll("#compare-modal"));
	}

	[Fact]
	public void Compare_SwipeMode_StepsTheSameFrames() {
		scan.Settings.ThumbnailCount = 3;
		Guid group = Guid.NewGuid();
		Seed("a.mp4", group);
		Seed("b.mp4", group);
		var page = RenderPage();
		Click(page, "Compare");
		page.FindAll(".compare-mode-tabs button").Single(b => b.TextContent == "Swipe").Click();

		page.Find(".compare-frame-next").Click();

		Assert.EndsWith("&t=45.00", page.Find(".compare-swipe-img-a img").GetAttribute("src"));
		Assert.EndsWith("&t=45.00", page.Find(".compare-swipe-img-b img").GetAttribute("src"));
		Assert.Equal("A 00:00:45", page.Find(".compare-swipe-label.label-a").TextContent);
	}

	[Fact]
	public void Compare_WithOneSampledFrame_HasNothingToStepThrough() {
		scan.Settings.ThumbnailCount = 1;
		Guid group = Guid.NewGuid();
		Seed("a.mp4", group);
		Seed("b.mp4", group);
		var page = RenderPage();

		Click(page, "Compare");

		Assert.Empty(page.FindAll(".compare-frames"));
		Assert.All(PaneFrames(page), src => Assert.EndsWith("&t=30.00", src));
	}

	[Fact]
	public void Compare_PartialClip_ShowsTheSameMomentOfClipAndSource() {
		// A 60 second "clip" found 42 seconds into its source. Both files showed their own
		// 10 percent before, two unrelated moments, so a correct match looked wrong.
		scan.Settings.ThumbnailCount = 1;
		Guid group = Guid.NewGuid();
		var source = Seed("source.mp4", group, difference: 0f);
		source.Duration = TimeSpan.FromSeconds(600);
		Seed("clip.mp4", group, DuplicateFlags.PartialClip);
		var page = RenderPage();

		Click(page, "Compare");

		// Sorted by similarity: the source (100 percent) is A, the clip is B.
		Assert.Equal("Frame 2 / 3", page.Find(".compare-frame-count").TextContent);
		var frames = PaneFrames(page);
		Assert.Contains("source.mp4", frames[0]);
		Assert.EndsWith("&t=72.00", frames[0]); // 42 + 30
		Assert.EndsWith("&t=30.00", frames[1]);

		page.Find(".compare-frame-next").Click();

		frames = PaneFrames(page);
		Assert.EndsWith("&t=87.00", frames[0]); // 42 + 45
		Assert.EndsWith("&t=45.00", frames[1]);
	}

	// === CSV export ===

	[Fact]
	public void ExportCsv_MarksWhatIsSelectedInThisPage() {
		Guid group = Guid.NewGuid();
		Seed("keep.mp4", group);
		Seed("drop.mp4", group);
		string? csv = null;
		JSInterop.SetupVoid("vdf.downloadStream", inv => {
			Assert.Equal("vdf-results.csv", inv.Arguments[0]);
			var stream = ((Microsoft.JSInterop.DotNetStreamReference)inv.Arguments[1]!).Stream;
			csv = new StreamReader(stream).ReadToEnd();
			return true;
		}).SetVoidResult();

		var page = RenderPage();
		Row(page, "drop.mp4").Click();
		Click(page, "Export CSV", "#more-menu");

		Assert.NotNull(csv);
		string[] lines = csv!.TrimEnd().Split(Environment.NewLine);
		Assert.EndsWith(",IsImage,Checked,AudioLanguages,SubtitleLanguages", lines[0]);
		Assert.Equal("True", ResultsCsvTests.Field(lines[0], Assert.Single(lines, l => l.Contains("drop.mp4")), "Checked"));
		Assert.Equal("False", ResultsCsvTests.Field(lines[0], Assert.Single(lines, l => l.Contains("keep.mp4")), "Checked"));
	}

	// === Script calls the browser may no longer answer ===

	[Fact]
	public async Task KeyboardNavigation_SurvivesABrowserThatIsGone() {
		// Blazor Server: the tab can close or reconnect while a key press is on its way. The
		// scroll call then throws, and escaping the handler would end the whole circuit.
		Seed("a1.mp4", Guid.NewGuid());
		Seed("b1.mp4", Guid.NewGuid());
		JSInterop.SetupVoid("vdf.scrollToGroup", _ => true)
			.SetException(new Microsoft.JSInterop.JSDisconnectedException("circuit gone"));
		var page = RenderPage();

		foreach (string key in new[] { "j", "j", "k" }) await Key(page, key);

		// Down, down, up: back on the first group, and only there.
		Assert.Single(page.FindAll(".group.focused"));
		Assert.Contains("focused", page.FindAll(".group")[0].ClassList);
	}

	[Fact]
	public void CompareMode_SurvivesAFailingScript() {
		Guid group = Guid.NewGuid();
		Seed("a.mp4", group);
		Seed("b.mp4", group);
		JSInterop.SetupVoid("vdf.setCompareMode", _ => true)
			.SetException(new Microsoft.JSInterop.JSException("vdf is not defined"));
		var page = RenderPage();
		Click(page, "Compare");

		page.FindAll(".compare-mode-tabs button").Single(b => b.TextContent == "Swipe").Click();

		Assert.Contains("active", page.FindAll(".compare-mode-tabs button").Single(b => b.TextContent == "Swipe").ClassName);
	}
}
