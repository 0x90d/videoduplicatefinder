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

namespace VDF.GUI.Tests;

public class LanguageServiceTests {

	static readonly string[] Locales = { "de", "en", "es", "fr", "it", "ko", "pt", "ru", "zh-Hans" };

	[Theory]
	[InlineData("de", "de")]
	[InlineData("ZH-hans", "zh-Hans")]
	// Issue #943: Chinese Windows reports "zh", and the only Chinese file is zh-Hans.json.
	[InlineData("zh", "zh-Hans")]
	[InlineData("zh-CN", "zh-Hans")]
	[InlineData("pt-BR", "pt")]
	[InlineData("it-IT", "it")]
	[InlineData("it-CH", "it")]
	// Traditional Chinese must not get the Simplified file.
	[InlineData("zh-TW", "zh-TW")]
	[InlineData("zh-Hant", "zh-Hant")]
	[InlineData("ja", "ja")]
	[InlineData("zh_CN", "zh_CN")]
	public void ToAvailableLanguage_PicksTheLocaleFileForTheCode(string code, string expected) =>
		Assert.Equal(expected, LanguageService.ToAvailableLanguage(code, Locales));

	/// <summary>Every Chinese system stores the same "zh"; only its full culture tells the scripts apart.</summary>
	[Theory]
	[InlineData("zh", "zh-CN", "zh-Hans")]
	[InlineData("zh", "zh-SG", "zh-Hans")]
	[InlineData("zh", "zh-Hans-CN", "zh-Hans")]
	[InlineData("zh", "zh-Hans", "zh-Hans")]
	[InlineData("zh", "zh-TW", "zh")]
	[InlineData("zh", "zh-HK", "zh")]
	[InlineData("zh", "zh-MO", "zh")]
	// Chosen by hand on a Traditional Chinese system: stays.
	[InlineData("zh-Hans", "zh-TW", "zh-Hans")]
	// Another system's settings file: nothing more is known than "zh".
	[InlineData("zh", "en-US", "zh-Hans")]
	[InlineData("pt", "pt-BR", "pt")]
	[InlineData("de", "zh-TW", "de")]
	[InlineData("ja", "ja-JP", "ja")]
	public void ToAvailableLanguage_TellsChineseSystemsApart(string code, string systemCulture, string expected) =>
		Assert.Equal(expected, LanguageService.ToAvailableLanguage(code, Locales, CultureInfo.GetCultureInfo(systemCulture)));

	[Fact]
	public void ToAvailableLanguage_MapsChineseToAShippedLocaleFile() {
		var shipped = Directory.GetFiles(LocaleParityTests.LocalesFolder(), "*.json")
			.Select(Path.GetFileNameWithoutExtension)
			.ToList();

		Assert.Contains(LanguageService.ToAvailableLanguage("zh", shipped!), shipped);
	}
}
