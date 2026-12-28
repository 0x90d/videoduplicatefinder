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

using VDF.Core.ViewModels;

namespace VDF.Web.Services {
	/// <summary>One group of the results. Never changed in place: a group that loses a file is replaced.</summary>
	public sealed class ResultGroup {
		public Guid Id { get; }
		/// <summary>The name of the group on the page ("Group 12"). Stays the same however the list is sorted.</summary>
		public int Number { get; }
		/// <summary>Most similar first.</summary>
		public IReadOnlyList<DuplicateItem> Files { get; }
		public long TotalSize { get; }
		/// <summary>What deleting all but the largest file would free.</summary>
		public long Savings { get; }

		public ResultGroup(Guid id, int number, IEnumerable<DuplicateItem> files) {
			Id = id;
			Number = number;
			Files = files.OrderByDescending(f => f.Similarity).ToList();
			long largest = 0;
			foreach (var file in Files) {
				long size = Math.Max(0, file.SizeLong);
				TotalSize += size;
				largest = Math.Max(largest, size);
			}
			Savings = TotalSize - largest;
		}
	}

	/// <summary>What <see cref="ResultList.Remove"/> took away, for <see cref="ResultList.Undo"/>.</summary>
	public sealed class RemovedResults {
		internal int Generation;
		internal List<ResultGroup> Groups = [];
		internal HashSet<DuplicateItem> Files = [];
		internal List<DuplicateItem> Selected = [];
		internal List<DuplicateItem> Hidden = [];

		/// <summary>The part of this that belongs to one group.</summary>
		internal RemovedResults Of(ResultGroup group) => new() {
			Generation = Generation,
			Groups = Groups.Where(g => g.Id == group.Id).ToList(),
			Files = Files.Where(group.Files.Contains).ToHashSet(),
			Selected = Selected.Where(group.Files.Contains).ToList(),
			Hidden = Hidden.Where(group.Files.Contains).ToList()
		};
	}

	/// <summary>
	/// The results being reviewed: groups, ticks and hidden files. Shared by every open tab, and
	/// changed by batches on other threads while pages draw it. So everything handed out is a
	/// snapshot that never changes; a change replaces it.
	/// </summary>
	public sealed class ResultList {
		sealed class Snapshot(IReadOnlyList<ResultGroup> groups) {
			public readonly IReadOnlyList<ResultGroup> Groups = groups;
			readonly Lazy<List<DuplicateItem>> files = new(() => groups.SelectMany(g => g.Files).ToList());
			readonly Lazy<Dictionary<string, DuplicateItem>> byPath = new(() => {
				var map = new Dictionary<string, DuplicateItem>(StringComparer.Ordinal);
				foreach (var file in groups.SelectMany(g => g.Files))
					map.TryAdd(file.Path, file);
				return map;
			});
			public List<DuplicateItem> Files => files.Value;
			public Dictionary<string, DuplicateItem> ByPath => byPath.Value;
		}

		readonly object _sync = new();
		volatile Snapshot _now = new([]);
		volatile HashSet<DuplicateItem> _selected = [];
		volatile HashSet<DuplicateItem> _hidden = [];
		int _generation;

		/// <summary>Raised after a change; true when files came or went, false for ticks and hidden files.</summary>
		internal event Action<bool>? Changed;

		/// <summary>By number. A new list object after every change.</summary>
		public IReadOnlyList<ResultGroup> Groups => _now.Groups;
		public IReadOnlyCollection<DuplicateItem> Files => _now.Files;
		public IReadOnlySet<DuplicateItem> Selected => _selected;
		public IReadOnlySet<DuplicateItem> Hidden => _hidden;
		/// <summary>When the scan that found these ended.</summary>
		public DateTimeOffset Finished { get; private set; }

		public bool TryGetFile(string path, out DuplicateItem file) => _now.ByPath.TryGetValue(path, out file!);

		/// <summary>The results of a scan. Numbered so that the group with the most to free is group 1.</summary>
		public void Set(IEnumerable<DuplicateItem> items, DateTimeOffset finished) =>
			Set(items.GroupBy(i => i.GroupId)
				.Select(g => new ResultGroup(g.Key, 0, g))
				.OrderByDescending(g => g.Savings).ThenBy(g => g.Files[0].Path, StringComparer.Ordinal)
				.Select((g, i) => new ResultGroup(g.Id, i + 1, g.Files)), finished, [], []);

		internal void Set(IEnumerable<ResultGroup> groups, DateTimeOffset finished, IEnumerable<string> selected, IEnumerable<string> hidden) {
			lock (_sync) {
				_generation++;
				var now = new Snapshot(groups.OrderBy(g => g.Number).ToList());
				HashSet<DuplicateItem> Find(IEnumerable<string> paths) =>
					paths.Select(p => now.ByPath.GetValueOrDefault(p)).OfType<DuplicateItem>().ToHashSet();
				_hidden = Find(hidden);
				var ticked = Find(selected);
				ticked.ExceptWith(_hidden);
				_selected = ticked;
				Finished = finished;
				_now = now;
			}
			Changed?.Invoke(true);
		}

		public void Clear() => Set([], default);

		/// <summary>
		/// Takes files off the list, and with them groups that have shrunk to a single file: a group
		/// of one is not a duplicate.
		/// </summary>
		public RemovedResults Remove(IEnumerable<DuplicateItem> items) {
			RemovedResults removed;
			lock (_sync) {
				var gone = items.ToHashSet();
				var before = new List<ResultGroup>();
				var after = new List<ResultGroup>(_now.Groups.Count);
				foreach (var group in _now.Groups) {
					if (!group.Files.Any(gone.Contains)) {
						after.Add(group);
						continue;
					}
					before.Add(group);
					var left = group.Files.Where(f => !gone.Contains(f)).ToList();
					if (left.Count > 1) after.Add(new ResultGroup(group.Id, group.Number, left));
					else gone.UnionWith(left);
				}
				removed = new RemovedResults {
					Generation = _generation,
					Groups = before,
					Files = gone,
					Selected = _selected.Where(gone.Contains).ToList(),
					Hidden = _hidden.Where(gone.Contains).ToList()
				};
				if (before.Count == 0) return removed;
				_selected = _selected.Where(f => !gone.Contains(f)).ToHashSet();
				_hidden = _hidden.Where(f => !gone.Contains(f)).ToHashSet();
				_now = new Snapshot(after);
			}
			Changed?.Invoke(true);
			return removed;
		}

		/// <summary>Puts removed files back, ticks included. False when the list is from another scan by now.</summary>
		public bool Undo(params IReadOnlyCollection<RemovedResults> all) {
			lock (_sync) {
				if (all.Any(r => r.Generation != _generation)) return false;
				var groups = _now.Groups.ToDictionary(g => g.Id);
				foreach (var removed in all)
					foreach (var old in removed.Groups) {
						var now = groups.TryGetValue(old.Id, out var g) ? g.Files : [];
						// Files that were deleted since then stay away.
						groups[old.Id] = new ResultGroup(old.Id, old.Number, old.Files.Where(f => removed.Files.Contains(f) || now.Contains(f)));
					}
				_now = new Snapshot(groups.Values.OrderBy(g => g.Number).ToList());
				_selected = [.. _selected, .. all.SelectMany(r => r.Selected)];
				_hidden = [.. _hidden, .. all.SelectMany(r => r.Hidden)];
			}
			Changed?.Invoke(true);
			return true;
		}

		/// <summary>
		/// Changes the ticks. A hidden file is never ticked, so nothing the user cannot see is
		/// deleted and no link points to a file that is still marked for deletion.
		/// </summary>
		public void Select(Action<HashSet<DuplicateItem>> change) {
			lock (_sync) {
				var selected = new HashSet<DuplicateItem>(_selected);
				change(selected);
				selected.ExceptWith(_hidden);
				selected.RemoveWhere(f => !_now.ByPath.TryGetValue(f.Path, out var known) || known != f); // removed in another tab
				if (selected.SetEquals(_selected)) return;
				_selected = selected;
			}
			Changed?.Invoke(false);
		}

		public void Hide(DuplicateItem file) {
			lock (_sync) {
				_hidden = [.. _hidden, file];
				_selected = _selected.Where(f => f != file).ToHashSet();
			}
			Changed?.Invoke(false);
		}

		public void Unhide(IEnumerable<DuplicateItem> files) {
			lock (_sync) {
				var hidden = new HashSet<DuplicateItem>(_hidden);
				hidden.ExceptWith(files);
				_hidden = hidden;
			}
			Changed?.Invoke(false);
		}
	}
}
