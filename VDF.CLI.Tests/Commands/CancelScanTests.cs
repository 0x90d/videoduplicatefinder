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

using VDF.CLI.Commands;
using VDF.Core;
using VDF.Core.Utils;

namespace VDF.CLI.Tests.Commands;

/// <summary>Ctrl+C ends the process as soon as the command returns, so by then the progress must be on disk.</summary>
[Collection("DatabaseUtils")] // the scan database is static
public class CancelScanTests {
	[Fact]
	public async Task CanceledCompare_HasSavedItsProgressWhenItReturns() {
		string dir = Directory.CreateTempSubdirectory("vdf-cli-cancel").FullName;
		try {
			DatabaseUtils.Database.Clear();
			var random = new Random(1);
			for (int i = 0; i < 6; i++)
				DatabaseUtils.Database.Add(new FileEntry {
					_Path = Path.Combine(dir, $"{i}.mp4"),
					Folder = dir,
					invalid = false,
					AudioFingerprint = Enumerable.Range(0, 60 - i).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray(),
					mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(60 - i) },
				});
			DatabaseUtils.CustomDatabaseFolder = dir;
			DatabaseUtils.InvalidateDatabaseFolder();
			var engine = new ScanEngine();
			engine.Settings.CustomDatabaseFolder = dir;
			engine.Settings.ScanAgainstEntireDatabase = true;
			engine.Settings.EnablePartialClipDetection = true;
			engine.Settings.MatchingMaxDegreeOfParallelism = 1;
			using var goOn = new ManualResetEventSlim();
			using var reached = new ManualResetEventSlim();
			engine.PartialSourceDone = i => {
				if (i != 2)
					return;
				reached.Set();
				goOn.Wait(TimeSpan.FromSeconds(30)); // a worker that is busy and does not notice the stop
			};
			using var cts = new CancellationTokenSource();

			var compare = ScanRunner.RunCompareAsync(engine, cts.Token);
			Assert.True(reached.Wait(TimeSpan.FromSeconds(30)));
			await cts.CancelAsync();
			await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compare);
			bool saved = File.Exists(PartialClipCache.InterruptedFilePath);
			goOn.Set();
			Assert.True(SpinWait.SpinUntil(() => !engine.IsScanRunning, TimeSpan.FromSeconds(30)));

			Assert.True(saved);
		}
		finally {
			DatabaseUtils.Database.Clear();
			DatabaseUtils.CustomDatabaseFolder = null;
			DatabaseUtils.InvalidateDatabaseFolder();
			try { Directory.Delete(dir, true); } catch { /* best effort */ }
		}
	}
}
