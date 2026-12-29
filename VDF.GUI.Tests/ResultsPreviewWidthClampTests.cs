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

namespace VDF.GUI.Tests {
	[Collection("SettingsFile")] // SettingsFile.Instance is static, and SettingsLoadRecoveryTests replaces it
	public class ResultsPreviewWidthClampTests {
		[Fact]
		public void PreviewColumn_CanGrowPastTheOld480Cap() {
			// Held on to: a test running in parallel may load settings, which replaces Instance.
			SettingsFile settings = SettingsFile.Instance;
			double original = settings.ResultsPreviewWidth;
			try {
				// #834: the 480px cap made previews unresizable on large screens.
				settings.ResultsPreviewWidth = 1200;
				Assert.Equal(1200, settings.ResultsPreviewWidth);
				settings.ResultsPreviewWidth = 99999;
				Assert.Equal(1600, settings.ResultsPreviewWidth);
				settings.ResultsPreviewWidth = 1;
				Assert.Equal(56, settings.ResultsPreviewWidth);
			}
			finally {
				settings.ResultsPreviewWidth = original;
			}
		}
	}
}
