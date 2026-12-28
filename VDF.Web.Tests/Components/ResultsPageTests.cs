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
	readonly ScanService scan;
	readonly string folder = Directory.CreateTempSubdirectory("vdf-web-results-").FullName;

	public ResultsPageTests() {
		WebSettingsService.TestOverrideSettingsPath =
			Path.Combine(Path.GetTempPath(), $"VDF.WebTests.{Guid.NewGuid():N}.json");
		var webSettings = new WebSettingsService();
		scan = new ScanService(webSettings);
		Services.AddSingleton(webSettings);
		Services.AddSingleton(scan);
		JSInterop.Mode = JSRuntimeMode.Loose;
	}

	protected override void Dispose(bool disposing) {
		base.Dispose(disposing);
		scan.Dispose();
		try { Directory.Delete(folder, true); } catch (IOException) { }
		WebSettingsService.TestOverrideSettingsPath = null;
	}

	DuplicateItem Seed(string name, Guid group, DuplicateFlags flags = DuplicateFlags.None, float difference = 0.02f) {
		var item = new DuplicateItem(ScanServiceTests.MakeEntry(name), difference, group, flags) {
			PartialClipOffset = flags.HasFlag(DuplicateFlags.PartialClip) ? TimeSpan.FromSeconds(42) : TimeSpan.Zero,
			Duration = TimeSpan.FromSeconds(60), // the stream-less test entry leaves it at zero
		};
		scan.Engine.Duplicates.Add(item);
		return item;
	}

	IRenderedComponent<VDF.Web.Components.Pages.Results> RenderPage() =>
		Render<VDF.Web.Components.Pages.Results>();

	[Fact]
	public void NoDuplicates_ShowsTheEmptyStateInsteadOfTheToolbar() {
		var page = RenderPage();

		Assert.Contains("No duplicates found", page.Markup);
		Assert.Empty(page.FindAll(".results-toolbar"));
	}

	[Fact]
	public void Duplicates_RenderGroupedWithCountsAndCards() {
		Guid groupA = Guid.NewGuid();
		Guid groupB = Guid.NewGuid();
		Seed("a1.mp4", groupA);
		Seed("a2.mp4", groupA);
		Seed("b1.mp4", groupB);
		Seed("b2.mp4", groupB);
		Seed("b3.mp4", groupB);

		var page = RenderPage();

		Assert.Equal(2, page.FindAll(".dup-group").Count);
		Assert.Equal(5, page.FindAll(".dup-card").Count);
		Assert.Contains("2 group(s), 5 file(s)", page.Markup);
	}

	[Fact]
	public void AiAndPartialClipMatches_ShowTheirBadges() {
		Guid group = Guid.NewGuid();
		Seed("source.mp4", group);
		Seed("union-ai.mp4", group, DuplicateFlags.AiMatched);
		Seed("clip.mp4", group, DuplicateFlags.PartialClip | DuplicateFlags.AiMatched);

		var page = RenderPage();

		// Two AI-matched items, one of them additionally a partial clip with its offset.
		Assert.Equal(2, page.FindAll(".badge-ai-matched").Count);
		var partialBadge = Assert.Single(page.FindAll(".badge-partial-clip"));
		Assert.Contains("partial clip", partialBadge.TextContent);
		Assert.Contains("@ 00:00:42", partialBadge.TextContent);
	}

	// #899: a card lists the audio and subtitle languages, and only when there are any.
	[Fact]
	public void VideoCards_ShowTrackLanguages_WhenTheFileHasThem() {
		Guid group = Guid.NewGuid();
		var tagged = Seed("tagged.mkv", group);
		tagged.AudioLanguages = "GER, ENG";
		tagged.SubtitleLanguages = "GER";
		Seed("plain.mp4", group);

		var page = RenderPage();

		string LabelsOf(string name) => string.Join("|", page.FindAll(".dup-card")
			.Single(c => c.TextContent.Contains(name)).QuerySelectorAll(".meta-row")
			.Select(r => r.TextContent.Trim().Replace("\n", " ")));
		var taggedCard = page.FindAll(".dup-card").Single(c => c.TextContent.Contains("tagged.mkv"));
		var rows = taggedCard.QuerySelectorAll(".meta-row")
			.ToDictionary(r => r.QuerySelector(".meta-label")!.TextContent, r => r.QuerySelector(".meta-value")!.TextContent.Trim());
		Assert.Equal("GER, ENG", rows["Audio"]);
		Assert.Equal("GER", rows["Subs"]);
		Assert.DoesNotContain("Audio", LabelsOf("plain.mp4"));
		Assert.DoesNotContain("Subs", LabelsOf("plain.mp4"));
	}

	// === #973: the Select menu ===

	DuplicateItem SeedSized(string name, Guid group, long size, int height = 1080, DuplicateFlags flags = DuplicateFlags.None, bool deleted = false) {
		var item = Seed(name, group, flags);
		item.Path = Path.Combine(folder, name);
		if (!deleted) File.WriteAllText(item.Path, name);
		item.SizeLong = size;
		item.FrameSizeInt = height;
		item.Format = "h264";
		return item;
	}

	/// <summary>Picks entries of the Select menu one after the other; returns the names of the selected files.</summary>
	static string[] Select(IRenderedComponent<VDF.Web.Components.Pages.Results> page, params string[] entries) {
		foreach (string entry in entries) {
			page.FindAll(".dropdown-wrap > button").Single(b => b.TextContent.StartsWith("Select")).Click();
			page.FindAll(".dropdown-menu button").Single(b => b.TextContent == entry).Click();
		}
		return page.FindAll(".dup-card.selected").Select(c => c.QuerySelector(".card-filename")!.TextContent.Trim()).Order(StringComparer.Ordinal).ToArray();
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

	static void UseDatabaseFolder(string? path) {
		VDF.Core.Utils.DatabaseUtils.CustomDatabaseFolder = path;
		VDF.Core.Utils.DatabaseUtils.InvalidateDatabaseFolder(); // it is remembered after the first use
	}

	static void Filter(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string text) =>
		page.Find(".search-box").Input(text);

	static void ClickButton(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string text) =>
		page.FindAll("button").First(b => b.TextContent.Trim() == text).Click();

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
		Assert.Contains("0 selected (0 B)", page.Find(".result-count").TextContent);
		Assert.Contains("+ 1 hidden by the filter", page.Find(".result-count").TextContent);
		Assert.Empty(page.FindAll(".action-group")); // nothing on the page to act on
		Filter(page, "");

		Assert.Equal(["work-small.mp4"], Select(page));
		Assert.Empty(page.FindAll(".hidden-selection"));
	}

	[Fact]
	public void RemoveFromList_LeavesSelectedFilesHiddenByTheFilterAlone() {
		var (shown, hidden) = SeedShownAndHiddenGroup();
		var page = RenderPage();
		Select(page, KeepLargest);

		Filter(page, "holiday");
		ClickButton(page, "Remove from list");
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
		// These write the scan database: never the developer's own.
		UseDatabaseFolder(Directory.CreateDirectory(Path.Combine(folder, "db")).FullName);
		try {
			SeedShownAndHiddenGroup();
			string shownFile = Path.Combine(folder, "holiday-small.mp4"), hiddenFile = Path.Combine(folder, "work-small.mp4");
			string target = Path.Combine(folder, "moved");
			var page = RenderPage();
			Select(page, KeepLargest);
			Filter(page, "holiday");

			switch (operation) {
				case "delete":
					ClickButton(page, "Delete permanently");
					Assert.Contains("Permanently delete 1 file(s)?", string.Join(' ', page.Find(".confirm-panel").TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
					ClickButton(page, "Confirm");
					break;
				case "move":
					ClickButton(page, "Move to folder…");
					page.Find(".action-panel input").Change(target);
					ClickButton(page, "Move 1 file(s)");
					break;
				case "link":
					ClickButton(page, "Replace with links…");
					page.FindAll(".action-panel input[type=radio]")[1].Change(true); // symlinks need extra rights on Windows
					ClickButton(page, "Create links for 1 file(s)");
					break;
			}
			page.WaitForAssertion(() => Assert.Contains("1 file(s)", page.Find(".info-box").TextContent), TimeSpan.FromSeconds(20));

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
		finally { UseDatabaseFolder(null); }
	}

	// === Hidden cards (the eye button) are out of reach as well ===

	static AngleSharp.Dom.IElement Card(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string name) =>
		page.FindAll(".dup-card").Single(c => c.QuerySelector(".card-filename")!.TextContent.Trim() == name);

	static void HideCard(IRenderedComponent<VDF.Web.Components.Pages.Results> page, string name) =>
		Card(page, name).QuerySelector(".card-hide")!.Click();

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
	[InlineData("card menu", 2)]
	[InlineData("Keep Best", 1)]
	[InlineData("x key", 1)]
	public void HiddenCard_IsNeverSelectedWithItsGroup(string how, int expected) {
		SeedThree();
		var page = RenderPage();
		HideCard(page, "c-small.mp4");

		switch (how) {
			case "menu": Select(page, "Lowest quality"); break;
			case "invert": Select(page, "Invert selection"); break;
			case "group checkbox": page.Find(".group-select-all input").Change(true); break;
			case "card menu":
				Card(page, "a-best.mp4").ContextMenu();
				page.FindAll(".ctx-menu button").Single(b => b.TextContent.Trim() == "Select group").Click();
				break;
			case "Keep Best": ClickButton(page, "Keep Best"); break;
			case "x key":
				page.Find(".results-toolbar").KeyDown("j");
				page.Find(".results-toolbar").KeyDown("x");
				break;
		}

		Assert.Contains(expected + " selected", page.Find(".result-count").TextContent);
		page.Find(".hidden-indicator").Click();
		Assert.Equal(new[] { "a-best.mp4", "b-middle.mp4" }.TakeLast(expected), Select(page));
	}

	[Fact]
	public void HidingASelectedCard_DeselectsIt() {
		SeedThree();
		var page = RenderPage();
		Select(page, "Lowest quality");

		HideCard(page, "c-small.mp4");
		Assert.Contains("1 selected", page.Find(".result-count").TextContent);
		ClickButton(page, "Remove from list");

		Assert.Equal(["a-best.mp4", "c-small.mp4"], scan.Duplicates.Select(d => Path.GetFileName(d.Path)).Order());
	}

	[Fact]
	public void AllCardsHidden_TheGroupCheckboxIsNotTicked() {
		SeedThree();
		var page = RenderPage();
		foreach (string name in new[] { "a-best.mp4", "b-middle.mp4", "c-small.mp4" }) HideCard(page, name);

		Assert.False(page.Find(".group-select-all input").HasAttribute("checked"));
		Assert.Contains("+3 hidden", page.Find(".hidden-indicator").TextContent);
	}

	[Fact]
	public async Task SelectingAHiddenCardInTheMetadataWindow_BringsItBack() {
		// A tag that differs, or the window shows no table.
		MetadataLookup.Reader = path => FakeTags(path.Replace("c-small", "right"));
		try {
			SeedThree();
			var page = RenderPage();
			HideCard(page, "c-small.mp4");

			await page.Find(".metadata-btn").ClickAsync(new());
			page.FindAll(".metadata-table thead input").Single(i => i.GetAttribute("aria-label") == "Select c-small.mp4").Change(true);

			Assert.Contains("selected", Card(page, "c-small.mp4").ClassName);
			Assert.Empty(page.FindAll(".hidden-indicator"));
		}
		finally { MetadataLookup.Reader = VDF.Core.Utils.FileMetadata.Read; }
	}

	[Fact]
	public void NumberKeys_FollowTheOrderOfTheCards() {
		SeedThree();
		scan.Duplicates.Single(d => d.Path.EndsWith("a-best.mp4")).SizeLong = 1;
		var page = RenderPage();
		page.Find(".group-sort").Change("size"); // b, c, a
		HideCard(page, "b-middle.mp4");
		page.Find(".results-toolbar").KeyDown("j");

		page.Find(".results-toolbar").KeyDown("1");

		Assert.Equal(["c-small.mp4"], Select(page));
	}

	// === #926: Compare metadata ===

	static readonly Func<string, IReadOnlyList<VDF.Core.Utils.MetadataField>?> FakeTags = path => {
		VDF.Core.Utils.MetadataField C(string name, string value) => new(new(VDF.Core.Utils.MetadataSectionKind.Container), name, value);
		if (path.Contains("gone")) return null;
		string date = path.Contains("right") ? "2023-08-15T14:34:56+0200" : "2023-08-15T12:34:56";
		return new[] { C("creation_time", "2023-08-15T12:34:56Z"), C("com.apple.quicktime.creationdate", date) };
	};

	async Task<IRenderedComponent<VDF.Web.Components.Pages.Results>> OpenMetadataOfFirstGroup() {
		var page = RenderPage();
		// Await the click handler itself, not the first sight of the table: OpenMetadata renders
		// the table, then Blazor renders once more when the handler's task completes. A test that
		// finds an input between those two renders and then changes it hits an event handler id
		// the second render dropped (UnknownEventHandlerIdException, only under CPU load).
		await page.Find(".metadata-btn").ClickAsync(new());
		Assert.NotEmpty(page.FindAll(".metadata-table"));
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
			Assert.Contains("1 selected", page.Markup);
			Assert.Contains("selected", page.FindAll(".dup-card").Single(c => c.TextContent.Contains("wrong1.mov")).ClassName);

			page.Find("#metadata-modal").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
			Assert.Empty(page.FindAll("#metadata-modal"));
		}
		finally { MetadataLookup.Reader = VDF.Core.Utils.FileMetadata.Read; }
	}

	[Fact]
	public void Metadata_OpensFromTheCardMenu() {
		MetadataLookup.Reader = FakeTags;
		try {
			Guid group = Guid.NewGuid();
			Seed("wrong1.mov", group);
			Seed("right.mov", group);
			Seed("wrong2.mov", group);
			var page = RenderPage();

			page.FindAll(".dup-card").Single(c => c.TextContent.Contains("right.mov")).ContextMenu();
			page.FindAll(".ctx-menu button").Single(b => b.TextContent == "Compare metadata").Click();

			page.WaitForAssertion(() => Assert.Single(page.FindAll("td.metadata-odd")));
			Assert.Empty(page.FindAll(".ctx-menu"));
		}
		finally { MetadataLookup.Reader = VDF.Core.Utils.FileMetadata.Read; }
	}

	// === Frames: which moment of a file is shown ===
	// Seeded entries are 60 seconds long.

	static string[] PaneFrames(IRenderedComponent<VDF.Web.Components.Pages.Results> page) =>
		page.FindAll(".compare-pane-img img").Select(i => i.GetAttribute("src")!).ToArray();

	[Fact]
	public void Cards_AskForTheMiddleSampledFrame() {
		// Used to be left to the server, which always answered with 10 percent of the file:
		// a frame the scan never looked at.
		scan.Settings.ThumbnailCount = 3;
		Guid group = Guid.NewGuid();
		Seed("a.mp4", group);
		Seed("b.mp4", group);

		var page = RenderPage();

		Assert.All(page.FindAll(".card-thumb img"), img => {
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

		page.Find(".compare-btn").Click();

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
		page.Find(".compare-btn").Click();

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
		page.Find(".compare-btn").Click();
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

		page.Find(".compare-btn").Click();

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

		page.Find(".compare-btn").Click();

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

	[Fact]
	public void UnflaggedItems_ShowNoBadges() {
		Guid group = Guid.NewGuid();
		Seed("plain1.mp4", group);
		Seed("plain2.mp4", group);

		var page = RenderPage();

		Assert.Empty(page.FindAll(".badge-ai-matched"));
		Assert.Empty(page.FindAll(".badge-partial-clip"));
	}

	// === CSV export ===

	[Fact]
	public void ExportCsv_MarksWhatIsSelectedInThisPage() {
		// The export used to be a stateless endpoint with no way to know the selection,
		// which lives in the page (one per tab), so the CSV had no Checked column at all.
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
		page.FindAll(".dup-card").Single(c => c.TextContent.Contains("drop.mp4"))
			.QuerySelector(".card-check input")!.Change(true);
		page.FindAll("button").Single(b => b.TextContent == "Export CSV").Click();

		Assert.NotNull(csv);
		string[] lines = csv!.TrimEnd().Split(Environment.NewLine);
		Assert.EndsWith(",IsImage,Checked,AudioLanguages,SubtitleLanguages", lines[0]);
		Assert.Equal("True", ResultsCsvTests.Field(lines[0], Assert.Single(lines, l => l.Contains("drop.mp4")), "Checked"));
		Assert.Equal("False", ResultsCsvTests.Field(lines[0], Assert.Single(lines, l => l.Contains("keep.mp4")), "Checked"));
	}

	// === Script calls the browser may no longer answer ===

	[Fact]
	public void KeyboardNavigation_SurvivesABrowserThatIsGone() {
		// Blazor Server: the tab can close or reconnect while a key press is on its way. The
		// scroll call then throws, and escaping the handler would end the whole circuit.
		Seed("a1.mp4", Guid.NewGuid());
		Seed("b1.mp4", Guid.NewGuid());
		JSInterop.SetupVoid("vdf.scrollToGroup", _ => true)
			.SetException(new Microsoft.JSInterop.JSDisconnectedException("circuit gone"));
		var page = RenderPage();

		page.Find(".results-toolbar").KeyDown("j");
		page.Find(".results-toolbar").KeyDown("j");
		page.Find(".results-toolbar").KeyDown("k");

		// Down, down, up: back on the first group, and only there.
		Assert.Single(page.FindAll(".dup-group.focused"));
		Assert.Contains("focused", page.FindAll(".dup-group")[0].ClassName);
	}

	[Fact]
	public void CompareMode_SurvivesAFailingScript() {
		Guid group = Guid.NewGuid();
		Seed("a.mp4", group);
		Seed("b.mp4", group);
		JSInterop.SetupVoid("vdf.setCompareMode", _ => true)
			.SetException(new Microsoft.JSInterop.JSException("vdf is not defined"));
		var page = RenderPage();
		page.Find(".compare-btn").Click();

		page.FindAll(".compare-mode-tabs button").Single(b => b.TextContent == "Swipe").Click();

		Assert.Contains("active", page.FindAll(".compare-mode-tabs button").Single(b => b.TextContent == "Swipe").ClassName);
	}
}
