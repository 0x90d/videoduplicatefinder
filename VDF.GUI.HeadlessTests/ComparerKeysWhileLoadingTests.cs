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

	sealed class Video(string name, Guid group, ManualResetEventSlim mayLoad) : LargeThumbnailDuplicateItem(new DuplicateItemVM(new DuplicateItem {
		Path = Path.Combine(Path.GetTempPath(), "vdf-nowhere", name), GroupId = group, Similarity = 99f,
	})) {
		public override void LoadThumbnail(CancellationToken ct = default, Action? frameLoaded = null) {
			mayLoad.Wait(TimeSpan.FromSeconds(30));
			SetFrames(Enumerable.Range(0, 3).Select(_ =>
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
		var main = ApplicationHelpers.MainWindowDataContext;
		var settings = SettingsFile.Instance;
		var (folder, backup) = (settings.CustomDatabaseFolder, settings.BackupAfterListChanged);
		string dir = Directory.CreateTempSubdirectory("vdf-comparer").FullName;
		int removals = 0;
		void OnRemoved(object? s, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) {
			if (removals++ == 0) f.Press(key, pump: false);
		}
		try {
			settings.CustomDatabaseFolder = dir;
			settings.BackupAfterListChanged = false;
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
			main.Duplicates.CollectionChanged -= OnRemoved;
			main.Duplicates.Clear();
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
