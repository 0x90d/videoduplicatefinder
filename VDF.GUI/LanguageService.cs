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

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Platform;
using ReactiveUI;

namespace VDF.GUI {
	public class LanguageService : ReactiveObject {
		Dictionary<string, string> _translations = new();

		public IReadOnlyList<string> AvailableLanguages => field ??= LoadAvailableLanguages();
		public string CurrentLanguage {
			get;
			set {
				if (EqualityComparer<string>.Default.Equals(field, value))
					return;
				this.RaiseAndSetIfChanged(ref field, value);
				LoadLanguage(value);
			}
		} = "en";

		/// <summary>True when the loaded language is written from right to left, which the layout of every window follows.</summary>
		public bool IsRightToLeft { get; private set; }

		// A list instead of CultureInfo.TextInfo: that answer depends on the ICU data of the
		// system, and without any (minimal Linux installs) every culture claims to be left to right.
		static readonly string[] rightToLeftLanguages = { "ar", "ckb", "dv", "fa", "he", "ps", "sd", "ug", "ur", "yi" };

		internal static bool IsWrittenRightToLeft(string langCode) =>
			rightToLeftLanguages.Contains(langCode.Split('-', '_')[0], StringComparer.OrdinalIgnoreCase);

		public void LoadLanguage(string langCode) {
			try {
				var uri = new Uri($"avares://VDF.GUI/Assets/Locales/{langCode}.json");
				using var stream = AssetLoader.Open(uri);
				using var reader = new StreamReader(stream);
				var json = reader.ReadToEnd();
				_translations = JsonSerializer.Deserialize(json, Data.GuiJsonContext.Default.DictionaryStringString) ?? new();
				IsRightToLeft = IsWrittenRightToLeft(langCode);
				if (IsRightToLeft)
					foreach (string key in _translations.Keys.ToList())
						_translations[key] = Utils.Bidi.CloseSentence(_translations[key], true);
				this.RaisePropertyChanged(nameof(IsRightToLeft));
				this.RaisePropertyChanged("Item[]");
			}
			catch (Exception) {
				if (langCode != "en")
					LoadLanguage("en");
				else
					_translations = new();
			}
		}

		static IReadOnlyList<string> LoadAvailableLanguages() {
			try {
				var localeUri = new Uri("avares://VDF.GUI/Assets/Locales/");
				var assets = AssetLoader.GetAssets(localeUri, null)
					.Select(asset => Path.GetFileNameWithoutExtension(asset.AbsolutePath))
					.Where(name => !string.IsNullOrWhiteSpace(name))
					.Distinct(StringComparer.OrdinalIgnoreCase)
					.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
					.ToList();

				return assets.Count > 0 ? assets : new List<string> { "en" };
			}
			catch (Exception) {
				return new List<string> { "en" };
			}
		}

		/// <summary>
		/// Returns the locale file name to use for <paramref name="languageCode"/>: an exact match,
		/// else the file of a parent culture ("pt-BR" uses "pt"), else a file of the same language
		/// ("zh" uses "zh-Hans"). Returns the code unchanged when no file fits.
		/// </summary>
		public string ToAvailableLanguage(string languageCode) =>
			ToAvailableLanguage(languageCode, AvailableLanguages, CultureInfo.CurrentUICulture);

		/// <summary>
		/// The default language is the system's two-letter code, which is "zh" for Simplified and
		/// Traditional Chinese alike. When that code has no file of its own, the system's full
		/// culture decides: "zh-CN" gets "zh-Hans", "zh-TW" stays without a file.
		/// </summary>
		internal static string ToAvailableLanguage(string languageCode, IReadOnlyList<string> availableLanguages, CultureInfo systemCulture) {
			bool isSystemLanguage = string.Equals(languageCode, systemCulture.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase);
			if (!isSystemLanguage || availableLanguages.Contains(languageCode, StringComparer.OrdinalIgnoreCase))
				return ToAvailableLanguage(languageCode, availableLanguages);

			string match = ToAvailableLanguage(systemCulture.Name, availableLanguages);
			return availableLanguages.Contains(match) ? match : languageCode;
		}

		internal static string ToAvailableLanguage(string languageCode, IReadOnlyList<string> availableLanguages) {
			string? Find(string code) => availableLanguages.FirstOrDefault(available =>
				string.Equals(available, code, StringComparison.OrdinalIgnoreCase));

			if (Find(languageCode) is { } exact)
				return exact;

			CultureInfo culture;
			try {
				culture = CultureInfo.GetCultureInfo(languageCode);
			}
			catch (CultureNotFoundException) {
				return languageCode;
			}

			for (var parent = culture.Parent; parent.Name.Length > 0; parent = parent.Parent)
				if (Find(parent.Name) is { } inherited)
					return inherited;

			return availableLanguages.FirstOrDefault(available => IsWithin(available, culture)) ?? languageCode;
		}

		static bool IsWithin(string languageCode, CultureInfo ancestor) {
			try {
				for (var culture = CultureInfo.GetCultureInfo(languageCode).Parent; culture.Name.Length > 0; culture = culture.Parent)
					if (culture.Equals(ancestor))
						return true;
			}
			catch (CultureNotFoundException) { }
			return false;
		}

		public string this[string key] => _translations.TryGetValue(key, out var val) ? val : key;
	}
}
