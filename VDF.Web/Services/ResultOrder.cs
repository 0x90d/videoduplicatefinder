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

		public static List<ResultGroup> Groups(IReadOnlyList<ResultGroup> all, string filter, string sort, IReadOnlySet<DuplicateItem>? selectedOnly) {
			filter = filter.Trim();
			var shown = all.Where(g => (filter.Length == 0 || g.Files.Any(f => Matches(f.Path, filter))) &&
				(selectedOnly == null || g.Files.Any(selectedOnly.Contains)));
			// Each of these leaves groups that are alike in their usual order.
			return (sort switch {
				"total" => shown.OrderByDescending(g => g.TotalSize),
				"count" => shown.OrderByDescending(g => g.Files.Count),
				"similarity" => shown.OrderByDescending(g => g.Files.Min(f => f.Similarity)),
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
