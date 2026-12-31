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
using System.Globalization;

namespace VDF.TestSupport;

/// <summary>
/// Generates small synthetic test videos via FFmpeg CLI using lavfi sources.
/// Shared between VDF.IntegrationTests (correctness) and VDF.Benchmarks (perf).
/// </summary>
public static class TestVideoGenerator {
	static bool RunFfmpeg(string ffmpegPath, string arguments, int timeoutMs = 60_000) {
		var psi = new ProcessStartInfo {
			FileName = ffmpegPath,
			Arguments = arguments,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			WorkingDirectory = Path.GetDirectoryName(ffmpegPath)!,
		};
		try {
			// Bounded for real: the synchronous ReadToEnd before WaitForExit made that timeout
			// unreachable for an ffmpeg that hangs (the #865 trap, here in the test fixtures).
			var result = Process.RunAndCaptureText(psi, TimeSpan.FromMilliseconds(timeoutMs));
			return result.ExitStatus is { ExitCode: 0, Canceled: false };
		}
		catch {
			return false;
		}
	}

	public static bool HasEncoder(string ffmpegPath, string encoderName) {
		var psi = new ProcessStartInfo {
			FileName = ffmpegPath,
			Arguments = "-hide_banner -encoders",
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			WorkingDirectory = Path.GetDirectoryName(ffmpegPath)!,
		};
		try {
			var result = Process.RunAndCaptureText(psi, TimeSpan.FromSeconds(10));
			return result.ExitStatus is { ExitCode: 0, Canceled: false } && result.StandardOutput.Contains(encoderName);
		}
		catch {
			return false;
		}
	}

	/// <summary>
	/// 2s 320x240 H.264 8-bit yuv420p with a deterministic test pattern.
	/// </summary>
	public static bool GenerateH264_8bit(string ffmpegPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i testsrc2=duration=2:size=320x240:rate=25 " +
			$"-c:v libx264 -preset ultrafast -crf 23 -pix_fmt yuv420p \"{outputPath}\"");

	/// <summary>
	/// 2s anamorphic H.264: 320x240 coded raster with SAR 2:1, i.e. a 640x240
	/// display size. Exercises the SAR correction of display thumbnails.
	/// </summary>
	public static bool GenerateH264_Anamorphic(string ffmpegPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i testsrc2=duration=2:size=320x240:rate=25 " +
			$"-vf setsar=2/1 -c:v libx264 -preset ultrafast -crf 23 -pix_fmt yuv420p \"{outputPath}\"");

	/// <summary>
	/// 2s 320x240 HEVC 10-bit yuv420p10le with a deterministic test pattern.
	/// </summary>
	public static bool GenerateHEVC_10bit(string ffmpegPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i testsrc2=duration=2:size=320x240:rate=25 " +
			$"-c:v libx265 -preset ultrafast -crf 28 -pix_fmt yuv420p10le \"{outputPath}\"");

	/// <summary>
	/// 4s H.264 4:4:4 in one GOP: a profile no usual GPU decoder takes, so a decoder opened for
	/// hardware hands out frames it decoded in software.
	/// </summary>
	public static bool GenerateH264_444(string ffmpegPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i testsrc2=duration=4:size=320x240:rate=25 " +
			$"-c:v libx264 -preset ultrafast -crf 23 -g 250 -pix_fmt yuv444p \"{outputPath}\"");

	/// <summary>
	/// 2s 320x240 VP9 8-bit with a deterministic test pattern.
	/// </summary>
	public static bool GenerateVP9(string ffmpegPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i testsrc2=duration=2:size=320x240:rate=25 " +
			$"-c:v libvpx-vp9 -crf 30 -b:v 0 -pix_fmt yuv420p \"{outputPath}\"");

	/// <summary>
	/// 2s 320x240 H.264 with a visually different pattern (color bars).
	/// </summary>
	public static bool GenerateH264_Different(string ffmpegPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i smptebars=duration=2:size=320x240:rate=25 " +
			$"-c:v libx264 -preset ultrafast -crf 23 -pix_fmt yuv420p \"{outputPath}\"");

	/// <summary>
	/// 4s MPEG-4 Part 2 AVI with B-frames: a test pattern for 2s, then color bars, all in one
	/// GOP. AVI stores no presentation timestamps, so its keyframe decodes without a pts, as in
	/// many real AVI files; a seek into the bars must still decode forward to them.
	/// </summary>
	public static bool GenerateMpeg4Avi_NoKeyframePts(string ffmpegPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i \"testsrc2=duration=2:size=320x240:rate=25 [a]; smptebars=duration=2:size=320x240:rate=25 [b]; [a][b] concat [out0]\" " +
			$"-c:v mpeg4 -bf 2 -g 100 -q:v 3 \"{outputPath}\"");

	/// <summary>
	/// 4s HEVC with five temporal layers, so the decoder holds back up to four frames and hands
	/// them all out at the next keyframe (every 1.92s). Needs x265 4.0 or newer; older versions
	/// ignore the option and the file then has a shallower reorder buffer. Write it as MKV: in MP4 two
	/// frames get swapped timestamps, and FFmpeg then picks frames by another clock.
	/// </summary>
	public static bool GenerateHEVC_DeepReorder(string ffmpegPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i testsrc2=duration=4:size=320x240:rate=25 -c:v libx265 -preset fast -pix_fmt yuv420p " +
			$"-x265-params temporal-layers=5:bframes=15:rc-lookahead=40:b-adapt=0:keyint=48:min-keyint=48:open-gop=0:scenecut=0 \"{outputPath}\"");

	/// <summary>
	/// 16s 1080p H.264 with a single keyframe at the start: reaching a late position means
	/// decoding everything before it, which takes long enough to measure timeouts against.
	/// </summary>
	public static bool GenerateH264_SingleKeyframe(string ffmpegPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i testsrc2=duration=16:size=1920x1080:rate=25 " +
			$"-c:v libx264 -preset ultrafast -crf 23 -pix_fmt yuv420p -g 9999 -keyint_min 9999 -sc_threshold 0 \"{outputPath}\"");

	/// <summary>
	/// H.264 with the bitstream deliberately corrupted via the noise BSF, used to
	/// regression-test the AVERROR_INVALIDDATA tolerance in <c>VideoStreamDecoder.TryDecodeFrame</c>.
	/// </summary>
	public static bool GenerateH264_Corrupted(string ffmpegPath, string cleanInputPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -i \"{cleanInputPath}\" -c copy -bsf:v \"noise=amount=20:dropamount=8\" \"{outputPath}\"");

	/// <summary>
	/// H.264 with EVERY packet byte corrupted (noise=amount=1), so no frame can ever be
	/// recovered at any position — unlike <see cref="GenerateH264_Corrupted"/>, whose light
	/// noise lets the decoder recover frames at some positions. The container (and thus
	/// ffprobe metadata) stays intact. Drives the corrupt-file fast-fail (#867) deterministically.
	/// </summary>
	public static bool GenerateH264_FullyCorrupted(string ffmpegPath, string cleanInputPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -i \"{cleanInputPath}\" -c copy -bsf:v \"noise=amount=1\" \"{outputPath}\"");

	/// <summary>
	/// 20s H.264 of keyframes only, damaged so that FFmpeg reports several errors for nearly
	/// every frame and still decodes the video.
	/// </summary>
	public static bool GenerateH264_DamagedKeyframes(string ffmpegPath, string cleanPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i testsrc2=duration=20:size=320x240:rate=25 " +
			$"-c:v libx264 -preset ultrafast -crf 23 -pix_fmt yuv420p -g 1 \"{cleanPath}\"") &&
		RunFfmpeg(ffmpegPath,
			$"-y -i \"{cleanPath}\" -c copy -bsf:v \"noise=amount=500\" \"{outputPath}\"");

	/// <summary>
	/// Tiny 1s 64x48 H.264 clip stamped with an explicit container <c>creation_time</c> tag.
	/// Used to exercise <c>FFProbeEngine.GetCreationTime</c>, the HEIC EXIF-date fallback.
	/// </summary>
	public static bool GenerateMp4WithCreationTime(string ffmpegPath, string outputPath, string isoCreationTime) =>
		RunFfmpeg(ffmpegPath,
			string.Format(CultureInfo.InvariantCulture,
				"-y -f lavfi -i testsrc2=duration=1:size=64x48:rate=5 " +
				"-c:v libx264 -preset ultrafast -crf 23 -pix_fmt yuv420p " +
				"-metadata creation_time=\"{0}\" \"{1}\"",
				isoCreationTime, outputPath));

	/// <summary>
	/// Generic H.264 generator for benchmarks. Lets callers vary duration and resolution
	/// to expose decode/seek scaling characteristics. Output is yuv420p, ultrafast.
	/// </summary>
	public static bool GenerateH264(string ffmpegPath, string outputPath, int width, int height, int durationSeconds, int fps = 25) =>
		RunFfmpeg(ffmpegPath,
			string.Format(CultureInfo.InvariantCulture,
				"-y -f lavfi -i testsrc2=duration={0}:size={1}x{2}:rate={3} " +
				"-c:v libx264 -preset ultrafast -crf 23 -pix_fmt yuv420p \"{4}\"",
				durationSeconds, width, height, fps, outputPath),
			timeoutMs: Math.Max(30_000, durationSeconds * 2_000));

	/// <summary>
	/// Generic HEVC 10-bit generator for benchmarks.
	/// </summary>
	public static bool GenerateHEVC10(string ffmpegPath, string outputPath, int width, int height, int durationSeconds, int fps = 25) =>
		RunFfmpeg(ffmpegPath,
			string.Format(CultureInfo.InvariantCulture,
				"-y -f lavfi -i testsrc2=duration={0}:size={1}x{2}:rate={3} " +
				"-c:v libx265 -preset ultrafast -crf 28 -pix_fmt yuv420p10le \"{4}\"",
				durationSeconds, width, height, fps, outputPath),
			timeoutMs: Math.Max(30_000, durationSeconds * 4_000));

	/// <summary>
	/// Generates a single still image whose codec is inferred from the output extension
	/// (.jpg/.jpeg → MJPEG, .png → PNG). Content is the deterministic testsrc2 pattern so
	/// the decoded gray bytes are non-uniform. Used to guard native still-image decoding,
	/// which has no inter-frame timeline to seek into and so exercises the no-seek/drain path.
	/// </summary>
	public static bool GenerateStillImage(string ffmpegPath, string outputPath, int width = 320, int height = 240) =>
		RunFfmpeg(ffmpegPath,
			string.Format(CultureInfo.InvariantCulture,
				"-y -f lavfi -i testsrc2=size={0}x{1}:rate=1 -frames:v 1 \"{2}\"",
				width, height, outputPath));

	/// <summary>
	/// Raw AAC in an ADTS stream (no container), 44.1 kHz sine tone. ADTS is
	/// self-syncing, so two such files can be byte-concatenated into a stream whose
	/// channel config changes mid-stream — the corrupt-audio shape behind #861.
	/// </summary>
	public static bool GenerateAacAdts(string ffmpegPath, string outputPath, int channels, int durationSeconds = 2) =>
		RunFfmpeg(ffmpegPath,
			string.Format(CultureInfo.InvariantCulture,
				"-y -f lavfi -i sine=frequency=440:duration={0} " +
				"-ac {1} -ar 44100 -c:a aac -b:a 128k -f adts \"{2}\"",
				durationSeconds, channels, outputPath));

	/// <summary>
	/// 20s H.264 whose brightness tells the time: luma 20 in the first half second, 5 more in every
	/// following one. Keyframes are 10s apart, so most seeks land between them.
	/// </summary>
	public static bool GenerateH264_BrightnessClock(string ffmpegPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -f lavfi -i \"color=black:duration=20:size=64x64:rate=24,geq=lum='20+5*floor(T*2+0.001)':cb=128:cr=128\" " +
			$"-c:v libx264 -preset ultrafast -bf 2 -crf 10 -g 250 -pix_fmt yuv420p \"{outputPath}\"");

	/// <summary>
	/// 320x240 H.264 with a 440 Hz AAC tone, for code paths that need an audio track
	/// (the partial-clip audio fingerprint).
	/// </summary>
	public static bool GenerateH264WithAudio(string ffmpegPath, string outputPath, int durationSeconds = 2) =>
		RunFfmpeg(ffmpegPath,
			string.Format(CultureInfo.InvariantCulture,
				"-y -f lavfi -i testsrc2=duration={0}:size=320x240:rate=25 -f lavfi -i sine=frequency=440:duration={0} " +
				"-c:v libx264 -preset ultrafast -crf 23 -pix_fmt yuv420p -c:a aac -b:a 128k \"{1}\"",
				durationSeconds, outputPath));

	/// <summary>
	/// The audio stream of <paramref name="cleanInputPath"/> corrupted via the noise BSF, so
	/// FFmpeg reports a decode error for most audio packets while the video stays intact.
	/// </summary>
	public static bool GenerateAudioCorrupted(string ffmpegPath, string cleanInputPath, string outputPath) =>
		RunFfmpeg(ffmpegPath,
			$"-y -i \"{cleanInputPath}\" -c copy -bsf:a \"noise=amount=50\" \"{outputPath}\"");

	/// <summary>
	/// Generic VP9 generator for benchmarks.
	/// </summary>
	public static bool GenerateVP9(string ffmpegPath, string outputPath, int width, int height, int durationSeconds, int fps = 25) =>
		RunFfmpeg(ffmpegPath,
			string.Format(CultureInfo.InvariantCulture,
				"-y -f lavfi -i testsrc2=duration={0}:size={1}x{2}:rate={3} " +
				"-c:v libvpx-vp9 -crf 30 -b:v 0 -pix_fmt yuv420p \"{4}\"",
				durationSeconds, width, height, fps, outputPath),
			timeoutMs: Math.Max(60_000, durationSeconds * 6_000));
}
