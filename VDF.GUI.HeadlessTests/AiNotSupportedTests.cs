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
// Intel Macs have no ONNX Runtime any more, so AI matching cannot be set up there. A scan with an
// AI option on (the AI scan and Deep clean profiles switch them on) offers a scan without AI
// instead of a download that cannot work.

using Avalonia.Controls;
using Avalonia.LogicalTree;
using VDF.Core.AI;
using VDF.GUI.Data;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

public class AiNotSupportedTests {

	static async Task<(bool start, string text)> Prepare(MessageBoxButtons answer) {
		var (window, vm) = HeadlessUi.Shell();
		Task<bool> prepare = vm.PrepareAiForScanAsync();
		MessageBoxView? dialog = null;
		for (int i = 0; i < 200 && dialog == null; i++) {
			await Task.Delay(25);
			HeadlessUi.Pump();
			dialog = window.OwnedWindows.OfType<MessageBoxView>().FirstOrDefault();
		}
		Assert.NotNull(dialog);
		string text = string.Join("\n", dialog!.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));
		dialog.Close((MessageBoxButtons?)answer);
		HeadlessUi.Pump();
		return (await prepare, text);
	}

	[Theory]
	[InlineData(MessageBoxButtons.Yes, true)]
	[InlineData(MessageBoxButtons.No, false)]
	public Task IntelMac_ScanWithAi_OffersOneWithout(MessageBoxButtons answer, bool starts) => HeadlessUi.Run(async () => {
		var settings = SettingsFile.Instance;
		bool matching = settings.UseAiMatching, partial = settings.EnableAiPartialDetection;
		AiComponents.TestPlatform.Value = "osx-x64";
		try {
			settings.UseAiMatching = settings.EnableAiPartialDetection = true;

			var (start, text) = await Prepare(answer);

			Assert.Equal(starts, start);
			Assert.Contains("Intel", text);
			Assert.Equal(!starts, settings.UseAiMatching);
			Assert.Equal(!starts, settings.EnableAiPartialDetection);
		}
		finally {
			AiComponents.TestPlatform.Value = null;
			settings.UseAiMatching = matching;
			settings.EnableAiPartialDetection = partial;
		}
	});

	[Fact]
	public Task IntelMac_ScanWithoutAi_StartsWithoutAsking() => HeadlessUi.Run(async () => {
		var settings = SettingsFile.Instance;
		bool matching = settings.UseAiMatching, partial = settings.EnableAiPartialDetection;
		AiComponents.TestPlatform.Value = "osx-x64";
		try {
			settings.UseAiMatching = settings.EnableAiPartialDetection = false;
			Assert.True(await HeadlessUi.Shell().ViewModel.PrepareAiForScanAsync());
		}
		finally {
			AiComponents.TestPlatform.Value = null;
			settings.UseAiMatching = matching;
			settings.EnableAiPartialDetection = partial;
		}
	});
}
