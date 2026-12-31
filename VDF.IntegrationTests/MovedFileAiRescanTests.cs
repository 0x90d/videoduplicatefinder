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
using VDF.Core.AI;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.IntegrationTests.Fixtures;
using VDF.TestSupport;

namespace VDF.IntegrationTests;

/// <summary>
/// Files moved between two scans kept their frames but lost their AI data, so both AI passes
/// read every one of them again.
/// </summary>
[Collection("Ffmpeg")]
public sealed class MovedFileAiRescanTests : IDisposable {
	readonly FfmpegFixture _fixture;
	readonly string scanDir = Directory.CreateTempSubdirectory("vdf-moved-ai-scan").FullName;
	readonly string dbDir = Directory.CreateTempSubdirectory("vdf-moved-ai-db").FullName;
	readonly string? previousModel = AiComponents.TestOverrideModelPath;

	public MovedFileAiRescanTests(FfmpegFixture fixture) {
		_fixture = fixture;
		AiComponents.TestOverrideModelPath = TestModels.TinyEmbedderPath;
	}

	public void Dispose() {
		AiComponents.TestOverrideModelPath = previousModel;
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		try { Directory.Delete(scanDir, true); } catch { /* best effort */ }
		try { Directory.Delete(dbDir, true); } catch { /* best effort */ }
	}

	[SkippableFact]
	public async Task FilesMovedBetweenScans_AreNotEmbeddedAgain() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		string a = Path.Combine(scanDir, "a.mp4"), b = Path.Combine(scanDir, "b.mp4");
		// Long enough for the AI partial pass (3 s), and too different in length to be grouped.
		Assert.True(TestVideoGenerator.GenerateH264(FfmpegEngine.FFmpegPath, a, 320, 240, 6));
		Assert.True(TestVideoGenerator.GenerateH264(FfmpegEngine.FFmpegPath, b, 320, 240, 20));

		using (var first = new LogCollector()) {
			await ScanAsync();
			Assert.True(first.Any("AI embeddings computed for this scan: 2"));
			Assert.True(first.Any("(0 cached, 2 computed"));
		}

		string sorted = Directory.CreateDirectory(Path.Combine(scanDir, "sorted")).FullName;
		File.Move(a, Path.Combine(sorted, "a.mp4"));
		File.Move(b, Path.Combine(sorted, "renamed.mp4"));

		using var second = new LogCollector();
		await ScanAsync();
		Assert.True(second.Any("Detected 2 moved/renamed file(s)"));
		Assert.True(second.Any("AI embeddings computed for this scan: 0"));
		Assert.True(second.Any("(2 cached, 0 computed"));
	}

	/// <summary>A database cleanup removes the entries of such a drive, but leaves this data (#991).</summary>
	[SkippableFact]
	public async Task Scan_KeepsTheAiDataOfADriveThatIsNotConnected() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		Assert.True(TestVideoGenerator.GenerateH264(FfmpegEngine.FFmpegPath, Path.Combine(scanDir, "a.mp4"), 320, 240, 6));
		Assert.True(TestVideoGenerator.GenerateH264(FfmpegEngine.FFmpegPath, Path.Combine(scanDir, "b.mp4"), 320, 240, 20));
		DatabaseUtils.CustomDatabaseFolder = dbDir;
		DatabaseUtils.InvalidateDatabaseFolder();
		string unplugged = OperatingSystem.IsWindows()
			? Enumerable.Range('A', 26).Select(c => $@"{(char)c}:\").Except(DriveInfo.GetDrives().Select(d => d.Name)).Last() + "x.mp4"
			: "/Volumes/vdf-not-mounted/x.mp4";
		string deleted = Path.Combine(scanDir, "deleted.mp4");
		var dense = new DenseEmbeddingStore();
		var union = new UnionEmbeddingStore();
		foreach (string path in new[] { unplugged, deleted }) {
			dense.Put(path, new DenseEmbeddingStore.DenseRecord(1, 2, 5f, new[] { new byte[EmbeddingMath.Dimensions] }));
			union.Put(new FileEntry { _Path = path, FileSize = 1 }, 5, new byte[EmbeddingMath.Dimensions]);
		}
		dense.Save(keepOnly: null);
		union.Save(keepOnly: null);

		await ScanAsync();

		Assert.True(DenseEmbeddingStore.Load().TryGet(unplugged, 1, 2, out _));
		Assert.False(DenseEmbeddingStore.Load().TryGet(deleted, 1, 2, out _));
		Assert.Equal(3, DenseEmbeddingStore.Load().Count);
		Assert.Equal(3, UnionEmbeddingStore.Load().Count);
	}

	/// <summary>Another program has the files open, or there is too little memory: the scan goes on without AI.</summary>
	[SkippableFact]
	public async Task Scan_ThatCannotLoadTheAiData_LeavesItAsItIs() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		Assert.True(TestVideoGenerator.GenerateH264(FfmpegEngine.FFmpegPath, Path.Combine(scanDir, "a.mp4"), 320, 240, 6));
		Assert.True(TestVideoGenerator.GenerateH264(FfmpegEngine.FFmpegPath, Path.Combine(scanDir, "b.mp4"), 320, 240, 20));
		await ScanAsync();
		string[] files = [UnionEmbeddingStore.StorePath, DenseEmbeddingStore.StorePath];
		var before = files.Select(File.ReadAllBytes).ToArray();

		// A new video, so that there is something to compute and to save.
		Assert.True(TestVideoGenerator.GenerateH264(FfmpegEngine.FFmpegPath, Path.Combine(scanDir, "c.mp4"), 320, 240, 40));
		var locks = files.Select(f => new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None)).ToArray();
		try {
			using var log = new LogCollector();
			await ScanAsync();
			Assert.True(log.Any("AI matching is skipped this time"));
			Assert.True(log.Any("AI partial detection is skipped this time"));
			Assert.False(log.Any("AI embeddings computed for this scan"));
		}
		finally {
			foreach (var l in locks) l.Dispose();
		}
		Assert.Equal(before, files.Select(File.ReadAllBytes));

		using var next = new LogCollector();
		await ScanAsync();
		Assert.True(next.Any("AI embeddings computed for this scan: 1"));
		Assert.True(next.Any("(2 cached, 1 computed"));
	}

	async Task ScanAsync() {
		var engine = new ScanEngine();
		engine.Settings.CustomDatabaseFolder = dbDir;
		engine.Settings.IncludeList.Add(scanDir);
		engine.Settings.UseNativeFfmpegBinding = false;
		engine.Settings.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		engine.Settings.UseAiMatching = true;
		engine.Settings.EnableAiPartialDetection = true;
		var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => done.TrySetResult();
		engine.ScanAborted += (_, _) => done.TrySetException(new InvalidOperationException("Scan aborted unexpectedly."));

		engine.StartSearch();
		await done.Task.WaitAsync(TimeSpan.FromSeconds(120));
	}
}
