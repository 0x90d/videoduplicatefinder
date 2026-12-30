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

using Bunit;
using Microsoft.Extensions.DependencyInjection;
using VDF.Web.Services;

namespace VDF.Web.Tests.Components;

/// <summary>
/// Renders the real Settings page: the numeric-input clamps and culture-safe
/// parsing live in its markup lambdas, which compile-only verification never
/// executed.
/// </summary>
[Collection("WebSettingsOverride")]
public sealed class SettingsPageTests : BunitContext {
	readonly ScanService scan;

	public SettingsPageTests() {
		WebSettingsService.TestOverrideSettingsPath =
			Path.Combine(Path.GetTempPath(), $"VDF.WebTests.{Guid.NewGuid():N}.json");
		var webSettings = new WebSettingsService();
		scan = new ScanService(webSettings);
		Services.AddSingleton(webSettings);
		Services.AddSingleton(scan);
		JSInterop.Mode = JSRuntimeMode.Loose;
	}

	protected override void Dispose(bool disposing) {
		base.Dispose(disposing);
		scan.Dispose();
		WebSettingsService.TestOverrideSettingsPath = null;
	}

	IRenderedComponent<VDF.Web.Components.Pages.Settings> RenderPage() =>
		Render<VDF.Web.Components.Pages.Settings>();

	[Theory]
	[InlineData("120", 100f)] // above range
	[InlineData("30", 50f)] // below range
	[InlineData("95.5", 95.5f)] // in range, dot decimal
	[InlineData("95,5", 95.5f)] // in range, comma decimal (de-DE browser locale)
	public void AiPercentInput_ClampsAndParsesCultureSafe(string typed, float expected) {
		scan.Settings.UseAiMatching = true; // the input only renders with the feature on
		var page = RenderPage();

		page.Find("input[min='50'][max='100']").Change(typed);

		Assert.Equal(expected, scan.Settings.AiPercent);
	}

	[Theory]
	[InlineData("150", 99f)]
	[InlineData("10", 70f)]
	[InlineData("88,5", 88.5f)]
	public void AiPartialHitPercentInput_Clamps(string typed, float expected) {
		scan.Settings.EnableAiPartialDetection = true;
		var page = RenderPage();

		page.Find("input[min='70'][max='99']").Change(typed);

		Assert.Equal(expected, scan.Settings.AiPartialHitPercent);
	}

	[Fact]
	public void AiInputs_OnlyRenderWhenTheirFeatureIsEnabled() {
		scan.Settings.UseAiMatching = false;
		scan.Settings.EnableAiPartialDetection = false;
		var page = RenderPage();

		Assert.Empty(page.FindAll("input[min='50'][max='100']"));
		Assert.Empty(page.FindAll("input[min='70'][max='99']"));
	}

	[Fact]
	public void SampleCount_IsNamedForWhatItDoes() {
		// It was "Thumbnail count per file" while the results showed one thumbnail whatever
		// the count: reported as a bug by someone who had set it to 50.
		var page = RenderPage();

		var label = page.FindAll("label").Single(l => l.TextContent.Contains("Frames sampled per video"));
		label.QuerySelector("input")!.Change("7");

		Assert.Equal(7, scan.Settings.ThumbnailCount);
		Assert.DoesNotContain("Thumbnail count", page.Markup);
	}

	[Fact]
	public void ThumbnailWidthInput_ClampsToSupportedRange() {
		var webSettings = Services.GetRequiredService<WebSettingsService>();
		var page = RenderPage();

		page.Find("input[min='48'][max='960']").Change("5000");
		Assert.Equal(960, webSettings.ThumbnailWidth);

		page.Find("input[min='48'][max='960']").Change("10");
		Assert.Equal(48, webSettings.ThumbnailWidth);
	}

	[Theory]
	[InlineData(VDF.Core.FolderMatchMode.None, false)]
	[InlineData(VDF.Core.FolderMatchMode.SameFolderOnly, true)]
	[InlineData(VDF.Core.FolderMatchMode.DifferentFolderOnly, true)] // applied there too, but was hidden
	public void FolderDepth_IsShownWheneverItApplies(VDF.Core.FolderMatchMode mode, bool shown) {
		scan.Settings.FolderMatchMode = mode;
		var page = RenderPage();

		var label = page.FindAll("label").SingleOrDefault(l => l.TextContent.Contains("Folder depth"));
		Assert.Equal(shown, label != null);
		if (label != null) {
			label.QuerySelector("input")!.Change("2");
			Assert.Equal(2, scan.Settings.SameFolderDepth);
		}
	}

	[Fact]
	public void FolderDepthSavedUnderTheOldMeaning_IsNotTakenOver() {
		File.WriteAllText(WebSettingsService.TestOverrideSettingsPath!, """{"FolderMatchMode":"DifferentFolderOnly","SameFolderDepth":3}""");
		using var service = new ScanService(new WebSettingsService());

		Assert.Equal(VDF.Core.FolderMatchMode.DifferentFolderOnly, service.Settings.FolderMatchMode);
		Assert.Equal(1, service.Settings.SameFolderDepth);
	}
}
