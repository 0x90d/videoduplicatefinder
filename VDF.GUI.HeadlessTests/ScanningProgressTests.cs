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

using Avalonia.Controls;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

public class ScanningProgressTests {
	/// <summary>
	/// While the file list is built there is no total: the view counts the files found and leaves
	/// out the time left. It used to read "Files - ~ left" with nothing in between (#1002).
	/// </summary>
	[Fact]
	public Task WithoutATotal_CountsUpAndShowsNoTimeLeft() => HeadlessUi.Run(() => {
		var vm = new MainWindowVM();
		var view = new ScanningView { DataContext = vm };
		var window = HeadlessUi.Show(view);
		try {
			var remaining = view.FindControl<TextBlock>("RemainingText")!;
			Assert.False(remaining.IsVisible); // before the first report too

			vm.Scanner.InitProgress(0, "building file list");
			vm.Scanner.IncrementProgress("folder");
			HeadlessUi.Pump();
			Assert.Equal("1", vm.ScanProgressCount);
			Assert.Equal("building file list", vm.ScanStageText);
			Assert.Equal("folder", vm.ScanCurrentFile);
			Assert.Equal(0, vm.ScanProgressValue);
			Assert.False(remaining.IsVisible);

			vm.Scanner.InitProgress(4, "");
			vm.Scanner.IncrementProgress("film.mp4");
			HeadlessUi.Pump();
			Assert.Equal("1 / 4", vm.ScanProgressCount);
			Assert.Equal((1, 4), (vm.ScanProgressValue, vm.ScanProgressMaxValue));
			Assert.True(remaining.IsVisible);
		}
		finally { window.Close(); }
	});
}
