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
using System.Text.Json;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// Placeholders and notes are italic. In Arabic they were rows of empty boxes, because the
/// default font's italic has no Arabic letters and no fallback font was named for them (#944).
/// </summary>
public class LocaleGlyphTests {

	/// <summary>Characters drawn as the "missing glyph" box.</summary>
	static HashSet<char> Missing(string text, FontStyle style) {
		using var layout = new TextLayout(text, new Typeface(FontFamily.Default, style), 13, Brushes.White);
		var missing = new HashSet<char>();
		foreach (var run in layout.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>()) {
			// Clusters count within the run's own text buffer; the first one is where it starts.
			var glyphs = run.ShapedBuffer;
			int first = glyphs.Min(g => g.GlyphCluster);
			foreach (var glyph in glyphs.Where(g => g.GlyphIndex == 0)) {
				char c = run.Text.Span[glyph.GlyphCluster - first];
				if (!char.IsControl(c) && !char.IsWhiteSpace(c))
					missing.Add(c);
			}
		}
		return missing;
	}

	[Fact]
	public Task ItalicText_ShowsEveryLetterThatUprightTextShows() => HeadlessUi.Run(() => {
		// Compared with upright text, so a machine without fonts for a language does not fail.
		Assert.Contains("ar", App.Lang.AvailableLanguages);
		var failures = new List<string>();
		foreach (string lang in App.Lang.AvailableLanguages) {
			using var stream = AssetLoader.Open(new Uri($"avares://VDF.GUI/Assets/Locales/{lang}.json"));
			string letters = string.Join(" ", string.Concat(JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!.Values)
				.Where(c => !char.IsControl(c) && !char.IsSurrogate(c)).Distinct().Order());
			var lost = Missing(letters, FontStyle.Italic).Except(Missing(letters, FontStyle.Normal)).ToList();
			if (lost.Count > 0)
				failures.Add($"{lang}: {lost.Count} characters, e.g. {string.Join(" ", lost.Take(5))}");
		}
		Assert.True(failures.Count == 0, string.Join("\n", failures));
	});
}
