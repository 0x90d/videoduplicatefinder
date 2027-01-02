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

using VDF.GUI.Data;
using VDF.GUI.Utils;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM {

		/// <summary>Replaced by tests.</summary>
		internal Func<string, IDisposable> StartSleepPrevention = SleepPrevention.Start;
		IDisposable? sleepPrevention;

		/// <summary>Call when one of the things it depends on changes.</summary>
		void UpdateSleepPrevention() {
			bool working = IsScanning && !IsPaused || IsLoadingThumbnails;
			if (working && SettingsFile.Instance.PreventSleepWhileScanning)
				sleepPrevention ??= StartSleepPrevention(App.Lang["Scan.Title"]);
			else {
				sleepPrevention?.Dispose();
				sleepPrevention = null;
			}
		}
	}
}
