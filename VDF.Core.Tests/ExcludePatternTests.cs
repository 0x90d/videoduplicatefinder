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

namespace VDF.Core.Tests;

/// <summary>
/// An exclude pattern without a path ("*sample*", #582) matches folder names anywhere. Starting a
/// scan must not turn it into a path below the working directory, where it matches nothing.
/// </summary>
[Collection("DatabaseUtils")] // reads the shared static database and redirects the database folder
public class ExcludePatternTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-exclude-pattern").FullName;

	public ExcludePatternTests() => DatabaseUtils.CustomDatabaseFolder = dir;

	public void Dispose() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		Directory.Delete(dir, true);
	}

	[Theory]
	[InlineData("*sample*")]
	[InlineData("sampl?s")]
	[InlineData("*/samples")]
	public async Task NamePattern_StillExcludesAfterAScanStarted(string pattern) {
		var engine = new ScanEngine();
		engine.Settings.CustomDatabaseFolder = dir;
		engine.Settings.IncludeList.Add(dir);
		engine.Settings.BlackList.Add(pattern.Replace('/', Path.DirectorySeparatorChar));
		var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => ended.TrySetResult();
		engine.ScanAborted += (_, _) => ended.TrySetResult();
		engine.StartCompare();
		await ended.Task.WaitAsync(TimeSpan.FromSeconds(30));

		string excluded = Path.Combine(dir, "samples", "clip.mp4"), kept = Path.Combine(dir, "movies", "clip.mp4");
		foreach (string file in new[] { excluded, kept }) {
			Directory.CreateDirectory(Path.GetDirectoryName(file)!);
			File.WriteAllBytes(file, new byte[10]);
		}

		Assert.True(engine.InvalidEntry(new FileEntry(excluded), out _, out string? reason), $"not excluded; the pattern became '{engine.Settings.BlackList.Single()}'");
		Assert.Contains("excluded directories", reason);
		Assert.False(engine.InvalidEntry(new FileEntry(kept), out _, out _));
	}
}
