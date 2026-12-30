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

using System.Linq;
using VDF.Core.ViewModels;

namespace VDF.Core.Utils {
	/// <summary>
	/// What makes one file of a group better than another. The desktop app and the web page both
	/// rank by this list, so they agree on which file is the best one.
	/// </summary>
	public static class QualityCriteria {
		// Near-tie tolerances (#839): without them, near-continuous values decide alone -
		// a re-encode 200ms longer beat a file with double the resolution because
		// durations almost never tie to the tick. Values within tolerance pass the
		// decision on to the next criterion. Meaningful differences (a trimmed copy vs.
		// the full video, 25 vs. 50 fps) still decide.
		static bool DurationTies(IComparable a, IComparable b) {
			double x = ((TimeSpan)a).TotalSeconds, y = ((TimeSpan)b).TotalSeconds;
			double diff = Math.Abs(x - y);
			return diff <= 1 || diff <= Math.Max(x, y) * 0.01;
		}
		static bool FpsTies(IComparable a, IComparable b) => Math.Abs((float)a - (float)b) <= 0.5f;
		static bool BitrateTies(IComparable a, IComparable b) {
			decimal x = (decimal)a, y = (decimal)b;
			return Math.Abs(x - y) <= Math.Max(x, y) * 0.05m;
		}

		/// <summary>
		/// #848: bits per pixel = bitrate / (width * height * fps) - the cross-resolution
		/// quality signal raw bitrate cannot give (a bitrate-starved 4K beats a healthy
		/// 1080p on bitrate alone). Returns 0 when any component is unknown, so unknowns
		/// tie and the decision falls through to the next criterion. Its default rank is
		/// below Bitrate/FPS; ranking it above Resolution (Quality Order dialog) makes it
		/// the cross-resolution judge.
		/// </summary>
		public static decimal BitsPerPixel(DuplicateItem item) {
			if (item.BitRateKbs <= 0 || item.Fps <= 0)
				return 0;
			string? frameSize = item.FrameSize;
			if (string.IsNullOrEmpty(frameSize))
				return 0;
			int split = frameSize.IndexOf('x');
			if (split <= 0
				|| !int.TryParse(frameSize.AsSpan(0, split), out int width)
				|| !int.TryParse(frameSize.AsSpan(split + 1), out int height)
				|| width <= 0 || height <= 0)
				return 0;
			return item.BitRateKbs * 1000m / ((decimal)width * height * (decimal)item.Fps);
		}

		/// <summary>The criteria in their default order. Video bitrate ranks above FPS (#839).</summary>
		public static IReadOnlyList<QualityRanker.Criterion<DuplicateItem>> Default { get; } = [
			new("Duration", d => d.Duration, videoOnly: true, nearTie: DurationTies),
			new("Resolution", d => d.FrameSizeInt, videoOnly: false),
			new("Bitrate", d => d.BitRateKbs, videoOnly: true, nearTie: BitrateTies),
			new("FPS", d => d.Fps, videoOnly: true, nearTie: FpsTies),
			new("Bits per pixel", d => BitsPerPixel(d), videoOnly: true, nearTie: BitrateTies),
			new("Audio Bitrate", d => d.AudioBitRateKbs, videoOnly: true, nearTie: BitrateTies),
			new("Size", d => d.SizeLong, videoOnly: false, ascending: true),
		];

		/// <summary>For archives, where the bigger file is the better one (PNG over JPG, #895). Off unless the user turns it on.</summary>
		public static QualityRanker.Criterion<DuplicateItem> SizeLarger { get; } = new("SizeLarger", d => d.SizeLong, videoOnly: false);

		/// <summary>
		/// #986: the video codec by the user's own order of preference. A preference, not a measure
		/// of quality (an HEVC copy made from an H.264 original is not the better file), so it is
		/// off unless the user turns it on. Codecs the list does not name tie behind all it does.
		/// </summary>
		public static QualityRanker.Criterion<DuplicateItem> Codec(Func<IReadOnlyList<string>> preferred) =>
			new("Codec", d => CodecRank(d.Format, preferred()), videoOnly: true);

		/// <summary>Higher is better; 0 for a codec that is unknown or not in the list, best first.</summary>
		public static int CodecRank(string? codec, IReadOnlyList<string> preferred) {
			if (string.IsNullOrEmpty(codec)) return 0;
			string name = CodecName(codec);
			for (int i = 0; i < preferred.Count; i++)
				if (CodecName(preferred[i]) == name)
					return preferred.Count - i;
			return 0;
		}

		/// <summary>The codecs of a typed list such as "AV1, H.265 > h264", each once.</summary>
		public static List<string> ParseCodecs(string? text) =>
			(text ?? string.Empty)
				.Split([',', ';', '>', '/', ' ', '\t', '\r', '\n', '\u060C', '\uFF0C', '\u3001'], StringSplitOptions.RemoveEmptyEntries)
				.DistinctBy(CodecName).ToList();

		/// <summary>FFmpeg's name of a codec, also for the other names people know it by.</summary>
		static string CodecName(string codec) {
			string name = codec.Trim().ToLowerInvariant().Replace(".", "").Replace("-", "");
			return name switch {
				"h265" or "x265" or "hvc1" or "hev1" => "hevc",
				"avc" or "avc1" or "x264" => "h264",
				"xvid" or "divx" => "mpeg4",
				"mpeg2" => "mpeg2video",
				"mpeg1" => "mpeg1video",
				_ => name
			};
		}
	}
}
