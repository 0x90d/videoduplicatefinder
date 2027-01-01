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

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// A file the hardware decoder rejects is decoded natively in software instead of going to
/// the FFmpeg process, which would use the same hardware decoder and fail the same way.
/// </summary>
[Collection("Ffmpeg")]
public class HardwareDecodeFallbackTests {
	readonly FfmpegFixture _fixture;

	// A decoder that cannot exist on the machine running the tests.
	static FFHardwareAccelerationMode ImpossibleHardware =>
		OperatingSystem.IsMacOS() ? FFHardwareAccelerationMode.cuda : FFHardwareAccelerationMode.videotoolbox;

	public HardwareDecodeFallbackTests(FfmpegFixture fixture) => _fixture = fixture;

	[SkippableFact]
	public void HardwareDecoderFailure_IsDecodedNativelyInSoftware() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = true;
		FfmpegEngine.HardwareAccelerationMode = ImpossibleHardware;
		FfmpegEngine.CustomFFArguments = string.Empty;

		var entry = new FileEntry(_fixture.H264_8bit!);
		entry.mediaInfo = FFProbeEngine.GetMediaInfo(_fixture.H264_8bit!, extendedLogging: false);
		var positions = new List<float> { 0.3f, 0.7f };

		using var log = new LogCollector();
		var progress = new List<int>();
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, positions, 0, extendedLogging: false, onSampleComplete: progress.Add));
		Assert.Equal(positions.Count, entry.grayBytes.Count);
		Assert.Equal(new[] { 1, 2 }, progress); // the software retry does not restart the file's progress
		Assert.True(log.Any("decoded it in software instead"));
		Assert.False(log.Any("Failed using native FFmpeg binding")); // the software attempt worked: no failure recorded
		Assert.False(FfmpegEngine.NativeDisabledForSession);
	}

	/// <summary>'auto' works with the native binding and without, with a GPU or without, and finds the same picture on either.</summary>
	[SkippableTheory]
	[InlineData(nameof(FfmpegFixture.H264_8bit), true)]
	[InlineData(nameof(FfmpegFixture.HEVC_10bit), true)]
	[InlineData(nameof(FfmpegFixture.Mpeg4Avi_NoKeyframePts), true)]
	[InlineData(nameof(FfmpegFixture.H264_8bit), false)]
	[InlineData(nameof(FfmpegFixture.HEVC_10bit), false)]
	public void Auto_FindsTheSamePicture(string video, bool native) {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(native && !_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		string? file = (string?)typeof(FfmpegFixture).GetProperty(video)!.GetValue(_fixture);
		Skip.If(file == null, "test video not generated");

		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.CustomFFArguments = string.Empty;
		using var log = new LogCollector();
		byte[][] Sample(FFHardwareAccelerationMode mode) {
			FfmpegEngine.UseNativeBinding = native;
			FfmpegEngine.HardwareAccelerationMode = mode;
			var entry = new FileEntry(file!) { mediaInfo = FFProbeEngine.GetMediaInfo(file!, extendedLogging: false) };
			Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, new List<float> { 0.3f, 0.7f }, 0, extendedLogging: false));
			return entry.grayBytes.OrderBy(g => g.Key).Select(g => g.Value!).ToArray();
		}

		byte[][] software = Sample(FFHardwareAccelerationMode.none);
		FfmpegEngine.AutoTuner.Reset();
		for (int turn = 0; turn < 3; turn++) { // the third is the GPU's
			byte[][] auto = Sample(FFHardwareAccelerationMode.auto);
			Assert.Equal(software.Length, auto.Length);
			for (int i = 0; i < software.Length; i++)
				Assert.True(software[i].Zip(auto[i], (a, b) => Math.Abs(a - b)).Max() <= 2, $"other picture at sample {i}, turn {turn}");
		}
		// Empty when this machine has no GPU to choose.
		Assert.All(FfmpegEngine.AutoTuner.Summary(), kind => Assert.EndsWith("1 sent to the GPU, 2 to the CPU", kind));
		Assert.False(log.Any("Failed using native FFmpeg binding"));
		Assert.False(FfmpegEngine.NativeDisabledForSession);
	}

	[SkippableFact]
	public void HardwareDecoderThatNeverWorks_IsSkippedAfterFiveRescues() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = true;
		FfmpegEngine.HardwareAccelerationMode = ImpossibleHardware;
		FfmpegEngine.CustomFFArguments = string.Empty;

		using var log = new LogCollector();
		for (int i = 0; i < 6; i++) {
			var entry = new FileEntry(_fixture.H264_8bit!);
			entry.mediaInfo = FFProbeEngine.GetMediaInfo(_fixture.H264_8bit!, extendedLogging: false);
			Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, new List<float> { 0.3f, 0.7f }, 0, extendedLogging: false));
		}

		Assert.True(FfmpegEngine.HardwareDisabledForSession);
		Assert.Equal(5, log.Count("decoded it in software instead")); // the 6th file never tried hardware
		Assert.Equal(1, log.Count("Hardware decoding failed on 5 files"));
		Assert.False(FfmpegEngine.NativeDisabledForSession);
	}

	[SkippableFact]
	public void ThumbnailHardwareDecoderFailure_IsDecodedInSoftware() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = true;
		FfmpegEngine.HardwareAccelerationMode = ImpossibleHardware;
		FfmpegEngine.CustomFFArguments = string.Empty;

		using var log = new LogCollector();
		byte[]? jpeg = FfmpegEngine.ExtractThumbnailJpeg(_fixture.H264_8bit!, TimeSpan.FromSeconds(1), maxWidth: 100);
		Assert.NotNull(jpeg);
		Assert.NotEmpty(jpeg);
		Assert.True(log.Any("decoded it in software instead"));
		Assert.False(log.Any("Failed using native FFmpeg binding")); // the software attempt worked: no failure recorded
	}
}
