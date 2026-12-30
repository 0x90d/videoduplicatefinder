// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GPLv3 as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU General Public License for more details.
//     You should have received a copy of the GNU General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Linq;
using ReactiveUI;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM : ReactiveObject {

		internal static readonly Dictionary<string, QualityRanker.Criterion<DuplicateItemVM>> QualityCriteriaMap =
			QualityCriteria.Default
				.Append(QualityCriteria.SizeLarger)
				.Append(QualityCriteria.Codec(() => Data.SettingsFile.Instance.PreferredCodecs))
				.ToDictionary(c => c.Name, c => c.For<DuplicateItemVM>(d => d.ItemInfo));

		/// <summary>
		/// Not in the saved order means off, unlike every other criterion (#986): settings from before
		/// it existed have no way to say so, and it must not change anyone's best files on its own.
		/// </summary>
		internal const string OptInCriterion = "Codec";

		/// <summary>Every criterion, in the user's order, for the dialog. The codec starts right above the bitrate it corrects.</summary>
		internal static List<string> CompleteOrder(IEnumerable<string> saved) {
			var order = saved.Where(QualityCriteriaMap.ContainsKey).Distinct().ToList();
			order.AddRange(QualityCriteriaMap.Keys.Where(k => k != OptInCriterion).Except(order).ToList());
			if (!order.Contains(OptInCriterion))
				order.Insert(order.IndexOf("Bitrate"), OptInCriterion);
			return order;
		}

		// Yields criteria in the user's chosen order, then appends any map entries the
		// user's saved list doesn't include. This lets newly added criteria (e.g. Size)
		// take effect as a final tiebreaker for users with pre-existing settings,
		// without overwriting their explicit ordering.
		// Criteria the user switched off are skipped, wherever they stand (#885).
		internal static IEnumerable<QualityRanker.Criterion<DuplicateItemVM>> ResolveCriteria(IEnumerable<string> names, ICollection<string> disabled) {
			var seen = new HashSet<string>();
			foreach (var name in names)
				if (QualityCriteriaMap.TryGetValue(name, out var c) && seen.Add(name) && !disabled.Contains(name))
					yield return c;
			foreach (var kv in QualityCriteriaMap)
				if (kv.Key != OptInCriterion && !seen.Contains(kv.Key) && !disabled.Contains(kv.Key))
					yield return kv.Value;
		}

		/// <summary>The criteria the quality ranking uses, in order: the user's order minus what they switched off.</summary>
		IEnumerable<QualityRanker.Criterion<DuplicateItemVM>> ActiveQualityCriteria =>
			ResolveCriteria(QualityCriteriaOrder, Data.SettingsFile.Instance.QualityCriteriaDisabled);

		/// <summary>The file the quality ranking keeps, never one that was already deleted while another still exists.</summary>
		internal static DuplicateItemVM PickBestExisting(IReadOnlyCollection<DuplicateItemVM> items,
				IReadOnlyCollection<QualityRanker.Criterion<DuplicateItemVM>> criteria, Func<DuplicateItemVM, bool> isTombstone) =>
			QualityRanker.PickExisting(items, c => QualityRanker.PickKeeper(c, criteria, d => d.ItemInfo.IsImage), isTombstone);

		/// <summary>
		/// Fills in item.IsBestQuality and item.IsBestCodec for the Expression Builder (#986). A file
		/// that no longer exists is never the best one: "!item.IsBestQuality" would check the last
		/// real copy of the group. Only the winner is looked up on disk.
		/// </summary>
		internal static void MarkBestForExpression(IEnumerable<List<DuplicateItemVM>> groups,
				IEnumerable<QualityRanker.Criterion<DuplicateItemVM>> criteria, IReadOnlyList<string> preferredCodecs,
				Func<DuplicateItemVM, bool> isTombstone) {
			var ranking = criteria.ToList();
			foreach (var group in groups) {
				DuplicateItemVM? best = PickBestExisting(group, ranking, isTombstone);
				if (isTombstone(best)) best = null;
				int topCodec = group.Max(d => QualityCriteria.CodecRank(d.ItemInfo.Format, preferredCodecs));
				foreach (var d in group) {
					d.ItemInfo.IsBestQuality = ReferenceEquals(d, best);
					d.ItemInfo.IsBestCodec = QualityCriteria.CodecRank(d.ItemInfo.Format, preferredCodecs) == topCodec;
				}
			}
		}

		/// <summary>
		/// Whether the larger file counts as the better size: "Size (larger file wins)" is
		/// switched on and ranks above "Size (smaller file wins)", or the latter is off. With
		/// neither size criterion in use, the smaller file stays green, as it always was.
		/// </summary>
		internal static bool PrefersLargerSize(IEnumerable<string> order, ICollection<string> disabled) {
			foreach (var criterion in ResolveCriteria(order, disabled)) {
				if (criterion.Name == "SizeLarger") return true;
				if (criterion.Name == "Size") return false;
			}
			return false;
		}

		/// <summary>
		/// Re-marks each group's best size for the size direction in use, so the green size
		/// is the one the ranking prefers (#895, #915). The scan marks the smallest.
		/// </summary>
		bool sizePreferenceApplied;
		/// <summary>
		/// Leaves the scan's marks alone for everyone on the default direction; re-marks while
		/// the larger file is preferred, and once more to put the smaller back after switching.
		/// </summary>
		void ApplySizePreferenceIfChanged() {
			bool preferLarger = PrefersLargerSize(QualityCriteriaOrder, Data.SettingsFile.Instance.QualityCriteriaDisabled);
			if (!preferLarger && !sizePreferenceApplied) return;
			ApplySizePreference(Duplicates, preferLarger);
			sizePreferenceApplied = preferLarger;
		}

		internal static void ApplySizePreference(IEnumerable<DuplicateItemVM> items, bool preferLarger) {
			foreach (var group in items.GroupBy(d => d.ItemInfo.GroupId)) {
				long best = preferLarger ? group.Max(d => d.ItemInfo.SizeLong) : group.Min(d => d.ItemInfo.SizeLong);
				foreach (var d in group)
					d.ItemInfo.IsBestSize = d.ItemInfo.SizeLong == best;
			}
		}
	}

	sealed class ReferenceEqualityComparer<T> : IEqualityComparer<T> where T : class {
		public static readonly ReferenceEqualityComparer<T> Instance = new();
		public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
		public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
	}
}
