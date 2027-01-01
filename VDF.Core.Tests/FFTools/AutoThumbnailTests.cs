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

using VDF.Core.FFTools;

namespace VDF.Core.Tests.FFTools;

/// <summary>Hardware acceleration 'auto' makes thumbnails where that kind of video is faster, too.</summary>
[Collection(nameof(NativeSwitchOffTests))] // the engine's settings are static
public class AutoThumbnailTests : IDisposable {
	readonly bool _useNativeBinding = FfmpegEngine.UseNativeBinding;
	readonly FFHardwareAccelerationMode _mode = FfmpegEngine.HardwareAccelerationMode;
	readonly MediaInfo _video = new() {
		Streams = [new() { CodecType = "video", CodecName = "h264", PixelFormat = "yuv420p", Width = 1920, Height = 1080 }]
	};

	public AutoThumbnailTests() {
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.auto;
		FfmpegEngine.AutoTuner.Reset();
		FfmpegEngine.ThumbnailTuner.Reset();
	}

	public void Dispose() {
		FfmpegEngine.UseNativeBinding = _useNativeBinding;
		FfmpegEngine.HardwareAccelerationMode = _mode;
		FfmpegEngine.AutoTuner.Reset();
		FfmpegEngine.ThumbnailTuner.Reset();
	}

	static bool OnCpu(MediaInfo? video) {
		using var turn = new FfmpegEngine.ThumbnailTurn(video);
		return turn.OnCpu;
	}

	void Time(HardwareAutoTuner tuner, double cpuSeconds, double gpuSeconds) {
		var kind = HardwareAutoTuner.Kind.Of(_video, native: false)!.Value;
		for (int i = 0; i < 20; i++) {
			HardwareAutoTuner.Turn turn = tuner.Next(kind);
			tuner.Finished(turn, turn.OnGpu ? gpuSeconds : cpuSeconds, 0);
		}
	}

	[Theory]
	[InlineData(1, 3, true)]
	[InlineData(3, 1, false)]
	public void Thumbnails_FollowSampling(double cpuSeconds, double gpuSeconds, bool onCpu) {
		Time(FfmpegEngine.AutoTuner, cpuSeconds, gpuSeconds);
		Time(FfmpegEngine.ThumbnailTuner, gpuSeconds, cpuSeconds);
		Assert.Equal(onCpu, OnCpu(_video));
	}

	/// <summary>A rescan: every picture is cached.</summary>
	[Theory]
	[InlineData(1, 3, true)]
	[InlineData(3, 1, false)]
	public void WithNothingSampled_ThumbnailsFollowTheLastOnes(double cpuSeconds, double gpuSeconds, bool onCpu) {
		Time(FfmpegEngine.ThumbnailTuner, cpuSeconds, gpuSeconds);
		Assert.Equal(onCpu, OnCpu(_video));
	}

	[Fact]
	public void ThumbnailsThatAllFail_AreNotTimed() {
		for (int i = 0; i < 20; i++)
			OnCpu(_video);
		Assert.Null(FfmpegEngine.ThumbnailTuner.GpuIsFaster(HardwareAutoTuner.Kind.Of(_video, native: false)!.Value));
	}

	[Fact]
	public void WithoutMediaInfo_TheGpuIsTried() {
		Assert.False(OnCpu(null));
	}

	[Fact]
	public void AModeChosenByTheUser_IsNotOverruled() {
		Time(FfmpegEngine.AutoTuner, cpuSeconds: 1, gpuSeconds: 3);
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.videotoolbox;
		Assert.False(OnCpu(_video));
	}
}
