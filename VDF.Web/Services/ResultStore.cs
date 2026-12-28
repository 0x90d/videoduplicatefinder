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
using System.Text.Json.Serialization;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Web.Services {
	/// <summary>What happened to the saved results while VDF was not running.</summary>
	public sealed record RestoredResults(DateTimeOffset Finished, int Missing, int Unreachable);

	/// <summary>
	/// Keeps the results on disk, next to the scan database, so that a review goes on after a
	/// restart. The files and the review of them (ticks, hidden files) are separate: a tick must not
	/// rewrite a list of a hundred thousand files.
	/// </summary>
	internal static class ResultStore {
		internal const string ResultsFile = "web-results.json", ReviewFile = "web-results.review.json";

		internal sealed class SavedResults {
			public int Version { get; set; } = 1;
			public DateTimeOffset Finished { get; set; }
			public List<SavedGroup> Groups { get; set; } = [];
		}
		internal sealed class SavedGroup {
			public int Number { get; set; }
			public List<DuplicateItem> Files { get; set; } = [];
		}
		internal sealed class SavedReview {
			/// <summary>The results these ticks belong to.</summary>
			public DateTimeOffset Finished { get; set; }
			public List<string> Selected { get; set; } = [];
			public List<string> Hidden { get; set; } = [];
		}

		internal static void SaveResults(string folder, ResultList results) {
			string file = Path.Combine(folder, ResultsFile);
			var groups = results.Groups;
			if (groups.Count == 0) {
				File.Delete(file);
				File.Delete(Path.Combine(folder, ReviewFile));
				return;
			}
			Directory.CreateDirectory(folder);
			Write(file, new SavedResults {
				Finished = results.Finished,
				Groups = groups.Select(g => new SavedGroup { Number = g.Number, Files = g.Files.ToList() }).ToList()
			}, ResultsJsonContext.Default.SavedResults);
		}

		internal static void SaveReview(string folder, ResultList results) {
			if (results.Groups.Count == 0) return;
			Directory.CreateDirectory(folder);
			Write(Path.Combine(folder, ReviewFile), new SavedReview {
				Finished = results.Finished,
				Selected = results.Selected.Select(f => f.Path).ToList(),
				Hidden = results.Hidden.Select(f => f.Path).ToList()
			}, ResultsJsonContext.Default.SavedReview);
		}

		static void Write<T>(string file, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
			// Task.Run: the caller waits, and must not hold the thread the writer wants to go on with.
			Task.Run(() => AtomicJsonWriter.WriteAsync(file, value, type)).GetAwaiter().GetResult();

		internal static (SavedResults Results, SavedReview Review)? Load(string folder) {
			var results = Read(Path.Combine(folder, ResultsFile), ResultsJsonContext.Default.SavedResults);
			if (results == null) return null;
			var review = Read(Path.Combine(folder, ReviewFile), ResultsJsonContext.Default.SavedReview);
			return (results, review?.Finished == results.Finished ? review : new SavedReview());
		}

		static T? Read<T>(string file, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class {
			if (!File.Exists(file)) return null;
			try {
				using var stream = File.OpenRead(file);
				return JsonSerializer.Deserialize(stream, type);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) {
				Logger.Instance.Warn($"The saved results in '{file}' cannot be read: {e.Message}");
				return null;
			}
		}

		/// <summary>
		/// Which of the files are gone. A scanned folder without a single one of its files is not
		/// empty but unreachable (an unplugged drive, a share that is not mounted yet): its files are
		/// counted in <c>Unreachable</c> and stay on the list.
		/// </summary>
		internal static (HashSet<DuplicateItem> Missing, int Unreachable) FindMissing(IReadOnlyList<DuplicateItem> files,
			IEnumerable<string> scannedFolders, Func<string, bool> exists) {
			var folders = scannedFolders.Select(f => f.TrimEnd('/', '\\')).OrderByDescending(f => f.Length).ToList();
			string FolderOf(string path) =>
				folders.FirstOrDefault(f => path.Length > f.Length && path[f.Length] is '/' or '\\' && path.StartsWith(f, StringComparison.OrdinalIgnoreCase))
				?? Path.GetPathRoot(path) ?? string.Empty;

			var there = new bool[files.Count];
			// Each look is a round trip on a network share.
			Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i => there[i] = exists(files[i].Path));

			var missing = new HashSet<DuplicateItem>();
			int unreachable = 0;
			foreach (var folder in Enumerable.Range(0, files.Count).GroupBy(i => FolderOf(files[i].Path)))
				if (folder.Any(i => there[i])) missing.UnionWith(folder.Where(i => !there[i]).Select(i => files[i]));
				else unreachable += folder.Count();
			return (missing, unreachable);
		}
	}

	// A frame rate can be NaN, which plain JSON has no word for.
	[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
	[JsonSerializable(typeof(ResultStore.SavedResults))]
	[JsonSerializable(typeof(ResultStore.SavedReview))]
	internal sealed partial class ResultsJsonContext : JsonSerializerContext { }
}
