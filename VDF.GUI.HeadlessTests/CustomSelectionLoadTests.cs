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

using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>Loading a saved selection file into the real Custom Selection dialog (#930).</summary>
public class CustomSelectionLoadTests {
	static CustomSelectionPreset Template() {
		var template = new CustomSelectionPreset { Name = "My template" };
		template.Data.MinimumFileSize = 5000;
		template.Data.MaximumFileSize = 9000;
		template.Data.PathContains.Add("*/template/*");
		return template;
	}

	static CustomSelectionData Saved() {
		var data = new CustomSelectionData {
			FileTypeSelection = 1,
			IdenticalSelection = 3,
			DateTimeSelection = 2,
			MinimumFileSize = 12,
			MaximumFileSize = 345,
			SimilarityFrom = 91,
			SimilarityTo = 99,
		};
		data.PathContains.Add(@"*D:\Media\*");
		data.PathNotContains.Add("*/keep/*");
		return data;
	}

	static Task WithDialog(Action<Window, CustomSelectionVM, CustomSelectionPreset, string> body) => HeadlessUi.Run(() => {
		HeadlessUi.Shell();
		string file = Path.Combine(Path.GetTempPath(), $"vdf_{Guid.NewGuid():N}.vdfselection");
		var template = Template();
		var dialog = new CustomSelectionView(string.Empty);
		try {
			SettingsFile.Instance.CustomSelectionPresets.Add(template);
			dialog.Show();
			var vm = (CustomSelectionVM)dialog.DataContext!;
			vm.SelectedPreset = template;
			HeadlessUi.Pump();
			body(dialog, vm, template, file);
		}
		finally {
			dialog.Close();
			SettingsFile.Instance.CustomSelectionPresets.Remove(template);
			File.Delete(file);
		}
	});

	static ComboBox TemplateBox(Window dialog) =>
		dialog.GetVisualDescendants().OfType<ComboBox>().Single(c => c.ItemsSource == SettingsFile.Instance.CustomSelectionPresets);

	[Fact]
	public Task LoadedFile_FillsEveryField() => WithDialog((dialog, vm, _, file) => {
		string saved = JsonSerializer.Serialize(Saved(), GuiJsonContext.Default.CustomSelectionData);
		File.WriteAllText(file, saved);

		vm.LoadFromFile(file);
		HeadlessUi.Pump();

		Assert.Equal(new decimal?[] { 12, 345, 91, 99 }, dialog.GetVisualDescendants().OfType<NumericUpDown>().Select(n => n.Value));
		Assert.Equal(new[] { 1, 3, 2 }, dialog.GetVisualDescendants().OfType<ComboBox>().Where(c => c != TemplateBox(dialog)).Select(c => c.SelectedIndex));
		Assert.Equal(new[] { @"*D:\Media\*", "*/keep/*" }, dialog.GetVisualDescendants().OfType<ListBox>().SelectMany(l => l.Items.Cast<string>()));
		// The controls write back into the data: showing the values must not have changed them.
		Assert.Equal(saved, JsonSerializer.Serialize(vm.Data, GuiJsonContext.Default.CustomSelectionData));
	});

	[Fact]
	public Task LoadedFile_IsNotShownAsTheTemplateSelectedBefore() => WithDialog((dialog, vm, template, file) => {
		Assert.Same(template, TemplateBox(dialog).SelectedItem);
		Assert.Equal("My template", vm.SuggestedPresetName);
		File.WriteAllText(file, JsonSerializer.Serialize(Saved(), GuiJsonContext.Default.CustomSelectionData));

		vm.LoadFromFile(file);
		HeadlessUi.Pump();

		Assert.Null(TemplateBox(dialog).SelectedItem);
		Assert.Equal(Path.GetFileNameWithoutExtension(file), vm.SuggestedPresetName);

		// Picking the template again brings its values back.
		TemplateBox(dialog).SelectedItem = template;
		HeadlessUi.Pump();
		Assert.Equal(5000, vm.Data.MinimumFileSize);
		Assert.Equal("*/template/*", Assert.Single(vm.Data.PathContains));
		Assert.Equal("My template", vm.SuggestedPresetName);
	});

	[Theory]
	[InlineData("null")]
	[InlineData("not a selection")]
	public Task UnreadableFile_LeavesTheDialogAsItWas(string content) => WithDialog((dialog, vm, template, file) => {
		File.WriteAllText(file, content);

		Assert.ThrowsAny<JsonException>(() => vm.LoadFromFile(file));
		HeadlessUi.Pump();

		Assert.Same(template, TemplateBox(dialog).SelectedItem);
		Assert.Equal(5000, vm.Data.MinimumFileSize);
	});
}
