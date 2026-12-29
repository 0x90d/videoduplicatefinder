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
using System.IO.Enumeration;
using VDF.Core.ViewModels;

namespace VDF.Web.Services {
	/// <summary>Which groups the results page shows and in what order.</summary>
	internal static class ResultOrder {
		public static readonly (string Key, string Name)[] GroupSorts = [
			("waste", "Space to free"), ("total", "Group total size"), ("count", "File count"),
			("similarity", "Similarity"), ("date", "Date"), ("path", "Folder path"),
		];
		public static readonly (string Key, string Name)[] FileSorts = [
			("", "Similarity"), ("size", "Size"), ("resolution", "Resolution"), ("duration", "Duration"),
			("bitrate", "Bitrate"), ("date", "Date"), ("name", "Name"),
		];

		/// <param name="minSimilarity">In percent. Groups below it are left out; 0 leaves out none.</param>
		public static List<ResultGroup> Groups(IReadOnlyList<ResultGroup> all, string filter, string sort, IReadOnlySet<DuplicateItem>? selectedOnly, float minSimilarity = 0) {
			filter = filter.Trim();
			var shown = all.Where(g => (filter.Length == 0 || g.Files.Any(f => Matches(f.Path, filter))) &&
				(selectedOnly == null || g.Files.Any(selectedOnly.Contains)) &&
				(minSimilarity <= 0 || ShownSimilarity(g) >= minSimilarity));
			// Each of these leaves groups that are alike in their usual order.
			return (sort switch {
				"total" => shown.OrderByDescending(g => g.TotalSize),
				"count" => shown.OrderByDescending(g => g.Files.Count),
				"similarity" => shown.OrderByDescending(Similarity),
				"date" => shown.OrderByDescending(g => g.Files.Max(f => f.DateCreated)),
				"path" => shown.OrderBy(g => Path.GetDirectoryName(g.Files[0].Path), StringComparer.OrdinalIgnoreCase),
				_ => shown.OrderByDescending(g => g.Savings),
			}).ToList();
		}

		public static List<DuplicateItem> Files(IEnumerable<DuplicateItem> files, string? sort) => (sort switch {
			"size" => files.OrderByDescending(f => f.SizeLong),
			"resolution" => files.OrderByDescending(GroupMetrics.Pixels),
			"duration" => files.OrderByDescending(f => f.Duration),
			"bitrate" => files.OrderByDescending(f => f.BitRateKbs),
			"date" => files.OrderByDescending(f => f.DateCreated),
			"name" => files.OrderBy(f => Path.GetFileName(f.Path), StringComparer.OrdinalIgnoreCase),
			_ => files.OrderByDescending(f => f.Similarity),
		}).ToList();

		/// <summary>A group is as similar as its least similar file: the low end of the range in its head.</summary>
		static float Similarity(ResultGroup group) => group.Files.Min(f => f.Similarity);

		// The number as the page writes it, so that a group that says "95%" passes a filter of 95
		// although its files are 94.96% alike.
		static float ShownSimilarity(ResultGroup group) =>
			float.Parse(ResultText.Similarity(Similarity(group)), CultureInfo.InvariantCulture);

		/// <summary>What was typed into the similarity filter, in percent. Nothing, or no number, is 0.</summary>
		internal static float ParseSimilarity(string? text) =>
			float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && value > 0
				? Math.Min(value, 100f) : 0f;

		// Substring match by default; * and ? switch to wildcard matching (same rules as the GUI filter).
		// Backslashes are escaped because MatchesSimpleExpression treats '\' in the pattern as an
		// escape character: raw Windows paths would never match (#864).
		internal static bool Matches(string path, string filter) {
			if (filter.IndexOfAny(['*', '?']) < 0)
				return path.Contains(filter, StringComparison.OrdinalIgnoreCase);
			string pattern = filter.Replace("\\", "\\\\");
			if (!pattern.StartsWith('*')) pattern = "*" + pattern;
			if (!pattern.EndsWith('*')) pattern += "*";
			return FileSystemName.MatchesSimpleExpression(pattern, path);
		}
	}
}
