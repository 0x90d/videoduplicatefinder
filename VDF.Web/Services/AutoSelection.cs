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

using VDF.Core;
using VDF.Core.ViewModels;

namespace VDF.Web.Services {
	public enum AutoSelectMode { LowestQuality, SmallestFile, LargestFile, Oldest, Newest, HundredPercentEqual, IdenticalExceptSize }

	/// <summary>
	/// The rules of the results page's "Select" menu. Each picks one file per group to keep and
	/// selects the others for deletion, on top of what is selected already.
	/// </summary>
	public static class AutoSelection {
		static readonly VDF.Core.Utils.QualityRanker.Criterion<DuplicateItem>[] Criteria = {
			new("Duration",      d => d.Duration,        videoOnly: true),
			new("Resolution",    d => d.FrameSizeInt,    videoOnly: false),
			new("Bitrate",       d => d.BitRateKbs,      videoOnly: true),
			new("FPS",           d => d.Fps,             videoOnly: true),
			new("Audio Bitrate", d => d.AudioSampleRate, videoOnly: true),
			new("Size",          d => d.SizeLong,        videoOnly: false, ascending: true),
		};

		/// <summary>The file "Keep best" keeps, and the one marked "Best" on the page.</summary>
		public static DuplicateItem PickBest(List<DuplicateItem> items) =>
			VDF.Core.Utils.QualityRanker.PickKeeper(items, Criteria, d => d.IsImage);

		public static void Apply(IReadOnlyCollection<DuplicateItem> all, AutoSelectMode mode,
			Func<List<DuplicateItem>, DuplicateItem> pickHighestQuality, HashSet<DuplicateItem> selected) {
			foreach (var group in all.GroupBy(d => d.GroupId)) {
				var items = group.ToList();
				if (mode == AutoSelectMode.IdenticalExceptSize)
					items = FirstIdenticalExceptSize(items);
				if (items.Count < 2 || !AppliesTo(items, mode)) continue;

				DuplicateItem? keeper = mode switch {
					AutoSelectMode.LowestQuality => pickHighestQuality(items),
					AutoSelectMode.SmallestFile => items.OrderByDescending(d => d.SizeLong).First(),
					AutoSelectMode.LargestFile or AutoSelectMode.IdenticalExceptSize => Smallest(items),
					AutoSelectMode.Oldest => items.OrderByDescending(d => d.DateCreated).First(),
					AutoSelectMode.Newest => items.OrderBy(d => d.DateCreated).First(),
					_ => items[0]
				};
				if (keeper != null)
					SelectAllBut(keeper, items, selected);
			}
		}

		/// <summary>
		/// Also takes the kept file out of the selection: "keep largest" followed by "keep
		/// smallest" would otherwise leave both files of a pair selected, and deleting them
		/// would leave no copy.
		/// </summary>
		public static void SelectAllBut(DuplicateItem keeper, IEnumerable<DuplicateItem> items, HashSet<DuplicateItem> selected) {
			foreach (var item in items)
				if (item.Path != keeper.Path)
					selected.Add(item);
				else
					selected.Remove(item);
		}

		static bool AppliesTo(List<DuplicateItem> items, AutoSelectMode mode) => mode switch {
			AutoSelectMode.HundredPercentEqual => items.All(i => i.Similarity >= 100f),
			// The smallest file of such a group is an excerpt; keeping it alone would lose the rest.
			AutoSelectMode.LargestFile => !items.Any(i => i.Flags.HasFlag(DuplicateFlags.PartialClip)),
			_ => true
		};

		/// <summary>The files that differ from one another in size only, as the desktop app picks them.</summary>
		static List<DuplicateItem> FirstIdenticalExceptSize(List<DuplicateItem> items) =>
			items.Select(first => items.Where(first.IsIdenticalExceptSize).ToList())
				.FirstOrDefault(same => same.Count > 1) ?? [];

		/// <summary>
		/// A file of unknown or zero size is no copy worth keeping, and one that was deleted before
		/// (it stays listed when deleted content is remembered) is none at all.
		/// </summary>
		static DuplicateItem? Smallest(List<DuplicateItem> items) =>
			items.OrderBy(d => d.SizeLong <= 0).ThenBy(d => d.SizeLong).FirstOrDefault(d => !ScanEngine.PathIsTombstone(d.Path));
	}
}
