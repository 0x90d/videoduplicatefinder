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

using System.Xml.Linq;
using VDF.GUI.Utils;

namespace VDF.GUI.Tests;

/// <summary>
/// The Windows notification is a PowerShell script with the translated texts inside a
/// single-quoted string. PowerShell ends such a string at any of five quote characters, so a
/// typographic apostrophe in a translation broke the script, and what followed it was run as code.
/// </summary>
public class DesktopNotificationTests {

	const string QuotesOfPowerShell = "'\u2018\u2019\u201A\u201B";

	/// <summary>The toast XML the way PowerShell reads it: up to the first quote of any kind.</summary>
	static string ToastXml(string title, string message, out string rest) {
		const string start = "$xml.LoadXml('";
		string script = DesktopNotificationHelper.WindowsScript(title, message);
		string text = script[(script.IndexOf(start, StringComparison.Ordinal) + start.Length)..];
		int end = text.IndexOfAny(QuotesOfPowerShell.ToCharArray());
		rest = text[end..];
		return text[..end];
	}

	[Theory]
	[InlineData("'")]
	[InlineData("\u2018")]
	[InlineData("\u2019")]
	[InlineData("\u201A")]
	[InlineData("\u201B")]
	[InlineData("\"")]
	[InlineData("&<>")]
	[InlineData("$(Get-Date)`")]
	public void WindowsScript_KeepsTheTextInsideItsString(string special) {
		string title = $"L{special}title", message = $"L{special}); Get-Date; ({special}end";

		string xml = ToastXml(title, message, out string rest);

		Assert.StartsWith("')", rest); // the string ends where the script closes it
		Assert.Equal([title, message], XDocument.Parse(xml).Descendants("text").Select(t => t.Value));
	}
}
