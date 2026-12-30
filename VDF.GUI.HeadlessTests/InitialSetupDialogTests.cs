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

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// The dialog of the first launch asks for folders and basic settings only. It used to start with
/// a choice between a 16x16 and a 32x32 database, which did not change the fingerprints.
/// </summary>
public class InitialSetupDialogTests {
	[Fact]
	public Task Setup_StartsWithTheFolders_AndEndsAfterTheBasicSettings() => HeadlessUi.Run(() => {
		HeadlessUi.Shell();
		var dialog = new ChooseAlgoView();
		dialog.Show();
		HeadlessUi.Pump();
		try {
			var pages = dialog.GetVisualDescendants().OfType<TabItem>().Select(t => AutomationProperties.GetName(t));
			Assert.Equal([App.Lang["ChooseAlgo.Step.Folders"], App.Lang["ChooseAlgo.Step.BasicSettings"]], pages);
			Assert.Empty(dialog.GetVisualDescendants().OfType<RadioButton>());
			// Both pages are optional, so the first one can be skipped too.
			Assert.Equal(["ButtonSkip", "ButtonNext"], ShownButtons());

			Press("ButtonNext");
			Assert.Equal(1, dialog.StepIndex);
			AccessibleNameTests.AssertEverythingIsNamed(dialog, []);
			Assert.Equal(["ButtonBack", "ButtonSkip", "ButtonFinish"], ShownButtons());

			Press("ButtonBack");
			Assert.Equal(0, dialog.StepIndex);
			Assert.Equal(["ButtonSkip", "ButtonNext"], ShownButtons());

			Press("ButtonNext");
			Press("ButtonFinish");
			Assert.False(dialog.IsVisible);
		}
		finally {
			dialog.Hide();
			HeadlessUi.Pump();
		}

		List<string?> ShownButtons() =>
			new[] { "ButtonBack", "ButtonSkip", "ButtonNext", "ButtonFinish" }
				.Where(name => dialog.FindControl<Button>(name)!.IsVisible).ToList<string?>();

		void Press(string name) {
			dialog.FindControl<Button>(name)!.Focus(NavigationMethod.Tab);
			HeadlessUi.Pump();
			dialog.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
			dialog.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
			HeadlessUi.Pump();
		}
	});
}
