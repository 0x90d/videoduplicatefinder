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

using System.Collections.Concurrent;
using System.Linq;
using VDF.Core.Utils;

namespace VDF.Core.AI {
	static class EmbeddingStoreKeys {
		/// <summary>
		/// Re-keys records whose path is not a database path exactly but is one when case and Unicode
		/// normalization are ignored. The scan database respells entries to their on-disk spelling
		/// (typically a whole library at once), and records stay valid across that: they still check
		/// size and modification time. Several candidate spellings are ambiguous and left alone, as is
		/// a spelling that already has its own record. Returns the number of records re-keyed.
		/// </summary>
		internal static int Rekey<T>(ConcurrentDictionary<string, T> records, IReadOnlySet<string> databasePaths) where T : class {
			var unmatched = records.Keys.Where(k => !databasePaths.Contains(k)).ToList();
			if (unmatched.Count == 0)
				return 0;
			var byLooseKey = databasePaths.ToLookup(FileUtils.NormalizeOrSelf, StringComparer.OrdinalIgnoreCase);
			int rekeyed = 0;
			foreach (string old in unmatched) {
				var candidates = byLooseKey[FileUtils.NormalizeOrSelf(old)].Take(2).ToList();
				if (candidates.Count == 1 && !records.ContainsKey(candidates[0]) && records.TryRemove(old, out T? record) && records.TryAdd(candidates[0], record))
					rekeyed++;
			}
			return rekeyed;
		}

		/// <summary>
		/// Re-keys the records of files that were moved or renamed. The scan database follows such a file
		/// (by content hash on a scan, directly when VDF did the renaming), but these records only know its
		/// old path. A move changes neither size nor modification time, which is what records are validated
		/// by, so a record without a database path belongs to the one database file with the same two values
		/// and no valid record of its own. Several records or several files with the same values are ambiguous
		/// and left alone. Returns the number of records re-keyed.
		/// </summary>
		internal static int RekeyMoved<T>(ConcurrentDictionary<string, T> records, IReadOnlySet<string> databasePaths,
			IEnumerable<FileEntry> database, Func<T, (long Size, long MTimeUtcTicks)> identity) where T : class {
			var orphans = records.Where(r => !databasePaths.Contains(r.Key)).ToLookup(r => identity(r.Value), r => r.Key);
			if (orphans.Count == 0)
				return 0;
			var candidates = database
				.Where(e => orphans.Contains((e.FileSize, e.DateModified.Ticks)) &&
					!(records.TryGetValue(e.Path, out T? own) && identity(own) == (e.FileSize, e.DateModified.Ticks)))
				.ToLookup(e => (e.FileSize, e.DateModified.Ticks), e => e.Path);
			int rekeyed = 0;
			foreach (var orphan in orphans) {
				var targets = candidates[orphan.Key].Take(2).ToList();
				if (targets.Count == 1 && orphan.Take(2).Count() == 1 && records.TryRemove(orphan.Single(), out T? record)) {
					// Overwrites on purpose: a record still there describes a file that was replaced by this one.
					records[targets[0]] = record;
					rekeyed++;
				}
			}
			return rekeyed;
		}
	}
}
