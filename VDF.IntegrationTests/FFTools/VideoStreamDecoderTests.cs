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

using System.Diagnostics;
using FFmpeg.AutoGen;
using VDF.Core.FFTools;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;
using VDF.IntegrationTests.Fixtures;
using VDF.TestSupport;

namespace VDF.IntegrationTests.FFTools;

[Collection("Ffmpeg")]
public class VideoStreamDecoderTests {
	readonly FfmpegFixture _fixture;

	public VideoStreamDecoderTests(FfmpegFixture fixture) => _fixture = fixture;

	/// <summary>
	/// Sweeps every 0.1s through a clean 2s H.264 file and asserts every in-range
	/// position decodes successfully. Pins the new packet-loop control flow so a
	/// future refactor can't accidentally infinite-loop, leak packet refs, or
	/// confuse continue/break across the inner read-loop and outer decode-loop.
	/// </summary>
	[SkippableFact]
	public void TryDecodeFrame_CleanFile_AllPositionsDecode() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		using var vsd = new VideoStreamDecoder(_fixture.H264_8bit!);

		// Fixture is testsrc2 duration=2s. Sweep up to 1.9s; positions at/past 2.0s
		// are legitimately past EOF and would return false.
		int succeeded = 0;
		for (double pos = 0; pos < 1.95; pos += 0.1) {
			bool decoded = vsd.TryDecodeFrame(out _, TimeSpan.FromSeconds(pos));
			Assert.True(decoded, $"TryDecodeFrame returned false at pos={pos:F2}s on a clean file");
			succeeded++;
		}
		Assert.True(succeeded >= 18, $"Expected ~20 successful decodes, got {succeeded}");
	}

	/// <summary>
	/// libavcodec decodes on a single thread unless told otherwise, which left native decoding
	/// far slower than the ffmpeg process when few files are read at once.
	/// </summary>
	[SkippableFact]
	public void Decoder_UsesMoreThanOneThread() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");
		Skip.If(Environment.ProcessorCount < 2, "single-core machine");

		using var vsd = new VideoStreamDecoder(_fixture.H264_8bit!);
		Assert.True(vsd.ThreadCount > 1, $"decoder uses {vsd.ThreadCount} thread(s)");
	}

	[Theory]
	[InlineData(1, 8, 8)]
	[InlineData(1, 32, 16)] // libavcodec's own maximum
	[InlineData(2, 32, 16)]
	[InlineData(12, 32, 3)]
	[InlineData(32, 32, 1)]
	[InlineData(40, 32, 1)]
	[InlineData(1, 1, 1)]
	public void SoftwareDecodeThreads_ShareTheCores(int openDecoders, int cores, int expected) =>
		Assert.Equal(expected, VideoStreamDecoder.SoftwareDecodeThreads(openDecoders, cores));

	/// <summary>Files decoded at the same time share the cores, and closing one gives its share back.</summary>
	[SkippableFact]
	public void Decoders_OpenAtTheSameTime_ShareTheCores() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");
		int cores = Environment.ProcessorCount;
		Skip.If(cores < 4, "too few cores to tell the shares apart");

		int alone;
		using (var vsd = new VideoStreamDecoder(_fixture.H264_8bit!))
			alone = vsd.ThreadCount;
		var open = new List<VideoStreamDecoder>();
		try {
			while (open.Count < cores)
				open.Add(new VideoStreamDecoder(_fixture.H264_8bit!));
			Assert.Equal(1, open[^1].ThreadCount);
			Assert.True(open[0].ThreadCount > 1);
		}
		finally {
			open.ForEach(d => d.Dispose());
		}
		using var after = new VideoStreamDecoder(_fixture.H264_8bit!);
		Assert.Equal(alone, after.ThreadCount);
	}

	// The usual hardware devices; the first that opens on the machine running the tests.
	static unsafe AVHWDeviceType? AnyHardwareDevice() {
		foreach (AVHWDeviceType type in new[] { AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, AVHWDeviceType.AV_HWDEVICE_TYPE_DXVA2,
			AVHWDeviceType.AV_HWDEVICE_TYPE_VIDEOTOOLBOX, AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI, AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA }) {
			AVBufferRef* device = null;
			int ret = ffmpeg.av_hwdevice_ctx_create(&device, type, null, null, 0);
			ffmpeg.av_buffer_unref(&device);
			if (ret >= 0)
				return type;
		}
		return null;
	}

	/// <summary>
	/// A decoder opened for hardware gets one thread. For a profile the GPU cannot decode it
	/// silently works in software, and on that one thread took up to eight times as long.
	/// </summary>
	[SkippableTheory]
	[InlineData(0.0)] // found by the first frame: the switch waits for the next position
	[InlineData(1.0)]
	public unsafe void HardwareDecoderThatWorksInSoftware_UsesTheCpuCores(double firstPosition) {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(Environment.ProcessorCount < 2, "single-core machine");
		AVHWDeviceType? device = AnyHardwareDevice();
		Skip.If(device == null, "no hardware decoder on this machine");
		// Apple's GPUs do decode H.264 4:4:4, but not MPEG-4.
		bool mpeg4 = OperatingSystem.IsMacOS();
		string file = Path.Combine(_fixture.TempDir, $"not_for_gpu_{Guid.NewGuid():N}.{(mpeg4 ? "avi" : "mp4")}");
		Skip.If(!(mpeg4 ? TestVideoGenerator.GenerateMpeg4Avi_NoKeyframePts(FfmpegEngine.FFmpegPath, file)
			: TestVideoGenerator.GenerateH264_444(FfmpegEngine.FFmpegPath, file)), "test video not generated");

		using var software = new VideoStreamDecoder(file);
		using (var vsd = new VideoStreamDecoder(file, device!.Value)) {
			Assert.Equal(1, vsd.ThreadCount);
			foreach (double position in new[] { firstPosition, 2.0, 3.0, 1.5 }) {
				Assert.True(vsd.TryDecodeFrame(out AVFrame frame, TimeSpan.FromSeconds(position)));
				Assert.True(software.TryDecodeFrame(out AVFrame expected, TimeSpan.FromSeconds(position)));
				Assert.Equal(expected.best_effort_timestamp, frame.best_effort_timestamp);
				Assert.True(new ReadOnlySpan<byte>(expected.data[0], expected.linesize[0] * expected.height)
					.SequenceEqual(new ReadOnlySpan<byte>(frame.data[0], frame.linesize[0] * frame.height)), $"other picture at {position}s");
			}
			Assert.False(vsd.DecodedOnGpu);
			Assert.True(vsd.ThreadCount > 1, $"decoder uses {vsd.ThreadCount} thread(s)");
		}
	}

	/// <summary>A file the GPU does decode keeps its hardware decoder.</summary>
	[SkippableFact]
	public void HardwareDecoderThatWorks_IsKept() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");
		AVHWDeviceType? device = AnyHardwareDevice();
		Skip.If(device == null, "no hardware decoder on this machine");

		using var vsd = new VideoStreamDecoder(_fixture.H264_8bit!, device!.Value);
		Assert.True(vsd.TryDecodeFrame(out _, TimeSpan.FromSeconds(0.5)));
		Skip.If(!vsd.DecodedOnGpu, "the hardware decoder of this machine does not take the test video");
		Assert.True(vsd.TryDecodeFrame(out AVFrame second, TimeSpan.FromSeconds(1.5)));
		Assert.Equal(1, vsd.ThreadCount);
		Assert.Equal(320, second.width);
	}

	[SkippableFact]
	public void Decoder_OfAStillImage_UsesOneThread() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		string dir = Directory.CreateTempSubdirectory("vdf-image-threads").FullName;
		try {
			string png = Path.Combine(dir, "still.png");
			using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(FfmpegEngine.FFmpegPath) {
				ArgumentList = { "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x240", "-frames:v", "1", png }, CreateNoWindow = true })!)
				Assert.True(p.WaitForExit(30_000));
			using var vsd = new VideoStreamDecoder(png);
			Assert.Equal(1, vsd.ThreadCount);
		}
		finally {
			Directory.Delete(dir, true);
		}
	}

	/// <summary>
	/// Decodes a deliberately corrupted H.264 file. Before the #731 fix, the first
	/// AVERROR_INVALIDDATA from av_read_frame or avcodec_send_packet bubbled out as
	/// FFInvalidExitCodeException("Invalid data found when processing input"), which
	/// forced VDF to spam the log and fall through to CLI process mode. The fix
	/// skips bad packets and either returns true with a recovered frame or false
	/// when the cap (64 bad packets) is reached — but never throws AVERROR_INVALIDDATA.
	/// </summary>
	[SkippableFact]
	public void TryDecodeFrame_CorruptedFile_DoesNotThrowInvalidData() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_Corrupted == null, "Corrupted H264 test video not generated");

		using var vsd = new VideoStreamDecoder(_fixture.H264_Corrupted!);

		// A handful of positions across the 2s clip; each must complete without
		// throwing. Whether the call returns true (recovered) or false (gave up
		// after the bad-packet cap) is fixture-noise-dependent and intentionally
		// not asserted — the contract under test is "no INVALIDDATA escapes".
		foreach (double pos in new[] { 0.0, 0.5, 1.0, 1.5 }) {
			var ex = Record.Exception(() => vsd.TryDecodeFrame(out _, TimeSpan.FromSeconds(pos)));
			Assert.True(ex == null,
				$"TryDecodeFrame at pos={pos:F2}s threw {ex?.GetType().Name}: {ex?.Message}");
		}
	}

	/// <summary>
	/// AVERROR_EOF (e.g. seeking past the end of the stream) must continue to
	/// return false rather than throwing — the new bad-packet handling sits next
	/// to the EOF check, so it's worth pinning that EOF still wins.
	/// </summary>
	[SkippableFact]
	public void TryDecodeFrame_PastEnd_ReturnsFalseWithoutThrowing() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		using var vsd = new VideoStreamDecoder(_fixture.H264_8bit!);

		// Fixture is 2s; 60s is well past EOF.
		bool decoded = vsd.TryDecodeFrame(out _, TimeSpan.FromSeconds(60));
		Assert.False(decoded);
	}

	/// <summary>
	/// The decode timeout must be a per-position budget, not a per-decoder-lifetime
	/// deadline. One decoder serves ALL sampled positions of a file (batch
	/// extraction), so a construction-time deadline meant the batch's total wall
	/// time counted against a single 15 s budget — slow drives or many positions
	/// tripped the interrupt callback mid-file and every remaining position failed
	/// to CLI fallback. Regression check: let more than the timeout pass between
	/// two calls; the second must still decode because its budget starts fresh.
	/// </summary>
	[SkippableFact]
	public async Task TryDecodeFrame_TimeoutBudgetIsPerPosition_NotPerDecoderLifetime() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		using var vsd = new VideoStreamDecoder(_fixture.H264_8bit!, timeoutMs: 500);

		Assert.True(vsd.TryDecodeFrame(out _, TimeSpan.Zero), "first position failed on a clean file");

		// Outlive the construction-time deadline. With the old lifetime deadline the
		// interrupt callback now reports "expired" for every subsequent blocking call.
		await Task.Delay(800);

		Assert.True(vsd.TryDecodeFrame(out _, TimeSpan.FromSeconds(1)),
			"second position failed after idling past the timeout — the deadline was not re-armed per call");
	}

	[SkippableFact]
	public void TryDecodeFrame_Hevc10Bit_MultiplePositionsDecodeWithoutThrowing() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.HEVC_10bit == null, "HEVC 10-bit test video not generated");

		using var vsd = new VideoStreamDecoder(_fixture.HEVC_10bit!);

		foreach (double pos in new[] { 0.0, 0.5, 1.0, 1.5 }) {
			bool decoded = vsd.TryDecodeFrame(out _, TimeSpan.FromSeconds(pos));
			Assert.True(decoded, $"TryDecodeFrame returned false at pos={pos:F2}s on HEVC 10-bit clip");
		}
	}

	/// <summary>
	/// With a deep reorder buffer the decoder hands out four frames at a keyframe and refuses
	/// the next packet (EAGAIN) until they are taken. That ended the decode with "Resource
	/// temporarily unavailable" at every position from there on. The pictures are compared with
	/// the FFmpeg process as well: a packet dropped instead of sent again would damage them.
	/// </summary>
	[SkippableFact]
	public void TryDecodeFrame_DecoderRefusesPacketUntilDrained_EveryPositionDecodes() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.HEVC_DeepReorder == null, "HEVC test video with a deep reorder buffer not generated");
		Skip.If(GetReorderDepth(_fixture.HEVC_DeepReorder!) < 4, "this x265 is too old for five temporal layers");

		using (var vsd = new VideoStreamDecoder(_fixture.HEVC_DeepReorder!)) {
			for (int i = 0; i < 98; i++) {
				double pos = i * 0.04;
				Assert.True(vsd.TryDecodeFrame(out _, TimeSpan.FromSeconds(pos)), $"TryDecodeFrame returned false at pos={pos:F2}s");
			}
		}

		using var guard = new FfmpegStaticStateGuard();
		var positions = new[] { 1.0, 1.76, 1.88, 3.0 };
		FfmpegEngine.UseNativeBinding = true;
		var native = FfmpegEngine.GetGrayFrames(_fixture.HEVC_DeepReorder!, positions, extendedLogging: false);
		FfmpegEngine.UseNativeBinding = false;
		var process = FfmpegEngine.GetGrayFrames(_fixture.HEVC_DeepReorder!, positions, extendedLogging: false);
		for (int i = 0; i < positions.Length; i++) {
			Assert.NotNull(native[i]);
			Assert.NotNull(process[i]);
			float diff = GrayBytesUtils.PercentageDifference(native[i]!, process[i]!);
			Assert.True(diff < 0.01f, $"At {positions[i]}s native vs process graybytes differ by {diff:P2}, expected < 1%");
		}
	}

	static unsafe int GetReorderDepth(string path) {
		AVFormatContext* format = null;
		ffmpeg.avformat_open_input(&format, path, null, null).ThrowExceptionIfError();
		try {
			ffmpeg.avformat_find_stream_info(format, null).ThrowExceptionIfError();
			return format->streams[0]->codecpar->video_delay;
		}
		finally {
			ffmpeg.avformat_close_input(&format);
		}
	}

	static readonly TimeSpan LatePosition = TimeSpan.FromSeconds(15.5);

	/// <summary>How long this machine needs to decode up to <see cref="LatePosition"/>, so the limits below fit it.</summary>
	int MeasureLateDecodeMs() {
		using var vsd = new VideoStreamDecoder(_fixture.H264_SingleKeyframe!);
		var sw = Stopwatch.StartNew();
		Assert.True(vsd.TryDecodeFrame(out _, LatePosition));
		return (int)sw.ElapsedMilliseconds;
	}

	/// <summary>
	/// The stall timeout is about waiting for the next packet. A position that takes several
	/// times as long in total, with packets arriving all the while, must still decode.
	/// </summary>
	[SkippableFact]
	public void TryDecodeFrame_SteadyProgress_OutlastsTheStallTimeout() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_SingleKeyframe == null, "single-keyframe test video not generated");

		// The limit is well under 100 ms, which a busy machine can exceed between two packets.
		// A timeout for the whole position would fail every attempt.
		bool Decodes() {
			int timeoutMs = MeasureLateDecodeMs() / 3;
			try {
				using var vsd = new VideoStreamDecoder(_fixture.H264_SingleKeyframe!, timeoutMs: timeoutMs);
				return vsd.TryDecodeFrame(out _, LatePosition);
			}
			catch (FFInvalidExitCodeException) { return false; }
		}
		Assert.True(Decodes() || Decodes() || Decodes());
	}

	/// <summary>
	/// Steady packets must not keep one position going without end: it stops at its own limit,
	/// and the next position gets a fresh one.
	/// </summary>
	[SkippableFact]
	public void TryDecodeFrame_SteadyProgress_StopsAtThePositionLimit() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_SingleKeyframe == null, "single-keyframe test video not generated");

		int decodeMs = MeasureLateDecodeMs();
		using var vsd = new VideoStreamDecoder(_fixture.H264_SingleKeyframe!, positionTimeoutMs: decodeMs / 3);
		Assert.Throws<FFInvalidExitCodeException>(() => vsd.TryDecodeFrame(out _, LatePosition));
		Assert.True(vsd.TryDecodeFrame(out _, TimeSpan.FromSeconds(0.2)), "the position after the aborted one failed");
	}
}
