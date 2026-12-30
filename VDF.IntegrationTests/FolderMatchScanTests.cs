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
using VDF.Core.Utils;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests;

/// <summary>The folder match modes in a whole scan, with a folder name that exists in two places.</summary>
[Collection("Ffmpeg")]
public sealed class FolderMatchScanTests : IDisposable {
	readonly FfmpegFixture _fixture;
	readonly string scanDir = Directory.CreateTempSubdirectory("vdf-folder-match-scan").FullName;
	readonly string dbDir = Directory.CreateTempSubdirectory("vdf-folder-match-db").FullName;

	public FolderMatchScanTests(FfmpegFixture fixture) => _fixture = fixture;

	public void Dispose() {
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		try { Directory.Delete(scanDir, true); } catch { /* best effort */ }
		try { Directory.Delete(dbDir, true); } catch { /* best effort */ }
	}

	[SkippableTheory]
	[InlineData(FolderMatchMode.SameFolderOnly, "", "")]
	[InlineData(FolderMatchMode.SameFolderOnly, "photos/2020/copy.jpg", "photos/2020/a.jpg photos/2020/copy.jpg")]
	[InlineData(FolderMatchMode.DifferentFolderOnly, "", "backup/2020/a.jpg photos/2020/a.jpg")]
	public async Task Scan_TellsFoldersWithTheSameNameApart(FolderMatchMode mode, string extraFile, string expected) {
		Skip.If(_fixture.SampleJpeg == null, "test image not generated");
		using var guard = new FfmpegStaticStateGuard();
		foreach (string file in new[] { "photos/2020/a.jpg", "backup/2020/a.jpg", extraFile }.Where(f => f.Length > 0)) {
			string path = Path.Combine(scanDir, Path.Combine(file.Split('/')));
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.Copy(_fixture.SampleJpeg!, path);
		}

		var engine = new ScanEngine();
		engine.Settings.CustomDatabaseFolder = dbDir;
		engine.Settings.IncludeList.Add(scanDir);
		engine.Settings.UseNativeFfmpegBinding = false;
		engine.Settings.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		engine.Settings.FolderMatchMode = mode;
		var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => done.TrySetResult();
		engine.ScanAborted += (_, _) => done.TrySetException(new InvalidOperationException("Scan aborted unexpectedly."));
		engine.StartSearch();
		await done.Task.WaitAsync(TimeSpan.FromSeconds(120));

		Assert.Equal(expected, string.Join(" ", engine.Duplicates
			.Select(d => Path.GetRelativePath(scanDir, d.Path).Replace(Path.DirectorySeparatorChar, '/')).Order(StringComparer.Ordinal)));
	}
}
