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
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.ViewModels;

namespace VDF.Web.Services {
	/// <param name="How">"file", "repack" or "convert".</param>
	/// <param name="Type">What the browser is asked about before this is tried.</param>
	/// <param name="Text">What the compare window says while it plays this way.</param>
	public sealed record PlayMethod(string How, string Type, string Text);

	/// <param name="Offset">Where the file starts on the time bar both share, in seconds.</param>
	/// <param name="Methods">The ways to play it, the best one first.</param>
	public sealed record PlaySide(string Path, double Length, double Offset, double Fps, IReadOnlyList<PlayMethod> Methods);

	/// <param name="At">The place on the time bar.</param>
	/// <param name="A">The moment of file A the scan looked at.</param>
	/// <param name="B">The moment of file B it was compared with.</param>
	public sealed record PlayFrame(double At, double A, double B);

	/// <summary>All the script needs to play two files in step.</summary>
	/// <param name="Frames">The pictures of the scan.</param>
	/// <param name="Frame">The one to open on.</param>
	/// <param name="Clip">Whether B or A is a part of the other, which the time bar marks.</param>
	public sealed record PlayPair(PlaySide A, PlaySide B, IReadOnlyList<PlayFrame> Frames, int Frame, bool Clip, bool Converts);

	/// <summary>How the compare window plays a file: as it is, repacked or converted.</summary>
	public static class Playback {
		/// <summary>Converted video has at most this many lines (columns when it is upright).</summary>
		const int MaxLines = 720;
		/// <summary>
		/// Added to all times of a stream, and taken off again by the script. The first pictures
		/// can have times just below zero, which the format cannot store: FFmpeg would move the
		/// whole stream instead, and the two videos would be some pictures apart.
		/// </summary>
		public const int TimeShift = 10;

		static readonly Dictionary<string, string> Mp4Video = new() {
			["h264"] = "avc1.640028", ["hevc"] = "hvc1.1.6.L150.B0", ["av1"] = "av01.0.08M.08", ["vp9"] = "vp09.00.40.08",
		};
		static readonly Dictionary<string, string> Mp4Audio = new() {
			["aac"] = "mp4a.40.2", ["mp3"] = "mp4a.6B", ["opus"] = "opus", ["flac"] = "flac", ["ac3"] = "ac-3", ["eac3"] = "ec-3",
		};
		static readonly Dictionary<string, string> WebmVideo = new() { ["vp8"] = "vp8", ["vp9"] = "vp9", ["av1"] = "av01.0.08M.08" };
		static readonly Dictionary<string, string> WebmAudio = new() { ["opus"] = "opus", ["vorbis"] = "vorbis" };

		static string Extension(DuplicateItem item) => Path.GetExtension(item.Path).ToLowerInvariant();

		/// <summary>The content type of a file browsers may know, null for all others.</summary>
		public static string? ContainerOf(DuplicateItem item) => Extension(item) switch {
			".mp4" or ".m4v" or ".mov" => "video/mp4",
			".webm" => "video/webm",
			_ => null
		};

		/// <summary>AVI and WMV store no usable times for the pictures of these formats.</summary>
		static bool CanRepack(DuplicateItem item) =>
			Mp4Video.ContainsKey(item.Format ?? "") && Extension(item) is not (".avi" or ".divx" or ".wmv" or ".asf");

		/// <summary>In recordings the sound carries its description in every piece, and MP4 wants it once, before there is a piece.</summary>
		static bool CanCopySound(DuplicateItem item) => item.AudioFormat == "aac" && FFToolsUtils.SeekLeadIn(item.Path) == TimeSpan.Zero;

		static string TypeOf(string container, string video, string? audio) =>
			$"{container}; codecs=\"{video}{(audio == null ? "" : ", " + audio)}\"";

		/// <summary>
		/// A format missing from the lists rules a way out: a browser that knows the picture but
		/// not the sound plays the file without a word about it.
		/// </summary>
		public static IReadOnlyList<PlayMethod> MethodsFor(DuplicateItem item, bool convert) {
			var methods = new List<PlayMethod>();
			string video = item.Format ?? "", sound = item.AudioFormat ?? "";
			bool silent = sound.Length == 0;

			if (ContainerOf(item) is { } container) {
				var (videos, sounds) = container == "video/webm" ? (WebmVideo, WebmAudio) : (Mp4Video, Mp4Audio);
				if (videos.TryGetValue(video, out var v) && (sounds.TryGetValue(sound, out var s) || silent))
					methods.Add(new("file", TypeOf(container, v, s), "Plays the original file"));
			}
			if (CanRepack(item))
				methods.Add(new("repack", TypeOf("video/mp4", Mp4Video[video], silent ? null : Mp4Audio["aac"]),
					silent || CanCopySound(item) ? "Plays repacked, without loss" : "Plays repacked, only the sound is converted"));
			if (convert)
				methods.Add(new("convert", TypeOf("video/mp4", "avc1.42E01F", silent ? null : Mp4Audio["aac"]),
					$"Converted for playback, {Lines(item)}p"));
			return methods;
		}

		static int Lines(DuplicateItem item) =>
			item.FrameSize?.Split('x') is [var w, var h] && int.TryParse(w, out int width) && int.TryParse(h, out int height) && width > 0 && height > 0
				? Math.Min(MaxLines, Math.Min(width, height)) : MaxLines;

		public static PlayPair Pair(DuplicateItem a, DuplicateItem b, Settings settings, bool convert) {
			var (offsetA, offsetB) = FramePositions.Offsets(a, b);
			var frames = new List<PlayFrame>();
			for (int i = 0; i < FramePositions.FrameCount(a, b, settings); i++) {
				var (atA, atB) = FramePositions.AlignedPair(a, b, i, settings);
				frames.Add(new(atA.TotalSeconds + offsetA, atA.TotalSeconds, atB.TotalSeconds));
			}
			return new(Side(a, offsetA), Side(b, offsetB), frames, FramePositions.MiddleFrame(frames.Count), offsetA != offsetB, convert);

			PlaySide Side(DuplicateItem item, double offset) =>
				new(item.Path, item.Duration.TotalSeconds, offset, float.IsFinite(item.Fps) && item.Fps > 0 ? item.Fps : 25, MethodsFor(item, convert));
		}

		/// <summary>
		/// The FFmpeg command for a stream of short pieces (fragmented MP4) from a place in the
		/// file on, in which every picture has the time it has in the file. A repacked stream
		/// starts with the full picture before that place.
		/// </summary>
		public static List<string> Arguments(DuplicateItem item, double from, bool convert) {
			List<string> args = ["-hide_banner", "-loglevel", "error", "-nostdin",
				"-copyts", "-start_at_zero", "-ss", Math.Max(0, from - FFToolsUtils.SeekLeadIn(item.Path).TotalSeconds).ToString("0.###", CultureInfo.InvariantCulture),
				"-i", FFToolsUtils.LongPathFix(item.Path),
				"-map", "0:V:0", "-map", "0:a:0?", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1"];
			if (convert) {
				string shorter = $"trunc(min({MaxLines},min(iw,ih))/2)*2";
				args.AddRange(["-vf", $"scale=w='if(gt(iw,ih),-2,{shorter})':h='if(gt(iw,ih),{shorter},-2)'",
					"-c:v", "libx264", "-preset", "ultrafast", "-crf", "23", "-pix_fmt", "yuv420p"]);
			}
			else {
				args.AddRange(["-c:v", "copy"]);
				if (item.Format == "hevc") args.AddRange(["-tag:v", "hvc1"]); // the only one Safari takes
			}
			args.AddRange(!convert && CanCopySound(item)
				? ["-c:a", "copy"]
				: ["-c:a", "aac", "-ac", "2"]);
			args.AddRange(["-output_ts_offset", TimeShift.ToString(CultureInfo.InvariantCulture), "-avoid_negative_ts", "disabled", "-use_editlist", "0",
				"-movflags", "empty_moov+default_base_moof+frag_discont", "-frag_duration", "500000", "-f", "mp4", "pipe:1"]);
			return args;
		}
	}
}
