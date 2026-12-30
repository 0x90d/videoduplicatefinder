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

using System.Collections.Concurrent;
using VDF.Core.Utils;

namespace VDF.Core.Tests;

/// <summary>
/// #1002: building the file list raised no progress at all. On a slow network drive the window
/// showed neither a stage, nor a count, nor a clock, for as long as it took.
/// </summary>
[Collection("DatabaseUtils")] // the file list is written into the shared static database
public sealed class FileListProgressTests : IDisposable {
	readonly string root = Directory.CreateTempSubdirectory("vdf-filelist").FullName;
	readonly ScanEngine engine = new();
	readonly ConcurrentQueue<ScanProgressSnapshot> events = new();

	public FileListProgressTests() {
		DatabaseUtils.CustomDatabaseFolder = Directory.CreateDirectory(Path.Combine(root, "db")).FullName;
		DatabaseUtils.InvalidateDatabaseFolder();
		engine.Progress += (_, e) => events.Enqueue(e);
		engine.ElapsedTimer.Start();
	}

	public void Dispose() {
		DatabaseUtils.Database.RemoveWhere(e => e.Path.StartsWith(root, StringComparison.OrdinalIgnoreCase));
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		try { Directory.Delete(root, true); } catch { /* best effort */ }
	}

	string Folder(string name, int files) {
		string folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
		for (int i = 0; i < files; i++)
			File.WriteAllBytes(Path.Combine(folder, $"{i}.mp4"), [1]);
		return folder;
	}

	/// <summary>What the timer of a running scan does twice a second.</summary>
	async Task<ScanProgressSnapshot> NextHeartbeat() {
		await Task.Delay(400); // a heartbeat stays quiet right after real progress
		engine.EmitProgressHeartbeat();
		return events.Last();
	}

	[Fact]
	public async Task FolderThatDoesNotAnswer_IsNamed_WithTheFilesFoundBefore() {
		string good = Folder("good", 3), dead = Folder("dead", 0);
		engine.Settings.IncludeList = [good, dead];
		engine.resolveOnDiskSpelling = path => path;
		using var asked = new ManualResetEventSlim();
		using var answer = new ManualResetEventSlim();
		engine.directoryExists = path => {
			if (path != dead) return true;
			asked.Set();
			answer.Wait(TimeSpan.FromSeconds(30));
			return false;
		};

		Task list = engine.BuildFileList(CancellationToken.None);
		try {
			Assert.True(asked.Wait(TimeSpan.FromSeconds(20)));
			var shown = await NextHeartbeat();
			Assert.Equal(dead, shown.CurrentFile);
			Assert.Equal(3, shown.CurrentPosition);
			Assert.Equal(0, shown.MaxPosition); // no total yet, so no time left either
			Assert.Equal(TimeSpan.Zero, shown.Remaining);
			Assert.Equal("building file list", shown.CurrentStage);
			Assert.True(shown.Elapsed > TimeSpan.Zero);
		}
		finally { answer.Set(); }
		await list.WaitAsync(TimeSpan.FromSeconds(20));
	}

	[Fact]
	public async Task LookingUpAnIncludeFolder_NamesIt() {
		string dead = Folder("dead", 0);
		engine.Settings.IncludeList = [dead];
		using var asked = new ManualResetEventSlim();
		using var answer = new ManualResetEventSlim();
		engine.resolveOnDiskSpelling = path => {
			asked.Set();
			answer.Wait(TimeSpan.FromSeconds(30));
			return path;
		};

		Task list = engine.BuildFileList(CancellationToken.None);
		try {
			Assert.True(asked.Wait(TimeSpan.FromSeconds(20)));
			Assert.Equal(dead, (await NextHeartbeat()).CurrentFile);
		}
		finally { answer.Set(); }
		await list.WaitAsync(TimeSpan.FromSeconds(20));
	}

	[Fact]
	public async Task NextPhase_ShowsItsOwnNumbersAgain() {
		engine.Settings.IncludeList = [Folder("good", 3)];
		await engine.BuildFileList(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

		engine.InitProgress(10, "comparing duplicates");
		engine.IncrementProgress("film.mp4");
		var shown = await NextHeartbeat();
		Assert.Equal(("film.mp4", 1, 10), (shown.CurrentFile, shown.CurrentPosition, shown.MaxPosition));
	}

	/// <summary>Several folders of a network share are read at once: the one that hangs must be named, not the last one that was fine.</summary>
	[Fact]
	public async Task ParallelWalk_EndsUpNamingTheFolderThatHangs() {
		string share = Folder("share", 0), stuck = Folder(Path.Combine("share", "a-stuck"), 1);
		for (int i = 0; i < 60; i++)
			Folder(Path.Combine("share", $"b{i}"), 1);
		string last = "";
		int files = 0, hung = 0;
		using var answer = new ManualResetEventSlim();

		Task walk = Task.Run(() => FileUtils.GetFilesRecursive(share, false, false, true, false, [], CancellationToken.None, 8,
			folder => {
				Volatile.Write(ref last, folder);
				if (folder == stuck && Interlocked.Exchange(ref hung, 1) == 0)
					answer.Wait(TimeSpan.FromSeconds(30));
			}, () => Interlocked.Increment(ref files)));
		try {
			Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref files) == 60, TimeSpan.FromSeconds(20)));
			Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref last) == stuck, TimeSpan.FromSeconds(5)), $"names {last}");
		}
		finally { answer.Set(); }
		await walk.WaitAsync(TimeSpan.FromSeconds(20));
	}

	[Theory]
	[InlineData(1)]
	[InlineData(8)]
	public void FolderWalk_ReportsEveryFolderAndFile(int parallel) {
		string a = Folder("a", 2), b = Folder(Path.Combine("a", "b"), 3);
		var folders = new ConcurrentBag<string>();
		int files = 0;

		var found = FileUtils.GetFilesRecursive(a, false, false, true, false, [], CancellationToken.None, parallel,
			folders.Add, () => Interlocked.Increment(ref files));

		Assert.Equal([a, b], folders.Distinct().Order(StringComparer.Ordinal));
		Assert.Equal(5, files);
		Assert.Equal(5, found.Count);
	}
}
