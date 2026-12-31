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

using System.Collections.Concurrent;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using VDF.Core;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>#952: deleting single results was slow, above all on network shares.</summary>
public sealed class ResultsPathStatusTests : IDisposable {
	readonly string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vdf-status-" + Guid.NewGuid().ToString("N"))).FullName;

	public void Dispose() {
		try { Directory.Delete(folder, true); } catch { }
	}

	DuplicateItemVM Add(MainWindowVM vm, Guid group, string name, bool exists = true) {
		string path = Path.Combine(folder, name);
		if (exists)
			File.WriteAllBytes(path, new byte[16]);
		var item = new DuplicateItemVM(new DuplicateItem {
			Path = path, GroupId = group, Folder = folder, SizeLong = 16, Similarity = 100f,
			Duration = TimeSpan.FromSeconds(10), FrameSize = "1920x1080", FrameSizeInt = 1920 * 1080,
		});
		vm.Duplicates.Add(item);
		return item;
	}

	[Fact]
	public Task FileDeletedOutsideTheApp_IsShownAsDeletedAfterARebuild() => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var a = Add(vm, group, "a.mp4");
		Add(vm, group, "b.mp4");
		var late = Add(vm, group, "late.mp4", exists: false);
		vm.RebuildResultsList();
		Assert.Equal(2, OnDisk(vm));

		File.Delete(a.ItemInfo.Path);
		File.WriteAllBytes(late.ItemInfo.Path, new byte[16]);
		vm.RebuildResultsList();

		await vm.RememberedFilesCheck;
		Assert.True(Row(vm, a).IsTombstone);
		Assert.Contains(App.Lang["DupList.AlreadyDeleted"], Row(vm, a).AccessibleName);
		Assert.False(Row(vm, late).IsTombstone);
		vm.RebuildResultsList(); // looks for the missing file again, for the group's count too
		Assert.Equal(2, OnDisk(vm));
	});

	[Fact]
	public Task Rebuild_LeavesRememberedFilesToAnotherThread() => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var a = Add(vm, group, "a.mp4");
		Add(vm, group, "b.mp4");
		vm.RebuildResultsList();
		var threads = new ConcurrentBag<int>();
		using var gate = new ManualResetEventSlim();
		vm.RememberedFileExists = Gated(gate, _ => threads.Add(Environment.CurrentManagedThreadId));
		File.Delete(a.ItemInfo.Path);

		vm.RebuildResultsList();
		// Had the rebuild looked for itself, the file would be gone from the list already.
		Assert.False(Row(vm, a).IsTombstone);

		gate.Set();
		await vm.RememberedFilesCheck;
		Assert.True(Row(vm, a).IsTombstone);
		Assert.Equal(2, threads.Count);
		Assert.DoesNotContain(Environment.CurrentManagedThreadId, threads);
	});

	[Fact]
	public Task Check_WithNothingMissing_LeavesTheListAlone() => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		Add(vm, group, "a.mp4");
		Add(vm, group, "b.mp4");
		vm.RebuildResultsList();
		vm.RebuildResultsList();
		var rows = vm.ResultsRows.ToList();

		await vm.RememberedFilesCheck;

		Assert.Equal(rows, vm.ResultsRows);
	});

	[Fact]
	public Task RebuildsDuringACheck_CauseOneMoreCheck() => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var a = Add(vm, group, "a.mp4");
		Add(vm, group, "b.mp4");
		vm.RebuildResultsList();
		int calls = 0;
		using var gate = new ManualResetEventSlim();
		vm.RememberedFileExists = Gated(gate, _ => Interlocked.Increment(ref calls));

		for (int i = 0; i < 4; i++)
			vm.RebuildResultsList();
		File.Delete(a.ItemInfo.Path);
		gate.Set();
		await vm.RememberedFilesCheck;
		HeadlessUi.Pump();

		Assert.True(vm.RememberedFilesCheck.IsCompleted);
		// The running pass over two files, then one more for the rebuilds that came in meanwhile.
		Assert.Equal(4, calls);
		Assert.True(Row(vm, a).IsTombstone);
	});

	/// <summary>As a scan lists folders: only a network share gains from several requests at once.</summary>
	[Theory]
	[InlineData(true, -1, true)]
	[InlineData(true, 1, false)]
	[InlineData(false, -1, false)]
	public Task Check_AsksForSeveralFilesAtOnce_OnlyOnANetworkShare(bool network, int setting, bool several) => HeadlessUi.Run(async () => {
		int before = SettingsFile.Instance.MaxDegreeOfParallelism;
		try {
			SettingsFile.Instance.MaxDegreeOfParallelism = setting;
			var vm = new MainWindowVM();
			var group = Guid.NewGuid();
			var gone = Enumerable.Range(0, 40).Select(i => Add(vm, group, $"{i}.mp4")).Where((_, i) => i % 4 == 0).ToList();
			vm.RebuildResultsList();
			foreach (var item in gone) File.Delete(item.ItemInfo.Path);
			int active = 0;
			var atOnce = new ConcurrentBag<int>();
			vm.IsNetworkDrive = _ => network;
			vm.RememberedFileExists = path => {
				atOnce.Add(Interlocked.Increment(ref active));
				Thread.Sleep(10);
				Interlocked.Decrement(ref active);
				return File.Exists(path);
			};

			vm.RebuildResultsList();
			await vm.RememberedFilesCheck;

			Assert.Equal(40, atOnce.Count);
			Assert.InRange(atOnce.Max(), several ? 2 : 1, several ? 8 : 1);
			Assert.All(gone, item => Assert.True(Row(vm, item).IsTombstone));
		}
		finally {
			SettingsFile.Instance.MaxDegreeOfParallelism = before;
		}
	});

	[Theory]
	[InlineData(true)]  // replaced by another result set
	[InlineData(false)] // cleared
	public Task Check_OfResultsThatAreGone_IsNotApplied(bool replaced) => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var old = Add(vm, group, "a.mp4");
		Add(vm, group, "b.mp4");
		vm.RebuildResultsList();
		using var gate = new ManualResetEventSlim();
		vm.RememberedFileExists = Gated(gate);
		File.Delete(old.ItemInfo.Path);
		vm.RebuildResultsList();

		vm.Duplicates.Clear();
		if (replaced) {
			Add(vm, group, "c.mp4");
			Add(vm, group, "d.mp4");
		}
		vm.RebuildResultsList();
		var rows = vm.ResultsRows.ToList();
		gate.Set();
		await vm.RememberedFilesCheck;

		Assert.Equal(rows, vm.ResultsRows);
		Assert.True(old.IsSeenOnDisk);
	});

	[Fact]
	public Task Check_FinishingAfterARename_DoesNotShowTheFileAsDeleted() => HeadlessUi.Run(() => RenameResultTests.InOwnFolder(async _ => {
		var (_, vm) = HeadlessUi.Shell();
		var group = Guid.NewGuid();
		var item = Add(vm, group, "old-name.mp4");
		Add(vm, group, "other.mp4");
		using var gate = new ManualResetEventSlim();
		try {
			await vm.RememberedFilesCheck;
			vm.RebuildResultsList();
			vm.RememberedFileExists = Gated(gate);
			vm.RebuildResultsList(); // the check now holds the old path
			var rows = vm.ResultsRows.ToList();

			var rename = vm.RenameItem(item, Path.Combine(folder, "new-name.mp4"));
			Assert.False(item.IsSeenOnDisk); // a check that ends before the row has its new path is not applied either
			await rename;
			gate.Set(); // the old path is gone by now
			await vm.RememberedFilesCheck;

			Assert.Equal(rows, vm.ResultsRows);
			vm.RebuildResultsList();
			Assert.Equal(2, OnDisk(vm));
			await vm.RememberedFilesCheck;
		}
		finally {
			gate.Set();
			vm.RememberedFileExists = File.Exists;
			vm.Duplicates.Clear();
			vm.RebuildResultsList();
		}
	}));

	/// <summary>The badge would name a deleted file as the one to keep.</summary>
	[Fact]
	public Task BestFileGone_TheBadgeMovesToTheBestOneLeft() => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var items = new[] { 9000, 5000, 1000 }.Select(bitrate => {
			var item = Add(vm, group, $"{bitrate}.mp4");
			item.ItemInfo.BitRateKbs = bitrate;
			return item;
		}).ToList();
		var window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
		try {
			vm.RebuildResultsList();
			HeadlessUi.Pump();
			string best = App.Lang["Results.Row.Best"], deleted = App.Lang["DupList.AlreadyDeleted"];
			// What a screen reader gets, and the badge as shown.
			string Name(DuplicateItemVM item) => AutomationProperties.GetName(Container(window, item))!;
			bool Badge(DuplicateItemVM item) => Container(window, item).GetVisualDescendants().OfType<TextBlock>()
				.Any(t => t.Text == best && t.IsEffectivelyVisible);
			void AssertBest(DuplicateItemVM expected) {
				Assert.Equal(new[] { expected }, items.Where(i => Row(vm, i).IsBest));
				Assert.Equal(new[] { expected }, items.Where(Badge));
				Assert.Equal(new[] { expected }, items.Where(i => Name(i).Contains(best)));
			}
			async Task DeleteAndCheck(DuplicateItemVM item) {
				File.Delete(item.ItemInfo.Path);
				vm.RebuildResultsList();
				var rows = vm.ResultsRows.ToList();
				HeadlessUi.Pump();
				Assert.DoesNotContain(deleted, Name(item));
				await vm.RememberedFilesCheck;
				HeadlessUi.Pump();
				Assert.Equal(rows, vm.ResultsRows);
				Assert.Contains(deleted, Name(item));
			}
			AssertBest(items[0]);
			string? tooltip = Row(vm, items[0]).BestTooltip;
			Assert.Contains(App.Lang["QualityCriteria.Bitrate"], tooltip);

			using (var gate = new ManualResetEventSlim()) {
				vm.RememberedFileExists = Gated(gate);
				var check = DeleteAndCheck(items[0]);
				gate.Set();
				await check;
			}
			AssertBest(items[1]);
			Assert.Null(Row(vm, items[0]).BestTooltip);
			Assert.Equal(tooltip, Row(vm, items[1]).BestTooltip);
			items[1].Checked = true; // the name the view adds the checked state to is the new one
			Assert.Contains(best, Name(items[1]));
			Assert.Contains(App.Lang["Comparer.CheckedTag"], Name(items[1]));

			using (var gate = new ManualResetEventSlim()) {
				vm.RememberedFileExists = Gated(gate);
				File.Delete(items[2].ItemInfo.Path);
				var check = DeleteAndCheck(items[1]);
				gate.Set();
				await check;
			}
			// All gone: ranked among all of them again, as a rebuild does.
			AssertBest(items[0]);
			vm.RebuildResultsList();
			HeadlessUi.Pump();
			AssertBest(items[0]);
		}
		finally {
			window.Close();
		}
	});

	static ListBoxItem Container(Window window, DuplicateItemVM item) =>
		window.GetVisualDescendants().OfType<ListBoxItem>().Single(c => c.DataContext is ResultsItemRow row && row.Item == item);

	/// <summary>They decide what "delete checked" applies to.</summary>
	[Fact]
	public Task HighlightedRows_StayHighlighted_WhenACheckFindsAMissingFile() => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var items = new[] { "a.mp4", "b.mp4", "c.mp4" }.Select(name => Add(vm, group, name)).ToList();
		var window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
		using var gate = new ManualResetEventSlim();
		try {
			vm.RebuildResultsList();
			vm.RememberedFileExists = Gated(gate);
			File.Delete(items[1].ItemInfo.Path);
			vm.RebuildResultsList();
			HeadlessUi.Pump();
			var list = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "ResultsList");
			list.SelectedItems!.Add(Row(vm, items[0]));
			list.SelectedItems.Add(Row(vm, items[1]));
			Assert.Empty(NamesOfRowsShowing(window, App.Lang["DupList.AlreadyDeleted"]));

			gate.Set();
			await vm.RememberedFilesCheck;
			HeadlessUi.Pump();

			Assert.Equal(["b.mp4"], NamesOfRowsShowing(window, App.Lang["DupList.AlreadyDeleted"]));
			Assert.Equal([items[0], items[1]], vm.NewResultsSelectionProvider!().OrderBy(d => d.ItemInfo.Path, StringComparer.Ordinal));
		}
		finally {
			gate.Set();
			window.Close();
		}
	});

	/// <summary>The filter keeps the last copy from being deleted, so it does not go by what was there before.</summary>
	[Fact]
	public Task HideGroupsWithOneFileLeft_AlwaysLooksAtTheDisk() => HeadlessUi.Run(() => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		Add(vm, group, "last.mp4");
		var twin = Add(vm, group, "twin.mp4");
		vm.FilterHideGroupsWithOneFileLeft = true;
		vm.RebuildResultsList();
		Assert.Equal(2, OnDisk(vm));

		File.Delete(twin.ItemInfo.Path);
		vm.RebuildResultsList();

		Assert.Empty(vm.ResultsRows);
		Assert.True(vm.RememberedFilesCheck.IsCompleted);
	});

	[Fact]
	public Task ResultsThatAreGone_AreNotCheckedOnceMore() => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		Add(vm, group, "a.mp4");
		Add(vm, group, "b.mp4");
		vm.RebuildResultsList();
		int calls = 0;
		using var gate = new ManualResetEventSlim();
		vm.RememberedFileExists = Gated(gate, _ => Interlocked.Increment(ref calls));
		vm.RebuildResultsList();
		vm.RebuildResultsList(); // queues a second pass

		vm.Duplicates.Clear();
		vm.RebuildResultsList();
		gate.Set();
		await vm.RememberedFilesCheck;

		Assert.Equal(2, calls);
	});

	/// <summary>File.Exists, held back until the test opens the gate.</summary>
	static Func<string, bool> Gated(ManualResetEventSlim gate, Action<string>? seen = null) => path => {
		gate.Wait(TimeSpan.FromSeconds(30));
		seen?.Invoke(path);
		return File.Exists(path);
	};

	static int OnDisk(MainWindowVM vm) => vm.ResultsRows.OfType<ResultsGroupHeader>().Single().OnDiskCount;

	static ResultsItemRow Row(MainWindowVM vm, DuplicateItemVM item) =>
		vm.ResultsRows.OfType<ResultsItemRow>().Single(r => ReferenceEquals(r.Item, item));

	[Fact]
	public Task RowBadges_ShowOnlyOnTheMissingFile() => HeadlessUi.Run(() => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		Add(vm, group, "here.mp4");
		Add(vm, group, "gone.mp4", exists: false);
		var window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
		try {
			vm.RebuildResultsList();
			HeadlessUi.Pump();

			Assert.Equal(["gone.mp4"], NamesOfRowsShowing(window, App.Lang["DupList.AlreadyDeleted"]));
			Assert.Empty(NamesOfRowsShowing(window, App.Lang["DupList.Offline"]));
		}
		finally {
			window.Close();
		}
	});

	static List<string> NamesOfRowsShowing(Window window, string badge) => window.GetVisualDescendants().OfType<TextBlock>()
		.Where(t => t.Text == badge && t.IsEffectivelyVisible)
		.Select(t => Path.GetFileName(((ResultsItemRow)t.DataContext!).Item.ItemInfo.Path))
		.ToList();

	// The app changed (or tried to change) these files, so the next rebuild has to look again.
	[Fact]
	public Task FailedLinkReplacement_ForgetsWhatWasOnDisk() => HeadlessUi.Run(async () => {
		var (window, vm) = HeadlessUi.Shell();
		var group = Guid.NewGuid();
		var items = new[] { Add(vm, group, "one.mp4"), Add(vm, group, "two.mp4") };
		bool backup = SettingsFile.Instance.BackupAfterListChanged;
		SettingsFile.Instance.BackupAfterListChanged = false;
		try {
			vm.RebuildResultsList();
			Assert.All(items, i => Assert.True(i.IsSeenOnDisk));
			foreach (var item in items)
				item.Checked = true; // no file left to link to, so every replacement fails

			vm.CreateHardLinksForCheckedItemsCommand.Execute().Subscribe();
			MessageBoxView? Dialog() => window.OwnedWindows.OfType<MessageBoxView>().FirstOrDefault();
			await HeadlessUi.Until(() => Dialog() != null);
			var confirm = Dialog()!;
			confirm.Close((MessageBoxButtons?)MessageBoxButtons.Yes);
			await HeadlessUi.Until(() => Dialog() is { } d && d != confirm); // "completed with failures"
			Dialog()!.Close(null);
			HeadlessUi.Pump();

			Assert.All(items, i => Assert.False(i.IsSeenOnDisk));
		}
		finally {
			SettingsFile.Instance.BackupAfterListChanged = backup;
			vm.Duplicates.Clear();
		}
	});
}
