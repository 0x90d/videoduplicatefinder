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

using System.Reactive;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ReactiveUI;
using VDF.GUI.Data;
using VDF.Core.ViewModels;
using VDF.GUI.Utils;
using VDF.GUI.ViewModels;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// The next group can be decided on before its pictures are there. The culling keys still went by
/// the position in the group before: they checked another file than the pair shown, or skipped the group.
/// </summary>
public class ComparerKeysWhileLoadingTests {

	sealed class Video(string name, Guid group, ManualResetEventSlim mayLoad, int frames = 3) : LargeThumbnailDuplicateItem(new DuplicateItemVM(new DuplicateItem {
		Path = Path.Combine(Path.GetTempPath(), "vdf-nowhere", name), GroupId = group, Similarity = 99f,
	})) {
		static readonly object counting = new();
		static int loading;
		public static int MostAtOnce;
		public static bool AnyLoading { get { lock (counting) return loading > 0; } }

		public override void LoadThumbnail(CancellationToken ct = default, Action? frameLoaded = null) {
			lock (counting) MostAtOnce = Math.Max(MostAtOnce, ++loading);
			mayLoad.Wait(TimeSpan.FromSeconds(30));
			lock (counting) loading--;
			SetFrames(Enumerable.Range(0, frames).Select(_ =>
				(Bitmap)new WriteableBitmap(new PixelSize(4, 4), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul)));
			Thumbnail = Frames[0];
			IsLoadingThumbnail = false;
		}
	}

	sealed class Fixture : IDisposable {
		public readonly ManualResetEventSlim FirstMayLoad = new(), SecondMayLoad = new();
		public readonly List<LargeThumbnailDuplicateItem> First, Second;
		public readonly ThumbnailComparerVM Vm;
		public int Switches;

		public Fixture() {
			HeadlessUi.Shell();
			Guid first = Guid.NewGuid(), second = Guid.NewGuid();
			First = [new Video("a0.mp4", first, FirstMayLoad), new Video("a1.mp4", first, FirstMayLoad)];
			Second = [new Video("b0.mp4", second, SecondMayLoad), new Video("b1.mp4", second, SecondMayLoad), new Video("b2.mp4", second, SecondMayLoad)];
			Vm = new ThumbnailComparerVM(First, first, (_, _) => { Switches++; return (second, Second); });
		}

		public void Press(string key, bool pump = true) {
			ReactiveCommand<Unit, Unit> command = key switch {
				"A" => Vm.KeepLeftCommand,
				"D" => Vm.KeepRightCommand,
				"Space" => Vm.SkipPairCommand,
				"N" => Vm.NotAMatchCommand,
				_ => Vm.NextGroupCommand!,
			};
			command.Execute().Subscribe();
			if (pump) HeadlessUi.Pump();
		}

		public void Dispose() {
			Vm.CancelBackgroundWork();
			FirstMayLoad.Set();
			SecondMayLoad.Set();
			SpinWait.SpinUntil(() => !Video.AnyLoading, TimeSpan.FromSeconds(10)); // or the next test counts them
		}
	}

	[Theory]
	[InlineData("A", "A", new[] { false, true, false }, new[] { false, true, true })] // the group before was finished
	[InlineData("A", "D", new[] { true, false, false }, new[] { true, false, true })]
	[InlineData("A", "Space", new[] { false, false, false }, new[] { false, false, true })]
	[InlineData("next group", "A", new[] { false, true, false }, new[] { false, true, true })] // and here it was not
	[InlineData("next group", "D", new[] { true, false, false }, new[] { true, false, true })]
	[InlineData("next group", "Space", new[] { false, false, false }, new[] { false, false, true })]
	public Task AKey_WhileTheNextGroupLoads_DecidesOnThePairShown(string leave, string key, bool[] afterKey, bool[] afterLoadAndA) => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		f.FirstMayLoad.Set();
		await f.Vm.LoadThumbnailsAsync();
		f.Press(leave);
		Assert.True(f.Vm.IsLoadingThumbnails);
		Assert.Equal((f.Second[0], f.Second[1]), (f.Vm.SelectedItemA, f.Vm.SelectedItemB));

		f.Press(key);
		Assert.Equal(1, f.Switches);
		Assert.Equal(afterKey, f.Second.Select(item => item.Item.Checked));

		// The pictures come in for the pair reached by then, not for the first one again.
		var shown = (f.Vm.SelectedItemA, f.Vm.SelectedItemB);
		f.SecondMayLoad.Set();
		await HeadlessUi.Until(() => !f.Vm.IsLoadingThumbnails);
		Assert.Equal(shown, (f.Vm.SelectedItemA, f.Vm.SelectedItemB));
		Assert.Same(shown.SelectedItemA!.Thumbnail, f.Vm.ImageA);
		Assert.Same(shown.SelectedItemB!.Thumbnail, f.Vm.ImageB);

		f.Press("A");
		Assert.Equal(afterLoadAndA, f.Second.Select(item => item.Item.Checked));
	});

	[Fact]
	public Task TheFirstGroup_CanBeDecidedOnBeforeItLoads() => HeadlessUi.Run(() => {
		using var f = new Fixture();
		_ = f.Vm.LoadThumbnailsAsync();

		f.Press("D");

		Assert.Equal([true, false], f.First.Select(item => item.Item.Checked));
		Assert.Equal(1, f.Switches);
	});

	/// <summary>A command that is still running disables its button.</summary>
	[Fact]
	public Task TheGroupButtons_StayUsableWhileAGroupLoads() => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		f.FirstMayLoad.Set();
		await f.Vm.LoadThumbnailsAsync();

		f.Press("next group");
		Assert.True(f.Vm.IsLoadingThumbnails);
		Assert.True(((System.Windows.Input.ICommand)f.Vm.NextGroupCommand!).CanExecute(null));

		f.Press("N");
		Assert.Equal(2, f.Switches);
		Assert.True(f.Vm.IsLoadingThumbnails);
		Assert.True(((System.Windows.Input.ICommand)f.Vm.NotAMatchCommand).CanExecute(null));
	});

	/// <summary>The marked group leaves the results before that is saved: going on from it started over at the first group.</summary>
	[Theory]
	[InlineData("A")]
	[InlineData("D")]
	[InlineData("Space")]
	[InlineData("N")]
	[InlineData("next group")]
	public Task AKey_WhileNotAMatchIsBeingSaved_DoesNothing(string key) => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		f.FirstMayLoad.Set();
		await f.Vm.LoadThumbnailsAsync();
		var (window, shared) = HeadlessUi.Shell();
		var settings = SettingsFile.Instance;
		var (folder, backup) = (settings.CustomDatabaseFolder, settings.BackupAfterListChanged);
		string dir = Directory.CreateTempSubdirectory("vdf-comparer").FullName;
		int removals = 0;
		MainWindowVM? main = null;
		void OnRemoved(object? s, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) {
			if (removals++ == 0) f.Press(key, pump: false);
		}
		try {
			settings.CustomDatabaseFolder = dir;
			settings.BackupAfterListChanged = false;
			window.DataContext = main = new MainWindowVM(); // the marks stay in the view model
			main.AddDuplicatesInBulk(f.First.Select(i => i.Item));
			main.Duplicates.CollectionChanged += OnRemoved;

			f.Press("N");
			await HeadlessUi.Until(() => f.Vm.SelectedItemA == f.Second[0]);

			Assert.True(removals > 0);
			Assert.Equal(1, f.Switches);
			Assert.All(f.First.Concat(f.Second), item => Assert.False(item.Item.Checked));

			f.Press("A"); // and they work again afterwards
			Assert.True(f.Second[1].Item.Checked);
		}
		finally {
			window.DataContext = shared;
			(settings.CustomDatabaseFolder, settings.BackupAfterListChanged) = (folder, backup);
			Directory.Delete(dir, true);
		}
	});

	[Fact]
	public Task TheFramePosition_IsKeptAcrossGroups() => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		f.FirstMayLoad.Set();
		await f.Vm.LoadThumbnailsAsync();
		f.Vm.BaseThumbnailIndex = 2;

		f.Press("next group");
		f.Press("A");
		f.SecondMayLoad.Set();
		await HeadlessUi.Until(() => !f.Vm.IsLoadingThumbnails);

		Assert.Equal(2, f.Vm.BaseThumbnailIndex);
	});

	/// <summary>Otherwise the pictures of two different moments are compared until the whole group is there.</summary>
	[Fact]
	public Task TheFramePosition_AlsoCountsForPicturesThatAreThereWhileOthersLoad() => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		using var lastMayLoad = new ManualResetEventSlim();
		f.Second[2] = new Video("b2.mp4", f.Second[0].Item.ItemInfo.GroupId, lastMayLoad);
		f.FirstMayLoad.Set();
		f.SecondMayLoad.Set();
		await f.Vm.LoadThumbnailsAsync();
		f.Vm.BaseThumbnailIndex = 2;
		f.Press("next group");
		try {
			await HeadlessUi.Until(() => f.Second[0].Thumbnail != null && f.Second[1].Thumbnail != null);
			f.Vm.SelectedItemA = f.Second[1];
			f.Vm.SelectedItemB = f.Second[0];

			Assert.True(f.Vm.IsLoadingThumbnails);
			Assert.Same(f.Second[1].Frames[2], f.Vm.ImageA);
			Assert.Same(f.Second[0].Frames[2], f.Vm.ImageB);
		}
		finally {
			lastMayLoad.Set();
			await HeadlessUi.Until(() => !f.Vm.IsLoadingThumbnails);
		}
	});

	/// <summary>A video with fewer frames showed its first one next to a later one of the other.</summary>
	[Fact]
	public Task PicturesShownWhileOthersLoad_AreOfTheSamePosition() => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		using var lastMayLoad = new ManualResetEventSlim();
		var group = f.Second[0].Item.ItemInfo.GroupId;
		f.Second[1] = new Video("b1.mp4", group, f.SecondMayLoad, frames: 2);
		f.Second[2] = new Video("b2.mp4", group, lastMayLoad);
		f.FirstMayLoad.Set();
		f.SecondMayLoad.Set();
		await f.Vm.LoadThumbnailsAsync();
		f.Vm.BaseThumbnailIndex = 2;
		f.Press("next group");
		try {
			await HeadlessUi.Until(() => f.Second[0].Thumbnail != null && f.Second[1].Thumbnail != null);
			f.Vm.SelectedItemA = f.Second[1];
			f.Vm.SelectedItemB = f.Second[0];

			Assert.True(f.Vm.IsLoadingThumbnails);
			Assert.Same(f.Second[1].Frames[1], f.Vm.ImageA);
			Assert.Same(f.Second[0].Frames[1], f.Vm.ImageB);
			Assert.Equal(2, f.Vm.BaseThumbnailIndex);

			f.Vm.PrevBaseCommand.Execute().Subscribe();
			f.Vm.NextBaseCommand.Execute().Subscribe();
			Assert.Same(f.Second[1].Frames[1], f.Vm.ImageA);
			Assert.Same(f.Second[0].Frames[1], f.Vm.ImageB);
		}
		finally {
			lastMayLoad.Set();
			await HeadlessUi.Until(() => !f.Vm.IsLoadingThumbnails);
		}
	});

	/// <summary>It names the left file, so the right one's picture there leads to checking the file that is seen.</summary>
	[Fact]
	public Task SingleView_NeverShowsTheRightFileUnderTheLeftName() => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		using var leftMayLoad = new ManualResetEventSlim();
		f.First[0] = new Video("a0.mp4", f.First[1].Item.ItemInfo.GroupId, leftMayLoad);
		f.Vm.Items[0] = f.First[0];
		f.FirstMayLoad.Set();
		var load = f.Vm.LoadThumbnailsAsync();
		try {
			await HeadlessUi.Until(() => f.First[1].Thumbnail != null);
			f.Vm.SelectedItemB = null;
			f.Vm.SelectedItemB = f.First[1];

			Assert.Same(f.First[1].Thumbnail, f.Vm.ImageB);
			Assert.Null(f.Vm.ImageSingle);
		}
		finally {
			leftMayLoad.Set();
			await load;
		}
		Assert.Same(f.First[0].Thumbnail, f.Vm.ImageSingle);
	});

	/// <summary>A frame step reads the file outside the two that may be read at once.</summary>
	[Fact]
	public Task FrameSteps_WaitUntilTheGroupHasLoaded() => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		var load = f.Vm.LoadThumbnailsAsync();

		f.Vm.StepBothPlusCommand.Execute().Subscribe();
		Assert.Equal((0, 0), (f.Vm.StepA, f.Vm.StepB));
		f.Vm.StepBothMinusCommand.Execute().Subscribe();
		Assert.Equal((0, 0), (f.Vm.StepA, f.Vm.StepB));

		f.FirstMayLoad.Set();
		await load;
	});

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public Task TheSameFileOnBothSides_IsNotDecidedOn(bool loading) => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		if (!loading) f.FirstMayLoad.Set();
		var load = f.Vm.LoadThumbnailsAsync();
		if (!loading) await load;
		f.Vm.SelectedItemB = f.First[0];

		f.Press("A");
		f.Press("D");
		Assert.All(f.First, item => Assert.False(item.Item.Checked));
		Assert.Equal(0, f.Switches);

		f.Vm.SelectedItemB = f.First[1];
		f.Press("A");
		Assert.Equal([false, true], f.First.Select(item => item.Item.Checked));
	});

	/// <summary>Reading an image cannot be interrupted or timed out, unlike FFmpeg.</summary>
	[Fact]
	public Task ImagesThatCannotBeRead_DoNotHoldUpTheNextGroup() => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		foreach (var item in f.First) item.Item.ItemInfo.IsImage = true;
		_ = f.Vm.LoadThumbnailsAsync();
		await HeadlessUi.Until(() => Video.AnyLoading);
		f.SecondMayLoad.Set();

		f.Press("next group");
		await HeadlessUi.Until(() => !f.Vm.IsLoadingThumbnails);

		Assert.All(f.Second, item => Assert.NotNull(item.Thumbnail));
	});

	/// <summary>A file that takes long to read keeps being read after its group was left.</summary>
	[Fact]
	public Task GoingThroughGroupsQuickly_DoesNotReadMoreFilesAtOnce() => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		Video.MostAtOnce = 0;
		_ = f.Vm.LoadThumbnailsAsync();
		for (int i = 0; i < 4; i++) {
			await Task.Delay(50);
			f.Press("next group");
		}
		await Task.Delay(50);

		f.FirstMayLoad.Set();
		f.SecondMayLoad.Set();
		await HeadlessUi.Until(() => !f.Vm.IsLoadingThumbnails);

		Assert.Equal(2, Video.MostAtOnce);
		Assert.All(f.Second, item => Assert.NotNull(item.Thumbnail));
	});

	[Fact]
	public Task LeavingAGroupJustAsItHasLoaded_DoesNotReportTheNextOneAsFailed() => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		var firstLoad = f.Vm.LoadThumbnailsAsync();
		f.FirstMayLoad.Set();
		// Without giving the UI thread back, so that the end of the load is still waiting for it.
		Assert.True(SpinWait.SpinUntil(() => f.First.All(i => i.Thumbnail != null), TimeSpan.FromSeconds(10)));
		Thread.Sleep(200);
		f.Press("next group", pump: false);
		await Task.WhenAny(firstLoad, Task.Delay(500));

		Assert.False(f.Vm.IsMessageVisible);
		Assert.True(f.Vm.IsLoadingThumbnails);
	});

	/// <summary>Leaving a group that is still loading cancels that load, and its end came as the next group's.</summary>
	[Fact]
	public Task LeavingAGroupThatIsStillLoading_LeavesTheNextOneLoading() => HeadlessUi.Run(async () => {
		using var f = new Fixture();
		var firstLoad = f.Vm.LoadThumbnailsAsync();
		f.Press("next group");
		f.Press("A");
		await firstLoad;
		HeadlessUi.Pump();

		Assert.True(f.Vm.IsLoadingThumbnails);
		Assert.Equal((f.Second[0], f.Second[2]), (f.Vm.SelectedItemA, f.Vm.SelectedItemB));
	});
}
