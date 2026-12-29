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

		await HeadlessUi.Until(() => Row(vm, a).IsTombstone);
		await vm.RememberedFilesCheck;
		Assert.False(Row(vm, late).IsTombstone);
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
		Assert.Equal(2, OnDisk(vm));

		gate.Set();
		await vm.RememberedFilesCheck;
		Assert.Equal(1, OnDisk(vm));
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
		File.Delete(a.ItemInfo.Path); // also: the rebuild a check causes starts no further one
		gate.Set();
		await vm.RememberedFilesCheck;
		HeadlessUi.Pump();

		Assert.True(vm.RememberedFilesCheck.IsCompleted);
		// The running pass over two files, then one more for the rebuilds that came in meanwhile.
		Assert.Equal(4, calls);
		Assert.Equal(1, OnDisk(vm));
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
			Assert.Equal(30, OnDisk(vm));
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
	public Task Check_FinishingWhileBusy_IsAppliedAfterwards() => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var a = Add(vm, group, "a.mp4");
		Add(vm, group, "b.mp4");
		vm.RebuildResultsList();
		File.Delete(a.ItemInfo.Path);
		bool looked = false;
		vm.RememberedFileExists = p => { bool found = File.Exists(p); looked = true; return found; };
		vm.IsBusy = true;
		vm.RebuildResultsList();
		var rows = vm.ResultsRows.ToList();

		await HeadlessUi.Until(() => looked);
		await Task.Delay(100);
		HeadlessUi.Pump();
		Assert.Equal(rows, vm.ResultsRows);

		vm.IsBusy = false;
		await vm.RememberedFilesCheck;
		Assert.True(Row(vm, a).IsTombstone);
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

	[Fact]
	public Task Check_FinishingAfterARenameThereAndBack_DoesNotShowTheFileAsDeleted() => HeadlessUi.Run(() => RenameResultTests.InOwnFolder(async _ => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var item = Add(vm, group, "name.mp4");
		Add(vm, group, "other.mp4");
		string path = item.ItemInfo.Path;
		vm.RebuildResultsList();
		await vm.RememberedFilesCheck;
		using var gate = new ManualResetEventSlim();
		int looks = 0;
		vm.RememberedFileExists = p => {
			gate.Wait(TimeSpan.FromSeconds(30));
			return p != path || Interlocked.Increment(ref looks) > 1; // the first look found it renamed
		};
		vm.RebuildResultsList();
		await vm.RenameItem(item, Path.Combine(folder, "new-name.mp4"));
		await vm.RenameItem(item, path);
		vm.RebuildResultsList();
		Assert.True(item.IsSeenOnDisk);

		gate.Set();
		await vm.RememberedFilesCheck;

		Assert.False(Row(vm, item).IsTombstone);
	}));

	[Fact]
	public Task ARebuildWhileAFileIsRenamed_DoesNotLeaveItShownAsDeleted() => HeadlessUi.Run(() => RenameResultTests.InOwnFolder(async _ => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var item = Add(vm, group, "old-name.mp4");
		Add(vm, group, "other.mp4");
		vm.RebuildResultsList();
		string target = Path.Combine(folder, "new-name.mp4");

		var rename = vm.RenameItem(item, target);
		Assert.True(SpinWait.SpinUntil(() => File.Exists(target), TimeSpan.FromSeconds(10)));
		vm.RebuildResultsList(); // moved, but the row still has the old path
		await rename;

		Assert.Equal(2, OnDisk(vm));
		await vm.RememberedFilesCheck;
	}));

	/// <summary>Without them "delete checked" would go by every checked file instead of the highlighted ones.</summary>
	[Theory]
	[InlineData(null)]
	[InlineData(1)] // as after clicking them
	[InlineData(2)] // as after Ctrl+clicking one of them away
	public Task HighlightedRows_StayHighlighted_WhenACheckFindsAMissingFile(int? focused) => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var items = new[] { "a.mp4", "b.mp4", "c.mp4", "d.mp4" }.Select(name => Add(vm, group, name)).ToList();
		var window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
		using var gate = new ManualResetEventSlim();
		try {
			vm.RebuildResultsList();
			vm.RememberedFileExists = Gated(gate);
			File.Delete(items[3].ItemInfo.Path);
			vm.RebuildResultsList();
			HeadlessUi.Pump();
			var list = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "ResultsList");
			if (focused is { } index)
				Assert.True(list.ContainerFromIndex(list.Items.IndexOf(Row(vm, items[index])))!.Focus(Avalonia.Input.NavigationMethod.Pointer));
			list.SelectedItems!.Clear();
			list.SelectedItems.Add(Row(vm, items[0]));
			list.SelectedItems.Add(Row(vm, items[1]));

			gate.Set();
			await vm.RememberedFilesCheck;
			HeadlessUi.Pump();

			Assert.True(Row(vm, items[3]).IsTombstone);
			Assert.Equal([items[0], items[1]], vm.NewResultsSelectionProvider!().OrderBy(d => d.ItemInfo.Path, StringComparer.Ordinal));
		}
		finally {
			gate.Set();
			window.Close();
		}
	});

	/// <summary>Fewer than two highlighted rows mean the whole list, so what a check hides must not lead there.</summary>
	[Theory]
	[InlineData(1, null)]
	[InlineData(0, null)]
	[InlineData(1, 0)] // the focus, as after clicking the row
	[InlineData(1, 1)]
	[InlineData(0, 1)]
	public Task HighlightedRowsThatACheckHides_DoNotWidenTheScopeToTheWholeList(int left, int? focused) => HeadlessUi.Run(async () => {
		var (main, _) = HeadlessUi.Shell();
		List<MessageBoxView> Dialogs() => main.OwnedWindows.OfType<MessageBoxView>().ToList();
		var vm = new MainWindowVM();
		var groups = Enumerable.Range(0, 4).Select(g => {
			var id = Guid.NewGuid();
			return (File: Add(vm, id, $"{g}.mp4"), Twin: Add(vm, id, $"{g}-twin.mp4"));
		}).ToList();
		var other = groups[3].File;
		var window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
		void Invert() => vm.InvertCheckedItemsCommand.Execute().Subscribe();
		try {
			vm.FilterHideGroupsWithOneFileLeft = true;
			vm.RebuildResultsList();
			await vm.RememberedFilesCheck;
			var list = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "ResultsList");
			void Highlight(params DuplicateItemVM[] items) {
				list.SelectedItems!.Clear();
				foreach (var item in items) list.SelectedItems.Add(Row(vm, item));
			}
			using var gate = new ManualResetEventSlim();
			vm.RememberedFileExists = Gated(gate);
			for (int i = left; i < 2; i++)
				File.Delete(groups[i].Twin.ItemInfo.Path);
			vm.RebuildResultsList();
			HeadlessUi.Pump();
			if (focused is { } index)
				Assert.True(list.ContainerFromIndex(list.Items.IndexOf(Row(vm, groups[index].File)))!.Focus(Avalonia.Input.NavigationMethod.Pointer));
			Highlight(groups[0].File, groups[1].File);
			gate.Set();
			await vm.RememberedFilesCheck;
			HeadlessUi.Pump();
			Assert.Equal(left, vm.NewResultsSelectionProvider!().Count);

			vm.RebuildResultsList(inBackground: true); // another update of the same kind does not forget it
			other.Checked = true;
			if (left == 1) {
				Invert();
				Assert.True(groups[0].File.Checked);
				Assert.True(other.Checked);
				Highlight(other); // the user's own choice counts as ever, also when it leads back to the same row
				Highlight(groups[0].File);
			}
			else {
				// Nothing is highlighted any more, so the user has to be told why nothing happens.
				vm.DeleteCheckedItemsPermanentlyCommand.Execute().Subscribe();
				HeadlessUi.Pump();
				Assert.Equal(App.Lang["Message.HighlightedFilesHidden"], Assert.Single(Dialogs()).GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).FirstOrDefault(t => t == App.Lang["Message.HighlightedFilesHidden"]));
				Dialogs().ForEach(d => d.Close());
				HeadlessUi.Pump();
				Assert.True(File.Exists(other.ItemInfo.Path));
			}
			Invert();
			Assert.False(other.Checked);
			Assert.True(groups[2].File.Checked);
			Assert.Empty(Dialogs());
		}
		finally {
			Dialogs().ForEach(d => d.Close());
			window.Close();
		}
	});

	[Fact]
	public Task HiddenGroupsWithOneFileLeft_AreNotDeletedFrom_WhileACheckRuns() => HeadlessUi.Run(async () => {
		var (window, vm) = HeadlessUi.Shell();
		var group = Guid.NewGuid();
		var last = Add(vm, group, "last.mp4");
		var twin = Add(vm, group, "twin.mp4");
		using var gate = new ManualResetEventSlim();
		List<MessageBoxView> Dialogs() => window.OwnedWindows.OfType<MessageBoxView>().ToList();
		try {
			await vm.RememberedFilesCheck;
			vm.FilterHideGroupsWithOneFileLeft = true;
			vm.RebuildResultsList();
			await vm.RememberedFilesCheck;
			last.Checked = true;
			File.Delete(twin.ItemInfo.Path);
			vm.RememberedFileExists = Gated(gate);
			vm.RebuildResultsList();

			vm.DeleteCheckedItemsPermanentlyCommand.Execute().Subscribe();
			HeadlessUi.Pump();
			Assert.Empty(Dialogs());
			gate.Set();
			await vm.RememberedFilesCheck;
			HeadlessUi.Pump();

			Assert.Empty(vm.ResultsRows);
			Assert.Empty(Dialogs());
			Assert.True(File.Exists(last.ItemInfo.Path));
		}
		finally {
			gate.Set();
			foreach (var dialog in Dialogs()) dialog.Close();
			vm.RememberedFileExists = File.Exists;
			vm.Duplicates.Clear();
			vm.FilterHideGroupsWithOneFileLeft = false;
			vm.RebuildResultsList();
		}
	});

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public Task ACheck_IsAppliedWithoutLookingAgain(bool hideGroupsWithOneFileLeft) => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM();
		var group = Guid.NewGuid();
		var a = Add(vm, group, "a.mp4");
		Add(vm, group, "b.mp4");
		vm.FilterHideGroupsWithOneFileLeft = hideGroupsWithOneFileLeft;
		vm.RebuildResultsList();
		await vm.RememberedFilesCheck;
		vm.RememberedFileExists = path => path != a.ItemInfo.Path; // the file is there: a second look would find it

		vm.RebuildResultsList();
		await vm.RememberedFilesCheck;
		if (hideGroupsWithOneFileLeft)
			Assert.Empty(vm.ResultsRows);
		else
			Assert.True(Row(vm, a).IsTombstone);

		vm.RememberedFileExists = File.Exists;
		vm.RebuildResultsList(); // the next one does look
		Assert.Equal(2, OnDisk(vm));
		await vm.RememberedFilesCheck;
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

			Assert.Equal(["gone.mp4"], NamesOfRowsShowing(App.Lang["DupList.AlreadyDeleted"]));
			Assert.Empty(NamesOfRowsShowing(App.Lang["DupList.Offline"]));
		}
		finally {
			window.Close();
		}

		List<string> NamesOfRowsShowing(string badge) => window.GetVisualDescendants().OfType<TextBlock>()
			.Where(t => t.Text == badge && t.IsEffectivelyVisible)
			.Select(t => Path.GetFileName(((ResultsItemRow)t.DataContext!).Item.ItemInfo.Path))
			.ToList();
	});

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
