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

using VDF.Core;
using VDF.Core.FFTools;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests;

/// <summary>
/// #937: a pause clicked while the last files were being read was forgotten when the scan went on
/// to compare, so the comparison ran although the window said "Paused".
/// </summary>
[Collection("Ffmpeg")]
public class PauseBeforeCompareTests {
	readonly FfmpegFixture _fixture;

	public PauseBeforeCompareTests(FfmpegFixture fixture) => _fixture = fixture;

	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PauseAtTheEndOfReading_HoldsTheComparison(bool stopInstead) {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		string scanDir = Directory.CreateTempSubdirectory("vdf-pause-scan").FullName;
		string dbDir = Directory.CreateTempSubdirectory("vdf-pause-db").FullName;
		using var guard = new FfmpegStaticStateGuard();
		try {
			File.Copy(_fixture.H264_8bit!, Path.Combine(scanDir, "a.mp4"));
			File.Copy(_fixture.H264_8bit!, Path.Combine(scanDir, "b.mp4"));
			var engine = new ScanEngine();
			engine.Settings.CustomDatabaseFolder = dbDir;
			engine.Settings.IncludeList.Add(scanDir);
			engine.Settings.UseNativeFfmpegBinding = false;
			engine.Settings.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
			var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			engine.ScanDone += (_, _) => finished.TrySetResult(true);
			engine.ScanAborted += (_, _) => finished.TrySetResult(false);
			// The last moment before the comparison starts.
			engine.BuildingHashesDone += (_, _) => {
				engine.Pause();
				paused.TrySetResult();
			};

			engine.StartSearch(searchAndCompare: true);
			await paused.Task.WaitAsync(TimeSpan.FromSeconds(60));
			TimeSpan elapsed = engine.ElapsedTimer.Elapsed;
			await Task.WhenAny(finished.Task, Task.Delay(TimeSpan.FromSeconds(2)));

			Assert.False(finished.Task.IsCompleted, "The comparison ran through a paused scan.");
			// The clock stands still while paused, and what was spent so far is not forgotten.
			Assert.True(elapsed > TimeSpan.Zero);
			Assert.Equal(elapsed, engine.ElapsedTimer.Elapsed);

			if (stopInstead)
				engine.Stop();
			else
				engine.Resume();
			Assert.Equal(!stopInstead, await finished.Task.WaitAsync(TimeSpan.FromSeconds(60)));
			if (stopInstead) {
				// Comparing alone afterwards is a run of its own: neither the stop nor the pause carries over.
				finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
				engine.StartCompare();
				Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(60)), "The comparison aborted.");
			}
			Assert.Equal(2, engine.Duplicates.Count);
		}
		finally {
			// In memory only: the entries outlive the engine and would be part of the next test's scan.
			VDF.Core.Utils.DatabaseUtils.Database.Clear();
			VDF.Core.Utils.DatabaseUtils.CustomDatabaseFolder = null;
			VDF.Core.Utils.DatabaseUtils.InvalidateDatabaseFolder();
			try { Directory.Delete(scanDir, true); } catch { /* best effort */ }
			try { Directory.Delete(dbDir, true); } catch { /* best effort */ }
		}
	}
}
