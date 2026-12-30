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

using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

/// <summary>#986: codecs are ranked by the user's list, whatever name they typed for them.</summary>
public class PreferredCodecTests {
	static readonly string[] Preferred = ["av1", "hevc", "h264"];

	[Fact]
	public void TheListRanksBestFirst_AndEverythingElseLast() {
		Assert.True(QualityCriteria.CodecRank("av1", Preferred) > QualityCriteria.CodecRank("hevc", Preferred));
		Assert.True(QualityCriteria.CodecRank("hevc", Preferred) > QualityCriteria.CodecRank("h264", Preferred));
		Assert.True(QualityCriteria.CodecRank("h264", Preferred) > QualityCriteria.CodecRank("mpeg4", Preferred));
		Assert.Equal(QualityCriteria.CodecRank("mpeg4", Preferred), QualityCriteria.CodecRank("wmv3", Preferred));
		Assert.Equal(0, QualityCriteria.CodecRank(null, Preferred));
		Assert.Equal(0, QualityCriteria.CodecRank("h264", []));
	}

	[Theory]
	[InlineData("H.265", "hevc")]
	[InlineData("x265", "hevc")]
	[InlineData("HEVC", "hevc")]
	[InlineData("H.264", "h264")]
	[InlineData("AVC", "h264")]
	[InlineData("XviD", "mpeg4")]
	[InlineData("MPEG-2", "mpeg2video")]
	[InlineData("VP9", "vp9")]
	public void CommonNames_MeanTheCodecFFmpegReports(string typed, string reported) =>
		Assert.Equal(1, QualityCriteria.CodecRank(reported, QualityCriteria.ParseCodecs(typed)));

	[Theory]
	[InlineData("av1, hevc, h264")]
	[InlineData("av1 hevc h264")]
	[InlineData("av1>hevc>h264")]
	[InlineData(" av1;;hevc ;\n h264, ")]
	[InlineData("av1\uFF0Chevc\u060C h264")]
	[InlineData("av1, hevc, hevc, h264")]
	public void AnyUsualSeparator_Works(string typed) => Assert.Equal(Preferred, QualityCriteria.ParseCodecs(typed));

	[Fact]
	public void TwoNamesForOneCodec_CountOnce() =>
		Assert.Equal(["AV1", "H.265"], QualityCriteria.ParseCodecs("AV1, H.265/HEVC"));

	[Theory]
	[InlineData(null)]
	[InlineData("  , ")]
	public void NothingTyped_IsAnEmptyList(string? typed) => Assert.Empty(QualityCriteria.ParseCodecs(typed));
}
