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

using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.VisualTree;
using VDF.GUI.Controls;
using VDF.GUI.Data;
using VDF.GUI.Utils;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// Arabic mirrors the interface. What must not be mirrored or taken apart along with it: text,
/// pictures, values with units, paths, and in the comparer the sides that "left" and "right"
/// in its buttons and keys speak of.
/// </summary>
public class RightToLeftTests {

	static async Task InArabic(Func<Task> body) {
		HeadlessUi.Shell();
		App.Lang.LoadLanguage("ar");
		HeadlessUi.Pump();
		try { await body(); }
		finally {
			App.Lang.LoadLanguage("en");
			HeadlessUi.Pump();
		}
	}

	static Task RunInArabic(Action body) => HeadlessUi.Run(() => InArabic(() => { body(); return Task.CompletedTask; }));

	/// <summary>A window that follows the language, as every window of the app does.</summary>
	static Window Show(Control content, double width = 1300, double height = 950) {
		var window = new Window { Width = width, Height = height };
		Appearance.Attach(window);
		window.Content = content;
		window.Show();
		HeadlessUi.Pump();
		return window;
	}

	/// <summary>What the eye meets from left to right: runs as drawn, right to left ones named as a whole.</summary>
	static List<string> RunsOnScreen(TextBlock block) =>
		block.TextLayout.TextLines[0].TextRuns.OfType<ShapedTextRun>()
			.Select(r => r.Text.ToString().Trim('\u2066', '\u2069', '\u200F', ' ')).Where(t => t.Length > 0).ToList();

	static Rect OnScreen(Visual visual, Window window) => new Rect(visual.Bounds.Size).TransformToAABB(visual.TransformToVisual(window)!.Value);

	[Fact]
	public Task EveryWindow_FollowsTheLanguage() => HeadlessUi.Run(async () => {
		var (shell, _) = HeadlessUi.Shell();
		var dialog = new AboutWindow();
		dialog.Show();
		await InArabic(() => {
			Assert.Equal(FlowDirection.RightToLeft, shell.FlowDirection);
			Assert.Equal(FlowDirection.RightToLeft, dialog.FlowDirection);
			return Task.CompletedTask;
		});
		Assert.Equal(FlowDirection.LeftToRight, shell.FlowDirection);
		Assert.Equal(FlowDirection.LeftToRight, dialog.FlowDirection);
		Assert.DoesNotContain("rtl", shell.Classes);
		dialog.Hide();
	});

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public Task MacDataCopy_FollowsTheLanguage_AndKeepsPathsInOnePiece(bool appWon) => RunInArabic(() => {
		var window = MacAppDataCopy.CreateProgressWindow(new ProgressBar());
		Assert.Equal(FlowDirection.RightToLeft, window.FlowDirection);
		window.Close();

		string text = MacAppDataCopy.TwoLibrariesText(new(MacAppData.Result.Copied, "/Applications/VDF.app", appWon, "/Library/VDF/Previous library"), "/Library/VDF");
		Assert.Contains(Bidi.Isolate("/Library/VDF"), text);
		Assert.Contains(Bidi.Isolate("/Library/VDF/Previous library"), text);
		if (!appWon) Assert.Contains(Bidi.Isolate("/Applications/VDF.app"), text);
	});

	[Fact]
	public Task EveryLanguage_HasTheDirectionItsTextIsWrittenIn() => HeadlessUi.Run(() => {
		foreach (string lang in App.Lang.AvailableLanguages) {
			using var stream = AssetLoader.Open(new Uri($"avares://VDF.GUI/Assets/Locales/{lang}.json"));
			var texts = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!.Values;
			bool mostlyRightToLeft = texts.Count(t => Bidi.DirectionOf(t, true) == FlowDirection.RightToLeft && t.Any(char.IsLetter)) > texts.Count / 2;
			Assert.True(mostlyRightToLeft == LanguageService.IsWrittenRightToLeft(lang), $"{lang}: add it to LanguageService.rightToLeftLanguages");
		}
	});

	public static TheoryData<string> Views() => new("Setup", "Scanning", "Settings", "Results", "Log");
	public static TheoryData<string> Dialogs() => new(DialogContrastTests.Dialogs.Keys);

	[Theory]
	[MemberData(nameof(Views))]
	public Task View_MirrorsNoTextAndNoPicture(string name) => RunInArabic(() => {
		var (view, cleanup) = ContrastTests.Create(name);
		var window = Show(view);
		try { AssertNothingReadsBackwards(window); }
		finally { window.Close(); cleanup(); }
	});

	[Theory]
	[MemberData(nameof(Dialogs))]
	public Task Dialog_MirrorsNoTextAndNoPicture(string name) => RunInArabic(() => {
		var dialog = DialogContrastTests.Dialogs[name]();
		dialog.Show();
		HeadlessUi.Pump();
		try { AssertNothingReadsBackwards(dialog); }
		finally { dialog.Hide(); HeadlessUi.Pump(); }
	});

	static void AssertNothingReadsBackwards(Window window) {
		var content = window.GetVisualDescendants().OfType<Control>().Where(c =>
			c is TextBlock or TextPresenter or Image or MiddleEllipsisTextBlock or WrappedFilmstrip && !c.Classes.Contains("directional")).ToList();
		Assert.NotEmpty(content);
		foreach (var control in content) {
			if (control.TransformToVisual(window) is not { } matrix) continue;
			Assert.True(matrix.M11 > 0, $"{control.GetType().Name} '{(control as TextBlock)?.Text}' is drawn as a mirror image");
			// TextAlignment is physical: "Left" in XAML stays left while its column moves.
			if (control is TextBlock { FlowDirection: FlowDirection.RightToLeft, TextAlignment: TextAlignment.Left } text)
				Assert.Fail($"'{text.Text}' is aligned to the left, use Start or End");
		}
	}

	[Fact]
	public Task Results_KeepValuesInOnePiece() => RunInArabic(() => {
		var vm = ResultsFixture.CreatePopulatedViewModel();
		var window = Show(new DuplicateResultsView { DataContext = vm });
		try {
			var blocks = window.GetVisualDescendants().OfType<TextBlock>().Where(b => b.IsEffectivelyVisible).ToList();
			foreach (string value in new[] { "1.8 GB", "667.6 MB", "1920x1080", "beach_2019_final (1).mp4" }) {
				var cell = blocks.First(b => b.Text == value);
				Assert.Equal([value], RunsOnScreen(cell));
			}
			// The mixed sentence in the group header: "save up to 667.6 MB · 0 on disk".
			var summary = blocks.First(b => b.Text?.Contains("667.6") == true && b.Text.Contains("2.4"));
			Assert.Contains("667.6 MB", RunsOnScreen(summary));
			Assert.Contains("2.4 GB", RunsOnScreen(summary));

			// File column: name and path start on the same side, the right one.
			var path = window.GetVisualDescendants().OfType<MiddleEllipsisTextBlock>().First();
			var checkbox = window.GetVisualDescendants().OfType<CheckBox>().First();
			var match = window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("simchip") && b.Width == 70);
			Assert.True(OnScreen(checkbox, window).X > OnScreen(path, window).Right && OnScreen(path, window).X > OnScreen(match, window).Right,
				"the columns run from right to left");
		}
		finally { window.Close(); }
	});

	[Fact]
	public Task Comparer_KeepsLeftOnTheLeft() => RunInArabic(() => {
		var comparer = DialogContrastTests.Dialogs["Comparer"]();
		comparer.Show();
		HeadlessUi.Pump();
		try {
			double Center(string accessibleName) => OnScreen(comparer.GetVisualDescendants().OfType<Control>().First(c =>
				c.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(c) == App.Lang[accessibleName]), comparer).Center.X;
			Assert.True(Center("A11y.Comparer.LeftFile") < comparer.Width / 2);
			Assert.True(Center("A11y.Comparer.RightFile") > comparer.Width / 2);
			Assert.True(Center("Comparer.KeepLeft") < Center("Comparer.KeepRight"));
			// Offsets, divider and pointer positions of the picture viewer are those of the pictures.
			Assert.All(comparer.GetVisualDescendants().OfType<ZoomPanPresenter>(), p => Assert.True(p.TransformToVisual(comparer)!.Value.M11 > 0));
		}
		finally { comparer.Hide(); HeadlessUi.Pump(); }
	});

	[Theory]
	[InlineData("ar", PhysicalKey.ArrowLeft, 6)]
	[InlineData("ar", PhysicalKey.ArrowRight, 4)]
	[InlineData("en", PhysicalKey.ArrowLeft, 4)]
	[InlineData("en", PhysicalKey.ArrowRight, 6)]
	public Task Slider_MovesWhereTheArrowPoints(string language, PhysicalKey key, double expected) => HeadlessUi.Run(() => InArabic(() => {
		App.Lang.LoadLanguage(language);
		var slider = new Slider { Minimum = 0, Maximum = 10, Value = 5, SmallChange = 1, Width = 200 };
		var window = Show(slider, 300, 100);
		slider.Focus(NavigationMethod.Tab);
		window.KeyPressQwerty(key, RawInputModifiers.None);
		HeadlessUi.Pump();
		Assert.Equal(expected, slider.Value);
		window.Close();
		return Task.CompletedTask;
	}));

	[Theory]
	[InlineData("ar", PhysicalKey.ArrowLeft)]
	[InlineData("en", PhysicalKey.ArrowRight)]
	public Task Submenu_OpensWithTheArrowThatPointsToIt(string language, PhysicalKey key) => HeadlessUi.Run(() => InArabic(() => {
		App.Lang.LoadLanguage(language);
		var parent = new MenuItem { Header = "parent", ItemsSource = new[] { new MenuItem { Header = "child" } } };
		var host = new Border { Background = Brushes.White, ContextMenu = new ContextMenu { ItemsSource = new[] { parent } } };
		var window = Show(host, 400, 300);
		host.ContextMenu.Open(host);
		HeadlessUi.Pump();
		parent.Focus(NavigationMethod.Directional);
		HeadlessUi.Pump();
		var root = TopLevel.GetTopLevel(parent)!;
		root.KeyPressQwerty(key == PhysicalKey.ArrowLeft ? PhysicalKey.ArrowRight : PhysicalKey.ArrowLeft, RawInputModifiers.None);
		HeadlessUi.Pump();
		Assert.False(parent.IsSubMenuOpen);
		root.KeyPressQwerty(key, RawInputModifiers.None);
		HeadlessUi.Pump();
		Assert.True(parent.IsSubMenuOpen);
		// Menus are windows of their own: their text must not be mirrored either.
		Assert.All(((Visual)root).GetVisualDescendants().OfType<TextBlock>(), t => Assert.True(t.TransformToVisual(root)!.Value.M11 > 0));
		host.ContextMenu.Close();
		window.Close();
		return Task.CompletedTask;
	}));

	[Fact]
	public Task TitlebarLinks_And_ResizeEdges_FitTheFrameAvaloniaDraws() => HeadlessUi.Run(async () => {
		foreach (string language in new[] { "en", "ar" }) {
			await InArabic(() => {
				App.Lang.LoadLanguage(language);
				var nav = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Classes = { "titlebarend" }, Children = { new Button { Content = "X", Width = 60 } } };
				var window = Show(nav, 800, 300);
				DrawFrame(window, "TitleBar"); // as on Windows
				var host = window.GetVisualParent()!;
				Rect On(WindowDecorationsElementRole role) {
					var part = host.GetVisualDescendants().First(v => WindowDecorationProperties.GetElementRole(v) == role);
					return new Rect(part.Bounds.Size).TransformToAABB(part.TransformToVisual(host)!.Value);
				}
				var links = new Rect(nav.Bounds.Size).TransformToAABB(nav.TransformToVisual(host)!.Value);
				bool left = language == "ar";
				var caption = On(WindowDecorationsElementRole.FullScreenButton).Union(On(WindowDecorationsElementRole.CloseButton));
				Assert.True(caption.Width > 100, $"{language}: {caption}");
				Assert.Equal(left, caption.Center.X < 400);
				Assert.Equal(left, links.Center.X < 400);
				Assert.False(links.Intersects(caption), $"{language}: {links} on {caption}");
				DrawFrame(window, "All"); // as on Linux
				Assert.True(On(WindowDecorationsElementRole.ResizeW).Right < 100, language);
				Assert.True(On(WindowDecorationsElementRole.ResizeE).X > 700, language);
				window.Close();
				return Task.CompletedTask;
			});
		}
	});

	/// <summary>The frame a platform without one asks Avalonia for. The headless platform never does, and the way in is internal.</summary>
	static void DrawFrame(Window window, string parts) {
		var host = window.GetVisualParent()!;
		var update = host.GetType().GetMethod("UpdateDrawnDecorations", BindingFlags.Instance | BindingFlags.NonPublic)!;
		var type = Nullable.GetUnderlyingType(update.GetParameters()[0].ParameterType)!;
		update.Invoke(host, [Enum.Parse(type, parts), WindowState.Normal, false, null]);
		HeadlessUi.Pump();
	}

	[Theory]
	[InlineData("ar", true)]
	[InlineData("en", false)]
	public Task Arrows_PointWhereReadingGoesOn(string language, bool mirrored) => HeadlessUi.Run(() => InArabic(() => {
		App.Lang.LoadLanguage(language);
		var next = new TextBlock { Text = "\u25B6", Classes = { "directional" } };
		var chevron = new Button { Content = "\u25B8", Classes = { "chevron", "collapsed" } };
		var window = Show(new StackPanel { Children = { next, chevron } }, 200, 100);
		Assert.Equal(mirrored, next.TransformToVisual(window)!.Value.M11 < 0);
		var glyph = chevron.GetVisualDescendants().OfType<TextBlock>().Single();
		Assert.Equal(mirrored, glyph.TransformToVisual(window)!.Value.M11 < 0);
		window.Close();
		return Task.CompletedTask;
	}));

	[Fact]
	public Task Sentence_EndingInALatinWord_KeepsItsPeriodAtItsEnd() => RunInArabic(() => {
		var block = new TextBlock { Text = Bidi.CloseSentence("يعمل على Linux.") };
		var window = Show(block, 400, 100);
		Assert.Equal(".", RunsOnScreen(block)[0]); // leftmost, where the sentence ends
		window.Close();
	});

	[Fact]
	public void Isolate_And_CloseSentence_LeaveLeftToRightLanguagesAlone() {
		Assert.Equal("1.8 GB", Bidi.Isolate("1.8 GB", false));
		Assert.Equal("\u20661.8 GB\u2069", Bidi.Isolate("1.8 GB", true));
		Assert.Equal("", Bidi.Isolate("", true));
		Assert.Equal("Runs on Linux.", Bidi.CloseSentence("Runs on Linux.", false));
		Assert.Equal("Runs on Linux.", Bidi.CloseSentence("Runs on Linux.", true));
		Assert.Equal("على Linux", Bidi.CloseSentence("على Linux", true));
	}

	[Theory]
	[InlineData("Scan finished.", true, FlowDirection.LeftToRight)]
	[InlineData("(3) اكتمل Scan", true, FlowDirection.RightToLeft)]
	[InlineData("12:30", true, FlowDirection.RightToLeft)]
	[InlineData("اكتمل", false, FlowDirection.LeftToRight)]
	public void DirectionOf_FollowsTheFirstLetter(string text, bool rightToLeft, FlowDirection expected) =>
		Assert.Equal(expected, Bidi.DirectionOf(text, rightToLeft));
}
