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

using Avalonia.Media;

namespace VDF.GUI.Utils;

/// <summary>Text that mixes writing directions, for languages written from right to left.</summary>
static class Bidi {
	const char LeftToRightIsolate = '\u2066', PopDirectionalIsolate = '\u2069', RightToLeftMark = '\u200F';

	/// <summary>
	/// Keeps a value that reads from left to right ("667.6 MB", a path) in one piece inside a
	/// sentence that reads from right to left. Without it, the number and the unit join
	/// different neighbors: "save up to 667.6 MB · 0 on disk" was shown as "MB · 0 667.6".
	/// Returns the value as it is in left to right languages.
	/// </summary>
	public static string Isolate(string value) => Isolate(value, App.Lang.IsRightToLeft);

	internal static string Isolate(string value, bool rightToLeft) =>
		rightToLeft && value.Length > 0 ? LeftToRightIsolate + value + PopDirectionalIsolate : value;

	/// <summary>
	/// Keeps the punctuation at the end of a right to left sentence at its end, on the left.
	/// Avalonia's TextBlock (12.1.6) closes each paragraph with a marker that its bidi pass takes
	/// for a Latin letter, so a period after a Latin word or a unit ("... Linux.") counted as
	/// part of the Latin text and moved to its right. An invisible mark takes the letter's place.
	/// </summary>
	public static string CloseSentence(string text) => CloseSentence(text, App.Lang.IsRightToLeft);

	internal static string CloseSentence(string text, bool rightToLeft) =>
		rightToLeft && text.Length > 0 && !char.IsLetterOrDigit(text[^1]) && !char.IsWhiteSpace(text[^1])
			&& DirectionOf(text, true) == FlowDirection.RightToLeft ? text + RightToLeftMark : text;

	/// <summary>
	/// The direction of text whose language is not known, such as a log line that is translated
	/// or not: that of its first letter, as Unicode has it. Always left to right in a left to
	/// right interface, where nothing changes.
	/// </summary>
	public static FlowDirection DirectionOf(string? text) => DirectionOf(text, App.Lang.IsRightToLeft);

	internal static FlowDirection DirectionOf(string? text, bool rightToLeft) {
		if (!rightToLeft) return FlowDirection.LeftToRight;
		foreach (char c in text ?? string.Empty)
			if (char.IsLetter(c))
				return c is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFC'
					? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
		return FlowDirection.RightToLeft;
	}
}
