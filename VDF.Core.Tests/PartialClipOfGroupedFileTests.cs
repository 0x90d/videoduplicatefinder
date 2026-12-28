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
// #975: the partial clip pass left out every file that already had a duplicate, so a copy with
// an added intro was never found once the original had an ordinary copy too; and it left out
// pairs of nearly the same length, so a short intro was never found at all.

using System.Text;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

[Collection("DatabaseUtils")] // ScanForPartialDuplicates reads the shared static database
public class PartialClipOfGroupedFileTests : IDisposable {

	readonly List<FileEntry> added = new();
	readonly string root = Directory.CreateTempSubdirectory("vdf-partial-grouped-").FullName;

	public PartialClipOfGroupedFileTests() {
		// The pass saves its comparison cache in the database folder; keep it out of the real one.
		DatabaseUtils.CustomDatabaseFolder = root;
		DatabaseUtils.InvalidateDatabaseFolder();
	}

	public void Dispose() {
		foreach (var e in added)
			DatabaseUtils.Database.Remove(e);
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		try { Directory.Delete(root, recursive: true); } catch (Exception) { }
	}

	static uint[] Audio(int seed, int seconds) {
		var random = new Random(seed);
		return Enumerable.Range(0, seconds).Select(_ => (uint)random.NextInt64(1, uint.MaxValue)).ToArray();
	}

	/// <summary>A video with one fingerprint block per second.</summary>
	FileEntry Add(string name, uint[] audio, string folder = "f", double? seconds = null) {
		string dir = Path.Combine(root, folder);
		var entry = new FileEntry {
			_Path = Path.Combine(dir, name),
			Folder = dir,
			FileSize = 1,
			invalid = false,
			AudioFingerprint = audio,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(seconds ?? audio.Length) },
		};
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	static ScanEngine NewEngine() {
		var engine = new ScanEngine();
		engine.Settings.EnablePartialClipDetection = true;
		engine.Settings.PartialClipRequireVisualMatch = false; // no frame decoding in this test
		engine.ElapsedTimer.Start();
		return engine;
	}

	/// <summary>Files the visual pass has put into one group.</summary>
	static Guid Group(ScanEngine engine, params FileEntry[] files) {
		var id = Guid.NewGuid();
		foreach (var file in files)
			engine.Duplicates.Add(new DuplicateItem(file, 0.01f, id, DuplicateFlags.None));
		return id;
	}

	static DuplicateItem Item(ScanEngine engine, FileEntry file) => Assert.Single(engine.Duplicates, d => d.Path == file.Path);

	static readonly uint[] Film = Audio(1, 200);
	static uint[] WithIntro(int seconds) => Audio(2, seconds).Concat(Film).ToArray();

	[Theory]
	[InlineData(40)]
	[InlineData(5)] // the longer file is less than 5% longer
	public void CopyWithIntro_JoinsTheGroupOfItsOriginal(int intro) {
		var a = Add("a.mp4", Film);
		var b = Add("b.mp4", Film);
		var longer = Add("intro.mp4", WithIntro(intro));
		var engine = NewEngine();
		Group(engine, a, b);

		engine.ScanForPartialDuplicates();

		Assert.Equal(3, engine.Duplicates.Count);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.Equal(DuplicateFlags.None, Item(engine, longer).Flags);
		// Both copies start after the intro, so comparing any two files of the group lines up.
		foreach (var copy in new[] { a, b }) {
			Assert.True(Item(engine, copy).Flags.HasFlag(DuplicateFlags.PartialClip));
			Assert.Equal(TimeSpan.FromSeconds(intro), Item(engine, copy).PartialClipOffset);
		}
	}

	[Fact]
	public void ClipOfAGroupedFile_JoinsThatGroup() {
		var a = Add("a.mp4", Film);
		var b = Add("b.mp4", Film);
		var clip = Add("clip.mp4", Film[30..90]);
		var engine = NewEngine();
		var id = Group(engine, a, b);

		engine.ScanForPartialDuplicates();

		Assert.Equal(3, engine.Duplicates.Count);
		Assert.All(engine.Duplicates, d => Assert.Equal(id, d.GroupId));
		Assert.Equal(DuplicateFlags.None, Item(engine, a).Flags);
		Assert.Equal(DuplicateFlags.None, Item(engine, b).Flags);
		Assert.Equal(TimeSpan.FromSeconds(30), Item(engine, clip).PartialClipOffset);
		Assert.True(Item(engine, clip).Flags.HasFlag(DuplicateFlags.PartialClip));
	}

	[Fact]
	public void TwoGroups_BecomeOne_WhenOneFilmHoldsTheOther() {
		var a = Add("a.mp4", Film);
		var b = Add("b.mp4", Film);
		var x = Add("x.mp4", WithIntro(40));
		var y = Add("y.mp4", WithIntro(40));
		var engine = NewEngine();
		Group(engine, a, b);
		Group(engine, x, y);

		engine.ScanForPartialDuplicates();

		Assert.Equal(4, engine.Duplicates.Count);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.Equal(new[] { 40d, 40d, 0d, 0d }, new[] { a, b, x, y }.Select(f => Item(engine, f).PartialClipOffset.TotalSeconds));
		Assert.Equal(new[] { true, true, false, false }, new[] { a, b, x, y }.Select(f => Item(engine, f).Flags.HasFlag(DuplicateFlags.PartialClip)));
	}

	/// <summary>
	/// The clip sits in the original twice removed. Listing the middle file in two groups would let
	/// "keep one per group" delete it in one of them while the other counts on it.
	/// </summary>
	[Fact]
	public void ClipThatIsASourceItself_IsListedOnce_WithOffsetsInTheLongestFile() {
		var longest = Add("longest.mp4", WithIntro(40));
		var middle = Add("middle.mp4", Film);
		var engine = NewEngine();
		var videos = new List<FileEntry> { longest, middle, Add("clip.mp4", Film[30..90]) };
		engine.EmitPartialClipAssignments(videos, new() {
			(0, 1, 1f, 40d, Guid.NewGuid()),
			(1, 2, 1f, 30d, Guid.NewGuid()),
		}, DuplicateFlags.PartialClip, (_, _, _, _) => { });

		Assert.Equal(3, engine.Duplicates.Count);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.Equal(new[] { 0d, 40d, 70d }, videos.Select(f => Item(engine, f).PartialClipOffset.TotalSeconds));
	}

	[Fact]
	public void MatchBelow100Percent_IsWhatTheWholeGroupShows() {
		var a = Add("a.mp4", Film);
		var b = Add("b.mp4", Film);
		// 4 of 32 bits differ in every block: 87.5%.
		Add("intro.mp4", Audio(2, 40).Concat(Film.Select(v => v ^ 0xFu)).ToArray());
		var engine = NewEngine();
		Group(engine, a, b);

		engine.ScanForPartialDuplicates();

		Assert.Equal(3, engine.Duplicates.Count);
		Assert.Equal(87.5f, Item(engine, a).Similarity, 0.01f);
		Assert.Equal(87.5f, Item(engine, b).Similarity, 0.01f);
	}

	[Fact]
	public void UnrelatedVideo_LeavesTheGroupAlone() {
		var a = Add("a.mp4", Film);
		var b = Add("b.mp4", Film);
		Add("other.mp4", Audio(3, 210));
		var engine = NewEngine();
		var id = Group(engine, a, b);

		engine.ScanForPartialDuplicates();

		Assert.Equal(2, engine.Duplicates.Count);
		Assert.All(engine.Duplicates, d => Assert.Equal((id, DuplicateFlags.None), (d.GroupId, d.Flags)));
	}

	/// <summary>The longest copy has no audio; another file of the group has to stand for it.</summary>
	[Fact]
	public void GroupWhoseLongestFileIsSilent_IsStillCompared() {
		var silent = Add("silent.mp4", new uint[201]);
		var a = Add("a.mp4", Film);
		var longer = Add("intro.mp4", WithIntro(40));
		var engine = NewEngine();
		Group(engine, silent, a);

		engine.ScanForPartialDuplicates();

		Assert.Equal(3, engine.Duplicates.Count);
		Assert.Equal(Item(engine, longer).GroupId, Item(engine, silent).GroupId);
	}

	/// <summary>The kept copy shares its folder with the clip; the other copy does not, and that pair is allowed.</summary>
	[Theory]
	[InlineData(FolderMatchMode.DifferentFolderOnly, 3)]
	[InlineData(FolderMatchMode.None, 3)]
	public void DifferentFoldersOnly_FindsTheClipThroughTheCopyInAnotherFolder(FolderMatchMode mode, int expected) {
		var a = Add("a.mp4", Film, "one");
		var b = Add("b.mp4", Film[..199], "two");
		Add("clip.mp4", Film[30..90], "one");
		var engine = NewEngine();
		engine.Settings.FolderMatchMode = mode;
		Group(engine, a, b);

		engine.ScanForPartialDuplicates();

		Assert.Equal(expected, engine.Duplicates.Count);
	}

	/// <summary>A cached run over other groups must not take "in one group, not reported" for "no match".</summary>
	[Fact]
	public void PairThatWasInOneGroup_IsFoundFromTheCacheOnceItIsNot() {
		var a = Add("a.mp4", Film, "one");
		var b = Add("b.mp4", Film[..199], "two");
		var first = NewEngine();
		first.Settings.FolderMatchMode = FolderMatchMode.DifferentFolderOnly; // keeps both files of the group
		Group(first, a, b);
		first.ScanForPartialDuplicates();
		Assert.Equal(1, first.PartialPairsComputed);
		Assert.Equal(2, first.Duplicates.Count);

		var second = NewEngine();
		second.Settings.FolderMatchMode = FolderMatchMode.DifferentFolderOnly;
		second.ScanForPartialDuplicates();

		Assert.Equal(0, second.PartialPairsComputed);
		Assert.Equal(2, second.Duplicates.Count);
	}

	[Theory]
	[InlineData(true, 0)]
	[InlineData(false, 2)]
	public void HardLinks_AreNoClipsOfEachOther_WhenExcluded(bool exclude, int expected) {
		string dir = Directory.CreateDirectory(Path.Combine(root, "links")).FullName;
		File.WriteAllBytes(Path.Combine(dir, "a.mp4"), new byte[] { 1 });
		HardLinkUtils.CreateHardLink(Path.Combine(dir, "b.mp4"), Path.Combine(dir, "a.mp4"));
		Add("a.mp4", Film, "links");
		Add("b.mp4", Film, "links");
		var engine = NewEngine();
		engine.Settings.ExcludeHardLinks = exclude;

		engine.ScanForPartialDuplicates();

		Assert.Equal(expected, engine.Duplicates.Count);
	}

	[Theory]
	[InlineData(5, "5s")]
	[InlineData(0, "0s")]
	public void PairTest_AgreesWithTheScanOnNearlyEqualLengths(int intro, string offset) {
		var report = new StringBuilder();
		List<string> failures = new(), hints = new();
		var engine = NewEngine();

		bool detected = engine.TestPartialClipPair(report, Add("a.mp4", Film), Add("intro.mp4", WithIntro(intro)), failures, hints,
			similarity => $"{similarity * 100:0}%", seconds => $"{seconds:0}s");
		engine.ScanForPartialDuplicates();

		Assert.True(detected, report.ToString());
		Assert.Contains($"offset {offset}", report.ToString());
		Assert.Equal(2, engine.Duplicates.Count);
	}
}
