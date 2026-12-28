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
using VDF.Core.ViewModels;

namespace VDF.Web.Services {
	/// <summary>How the results page writes its values. English like the page, whatever the server's language is.</summary>
	internal static class ResultText {
		static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

		/// <summary>"1 file", "1,240 files", "2 matches".</summary>
		public static string Count(int n, string word) => $"{n.ToString("N0", Inv)} {word}{(n == 1 ? "" : word.EndsWith("ch") ? "es" : "s")}";
		public static string Number(int n) => n.ToString("N0", Inv);

		public static string Size(long bytes) {
			if (bytes < 0) return "?";
			double mb = bytes / (1024d * 1024);
			if (mb >= 1024 * 1024) return (mb / (1024 * 1024)).ToString("F2", Inv) + " TB";
			if (mb >= 1024) return (mb / 1024).ToString("F1", Inv) + " GB";
			if (mb >= 100) return mb.ToString("F0", Inv) + " MB";
			if (mb >= 1) return mb.ToString("F1", Inv) + " MB";
			return bytes >= 1024 ? (bytes / 1024d).ToString("F0", Inv) + " KB" : bytes + " B";
		}

		/// <summary>"2:05", "1:02:05".</summary>
		public static string Time(TimeSpan t) =>
			t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

		public static string Similarity(float value) {
			// 99.97 is not 100.
			string text = (value < 100f ? Math.Min(value, 99.9f) : value).ToString("F1", Inv);
			return text.EndsWith(".0") ? text[..^2] : text;
		}

		/// <summary>"96.4 to 100%", or "100%" when all files are the same.</summary>
		public static string SimilarityRange(ResultGroup group) {
			string low = Similarity(group.Files.Min(f => f.Similarity)), high = Similarity(group.Files.Max(f => f.Similarity));
			return low == high ? low + "%" : $"{low} to {high}%";
		}

		public static string Day(DateTime date) => date.ToString("yyyy-MM-dd", Inv);
		/// <summary>"28 December, 21:40".</summary>
		public static string Moment(DateTimeOffset at) => at.ToLocalTime().ToString("d MMMM, HH:mm", Inv);
		public static string LongDay(DateTime utc) => utc.ToLocalTime().ToString(utc.Year == DateTime.UtcNow.Year ? "d MMMM" : "d MMMM yyyy", Inv);

		public static string Remaining(TimeSpan left) =>
			left <= TimeSpan.Zero ? string.Empty
			: left.TotalMinutes < 1 ? "less than a minute left"
			: left.TotalHours < 1 ? $"about {Math.Round(left.TotalMinutes)} min left"
			: $"about {(int)left.TotalHours} h {left.Minutes} min left";

		public static string Codec(string? format) => format?.ToLowerInvariant() switch {
			null or "" => "?",
			"h264" => "H.264",
			"mpeg1video" => "MPEG-1",
			"mpeg2video" => "MPEG-2",
			"mpeg4" => "MPEG-4",
			"prores" => "ProRes",
			_ => format.ToUpperInvariant()
		};
	}

	/// <param name="Delta">The difference to the best file of the group; null for the best one and where all are alike.</param>
	/// <param name="Class">"hi" for the best value, "lo" for one that is behind.</param>
	public sealed record MetricValue(string Text, string? Delta = null, string Class = "");

	/// <summary>The values of a group's files against each other.</summary>
	public sealed class GroupMetrics {
		readonly TimeSpan longest;
		readonly double mostPixels, highestBitRate, highestFps, smallest;
		readonly bool sameDuration, samePixels, sameBitRate, sameFps, sameSize;

		public GroupMetrics(IReadOnlyList<DuplicateItem> files) {
			longest = files.Max(f => f.Duration);
			mostPixels = files.Max(Pixels);
			highestBitRate = files.Max(f => (double)f.BitRateKbs);
			highestFps = files.Max(f => (double)f.Fps);
			smallest = files.Min(f => (double)f.SizeLong);
			sameDuration = files.All(f => (longest - f.Duration).TotalSeconds < 1);
			samePixels = files.All(f => Percent(Pixels(f), mostPixels) == 0);
			sameBitRate = files.All(f => Percent((double)f.BitRateKbs, highestBitRate) == 0);
			sameFps = files.All(f => Percent(f.Fps, highestFps) == 0);
			sameSize = files.All(f => Percent(f.SizeLong, smallest) == 0);
		}

		/// <summary>Width times height; <see cref="DuplicateItem.FrameSizeInt"/> is their sum.</summary>
		internal static double Pixels(DuplicateItem file) =>
			file.FrameSize?.Split('x') is [var w, var h] && int.TryParse(w, out int width) && int.TryParse(h, out int height)
				? (double)width * height : file.FrameSizeInt;

		static double Percent(double value, double best) =>
			best <= 0 || double.IsNaN(value) || double.IsNaN(best) ? 0 : Math.Round((value - best) / best * 100);

		static MetricValue Compare(string text, double percent, bool allSame, string behind = "lo") =>
			allSame ? new(text)
			: percent == 0 ? new(text, null, "hi")
			: new(text, percent.ToString("+0;-0", CultureInfo.InvariantCulture) + "%", behind);

		public MetricValue Duration(DuplicateItem f) {
			var missing = longest - f.Duration;
			string text = ResultText.Time(f.Duration);
			return sameDuration ? new(text)
				: missing.TotalSeconds < 1 ? new(text, null, "hi")
				: new(text, "\u2212" + ResultText.Time(missing), "lo");
		}
		public MetricValue Resolution(DuplicateItem f) => Compare(f.FrameSize?.Replace('x', '\u00d7') ?? "?", Percent(Pixels(f), mostPixels), samePixels);
		/// <summary>The smallest file is the best one, but a large one is not worse for that.</summary>
		public MetricValue Size(DuplicateItem f) => Compare(ResultText.Size(f.SizeLong), Percent(f.SizeLong, smallest), sameSize, "");
		public MetricValue BitRate(DuplicateItem f) => Compare(f.BitRateKbs.ToString("N0", CultureInfo.InvariantCulture) + " kbps", Percent((double)f.BitRateKbs, highestBitRate), sameBitRate);
		public MetricValue Fps(DuplicateItem f) => Compare(f.Fps.ToString("0.##", CultureInfo.InvariantCulture) + " fps", Percent(f.Fps, highestFps), sameFps);
	}
}
