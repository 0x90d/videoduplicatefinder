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
using VDF.GUI.ViewModels;

namespace VDF.GUI.HeadlessTests;

public class LanguageChoiceTests {
	/// <summary>
	/// A new language applies after a restart. Starting a scan before that wrote the old
	/// language back into the settings, so the choice was gone after the restart.
	/// </summary>
	[Fact]
	public Task ChosenLanguage_SurvivesAScanStartedBeforeTheRestart() => HeadlessUi.Run(() => {
		var vm = new MainWindowVM();
		string before = SettingsFile.Instance.LanguageCode;
		string onScreen = App.Lang.CurrentLanguage;
		try {
			string other = onScreen == "de" ? "fr" : "de";
			vm.SelectedLanguageOption = vm.LanguageOptions.Single(o => o.Code == other);

			vm.SyncCoreSettings(); // what every scan and compare starts with

			Assert.Equal(other, SettingsFile.Instance.LanguageCode);
			Assert.Equal(other, vm.SelectedLanguageOption!.Code);
			Assert.Equal(onScreen, vm.Scanner.Settings.LanguageCode);
		}
		finally {
			SettingsFile.Instance.LanguageCode = before;
		}
	});
}
