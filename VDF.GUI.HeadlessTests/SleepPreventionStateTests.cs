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

using System.Reactive.Disposables;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;

namespace VDF.GUI.HeadlessTests;

public class SleepPreventionStateTests {
	[Fact]
	public Task HeldWhileScanningOrLoadingThumbnails_NotWhilePausedOrSwitchedOff() => HeadlessUi.Run(() => {
		int held = 0;
		var vm = new MainWindowVM {
			StartSleepPrevention = _ => {
				held++;
				return Disposable.Create(() => held--);
			}
		};
		bool before = SettingsFile.Instance.PreventSleepWhileScanning;
		try {
			SettingsFile.Instance.PreventSleepWhileScanning = true;
			Assert.Equal(0, held);
			vm.IsScanning = true;
			Assert.Equal(1, held);
			vm.IsPaused = true;
			Assert.Equal(0, held);
			vm.IsPaused = false;
			Assert.Equal(1, held);

			vm.ShowThumbnailRetrievalProgressBar = true;
			vm.IsScanning = false;
			Assert.Equal(1, held); // the previews of the results are still loading
			vm.ShowThumbnailRetrievalProgressBar = false;
			Assert.Equal(0, held);

			vm.IsScanning = true;
			SettingsFile.Instance.PreventSleepWhileScanning = false;
			Assert.Equal(0, held);
			SettingsFile.Instance.PreventSleepWhileScanning = true; // also in the middle of a scan
			Assert.Equal(1, held);
			vm.IsScanning = false;
			Assert.Equal(0, held);
		}
		finally {
			SettingsFile.Instance.PreventSleepWhileScanning = before;
		}
	});
}
