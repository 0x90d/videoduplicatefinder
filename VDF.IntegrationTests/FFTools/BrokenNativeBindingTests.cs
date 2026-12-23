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

using FFmpeg.AutoGen;
using VDF.Core;
using VDF.Core.AI;
using VDF.Core.FFTools;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// A native binding that fails on every file, whatever it says about them, must not cost any
/// file its place in the scan: the FFmpeg process decodes them.
/// </summary>
[Collection("Ffmpeg")]
public class BrokenNativeBindingTests {
	readonly FfmpegFixture _fixture;

	public BrokenNativeBindingTests(FfmpegFixture fixture) => _fixture = fixture;

	static readonly List<float> Positions = new() { 0.3f, 0.7f };

	sealed class RecordingSink : IEmbeddingFrameSink {
		public int Frames;
		public bool WantsEmbedding(FileEntry entry, double positionKey) => true;
		public void SubmitFrame(FileEntry entry, double positionKey, byte[] rgb224) => Frames++;
	}

	FfmpegStaticStateGuard BreakNative(string error, FFHardwareAccelerationMode hardware = FFHardwareAccelerationMode.none, List<AVHWDeviceType>? opened = null) {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");
		var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = true; // also resets what the scan has learned about native
		FfmpegEngine.HardwareAccelerationMode = hardware;
		FfmpegEngine.CustomFFArguments = string.Empty;
		FfmpegEngine.beforeNativeOpen = (_, device) => {
			opened?.Add(device);
			throw new Exception(error);
		};
		return guard;
	}

	static FileEntry EntryFor(string path) =>
		new(path) { mediaInfo = FFProbeEngine.GetMediaInfo(path, extendedLogging: false) };

	[SkippableFact]
	public void GoodFilesThatNativeCallsDamaged_AreDecodedByTheProcess() {
		using var guard = BreakNative("Invalid data found when processing input");
		for (int i = 0; i < 6; i++) {
			var entry = EntryFor(_fixture.H264_8bit!);
			Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, Positions, 0, extendedLogging: false), $"file {i + 1} was given up");
			Assert.False(entry.Flags.Has(EntryFlags.ThumbnailError));
			Assert.Equal(i >= 4, FfmpegEngine.NativeDisabledForSession);
		}
	}

	[SkippableFact]
	public void DamagedFilesOnly_StopAskingTheProcessAfterThree() {
		Skip.If(_fixture.H264_FullyCorrupted == null, "fully corrupted H264 test video not generated");
		using var guard = BreakNative("Invalid data found when processing input");
		for (int i = 0; i < 4; i++) {
			using var log = new LogCollector();
			Assert.False(FfmpegEngine.GetGrayBytesFromVideo(EntryFor(_fixture.H264_FullyCorrupted!), Positions, 0, extendedLogging: false));
			Assert.Equal(i >= 3, log.Any("Skipping process-mode retry"));
		}
		Assert.False(FfmpegEngine.NativeDisabledForSession);
	}

	[SkippableTheory]
	[InlineData(true)]
	[InlineData(false)]
	public void AfterHardwareFailedOnAFile_TheProcessDecodesItInSoftware(bool withAiFrames) {
		// The process gets no picture out of the same hardware decoder.
		var opened = new List<AVHWDeviceType>();
		using var guard = BreakNative("decode failed",
			OperatingSystem.IsMacOS() ? FFHardwareAccelerationMode.cuda : FFHardwareAccelerationMode.videotoolbox, opened);
		var entry = EntryFor(_fixture.H264_8bit!);
		var sink = new RecordingSink();

		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, Positions, 0, extendedLogging: false, embeddingSink: withAiFrames ? sink : null));

		Assert.Equal(Positions.Count, entry.grayBytes.Count);
		Assert.Equal(withAiFrames ? Positions.Count : 0, sink.Frames);
		Assert.Equal(1, opened.Count(d => d != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)); // hardware is tried once per file
	}
}
