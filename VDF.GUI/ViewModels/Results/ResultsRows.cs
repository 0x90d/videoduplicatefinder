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

using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace VDF.GUI.ViewModels {

	/// <summary>
	/// Header entry of the flattened results list: one per duplicate group, followed by its
	/// <see cref="ResultsItemRow"/> members (unless collapsed). Immutable — the list is
	/// rebuilt whenever grouping-relevant state changes.
	/// </summary>
	public sealed class ResultsGroupHeader {
		public required Guid GroupId { get; init; }
		/// <summary>1-based position in the current sort order, for the "Group N" title.</summary>
		public int GroupNumber { get; internal set; }
		public required IReadOnlyList<ResultsItemRow> Rows { get; init; }
		public int FileCount => Rows.Count;
		/// <summary>Sum of member sizes; missing files count as 0.</summary>
		public long TotalBytes { get; init; }
		/// <summary>Bytes freed if only the largest member were kept.</summary>
		public long WastedBytes { get; init; }
		public float SimilarityMin { get; init; }
		public float SimilarityMax { get; init; }
		/// <summary>Group contains a tombstone: content the user already deleted matched again.</summary>
		public bool HasTombstone { get; init; }
		/// <summary>Group contains a member on an unmounted drive.</summary>
		public bool HasOffline { get; init; }
		/// <summary>Members that are neither tombstones nor offline.</summary>
		public int OnDiskCount { get; init; }
		public bool HasCheckedItems { get; init; }
		/// <summary>Member rows are omitted from the flattened list while collapsed.</summary>
		public bool IsCollapsed { get; init; }
		/// <summary>A member was matched by the grayscale comparison (combined mode, #842).</summary>
		public bool HasGrayscaleMatches { get; init; }
		/// <summary>A member was matched by the pHash comparison (combined mode, #842).</summary>
		public bool HasPHashMatches { get; init; }

		/// <summary>Localized "Group N" title, set by the builder from the active formats.</summary>
		public string Title { get; internal set; } = string.Empty;
		/// <summary>Localized "3 files · 1.9 GB · save up to 1.2 GB" line, set by the builder.</summary>
		public string Summary { get; internal set; } = string.Empty;

		/// <summary>What a screen reader says for this row ("Group 1, 2 files · 2.4 GB, 98.4–100 %").</summary>
		public string AccessibleName => ResultsAccessibleText.DescribeGroup(this);

		public string SimilarityRangeDisplay {
			get {
				string min = SimilarityMin.ToString("0.#", CultureInfo.CurrentCulture);
				string max = SimilarityMax.ToString("0.#", CultureInfo.CurrentCulture);
				return min == max ? $"{max} %" : $"{min}–{max} %";
			}
		}
	}

	/// <summary>
	/// Member entry of the flattened results list, wrapping the shared item VM. Not a ReactiveObject:
	/// every rebuild creates all rows again, and that costs about 1 KB per row as soon as one of its
	/// properties is set, half a second for 200,000 files.
	/// </summary>
	public sealed class ResultsItemRow : INotifyPropertyChanged {
		public ResultsItemRow(DuplicateItemVM item) => Item = item;

		public event PropertyChangedEventHandler? PropertyChanged;
		void Set<T>(ref T field, T value, [CallerMemberName] string? name = null) {
			if (EqualityComparer<T>.Default.Equals(field, value)) return;
			field = value;
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
		}

		public DuplicateItemVM Item { get; }
		public ResultsGroupHeader Group { get; internal set; } = null!;
		/// <summary>The member the quality ranker would keep; shown as the BEST badge.</summary>
		public bool IsBest { get; internal set => Set(ref field, value); }
		/// <summary>BEST badge tooltip: which quality criterion decided (#839).</summary>
		public string? BestTooltip { get; internal set => Set(ref field, value); }
		/// <summary>"Already deleted" and offline badges, set by the builder, and by the background check for a file that is gone since.</summary>
		public bool IsTombstone { get; internal set => Set(ref field, value); }
		public bool IsOffline { get; internal set => Set(ref field, value); }
		/// <summary>
		/// This member's HDR format beats at least one other member of the group — only
		/// then does the HDR chip turn green. In uniform groups (all HDR10, or all SDR)
		/// the chip stays neutral: there is nothing to win.
		/// </summary>
		public bool HdrIsUpgrade { get; internal set; }
		/// <summary>
		/// What a screen reader says for this row, set along with the badges. The checked state is
		/// not part of it, the view adds it.
		/// </summary>
		public string AccessibleName { get; internal set => Set(ref field, value); } = string.Empty;

		/// <summary>
		/// Metrics in which every member of the group has the same value. Those are shown
		/// neutral: there is nothing to win, and all-green read as "all equally good" next
		/// to groups where green means better (#888, #915). Set by the builder.
		/// </summary>
		public bool SameDuration { get; internal set; }
		public bool SameFrameSize { get; internal set; }
		public bool SameSize { get; internal set; }
		public bool SameBitRate { get; internal set; }
		public bool SameAudioBitRate { get; internal set; }

		public bool DurationHi => !SameDuration && Item.ItemInfo.IsBestDuration;
		public bool DurationLo => !SameDuration && !Item.ItemInfo.IsBestDuration;
		public bool FrameSizeHi => !SameFrameSize && Item.ItemInfo.IsBestFrameSize;
		public bool FrameSizeLo => !SameFrameSize && !Item.ItemInfo.IsBestFrameSize;
		public bool SizeHi => !SameSize && Item.ItemInfo.IsBestSize;
		public bool SizeLo => !SameSize && !Item.ItemInfo.IsBestSize;
		public bool BitRateHi => !SameBitRate && Item.ItemInfo.IsBestBitRateKbs;
		public bool BitRateLo => !SameBitRate && !Item.ItemInfo.IsBestBitRateKbs;
		public bool AudioBitRateHi => !SameAudioBitRate && Item.ItemInfo.IsBestAudioBitRateKbs;
		public bool AudioBitRateLo => !SameAudioBitRate && !Item.ItemInfo.IsBestAudioBitRateKbs;
	}

	/// <summary>
	/// Expanded per-file details panel, inserted directly after its owning row (Tier 2 of
	/// the metadata model: verbose facts that don't rank live here, not in columns).
	/// Text lines are precomputed here so the template binds plain strings.
	/// </summary>
	public sealed class ResultsDetailsRow {
		public ResultsDetailsRow(ResultsItemRow row, RowSpeechWords? words = null) {
			Row = row;
			words ??= RowSpeechWords.Default;
			var culture = CultureInfo.CurrentCulture;
			var info = row.Item.ItemInfo;
			VideoText = Data.ResultsBadgeRules.BuildVideoLine(info, culture);
			AudioText = Data.ResultsBadgeRules.BuildAudioLine(info, culture);
			FileText = Data.ResultsBadgeRules.BuildFileLine(info, culture);
			AudioLanguagesText = string.IsNullOrEmpty(info.AudioLanguages) ? string.Empty : string.Format(culture, words.LanguagesLine, info.AudioLanguages);
			SubtitlesText = info.SubtitleLanguages ?? string.Empty;
			SubtitlesSpokenText = SubtitlesText.Length == 0 ? string.Empty : string.Format(culture, words.SubtitlesLine, SubtitlesText);
		}
		public ResultsItemRow Row { get; }
		public DuplicateItemVM Item => Row.Item;
		public string VideoText { get; }
		public string AudioText { get; }
		public string FileText { get; }
		/// <summary>"Languages: GER, ENG" (#899); empty when no audio track is tagged.</summary>
		public string AudioLanguagesText { get; }
		/// <summary>"GER, ?" under the Subtitles heading; empty when the file has none.</summary>
		public string SubtitlesText { get; }
		public string SubtitlesSpokenText { get; }
		public bool HasAudio => AudioText.Length > 0 || AudioLanguagesText.Length > 0;
		public bool HasAudioLanguages => AudioLanguagesText.Length > 0;
		public bool HasSubtitles => SubtitlesText.Length > 0;
		public string AccessibleName => ResultsAccessibleText.DescribeDetails(this);
		public bool IsImage => Item.ItemInfo.IsImage;
	}

	/// <summary>
	/// Localizable format fragments used by <see cref="ResultsListBuilder"/> for header text.
	/// Defaults are English; the VM substitutes translations at runtime, tests use defaults.
	/// </summary>
	public sealed record GroupSummaryFormats {
		public string GroupTitle { get; init; } = "Group {0}";
		public string Files { get; init; } = "{0} files";
		public string SingleFile { get; init; } = "1 file";
		public string SaveUpTo { get; init; } = "save up to {0}";
		public string OnDisk { get; init; } = "{0} on disk";
		public string PreviouslyDeleted { get; init; } = "previously deleted content";
		public static readonly GroupSummaryFormats Default = new();
	}
}
