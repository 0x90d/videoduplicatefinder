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

using System.Threading;

namespace VDF.GUI.Utils {
	/// <summary>
	/// Decides when the results list has to be saved while it is being reviewed: something
	/// changed since the last save, and the checkpoint interval has passed. Ticking files for
	/// days used to be saved by nothing, so a crash threw all of it away (#978).
	/// </summary>
	internal sealed class ReviewAutosave {
		readonly Func<DateTime> utcNow;
		DateTime lastAttemptUtc = DateTime.MinValue;
		long version;
		long savedVersion;

		/// <param name="utcNow">Clock seam for tests; defaults to the real one.</param>
		internal ReviewAutosave(Func<DateTime>? utcNow = null) => this.utcNow = utcNow ?? (() => DateTime.UtcNow);

		/// <summary>Counts every change to the list. Read it before copying the list to save.</summary>
		internal long Version => Interlocked.Read(ref version);

		internal void MarkChanged() => Interlocked.Increment(ref version);

		/// <summary>The list as it was at <paramref name="version"/> is on disk; later changes stay unsaved.</summary>
		internal void MarkSaved(long version) {
			savedVersion = Math.Max(savedVersion, version);
			lastAttemptUtc = utcNow();
		}

		/// <summary>The save failed: try again after the interval, not at every tick.</summary>
		internal void MarkFailed() => lastAttemptUtc = utcNow();

		/// <param name="interval">Zero or negative switches the timed save off.</param>
		internal bool IsDue(TimeSpan interval) =>
			interval > TimeSpan.Zero && Version != savedVersion && utcNow() - lastAttemptUtc >= interval;
	}
}
