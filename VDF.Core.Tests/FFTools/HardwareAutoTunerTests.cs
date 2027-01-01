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
using Kind = VDF.Core.FFTools.HardwareAutoTuner.Kind;

namespace VDF.Core.Tests.FFTools;

/// <summary>
/// Hardware acceleration 'auto' sends every kind of video to whichever of GPU and CPU was faster
/// lately, and keeps checking.
/// </summary>
public class HardwareAutoTunerTests {
	static readonly Kind Hevc4K = new("hevc", "yuv420p10le", 3, true);
	static readonly Kind H264 = new("h264", "yuv420p", 1, true);
	readonly HardwareAutoTuner tuner = new();

	/// <summary>Decodes videos one after another. Returns which of them the GPU got.</summary>
	List<bool> Decode(Kind kind, int videos, double cpuSeconds, double gpuSeconds) {
		var onGpu = new List<bool>();
		for (int i = 0; i < videos; i++) {
			HardwareAutoTuner.Turn turn = tuner.Next(kind);
			onGpu.Add(turn.OnGpu);
			tuner.Finished(turn, turn.OnGpu ? gpuSeconds : cpuSeconds, 0);
		}
		return onGpu;
	}

	[Theory]
	[InlineData(4, 1, true)]
	[InlineData(1.3, 1, true)]
	[InlineData(1.05, 1, false)] // about the same: the CPU depends on no driver
	[InlineData(1, 1.3, false)]
	[InlineData(1, 4, false)]
	public void TheFasterOne_GetsNearlyAllVideos(double cpuSeconds, double gpuSeconds, bool gpuIsFaster) {
		foreach (Kind kind in new[] { H264, Hevc4K }) {
			List<bool> onGpu = Decode(kind, 400, cpuSeconds, gpuSeconds);
			Assert.Equal(gpuIsFaster, tuner.GpuIsFaster(kind));
			Assert.InRange(onGpu.Count(gpu => gpu == gpuIsFaster), 350, 399);
		}
	}

	[Fact]
	public void TheMuchSlowerOne_HardlyGetsAny() =>
		Assert.InRange(Decode(Hevc4K, 1000, cpuSeconds: 7, gpuSeconds: 1).Count(gpu => !gpu), 2, 6);

	/// <summary>Something else starts to use the CPU during the scan, and stops again.</summary>
	[Fact]
	public void WhenTheLoadChanges_SoDoesTheChoice() {
		Decode(H264, 100, cpuSeconds: 1, gpuSeconds: 1.5);
		Assert.False(tuner.GpuIsFaster(H264));
		Assert.InRange(Decode(H264, 100, cpuSeconds: 3, gpuSeconds: 1.5).Count(gpu => gpu), 85, 99);
		Assert.True(tuner.GpuIsFaster(H264));
		Decode(H264, 300, cpuSeconds: 1, gpuSeconds: 1.5);
		Assert.False(tuner.GpuIsFaster(H264));
	}

	/// <summary>Four 4K videos on a CPU that takes seven times as long would cost more than the comparison can save.</summary>
	[Fact]
	public void AFewVideos_HardlyTryTheOtherOne() {
		Assert.Equal([true, true, false, true], Decode(Hevc4K, 4, cpuSeconds: 7, gpuSeconds: 1));
		Assert.Equal([false, false], Decode(H264, 2, cpuSeconds: 1, gpuSeconds: 2));
	}

	/// <summary>Many workers take their videos before the first is done.</summary>
	[Fact]
	public void BeforeAnythingIsKnown_MostVideosFollowTheGuess() {
		Assert.Equal(2, Enumerable.Range(0, 16).Count(_ => tuner.Next(H264).OnGpu));
		Assert.Equal(14, Enumerable.Range(0, 16).Count(_ => tuner.Next(Hevc4K).OnGpu));
	}

	[Fact]
	public void VideosThatWaitForTheGpuToStart_AreNotTimed() {
		HardwareAutoTuner.Turn first = tuner.Next(Hevc4K), second = tuner.Next(Hevc4K);
		Assert.Equal((true, false), (first.OnGpu, first.Timed));
		Assert.Equal((true, false), (second.OnGpu, second.Timed));
		tuner.Finished(first, 100, 0);
		Decode(Hevc4K, 20, cpuSeconds: 4, gpuSeconds: 1);
		tuner.Finished(second, 100, 0);
		Assert.True(tuner.GpuIsFaster(Hevc4K));
	}

	/// <summary>Otherwise a few damaged files would leave the GPU and the CPU uncompared for good.</summary>
	[Fact]
	public void AVideoThatFails_GivesItsTurnBack() {
		for (int i = 0; i < 50; i++)
			tuner.Finished(tuner.Next(H264), null, 0);
		Decode(H264, 20, cpuSeconds: 4, gpuSeconds: 1);
		Assert.True(tuner.GpuIsFaster(H264));
	}

	/// <summary>The GPU gets all the videos that take long because their keyframes are far apart, and is still found faster.</summary>
	[Fact]
	public void HarderVideos_DoNotCountAgainstWhoGotThem() {
		static double Cpu(double frames) => 0.05 + 0.010 * frames;
		static double Gpu(double frames) => 0.15 + 0.002 * frames;
		for (int i = 0; i < 40; i++) {
			HardwareAutoTuner.Turn turn = tuner.Next(H264);
			double frames = (turn.OnGpu ? 150 : 10) + i % 8 * 10;
			tuner.Finished(turn, turn.OnGpu ? Gpu(frames) : Cpu(frames), frames);
		}
		Assert.True(tuner.GpuIsFaster(H264));
	}

	[Fact]
	public void EveryKind_IsComparedOnItsOwn() {
		Decode(Hevc4K, 20, cpuSeconds: 4, gpuSeconds: 1);
		Assert.Null(tuner.GpuIsFaster(Hevc4K with { PixelFormat = "yuv420p" }));
		Assert.Null(tuner.GpuIsFaster(Hevc4K with { SizeClass = 1 }));
		Assert.Null(tuner.GpuIsFaster(Hevc4K with { Native = false }));
	}

	/// <summary>Videos of the last scan may still be running when the next one begins.</summary>
	[Fact]
	public void ANewScan_StartsOver() {
		Decode(H264, 20, cpuSeconds: 4, gpuSeconds: 1);
		HardwareAutoTuner.Turn[] old = [.. Enumerable.Range(0, 8).Select(_ => tuner.Next(H264))];
		tuner.Reset();
		Assert.Null(tuner.GpuIsFaster(H264));
		Assert.Empty(tuner.Summary());
		Decode(H264, 20, cpuSeconds: 1, gpuSeconds: 4);
		foreach (HardwareAutoTuner.Turn turn in old)
			tuner.Finished(turn, 0.01, 0);
		Assert.False(tuner.GpuIsFaster(H264));
	}

	[Fact]
	public void TheSummary_SaysWhoGotTheVideos() {
		int gpu = Decode(Hevc4K, 20, cpuSeconds: 4, gpuSeconds: 1).Count(onGpu => onGpu);
		Assert.Equal([$"hevc yuv420p10le, 4K: {gpu} sent to the GPU, {20 - gpu} to the CPU"], tuner.Summary());
	}

	static MediaInfo Video(int width, int height, string codec = "h264") => new() {
		Streams = [
			new() { CodecType = "audio", CodecName = "aac" },
			new() { CodecType = "video", CodecName = "mjpeg", Width = 600, Height = 600, IsAttachedPicture = true },
			new() { CodecType = "video", CodecName = codec, PixelFormat = "yuv420p", Width = width, Height = height },
		]
	};

	[Theory]
	[InlineData(640, 480, -1)]
	[InlineData(1280, 720, 0)]
	[InlineData(1920, 1080, 1)]
	[InlineData(1080, 1920, 1)] // upright
	[InlineData(2560, 1440, 2)]
	[InlineData(3840, 2160, 3)]
	[InlineData(7680, 4320, 5)]
	public void TheKind_IsThatOfTheVideoItself(int width, int height, int sizeClass) =>
		Assert.Equal(new Kind("h264", "yuv420p", sizeClass, true), Kind.Of(Video(width, height), native: true));

	[Fact]
	public void WithoutUsableMediaInfo_ThereIsNoKind() {
		Assert.Null(Kind.Of(null, native: true));
		Assert.Null(Kind.Of(new MediaInfo { Streams = [] }, native: true));
		Assert.Null(Kind.Of(Video(0, 0), native: true));
		Assert.Null(Kind.Of(Video(1920, 1080, codec: ""), native: true));
	}
}
