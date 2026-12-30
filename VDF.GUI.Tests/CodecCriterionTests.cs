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
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Tests {
	/// <summary>#986: the codec as a quality criterion, and the best file of a group in expressions.</summary>
	public class CodecCriterionTests {
		static readonly string[] Preferred = ["av1", "hevc", "vp9", "h264"];

		static DuplicateItemVM Video(string path, string codec, decimal bitrate, double seconds = 3600, int frameSize = 3000, bool isImage = false) => new() {
			ItemInfo = new DuplicateItem {
				Path = path, Format = codec, BitRateKbs = bitrate, Duration = TimeSpan.FromSeconds(seconds),
				FrameSizeInt = frameSize, Fps = 25, SizeLong = (long)bitrate * 1000, IsImage = isImage,
			}
		};

		static (DuplicateItemVM Keeper, string? DecidedBy) Keep(IEnumerable<string> order, ICollection<string> disabled, params DuplicateItemVM[] items) {
			var (keeper, by) = QualityRanker.PickKeeperWithReason(items, MainWindowVM.ResolveCriteria(order, disabled), d => d.ItemInfo.IsImage);
			return (keeper, by?.Name);
		}

		[Fact]
		public void SwitchedOn_ThePreferredCodecBeatsTheHigherBitrate() {
			var h264 = Video("a", "h264", 8000);
			var hevc = Video("b", "hevc", 4500);
			var order = MainWindowVM.CompleteOrder(new SettingsFile().QualityCriteriaOrder);

			Assert.Equal((hevc, "Codec"), Keep(order, ["SizeLarger"], h264, hevc));
			// What ranks above it still decides first.
			var hevc720 = Video("c", "hevc", 4500, frameSize: 2000);
			Assert.Equal((h264, "Resolution"), Keep(order, ["SizeLarger"], h264, hevc720));
			// The same codec, or two the list does not name: on to the bitrate.
			Assert.Equal((hevc, "Bitrate"), Keep(order, ["SizeLarger"], hevc, Video("d", "hevc", 2000)));
			var wmv = Video("e", "wmv3", 9000);
			Assert.Equal((wmv, "Bitrate"), Keep(order, ["SizeLarger"], wmv, Video("f", "mpeg4", 3000)));
		}

		[Fact]
		public void UntilItIsSwitchedOn_NothingChanges() {
			var h264 = Video("a", "h264", 8000);
			var hevc = Video("b", "hevc", 4500);
			var fresh = new SettingsFile();
			Assert.Equal((h264, "Bitrate"), Keep(fresh.QualityCriteriaOrder, fresh.QualityCriteriaDisabled, h264, hevc));

			// Saved by an earlier version, also by someone who switched every criterion on.
			List<string> saved = ["Size", "Duration", "Resolution"];
			Assert.DoesNotContain("Codec", MainWindowVM.ResolveCriteria(saved, []).Select(c => c.Name));
			Assert.Contains("Bitrate", MainWindowVM.ResolveCriteria(saved, []).Select(c => c.Name));
		}

		[Fact]
		public void TheDialogListsIt_AboveTheBitrate_AndKeepsAnOrderThatHasIt() {
			var order = MainWindowVM.CompleteOrder(new SettingsFile().QualityCriteriaOrder);
			Assert.Equal(order.IndexOf("Bitrate") - 1, order.IndexOf("Codec"));
			Assert.Equal(MainWindowVM.QualityCriteriaMap.Count, order.Count);

			var chosen = new List<string> { "Codec" };
			chosen.AddRange(order.Where(o => o != "Codec"));
			Assert.Equal(chosen, MainWindowVM.CompleteOrder(chosen));
			Assert.Equal(order.Order(), MainWindowVM.CompleteOrder([]).Order());
		}

		[Fact]
		public void PreferredCodecs_SurviveTheSettingsFile() {
			var settings = new SettingsFile { PreferredCodecs = ["h264", "H.265"] };
			string json = JsonSerializer.Serialize(settings, GuiJsonContext.Default.SettingsFile);
			Assert.Equal(["h264", "H.265"], JsonSerializer.Deserialize(json, GuiJsonContext.Default.SettingsFile)!.PreferredCodecs);
			Assert.Empty(JsonSerializer.Deserialize("""{"PreferredCodecs":null}""", GuiJsonContext.Default.SettingsFile)!.PreferredCodecs);
			Assert.Equal(Preferred, JsonSerializer.Deserialize("{}", GuiJsonContext.Default.SettingsFile)!.PreferredCodecs);
		}

		static void Mark(DuplicateItemVM[] group, params DuplicateItemVM[] deleted) => MainWindowVM.MarkBestForExpression(
			[group.ToList()], MainWindowVM.ResolveCriteria(new SettingsFile().QualityCriteriaOrder, ["SizeLarger"]), Preferred, deleted.Contains);

		[Fact]
		public void Expressions_KnowTheBestFileOfTheGroup_AndItsCodec() {
			var h264 = Video("a", "h264", 8000);
			var hevc = Video("b", "hevc", 4500);
			var hevcSmall = Video("c", "hevc", 2000);
			Mark([hevcSmall, h264, hevc]);

			Assert.Equal([false, true, false], new[] { hevcSmall, h264, hevc }.Select(d => d.ItemInfo.IsBestQuality));
			Assert.Equal([true, false, true], new[] { hevcSmall, h264, hevc }.Select(d => d.ItemInfo.IsBestCodec));

			// Marks of an earlier run do not stay.
			Mark([hevcSmall, hevc]);
			Assert.True(hevc.ItemInfo.IsBestQuality);
			Mark([h264, hevc]);
			Assert.False(hevc.ItemInfo.IsBestQuality);
		}

		[Fact]
		public void ADeletedFile_IsNeverTheBest_SoTheLastCopyStaysUnchecked() {
			var deleted = Video("gone", "h264", 9000);
			var better = Video("better", "h264", 5000);
			var worse = Video("worse", "h264", 1000);
			Mark([deleted, worse, better], deleted);
			Assert.Equal([false, false, true], new[] { deleted, worse, better }.Select(d => d.ItemInfo.IsBestQuality));

			Mark([deleted, worse], deleted, worse);
			Assert.False(deleted.ItemInfo.IsBestQuality || worse.ItemInfo.IsBestQuality);
		}
	}
}
