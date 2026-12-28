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
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

/// <summary>
/// Pause has to hold every stage of a compare (#937). Comparing images, validating groups and
/// reading track languages never looked at it, so the counter went on after the click.
/// </summary>
[Collection("DatabaseUtils")] // the compare reads the shared static database
public class ComparePauseTests : IDisposable {
	static readonly TimeSpan HoldTime = TimeSpan.FromMilliseconds(400);
	static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

	readonly string dir = Directory.CreateTempSubdirectory("vdf-compare-pause").FullName;

	public ComparePauseTests() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = dir;
		DatabaseUtils.InvalidateDatabaseFolder();
	}

	public void Dispose() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		Directory.Delete(dir, true);
	}

	ScanEngine NewEngine() {
		var engine = new ScanEngine();
		engine.Settings.CustomDatabaseFolder = dir;
		engine.Settings.IncludeList.Add(dir);
		engine.Settings.IncludeImages = true;
		engine.Settings.ThumbnailCount = 1;
		engine.positionList.Add(0.5f);
		engine.ElapsedTimer.Start();
		return engine;
	}

	/// <summary>Files on disk with identical content data, so every pair is a duplicate.</summary>
	void AddImages(int count) {
		for (int i = 0; i < count; i++) {
			string path = Path.Combine(dir, $"img{i}.jpg");
			File.WriteAllBytes(path, new byte[10]);
			var frame = new byte[GrayBytesUtils.Side * GrayBytesUtils.Side];
			Array.Fill(frame, (byte)128);
			var entry = new FileEntry(path) {
				invalid = false,
				IsImage = true,
				mediaInfo = new MediaInfo { Duration = TimeSpan.Zero },
			};
			entry.grayBytes[0] = frame;
			entry.compareGray = new byte[]?[] { frame };
			DatabaseUtils.Database.Add(entry);
		}
	}

	[Theory]
	[InlineData(5)]   // compared one after the other
	[InlineData(450)] // compared in parallel
	public async Task ComparingImages_HoldsWhilePaused(int count) {
		AddImages(count);
		var engine = NewEngine();
		int position = 0;
		engine.Progress += (_, e) => position = e.CurrentPosition;
		engine.pauseTokenSource.IsPaused = true;

		var compare = Task.Run(engine.ScanForDuplicates);

		Assert.NotSame(compare, await Task.WhenAny(compare, Task.Delay(HoldTime)));
		Assert.Equal(0, position);
		engine.pauseTokenSource.IsPaused = false;
		await compare.WaitAsync(Timeout);
		Assert.Equal(count, engine.Duplicates.Count);
	}

	[Fact]
	public async Task ComparingImages_EndsWhenStoppedWhilePaused() {
		AddImages(5);
		var engine = NewEngine();
		int position = 0;
		engine.Progress += (_, e) => position = e.CurrentPosition;
		engine.pauseTokenSource.IsPaused = true;
		var compare = Task.Run(engine.ScanForDuplicates);
		await Task.Delay(HoldTime);

		engine.cancelationTokenSource.Cancel();

		await compare.WaitAsync(Timeout);
		Assert.Equal(0, position);
	}

	[Fact]
	public async Task ValidatingGroups_HoldsWhilePaused() {
		AddImages(6);
		var engine = NewEngine();
		foreach (var group in DatabaseUtils.Database.Chunk(3)) {
			var id = Guid.NewGuid();
			foreach (var entry in group)
				engine.Duplicates.Add(new DuplicateItem(entry, 0f, id, DuplicateFlags.None));
		}
		engine.pauseTokenSource.IsPaused = true;

		var validate = Task.Run(engine.SplitDaisyChainGroups);

		Assert.NotSame(validate, await Task.WhenAny(validate, Task.Delay(HoldTime)));
		engine.pauseTokenSource.IsPaused = false;
		await validate.WaitAsync(Timeout);
		Assert.Equal(6, engine.Duplicates.Count);
	}

	[Fact]
	public async Task ReadingTrackLanguages_HoldsWhilePaused() {
		string path = Path.Combine(dir, "clip.mkv");
		File.WriteAllBytes(path, new byte[10]);
		// Language null: scanned by a version that did not read it yet.
		var entry = new FileEntry(path) {
			mediaInfo = new MediaInfo { Streams = [new MediaInfo.StreamInfo { Index = "0", CodecType = "audio" }] },
		};
		var engine = NewEngine();
		engine.Duplicates.Add(new DuplicateItem(entry, 0f, Guid.NewGuid(), DuplicateFlags.None));
		engine.pauseTokenSource.IsPaused = true;
		int probes = 0;

		var read = Task.Run(() => engine.BackfillTrackLanguages(_ => entry, _ => {
			Interlocked.Increment(ref probes);
			return null;
		}, CancellationToken.None));

		Assert.NotSame(read, await Task.WhenAny(read, Task.Delay(HoldTime)));
		Assert.Equal(0, Volatile.Read(ref probes));
		engine.pauseTokenSource.IsPaused = false;
		await read.WaitAsync(Timeout);
		Assert.Equal(1, Volatile.Read(ref probes));
	}
}
