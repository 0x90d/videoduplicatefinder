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

using System.Reactive.Linq;
using VDF.GUI.ViewModels;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// "Paused" belongs to one scan (#937). A scan that ended while paused left it set, and the next
/// scan opened as paused, with a Resume button, while it was running.
/// </summary>
public class PausedStateTests {
	[Fact]
	public Task AScanThatEndsWhilePaused_LeavesTheNextOnePausable() => HeadlessUi.Run(async () => {
		var vm = new MainWindowVM { IsScanning = true, IsPaused = true };

		vm.Scanner.Stop(); // the engine reports the scan as over
		for (int i = 0; i < 100 && vm.IsScanning; i++) {
			await Task.Delay(20);
			HeadlessUi.Pump();
		}

		Assert.False(vm.IsScanning);
		Assert.False(vm.IsPaused);
		vm.IsScanning = true;
		Assert.True(await vm.PauseScanCommand.CanExecute.FirstAsync());
		vm.IsScanning = false;
	});
}
