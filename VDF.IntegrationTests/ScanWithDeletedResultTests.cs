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
/// #950, #979: a match whose file is gone (a deleted video the user wants to be reminded of)
/// aborted the whole scan at its last step, after every comparison was done.
/// </summary>
[Collection("Ffmpeg")]
public class ScanWithDeletedResultTests {
	readonly FfmpegFixture _fixture;

	public ScanWithDeletedResultTests(FfmpegFixture fixture) => _fixture = fixture;

	[SkippableTheory]
	[InlineData(true, false)]
	[InlineData(false, true)]
	public async Task RescanWithADeletedMatch_FinishesAndShowsIt(bool rememberDeleted, bool includeNonExisting) {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		string scanDir = Directory.CreateTempSubdirectory("vdf-deleted-match-scan").FullName;
		string dbDir = Directory.CreateTempSubdirectory("vdf-deleted-match-db").FullName;
		string kept = Path.Combine(scanDir, "kept.mp4"), deleted = Path.Combine(scanDir, "deleted.mp4");
		using var guard = new FfmpegStaticStateGuard();
		try {
			File.Copy(_fixture.H264_8bit!, kept);
			File.Copy(_fixture.H264_8bit!, deleted);
			await Scan();

			File.Delete(deleted);
			var engine = await Scan();

			Assert.Equal([deleted, kept], engine.Duplicates.Select(d => d.Path).Order());
		}
		finally {
			// In memory only: the entries outlive the engine and would be part of the next test's scan.
			VDF.Core.Utils.DatabaseUtils.Database.Clear();
			VDF.Core.Utils.DatabaseUtils.CustomDatabaseFolder = null;
			VDF.Core.Utils.DatabaseUtils.InvalidateDatabaseFolder();
			try { Directory.Delete(scanDir, true); } catch { /* best effort */ }
			try { Directory.Delete(dbDir, true); } catch { /* best effort */ }
		}

		async Task<ScanEngine> Scan() {
			var engine = new ScanEngine();
			engine.Settings.CustomDatabaseFolder = dbDir;
			engine.Settings.IncludeList.Add(scanDir);
			engine.Settings.UseNativeFfmpegBinding = false;
			engine.Settings.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
			engine.Settings.RememberDeletedContent = rememberDeleted;
			engine.Settings.IncludeNonExistingFiles = includeNonExisting;
			var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			engine.ScanDone += (_, _) => finished.TrySetResult(true);
			engine.ScanAborted += (_, _) => finished.TrySetResult(false);
			engine.StartSearch(searchAndCompare: true);
			Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(60)), "The scan aborted.");
			return engine;
		}
	}
}
