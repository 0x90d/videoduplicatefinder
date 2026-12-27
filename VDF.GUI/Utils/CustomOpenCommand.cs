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

using System.Diagnostics;

namespace VDF.GUI.Utils {
	/// <summary>Turns a line from Settings > Custom open commands into a program to start.</summary>
	static class CustomOpenCommand {
		/// <summary>
		/// Splits the line into the program and the rest. A program path with spaces has to be
		/// in single or double quotes; the quotes only mark where it ends and are not part of it.
		/// </summary>
		internal static (string Program, string Arguments) Split(string commandLine) {
			commandLine = commandLine.Trim();
			if (commandLine.Length == 0)
				return (string.Empty, string.Empty);

			char quote = commandLine[0];
			if (quote is not ('"' or '\'')) {
				int space = commandLine.IndexOf(' ');
				return space < 0
					? (commandLine, string.Empty)
					: (commandLine[..space], commandLine[(space + 1)..].TrimStart());
			}

			// The closing quote is the one a space follows, or the last character when
			// nothing comes after the program.
			int end = commandLine.IndexOf(quote + " ", 1, StringComparison.Ordinal);
			if (end >= 0)
				return (commandLine[1..end], commandLine[(end + 2)..].TrimStart());
			return (commandLine[1..].TrimEnd(quote), string.Empty);
		}

		/// <summary>The program with the files as its arguments, or null when the line names no program.</summary>
		internal static ProcessStartInfo? CreateStartInfo(string commandLine, IEnumerable<string> files) {
			var (program, arguments) = Split(commandLine);
			if (program.Length == 0)
				return null;

			var psi = new ProcessStartInfo {
				FileName = program,
				UseShellExecute = false,
			};
			if (arguments.Contains("%f")) {
				// Each file gets its own copy of the template as a separate argument to avoid injection.
				foreach (string file in files)
					psi.ArgumentList.Add(arguments.Replace("%f", file));
			}
			else {
				if (arguments.Length > 0)
					psi.ArgumentList.Add(arguments);
				foreach (string file in files)
					psi.ArgumentList.Add(file);
			}
			return psi;
		}
	}
}
