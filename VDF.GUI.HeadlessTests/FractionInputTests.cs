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

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using VDF.GUI.Data;
using VDF.GUI.Mvvm;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// #933: a similarity such as 99.6% can be typed into every box that takes one, with the unit the
/// box shows and with either decimal separator. Avalonia's parser dropped it or made 996 of it.
/// </summary>
public class FractionInputTests {
	/// <summary>Types like a user: replaces the whole text, unit included, and presses Enter.</summary>
	static void Type(Window window, NumericUpDown box, string text) {
		var input = box.GetVisualDescendants().OfType<TextBox>().First();
		input.Focus();
		input.SelectAll();
		window.KeyTextInput(text);
		window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
		HeadlessUi.Pump();
	}

	static NumericUpDown Named(Control root, string localeKey) => root.GetVisualDescendants().OfType<NumericUpDown>()
		.Single(n => Avalonia.Automation.AutomationProperties.GetName(n) == App.Lang[localeKey]);

	[Theory]
	[InlineData("99.6%")]
	[InlineData("99,6%")]
	[InlineData("99.6")]
	[InlineData("99,6")]
	[InlineData(" 99,6 % ")]
	public Task SettingsBoxes_TakeTenths(string typed) => HeadlessUi.Run(() => {
		var view = new SettingsView { DataContext = new MainWindowVM() };
		var window = HeadlessUi.Show(view);
		var restore = new List<Action>();
		try {
			foreach (var panel in view.FindControl<StackPanel>("SectionsHost")!.Children.OfType<StackPanel>())
				panel.IsVisible = true;
			foreach (var row in view.GetLogicalDescendants().OfType<SettingRow>())
				row.IsVisible = row.IsEnabled = true;
			HeadlessUi.Pump();
			// Every box that shows a unit or steps in fractions, so a new one is covered as well.
			var boxes = view.GetVisualDescendants().OfType<NumericUpDown>()
				.Where(n => n.Text?.Contains('%') == true || n.Increment % 1 != 0).ToList();
			Assert.True(boxes.Count >= 8, $"Only {boxes.Count} boxes found.");

			var texts = new List<(NumericUpDown Box, string Text)>();
			foreach (var box in boxes) {
				decimal? before = box.Value;
				restore.Add(() => box.Value = before);
				bool unit = box.Text!.Contains('%');
				// 99.6 is above the maximum of some.
				decimal expected = box.Maximum >= 99.6m ? 99.6m : box.Maximum - 0.4m;

				Type(window, box, typed.Replace("99", decimal.Truncate(expected).ToString(CultureInfo.InvariantCulture)));

				Assert.Equal(expected, box.Value);
				texts.Add((box, expected.ToString(CultureInfo.CurrentCulture) + (unit ? "%" : "")));
			}
			// Whatever was typed is tidied up when the box loses the focus.
			boxes[0].GetVisualDescendants().OfType<TextBox>().First().Focus();
			HeadlessUi.Pump();
			Assert.All(texts.Skip(1), t => Assert.Equal(t.Text, t.Box.Text));
			Assert.Equal(99.6f, SettingsFile.Instance.Percent);
		}
		finally {
			restore.ForEach(r => r());
			window.Close();
		}
	});

	[Fact]
	public Task ResultsFilter_TakesTenths_AndFiltersByThem() => HeadlessUi.Run(() => {
		var vm = new MainWindowVM();
		Guid group = Guid.NewGuid();
		foreach (float similarity in new[] { 99.4f, 99.7f, 100f })
			vm.Duplicates.Add(new DuplicateItemVM(new VDF.Core.ViewModels.DuplicateItem {
				Path = Path.Combine(Path.GetTempPath(), $"s{similarity.ToString(CultureInfo.InvariantCulture)}.mp4"), GroupId = group, Similarity = similarity,
			}));
		vm.RebuildResultsList();
		var view = new DuplicateResultsView { DataContext = vm };
		var window = HeadlessUi.Show(view);
		try {
			float[] Shown() => vm.Duplicates.Where(d => d.IsVisibleInFilter).Select(d => d.ItemInfo.Similarity).ToArray();

			Type(window, Named(view, "A11y.Results.SimilarityFrom"), "99.6%");
			Assert.Equal(99.6f, vm.FilterSimilarityFrom);
			Assert.Equal([99.7f, 100f], Shown());

			Type(window, Named(view, "A11y.Results.SimilarityTo"), "99,8%");
			Assert.Equal(99.8f, vm.FilterSimilarityTo);
			Assert.Equal([99.7f], Shown());
		}
		finally {
			window.Close();
		}
	});

	[Fact]
	public Task CustomSelection_TakesTenths() => HeadlessUi.Run(() => {
		HeadlessUi.Shell(); // the dialog's owner
		var dialog = new CustomSelectionView(string.Empty);
		dialog.Show();
		HeadlessUi.Pump();
		try {
			Type(dialog, Named(dialog, "CustomSelection.SimilarityFrom"), "99.6");
			Type(dialog, Named(dialog, "CustomSelection.SimilarityTo"), "99,8");

			var data = ((CustomSelectionVM)dialog.DataContext!).Data;
			Assert.Equal(99.6f, data.SimilarityFrom);
			Assert.Equal(99.8f, data.SimilarityTo);
		}
		finally {
			dialog.Close();
		}
	});

	[Theory]
	[InlineData("150%")] // more than the maximum
	[InlineData("abc")]
	[InlineData("9.9.6")]
	public Task SomethingElse_LeavesTheValueAlone(string typed) => HeadlessUi.Run(() => {
		var box = new NumericUpDown { TextConverter = FractionTextConverter.Percent, Minimum = 0, Maximum = 100, Value = 98 };
		var window = HeadlessUi.Show(box);
		try {
			Type(window, box, typed);
			Assert.Equal(98m, box.Value);
		}
		finally {
			window.Close();
		}
	});
}
