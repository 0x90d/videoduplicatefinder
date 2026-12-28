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

using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Web.Services {
	/// <summary>
	/// The groups the user marked as "not a match", in the desktop app's file. Both may run on the
	/// same database folder, so every change starts from what is in the file now.
	/// </summary>
	public sealed class NotAMatchList(Func<string> folder) {
		readonly object _sync = new();
		int? _count;

		string FilePath => Path.Combine(folder(), "BlacklistedGroups.json");

		List<(HashSet<string> Paths, DateTime? MarkedUtc)> Load() {
			var marks = BlacklistStore.LoadDated(FilePath, Logger.Instance.Warn);
			_count = marks.Count;
			return marks;
		}

		void Save(List<HashSet<string>> marks) {
			Directory.CreateDirectory(folder());
			Task.Run(() => BlacklistStore.SaveAsync(FilePath, marks)).GetAwaiter().GetResult();
			_count = marks.Count;
		}

		public int Count {
			get { lock (_sync) return _count ?? Load().Count; }
		}

		/// <summary>The marks, newest first.</summary>
		public List<(HashSet<string> Paths, DateTime? MarkedUtc)> Entries() {
			lock (_sync) {
				var marks = Load();
				marks.Reverse();
				return marks;
			}
		}

		public void Add(IEnumerable<HashSet<string>> groups) {
			lock (_sync) Save([.. Load().Select(m => m.Paths), .. groups]);
		}

		public void Remove(IReadOnlyCollection<HashSet<string>> groups) {
			lock (_sync) {
				var marks = Load().Select(m => m.Paths).ToList();
				foreach (var group in groups) {
					int last = marks.FindLastIndex(m => m.SetEquals(group));
					if (last >= 0) marks.RemoveAt(last);
				}
				Save(marks);
			}
		}

		/// <summary>The groups among these files that carry a mark.</summary>
		public HashSet<Guid> Covered(IReadOnlyCollection<DuplicateItem> files) {
			lock (_sync)
				return GroupBlacklistFilter.ComputeBlacklistedGroupIds(files.Select(f => (f.GroupId, f.Path)), Load().Select(m => m.Paths).ToList());
		}

		internal static HashSet<string> PathsOf(ResultGroup group) =>
			group.Files.Select(f => f.Path).ToHashSet(PathComparer.ForCurrentPlatform);
	}
}
