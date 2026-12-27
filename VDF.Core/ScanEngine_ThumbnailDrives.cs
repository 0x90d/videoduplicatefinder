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

using System.Linq;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core {
	public partial class ScanEngine {
		/// <summary>
		/// Runs <paramref name="load"/> over the results, every drive at the concurrency the scan
		/// itself would give it. Thumbnails seek to several places in every file, so a hard disk
		/// needs its own low limit here as much as while analyzing; with one degree for all of
		/// them it got as many readers at once as an SSD (#945).
		/// </summary>
		internal async Task ForEachResultPerDrive(IReadOnlyList<DuplicateItem> items, CancellationToken cancellationToken, Func<DuplicateItem, CancellationToken, ValueTask> load) {
			// 1 = strictly one file at a time, in the given order. A single file needs no plan either.
			if (Settings.MaxDegreeOfParallelism == 1 || items.Count <= 1) {
				await Parallel.ForEachAsync(items, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 1 }, load);
				return;
			}

			var itemOf = new Dictionary<FileEntry, DuplicateItem>(items.Count, ReferenceEqualityComparer.Instance);
			foreach (DuplicateItem item in items)
				itemOf.Add(new FileEntry { _Path = item.Path, Folder = item.Folder ?? string.Empty, FileSize = item.SizeLong }, item);

			// Asks the OS about the drives and may read from them; the caller can be the UI thread.
			List<DriveScanGroup> groups = await Task.Run(() => {
				List<DriveScanGroup> groups = DriveScanPlanner.PartitionByDrive(itemOf.Keys);
				DriveScanPlanner.ClassifyGroups(groups, Settings.DriveTypeOverrides,
					DriveScanPlanner.IsNetworkRoot,
					group => DriveScanPlanner.ProbeSeekLatencyMs(group.Entries),
					DriveScanPlanner.QueryHasSeekPenalty);
				DriveScanPlanner.AssignParallelism(groups, Settings.MaxDegreeOfParallelism, Settings.HddMaxDegreeOfParallelism, Environment.ProcessorCount);
				return groups;
			}, cancellationToken);

			var driveTasks = new List<Task>(groups.Count);
			foreach (DriveScanGroup group in groups) {
				Logger.Instance.Info($"Thumbnails: drive '{group.Root}': {group.Entries.Count:N0} file(s), concurrency {group.DegreeOfParallelism} ({(group.SpeedClass == DriveSpeedClass.Fast ? "fast" : "slow")}, {group.ClassSource})");
				driveTasks.Add(Parallel.ForEachAsync(group.Entries.Select(entry => itemOf[entry]),
					new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = group.DegreeOfParallelism }, load));
			}
			await Task.WhenAll(driveTasks);
		}
	}
}
