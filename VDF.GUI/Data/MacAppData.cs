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
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using VDF.GUI.Utils;

namespace VDF.GUI.Data {
	/// <summary>
	/// Earlier versions kept the database, settings and caches inside the Mac app, where replacing the
	/// app deleted them (#999). Copies them to the user's Library folders once. Nothing is deleted: the
	/// app keeps its files, and when both places have a library, the one not used is kept as well.
	/// Must not log or use CoreUtils.StateFolder: both settle on a folder the first time they are used.
	/// </summary>
	internal sealed class MacAppData {
		internal const string MarkerName = "app-data.json", LockName = "app-data.lock";
		internal const string CopyingName = "copying", CopiedName = "copied", PreviousName = "Previous library";
		internal const string SkippedName = "app-data.skipped";
		const string SettingsName = "Settings.json", AiName = "ai", MarksName = "BlacklistedGroups.json";
		static readonly string[] DatabaseNames = { "ScannedFiles.db", "ScannedFiles_new.db" };
		/// <summary>Belong to one database and stay with it; marks and settings make sense without it.</summary>
		static readonly string[] LibraryNames = [
			.. DatabaseNames, "ScannedFiles.fpheal1", "PartialClipCache.bin", "PartialClipCache.interrupted.bin",
			"PartialClipVisualCache.bin", "AudioFrames.bin", "AiPartialVerifyCache.bin", "DenseEmbeddings.db", "UnionEmbeddings.db",
			"backup.scanresults", "backup.scanresults.progress",
		];

		internal enum Result { NothingToDo, Copied, Failed, FailedAfterCommit }
		/// <param name="Source">The app folder the data was, or would have been, copied from.</param>
		/// <param name="AppWon">False when the library that was already in Application Support stays in use, also after a failure.</param>
		/// <param name="Previous">Where the library not used was put; null when there was only one.</param>
		internal sealed record Outcome(Result Result, string? Source = null, bool AppWon = true, string? Previous = null, string? Error = null);

		/// <summary>What <see cref="CopiedName"/> holds, and later the marker that all is done.</summary>
		internal sealed record Manifest(string Source, bool AppWon, string? Previous, string[] SetAside);

		readonly string state, settings;
		readonly IReadOnlyList<string> sources;
		readonly Func<string?> otherInstance;
		/// <summary>Bytes written and bytes in total; not called for files that could be cloned.</summary>
		internal Action<long, long>? Progress;
		// Replaceable, so that tests reach what depends on the disk.
		internal Func<string, string, bool> Clone = TryClone;
		internal Func<string, long> FreeSpace = folder => new DriveInfo(folder).AvailableFreeSpace;

		/// <param name="sources">Program folders of the apps to look at, the running one first.</param>
		/// <param name="otherInstance">The name of another running VDF, null if there is none.</param>
		internal MacAppData(string state, string settings, IReadOnlyList<string> sources, Func<string?> otherInstance) {
			this.state = state;
			this.settings = settings;
			this.sources = sources;
			this.otherInstance = otherInstance;
		}

		string InState(string name) => Path.Combine(state, name);
		/// <summary>Where a file of an app belongs outside of it.</summary>
		string Target(string name) => name == SettingsName ? Path.Combine(settings, name) : InState(name);

		internal Outcome Run() {
			string? source = null;
			bool committed = false;
			try {
				if (File.Exists(InState(MarkerName)))
					return new(Result.NothingToDo);
				committed = Directory.Exists(InState(CopiedName));
				// Known before anything is written: a failure below has to name the app the library is in.
				if (!committed && (source = FindSource(sources)) == null)
					return new(Result.NothingToDo);
				using FileStream _ = WaitForLock();
				if (File.Exists(InState(MarkerName))) // another instance was faster
					return new(Result.NothingToDo);
				committed = IsCommitted();
				if (!committed && (source = FindSource(sources)) == null)
					return new(Result.NothingToDo);
				if (otherInstance() is { } other)
					throw new InvalidOperationException(string.Format(App.Lang["MacData.OtherInstance"], other));
				if (!committed) {
					CopyOut(source!);
					committed = true;
				}
				return PutInPlace();
			}
			catch (Exception e) {
				return committed
					? new(Result.FailedAfterCommit, Error: e.Message)
					: new(Result.Failed, source, source == null || AppWins(source) || !HasOwnData(), Error: e.Message);
			}
		}

		/// <summary>The user starts VDF although the copy failed: what they save now must not count as newer than that app's library.</summary>
		internal void GoOnWithoutLibrary(string source) {
			try {
				File.WriteAllText(InState(SkippedName), source);
			}
			// Then nothing newer can be saved there either.
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
		}

		bool HasOwnData() => LibraryTime(state, settings) != null || File.Exists(Target(SettingsName));

		bool AppWins(string source) => LibraryTime(source, source) is { } appTime &&
			(File.Exists(InState(SkippedName)) && File.ReadAllText(InState(SkippedName)) == source || !(LibraryTime(state, settings) >= appTime));

		/// <summary>True when everything is copied and only has to be put in its place. Only while holding the lock.</summary>
		bool IsCommitted() {
			string copied = InState(CopiedName);
			if (!Directory.Exists(copied))
				return false;
			if (ReadManifest() != null)
				return true;
			// Cut off before it reached the disk. The files may be fine, so they are kept.
			Directory.Move(copied, FreeName(InState(PreviousName)));
			return false;
		}

		Manifest? ReadManifest() {
			try {
				return JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(InState(CopiedName), MarkerName)), GuiJsonContext.Default.Manifest);
			}
			catch (Exception e) when (e is JsonException or FileNotFoundException) {
				return null;
			}
		}

		FileStream WaitForLock() {
			for (int gone = 0; ;) {
				try {
					return new FileStream(InState(LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
				}
				// The other instance may delete it between the two calls; without a file every time, it is another error.
				catch (IOException) when (File.Exists(InState(LockName)) || ++gone < 5) {
					System.Threading.Thread.Sleep(200);
				}
			}
		}

		/// <summary>When the database in a folder was last saved; null without one.</summary>
		internal static DateTime? DatabaseTime(string folder) => DatabaseNames
			.Select(n => FileAt(Path.Combine(folder, n)))
			.Where(f => f.Exists && f.Length > 0)
			.Max(f => (DateTime?)f.LastWriteTimeUtc);

		/// <summary>A link to a file has its own size and date.</summary>
		static FileInfo FileAt(string path) {
			var file = new FileInfo(path);
			return file.LinkTarget != null && file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target ? target : file;
		}

		/// <summary>
		/// As <see cref="DatabaseTime"/>, but of the custom database folder when the settings name one. If that
		/// is not there now, the settings tell when it was last used: they are saved at every exit.
		/// </summary>
		static DateTime? LibraryTime(string folder, string settingsFolder) {
			string settingsFile = Path.Combine(settingsFolder, SettingsName);
			return ReadSetting(settingsFile, "CustomDatabaseFolder") is { } custom
				? DatabaseTime(custom) ?? FileAt(settingsFile).LastWriteTimeUtc
				: DatabaseTime(folder);
		}

		/// <summary>The language in the settings saved last, of all these folders; null when there are none.</summary>
		internal static string? SavedLanguage(IEnumerable<string> folders) {
			try {
				return folders
					.Select(f => FileAt(Path.Combine(f, SettingsName)))
					.Where(f => f.Exists)
					.OrderByDescending(f => f.LastWriteTimeUtc)
					.Select(f => ReadSetting(f.FullName, "LanguageCode"))
					.FirstOrDefault(language => language != null);
			}
			// The language of a message is no reason to stop.
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				return null;
			}
		}

		/// <summary>One text from a settings file; null when it is missing or empty.</summary>
		static string? ReadSetting(string settingsFile, string name) {
			try {
				if (!File.Exists(settingsFile))
					return null;
				using var json = JsonDocument.Parse(File.ReadAllBytes(settingsFile));
				return json.RootElement.ValueKind == JsonValueKind.Object &&
					json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
					value.GetString() is { Length: > 0 } text ? text : null;
			}
			catch (JsonException) {
				return null;
			}
		}

		/// <summary>The outcome when there is not even a folder to copy to.</summary>
		internal static Outcome NoFolder(IReadOnlyList<string> sources, string error) {
			string? source = null;
			try {
				source = FindSource(sources);
			}
			// Then the message cannot name it.
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
			return new(Result.Failed, source, Error: error);
		}

		static string? FindSource(IReadOnlyList<string> sources) {
			// OrderBy is stable: the running app comes first among equals.
			string? withDatabase = sources.Where(s => LibraryTime(s, s) != null).OrderByDescending(s => LibraryTime(s, s)).FirstOrDefault();
			return withDatabase ?? sources.FirstOrDefault(s => File.Exists(Path.Combine(s, SettingsName)));
		}

		void CopyOut(string source) {
			string copying = InState(CopyingName);
			if (Directory.Exists(copying))
				Directory.Delete(copying, recursive: true);
			Directory.CreateDirectory(copying);
			try {
				bool appWon = AppWins(source), noDatabase = DatabaseTime(state) == null;
				// With a custom database folder, a database in the app is a leftover: it only takes the place of an older one.
				bool libraryWon = appWon && DatabaseTime(source) is { } inAppTime &&
					(ReadSetting(Path.Combine(source, SettingsName), "CustomDatabaseFolder") == null || !(DatabaseTime(state) >= inAppTime));
				string[] inApp = LibraryNames.Append(MarksName).Append(SettingsName).Where(n => File.Exists(Path.Combine(source, n))).ToArray();
				string[] current = LibraryNames.Append(MarksName).Append(SettingsName).Where(n => File.Exists(Target(n))).ToArray();
				// No database on either side: only what is missing is taken over.
				bool IsUsed(string name) => LibraryNames.Contains(name)
					? libraryWon || noDatabase && !current.Contains(name)
					: appWon || !current.Contains(name);
				// Once all is copied there is no way back, and VDF could not start until this is repaired.
				if (inApp.Contains(SettingsName) && IsUsed(SettingsName) && !CanWrite(settings))
					throw new UnauthorizedAccessException($"Access to the path '{settings}' is denied.");
				string[] setAside = current.Where(n => LibraryNames.Contains(n) ? libraryWon : appWon && inApp.Contains(n)).ToArray();
				bool keepsOther = setAside.Length > 0 || inApp.Any(n => !IsUsed(n));
				string? previous = keepsOther ? FreeName(InState(PreviousName)) : null;

				var files = inApp.Select(n => (From: Path.Combine(source, n),
					To: Path.Combine(copying, IsUsed(n) ? n : Path.Combine(PreviousName, n)))).ToList();
				string ai = Path.Combine(source, AiName);
				if (Directory.Exists(ai) && !Directory.Exists(InState(AiName)))
					files.AddRange(Directory.GetFiles(ai).Select(f => (f, Path.Combine(copying, AiName, Path.GetFileName(f)))));
				CopyFiles(files);

				using (var stream = new FileStream(Path.Combine(copying, MarkerName), FileMode.CreateNew)) {
					JsonSerializer.Serialize(stream, new Manifest(source, appWon, previous, setAside), GuiJsonContext.Default.Manifest);
					stream.Flush(flushToDisk: true);
				}
				Directory.Move(copying, InState(CopiedName));
			}
			catch {
				try { Directory.Delete(copying, recursive: true); } catch (Exception) { }
				throw;
			}
		}

		static string FreeName(string path) {
			string free = path;
			for (int i = 2; Directory.Exists(free); i++)
				free = $"{path} {i}";
			return free;
		}

		void CopyFiles(List<(string From, string To)> files) {
			var before = files.Select(f => FileAt(f.From)).Select(f => (f.Length, f.LastWriteTimeUtc)).ToArray();
			long left = before.Sum(f => f.Length), total = left, done = 0;
			for (int i = 0; i < files.Count; i++) {
				var (from, to) = files[i];
				Directory.CreateDirectory(Path.GetDirectoryName(to)!);
				if (!Clone(from, to)) {
					const long reserve = 100L << 20;
					long free = FreeSpace(state);
					if (free < left + reserve)
						throw new IOException(string.Format(App.Lang["MacData.NoSpace"], (left + reserve - free + (1 << 20) - 1) >> 20));
					CopyFile(from, to, n => Progress?.Invoke(done + n, total));
					File.SetLastWriteTimeUtc(to, before[i].LastWriteTimeUtc);
				}
				left -= before[i].Length;
				done += before[i].Length;
			}
			for (int i = 0; i < files.Count; i++) {
				var now = FileAt(files[i].From);
				if ((now.Length, now.LastWriteTimeUtc) != before[i] || new FileInfo(files[i].To).Length != before[i].Length)
					throw new IOException(string.Format(App.Lang["MacData.Changed"], Bidi.Isolate(files[i].From)));
			}
		}

		static void CopyFile(string from, string to, Action<long> progress) {
			using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
			var buffer = new byte[1 << 22];
			long done = 0;
			for (int read; (read = source.Read(buffer)) > 0;) {
				target.Write(buffer, 0, read);
				progress(done += read);
			}
			target.Flush(flushToDisk: true);
		}

		/// <summary>Every step can be repeated: an interrupted run is finished by the next start.</summary>
		Outcome PutInPlace() {
			string copied = InState(CopiedName), manifestPath = Path.Combine(copied, MarkerName);
			Manifest manifest = ReadManifest() ?? throw new JsonException(manifestPath);
			if (manifest.Previous is { } previous) {
				Directory.CreateDirectory(previous);
				foreach (string name in manifest.SetAside) {
					// Already there: what is in its place now is the file from the app.
					if (!File.Exists(Path.Combine(previous, name)) && File.Exists(Target(name)))
						File.Move(Target(name), Path.Combine(previous, name));
				}
				string notUsed = Path.Combine(copied, PreviousName);
				if (Directory.Exists(notUsed))
					foreach (string file in Directory.GetFiles(notUsed))
						File.Move(file, Path.Combine(previous, Path.GetFileName(file)), overwrite: true);
			}
			string ai = Path.Combine(copied, AiName);
			if (Directory.Exists(ai) && !Directory.Exists(InState(AiName)))
				Directory.Move(ai, InState(AiName));
			foreach (string file in Directory.GetFiles(copied).Where(f => f != manifestPath))
				File.Move(file, Target(Path.GetFileName(file)), overwrite: true);
			File.Delete(InState(SkippedName));
			File.Move(manifestPath, InState(MarkerName), overwrite: true);
			Directory.Delete(copied, recursive: true);
			return new(Result.Copied, manifest.Source, manifest.AppWon, manifest.Previous);
		}

		/// <summary>Program folders of the running app and of other copies of it in the Applications folders.</summary>
		internal static List<string> FindApps(string runningApp, IEnumerable<string> applicationFolders) {
			var apps = new List<string> { runningApp };
			if (BundleId(runningApp) is { } id)
				foreach (string folder in applicationFolders.Where(Directory.Exists))
					apps.AddRange(Directory.GetDirectories(folder, "*.app").Where(app => app != runningApp && BundleId(app) == id));
			// Where the user cannot write, the old version did not keep its data either: it is another user's.
			return apps.Select(app => Path.Combine(app, "Contents", "MacOS")).Where(CanWrite).ToList();
		}

		static string? BundleId(string app) {
			try {
				var match = Regex.Match(File.ReadAllText(Path.Combine(app, "Contents", "Info.plist")),
					@"<key>CFBundleIdentifier</key>\s*<string>([^<]+)</string>");
				return match.Success ? match.Groups[1].Value : null;
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				return null;
			}
		}

		/// <summary>The name of another running VDF: it would save its own database over the copied one.</summary>
		internal static string? FindOtherInstance() {
			foreach (string name in new[] { "VDF.GUI", "VDF.Web", "vdf-cli" })
				foreach (Process process in Process.GetProcessesByName(name))
					using (process)
						if (process.Id != Environment.ProcessId)
							return name;
			return null;
		}

		/// <summary>True for a folder inside a Mac app, which an upgrade deletes.</summary>
		internal static bool IsInsideApp(string? folder) {
			for (string? path = folder; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
				if (path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(path, "Contents", "Info.plist")))
					return true;
			return false;
		}

		// Asks without writing a test file: writing into another app makes macOS ask the user for permission.
		static bool CanWrite(string folder) => Directory.Exists(folder) && (OperatingSystem.IsWindows() || Access(folder, 2) == 0);

		// Takes no time and no space, and keeps the file's date. Only within one APFS volume.
		static bool TryClone(string from, string to) => OperatingSystem.IsMacOS() && CloneFile(from, to, 0) == 0;

		[DllImport("libc", EntryPoint = "access")]
		static extern int Access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

		[DllImport("libc", EntryPoint = "clonefile")]
		static extern int CloneFile([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);
	}
}
