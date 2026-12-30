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

using System.Buffers.Binary;
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests;

/// <summary>
/// The desktop app used to ask for a 16x16 or a 32x32 database on its first launch. In 4.x
/// choosing 16x16 only marked the database as version 1, and every scan of such a database
/// switched pHash and the combined mode off without a word, although its frames are 32x32.
/// Databases with that mark, and those from 3.x that really hold 16x16 frames, use pHash
/// like any other.
/// </summary>
[Collection("Ffmpeg")]
public class DatabaseMarked16x16Tests {
	readonly FfmpegFixture _fixture;

	public DatabaseMarked16x16Tests(FfmpegFixture fixture) => _fixture = fixture;

	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PHash_WorksOnADatabaseMarkedAs16x16(bool holds16x16Frames) {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		string scanDir = Directory.CreateTempSubdirectory("vdf-16x16-scan").FullName;
		string dbDir = Directory.CreateTempSubdirectory("vdf-16x16-db").FullName;
		string dbFile = Path.Combine(dbDir, "ScannedFiles.db");
		using var guard = new FfmpegStaticStateGuard();
		try {
			File.Copy(_fixture.H264_8bit!, Path.Combine(scanDir, "a.mp4"));
			File.Copy(_fixture.H264_8bit!, Path.Combine(scanDir, "b.mp4"));
			await Scan();

			if (holds16x16Frames) {
				foreach (var entry in DatabaseUtils.Database)
					foreach (double position in entry.grayBytes.Keys.ToList()) {
						entry.grayBytes[position] = new byte[16 * 16];
						entry.PHashes.Remove(position);
					}
				DatabaseUtils.SaveDatabase();
			}
			MarkAs16x16(dbFile);

			var engine = await Scan();

			Assert.Equal(1, DatabaseUtils.DbVersion);
			Assert.True(engine.Settings.CombineGrayscaleAndPHash);
			Assert.Equal(2, engine.Duplicates.Count);
			// One file of a matched pair carries the algorithms that found it.
			Assert.Single(engine.Duplicates, d => d.Flags.HasFlag(DuplicateFlags.PHashMatched | DuplicateFlags.GrayscaleMatched));
			Assert.All(DatabaseUtils.Database, e => Assert.All(e.grayBytes.Values, g => Assert.Equal(32 * 32, g!.Length)));
		}
		finally {
			// In memory only: the entries outlive the engine and would be part of the next test's scan.
			DatabaseUtils.Database.Clear();
			DatabaseUtils.CustomDatabaseFolder = null;
			DatabaseUtils.InvalidateDatabaseFolder();
			try { Directory.Delete(scanDir, true); } catch { /* best effort */ }
			try { Directory.Delete(dbDir, true); } catch { /* best effort */ }
		}

		async Task<ScanEngine> Scan() {
			var engine = new ScanEngine();
			engine.Settings.CustomDatabaseFolder = dbDir;
			engine.Settings.IncludeList.Add(scanDir);
			engine.Settings.UseNativeFfmpegBinding = false;
			engine.Settings.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
			engine.Settings.CombineGrayscaleAndPHash = true;
			var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			engine.ScanDone += (_, _) => finished.TrySetResult(true);
			engine.ScanAborted += (_, _) => finished.TrySetResult(false);
			engine.StartSearch(searchAndCompare: true);
			Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(60)), "The scan aborted.");
			return engine;
		}
	}

	/// <summary>Writes version 1 where the first-launch dialog had it stored: right after the format's 8 magic bytes.</summary>
	static void MarkAs16x16(string dbFile) {
		byte[] raw = File.ReadAllBytes(dbFile);
		Assert.Equal("VDFDB002"u8.ToArray(), raw[..8]);
		BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(8), 1);
		File.WriteAllBytes(dbFile, raw);
	}
}
