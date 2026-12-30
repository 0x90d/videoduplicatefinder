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

using System.Globalization;
using VDF.Core;
using VDF.Core.ViewModels;
using VDF.Web.Services;

namespace VDF.Web.Tests.Services;

public class ResultListTests {
	static readonly DateTimeOffset Now = DateTimeOffset.Now;

	static DuplicateItem Item(string name, Guid group, long size = 100, float difference = 0) =>
		new(ScanServiceTests.MakeEntry(name), difference, group, DuplicateFlags.None) { SizeLong = size };
	static (ResultList List, DuplicateItem A, DuplicateItem B, DuplicateItem C) Three() {
		var list = new ResultList();
		Guid group = Guid.NewGuid();
		var (a, b, c) = (Item("a.mp4", group, difference: 0.01f), Item("b.mp4", group, difference: 0.02f), Item("c.mp4", group, difference: 0.03f));
		list.Set([a, b, c], Now);
		return (list, a, b, c);
	}

	[Fact]
	public void GroupsAreNumberedByWhatTheyFree_AndKeepTheirNumbers() {
		var list = new ResultList();
		Guid small = Guid.NewGuid(), large = Guid.NewGuid();
		list.Set([Item("s1.mp4", small, 10), Item("s2.mp4", small, 5), Item("l1.mp4", large, 900), Item("l2.mp4", large, 700)], Now);

		Assert.Equal([(1, large, 1600L, 700L), (2, small, 15L, 5L)], list.Groups.Select(g => (g.Number, g.Id, g.TotalSize, g.Savings)));
		list.Remove(list.Groups[0].Files);
		Assert.Equal(2, Assert.Single(list.Groups).Number);
	}

	[Fact]
	public void Undo_BringsBackWhatWasRemoved_AndNothingThatWasDeletedSince() {
		var (list, a, b, c) = Three();
		list.Select(s => s.Add(a));

		var removedA = list.Remove([a]);
		Assert.Empty(list.Selected);
		var removedB = list.Remove([b]); // c alone is no group: it goes too
		Assert.Empty(list.Groups);

		Assert.True(list.Undo(removedB));
		Assert.Equal([b, c], list.Files);
		Assert.True(list.Undo(removedA));
		Assert.Equal([a, b, c], list.Files);
		Assert.Equal([a], list.Selected);

		list.Set([a, b, c], Now);
		Assert.False(list.Undo(removedA)); // from another scan
	}

	[Fact]
	public void AFileRemovedInAnotherTab_CannotBeTicked() {
		var (list, a, _, _) = Three();
		list.Remove([a]);

		list.Select(s => s.Add(a));

		Assert.Empty(list.Selected);
	}

	[Fact]
	public void PagesCanDrawWhileFilesAreRemoved() {
		var list = new ResultList();
		var items = Enumerable.Range(0, 2000).SelectMany(_ => {
			Guid group = Guid.NewGuid();
			return Enumerable.Range(0, 3).Select(i => Item($"{group}-{i}.mp4", group));
		}).ToList();
		list.Set(items, Now);
		using var stop = new CancellationTokenSource();
		var drawing = Task.Run(() => {
			do {
				Assert.All(list.Groups, g => Assert.True(g.Files.Count > 1));
				Assert.All(list.Files.Where(list.Selected.Contains), f => Assert.NotNull(f.Path));
			} while (!stop.IsCancellationRequested);
		});

		foreach (var batch in items.Chunk(100)) {
			list.Select(s => s.UnionWith(batch));
			list.Remove(batch.Take(50));
		}
		stop.Cancel();

		drawing.GetAwaiter().GetResult();
		Assert.All(list.Selected, f => Assert.Contains(f, list.Files));
	}

	[Theory]
	[InlineData("total", "big,many,similar")]
	[InlineData("count", "many,big,similar")]
	[InlineData("similarity", "similar,big,many")]
	[InlineData("path", "big,many,similar")]
	[InlineData("waste", "many,big,similar")]
	[InlineData("date", "similar,many,big")]
	public void GroupSorts(string sort, string expected) {
		var ids = new Dictionary<string, Guid> { ["big"] = Guid.NewGuid(), ["many"] = Guid.NewGuid(), ["similar"] = Guid.NewGuid() };
		DuplicateItem In(string group, int n, long size, float difference, int year) {
			var item = Item($"{group}/{n}.mp4", ids[group], size, difference);
			item.DateCreated = new DateTime(year, 1, 1);
			return item;
		}
		var list = new ResultList();
		list.Set([In("big", 1, 1000, 0.05f, 2020), In("big", 2, 100, 0.05f, 2020),
			In("many", 1, 200, 0.09f, 2021), In("many", 2, 200, 0.09f, 2021), In("many", 3, 200, 0.09f, 2021),
			In("similar", 1, 50, 0, 2022), In("similar", 2, 50, 0, 2022)], Now);

		var sorted = ResultOrder.Groups(list.Groups, "", sort, null);

		Assert.Equal(expected, string.Join(',', sorted.Select(g => ids.Single(i => i.Value == g.Id).Key)));
	}

	// A group is as similar as its least similar file, in the number the page writes for it.
	[Theory]
	[InlineData(0f, "almost,exact,far,mixed,near")]
	[InlineData(80f, "almost,exact,far,mixed,near")]
	[InlineData(90f, "almost,exact,mixed,near")]
	[InlineData(95f, "almost,exact,near")] // 94.96 is written as 95
	[InlineData(95.1f, "almost,exact")]
	[InlineData(99.9f, "almost,exact")]
	[InlineData(100f, "exact")] // 99.97 is not 100
	public void MinimumSimilarity(float atLeast, string expected) {
		var ids = new[] { "exact", "almost", "near", "mixed", "far" }.ToDictionary(name => name, _ => Guid.NewGuid());
		DuplicateItem In(string group, int n, float difference) => Item($"{group}/{n}.mp4", ids[group], difference: difference);
		var list = new ResultList();
		list.Set([In("exact", 1, 0), In("exact", 2, 0),
			In("almost", 1, 0), In("almost", 2, 0.0003f),
			In("near", 1, 0.0504f), In("near", 2, 0.0504f),
			In("mixed", 1, 0), In("mixed", 2, 0.08f),
			In("far", 1, 0.2f), In("far", 2, 0.2f)], Now);

		var shown = ResultOrder.Groups(list.Groups, "", "waste", null, atLeast);

		Assert.Equal(expected, string.Join(',', shown.Select(g => ids.Single(i => i.Value == g.Id).Key).Order(StringComparer.Ordinal)));
	}

	[Theory]
	[InlineData(null, 0f)]
	[InlineData("", 0f)]
	[InlineData("95", 95f)]
	[InlineData("96.5", 96.5f)]
	[InlineData("no number", 0f)]
	[InlineData("-3", 0f)]
	[InlineData("NaN", 0f)]
	[InlineData("150", 100f)]
	public void TypedSimilarity(string? typed, float expected) =>
		Assert.Equal(expected, ResultOrder.ParseSimilarity(typed));

	[Theory]
	[InlineData("holiday", true)]
	[InlineData("HOLIDAY", true)]
	[InlineData("*.mkv", false)]
	[InlineData("hol*mp?", true)]
	[InlineData(@"videos\holiday", true)]
	[InlineData(@"videos\*.mp4", true)] // #864: a backslash is no escape character here
	public void Filter(string filter, bool expected) =>
		Assert.Equal(expected, ResultOrder.Matches(@"D:\videos\holiday.mp4", filter));

	// The page is English; a server in Germany must not write "1.240" for 1,240 or "1,5" for 1.5.
	[Fact]
	public void TextsDoNotDependOnTheLanguageOfTheServer() {
		var before = CultureInfo.CurrentCulture;
		CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
		try {
			Assert.Equal("1,240 files", ResultText.Count(1240, "file"));
			Assert.Equal("1 match", ResultText.Count(1, "match"));
			Assert.Equal("2 matches", ResultText.Count(2, "match"));
			Assert.Equal(["0 B", "2 KB", "1.5 MB", "150 MB", "1.5 GB", "2.00 TB", "?"],
				new[] { 0, 2048, 3 << 19, 150 << 20, 3L << 29, 2L << 40, -1 }.Select(ResultText.Size));
			Assert.Equal("99.9", ResultText.Similarity(99.97f));
			Assert.Equal("100", ResultText.Similarity(100f));
			Assert.Equal("96.4", ResultText.Similarity(96.42f));
			Assert.Equal(96.5f, ResultOrder.ParseSimilarity("96.5")); // the browser sends a point
			Assert.Equal("26:03:04", ResultText.Time(new TimeSpan(26, 3, 4)));
			Assert.Equal("2:05", ResultText.Time(TimeSpan.FromSeconds(125)));
			Assert.Equal("28 December", ResultText.LongDay(new DateTime(DateTime.UtcNow.Year, 12, 28, 12, 0, 0, DateTimeKind.Utc)));
			Assert.Equal("about 3 min left", ResultText.Remaining(TimeSpan.FromSeconds(185)));
			Assert.Equal("", ResultText.Remaining(TimeSpan.Zero));
		}
		finally { CultureInfo.CurrentCulture = before; }
	}

	[Fact]
	public void Values_ShowTheDifferenceToTheBestFile() {
		Guid group = Guid.NewGuid();
		DuplicateItem Video(string name, string frame, int seconds, decimal kbps, long size, float fps) =>
			new() { Path = name, GroupId = group, FrameSize = frame, Duration = TimeSpan.FromSeconds(seconds), BitRateKbs = kbps, SizeLong = size, Fps = fps };
		// 1000x2000 has more pixels than 1920x1000 though width + height says otherwise for others.
		var best = Video("a", "1920x1080", 125, 8000, 4 << 20, 25);
		var small = Video("b", "960x540", 60, 2000, 2 << 20, float.NaN);
		var metrics = new GroupMetrics([best, small]);

		Assert.Equal(new MetricValue("1920\u00d71080", null, "hi"), metrics.Resolution(best));
		Assert.Equal(new MetricValue("960\u00d7540", "-75%", "lo"), metrics.Resolution(small));
		Assert.Equal(new MetricValue("1:00", "\u22121:05", "lo"), metrics.Duration(small));
		Assert.Equal(new MetricValue("2,000 kbps", "-75%", "lo"), metrics.BitRate(small));
		// The smallest is the best one, but a large file is no worse for it.
		Assert.Equal(new MetricValue("4.0 MB", "+100%", ""), metrics.Size(best));
		Assert.Null(metrics.Fps(small).Delta);

		var alike = new GroupMetrics([best, best]);
		Assert.All([alike.Resolution(best), alike.Duration(best), alike.BitRate(best), alike.Size(best), alike.Fps(best)],
			v => Assert.Equal((null, ""), (v.Delta, v.Class)));
	}
}
