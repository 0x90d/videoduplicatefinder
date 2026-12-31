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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>#986: preferred codecs in the quality order dialog, and expressions that ask for the best file of a group.</summary>
public class PreferredCodecsTests {
	static Task WithSettings(Func<MainWindowVM, Task> body) => HeadlessUi.Run(async () => {
		var vm = HeadlessUi.Shell().ViewModel;
		var settings = SettingsFile.Instance;
		var (order, disabled, codecs) = (settings.QualityCriteriaOrder, settings.QualityCriteriaDisabled, settings.PreferredCodecs);
		var before = vm.Duplicates.ToList();
		try {
			await body(vm);
		}
		finally {
			(settings.QualityCriteriaOrder, settings.QualityCriteriaDisabled, settings.PreferredCodecs) = (order, disabled, codecs);
			vm.Duplicates.Clear();
			foreach (var item in before) vm.Duplicates.Add(item);
			vm.RebuildResultsList();
			HeadlessUi.Pump();
		}
	});

	[Fact]
	public Task Dialog_StartsWithTheCodecOff_AndTakesATypedList() => WithSettings(_ => {
		// Settings of an earlier version know nothing of the criterion.
		SettingsFile.Instance.QualityCriteriaDisabled = [];
		var dialog = new QualityOrderDialog();
		dialog.Show();
		HeadlessUi.Pump();
		try {
			var vm = dialog.ViewModel;
			var codec = vm.CriteriaOrder.Single(o => o.Key == "Codec");
			Assert.False(codec.IsEnabled);
			Assert.Equal(App.Lang["QualityCriteria.Codec"], codec.Display);
			Assert.Contains("Codec", vm.Result.Disabled);

			var box = dialog.FindControl<TextBox>("CodecsBox")!;
			Assert.Equal("av1, hevc, vp9, h264", box.Text);
			box.Focus();
			box.SelectAll();
			dialog.KeyTextInput("H.264, hevc");
			HeadlessUi.Pump();
			codec.IsEnabled = true;

			Assert.Equal(["H.264", "hevc"], vm.Result.Codecs);
			Assert.DoesNotContain("Codec", vm.Result.Disabled);
			Assert.Contains("Codec", vm.Result.Order);
		}
		finally {
			dialog.Hide();
			HeadlessUi.Pump();
		}
		return Task.CompletedTask;
	});

	/// <summary>In Russian the window was too narrow for its four buttons, and Cancel was cut off.</summary>
	[Theory]
	[InlineData("ar")]
	[InlineData("de")]
	[InlineData("en")]
	[InlineData("es")]
	[InlineData("fr")]
	[InlineData("it")]
	[InlineData("ko")]
	[InlineData("pt")]
	[InlineData("ru")]
	[InlineData("zh-Hans")]
	public Task Dialog_IsWideEnoughForItsButtons(string language) => WithSettings(_ => {
		App.Lang.LoadLanguage(language);
		var dialog = new QualityOrderDialog();
		dialog.Show();
		HeadlessUi.Pump();
		try {
			var buttons = dialog.GetVisualDescendants().OfType<Button>().Where(b => b.Content is string).ToList();
			Assert.Equal(4, buttons.Count);
			const double margin = 16; // how wide the text is depends on the system's font, so keep the window's margin free
			Assert.All(buttons, b => {
				double left = b.TranslatePoint(default, dialog)!.Value.X, right = b.TranslatePoint(new Point(b.Bounds.Width, 0), dialog)!.Value.X;
				Assert.InRange(Math.Min(left, right), margin - 1, dialog.ClientSize.Width - margin + 1);
				Assert.InRange(Math.Max(left, right), margin - 1, dialog.ClientSize.Width - margin + 1);
			});
		}
		finally {
			dialog.Hide();
			App.Lang.LoadLanguage("en");
			HeadlessUi.Pump();
		}
		return Task.CompletedTask;
	});

	[Fact]
	public Task Dialog_ShowsWhatWasSavedLast() => WithSettings(_ => {
		SettingsFile.Instance.QualityCriteriaOrder = ["Codec", "Duration"];
		SettingsFile.Instance.QualityCriteriaDisabled = [];
		SettingsFile.Instance.PreferredCodecs = ["vp9"];
		var vm = new QualityOrderVM();
		Assert.Equal("Codec", vm.CriteriaOrder[0].Key);
		Assert.True(vm.CriteriaOrder[0].IsEnabled);
		Assert.Equal("vp9", vm.Codecs);
		return Task.CompletedTask;
	});

	[Fact]
	public Task Expression_ChecksTheFilesThatAreNotTheBest_ByTheUsersOrder() => WithSettings(async vm => {
		string folder = Directory.CreateTempSubdirectory("vdf986").FullName;
		try {
			var group = Guid.NewGuid();
			DuplicateItemVM Add(string name, string codec, decimal bitrate, bool exists = true) {
				string path = Path.Combine(folder, name);
				if (exists) File.WriteAllText(path, name);
				var item = new DuplicateItemVM {
					ItemInfo = new DuplicateItem {
						Path = path, GroupId = group, Format = codec, BitRateKbs = bitrate, Duration = TimeSpan.FromHours(1),
						FrameSize = "1920x1080", FrameSizeInt = 3000, Fps = 25, SizeLong = 1000, Similarity = 100f,
					},
					IsVisibleInFilter = true,
				};
				vm.Duplicates.Add(item);
				return item;
			}
			vm.Duplicates.Clear();
			var gone = Add("gone.mkv", "hevc", 9000, exists: false);
			var h264 = Add("h264.mkv", "h264", 8000);
			var hevc = Add("hevc.mkv", "hevc", 4500);
			async Task<DuplicateItemVM[]> Checked(string expression) {
				foreach (var d in vm.Duplicates) d.Checked = false;
				await vm.ApplySelectionExpression(expression);
				return vm.Duplicates.Where(d => d.Checked).ToArray();
			}

			Assert.Equal([gone, hevc], await Checked("!item.IsBestQuality"));
			Assert.Equal([h264], await Checked("!item.IsBestCodec"));

			SettingsFile.Instance.QualityCriteriaOrder = ["Codec", "Bitrate"];
			Assert.Equal([gone, h264], await Checked("!item.IsBestQuality"));

			SettingsFile.Instance.PreferredCodecs = ["h264"];
			Assert.Equal([gone, hevc], await Checked("!item.IsBestCodec"));
			Assert.Equal([hevc], await Checked("!item.IsBestQuality && item.Path.Contains(\"hevc\")"));
		}
		finally {
			Directory.Delete(folder, true);
		}
	});
}
