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

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen;
using Microsoft.Win32.SafeHandles;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;

namespace VDF.Core.FFTools {
	internal static class FfmpegEngine {
		// Re-probes when unresolved (or the binary vanished): a once-only static cache made
		// an FFmpeg installed/downloaded while the app was running invisible until restart,
		// so the GUI kept offering the download forever (issue #788).
		public static string FFmpegPath {
			get {
				if (field.Length == 0 || !File.Exists(field))
					field = FFToolsUtils.GetPath(FFToolsUtils.FFTool.FFmpeg) ?? string.Empty;
				return field;
			}
		} = string.Empty;
		const int TimeoutDuration = 15_000; //15 seconds
		public static FFHardwareAccelerationMode HardwareAccelerationMode;
		public static string CustomFFArguments = string.Empty;

		public static bool UseNativeBinding {
			get;
			set {
				field = value;
				// Reset the per-scan native-health state whenever native binding is (re)configured,
				// i.e. at the start of each scan.
				_nativeConsecutiveFailures = 0;
				_nativeFailureLogCount = 0;
				_nativeDisabledForSession = false;
				_nativeHasSucceeded = false;
				_confirmedCorruptFiles = 0;
				_softwareFallbackCount = 0;
				_hardwareRescueCount = 0;
				_hardwareHasSucceeded = false;
				_hardwareDisabledForSession = false;
				_vulkanNativeWarningLogged = false;
			}
		}

		// Native-binding health. When the libraries load but native operations keep failing
		// (e.g. a hardware-decode mismatch — issue #795), fall back to process mode for the
		// rest of the scan after a few failures, with one summary message instead
		// of a per-file stack-trace storm. Only failures that can mean the binding itself is
		// broken count (see CountsTowardsSwitchOff), and only until native has decoded a frame
		// this scan: from then on it demonstrably works and a failure is the file's problem.
		// A failure counts only once the FFmpeg process has decoded the frames native could
		// not (see RecordNativeFailure): a file both fail on is damaged, whatever the error.
		static int _nativeConsecutiveFailures;
		static bool _nativeDisabledForSession;
		static volatile bool _nativeHasSucceeded;
		const int NativeFailureThreshold = 5;

		/// <summary>
		/// Whether a native failure counts towards switching native off for the scan. Unreadable
		/// and unsupported files fail the same way in process mode, so they say nothing about the
		/// binding. Neither does a retry (see <see cref="IsRetry"/>). A file native calls damaged
		/// does count: this is only asked once the process has decoded it, so it was not.
		/// Hardware failures rarely reach this: sampling retries them in software and records
		/// only that attempt. They still count when they do, as a broken hardware setup would.
		/// </summary>
		internal static bool CountsTowardsSwitchOff(FfmpegErrorCategory category, bool isRetry, bool nativeHasSucceeded) =>
			!nativeHasSucceeded && !isRetry &&
			category is FfmpegErrorCategory.Unknown or FfmpegErrorCategory.LibraryLoad or FfmpegErrorCategory.HardwareAcceleration
				or FfmpegErrorCategory.CorruptOrTruncated;

		// Files native called damaged and the FFmpeg process could not decode either.
		static int _confirmedCorruptFiles;
		const int ConfirmedCorruptFilesForTrust = 3;

		/// <summary>
		/// Whether native may call a file damaged without asking the FFmpeg process for a second
		/// opinion. A broken binding can make every good file look damaged, and believing it would
		/// mark the whole library as failed. So it takes proof first: native has decoded something
		/// this scan, or the process agreed about the first few files and disagreed about none.
		/// A retry needs none: the file already failed in an earlier scan.
		/// </summary>
		static bool TrustsNativeCorruptVerdict(bool isRetry) =>
			isRetry || _nativeHasSucceeded ||
			(Volatile.Read(ref _confirmedCorruptFiles) >= ConfirmedCorruptFilesForTrust && Volatile.Read(ref _nativeConsecutiveFailures) == 0);

		/// <summary>Tests make native decoding fail with this, as a broken binding would.</summary>
		internal static Action<string, AVHWDeviceType>? beforeNativeOpen;

		static VideoStreamDecoder OpenNativeDecoder(string file, AVHWDeviceType deviceType) {
			beforeNativeOpen?.Invoke(file, deviceType);
			return new VideoStreamDecoder(file, deviceType);
		}

		/// <summary>
		/// Whether sampling revisits a file an earlier scan already handled: one marked as failed
		/// ("Always retry failed sampling"), or one whose frames are all there and that is opened
		/// again only for something else, such as AI frames an earlier scan could not extract.
		/// Their failures come from the file, and a rescan often has little other work, so five
		/// of them in a row switched native off seconds into the scan.
		/// </summary>
		internal static bool IsRetry(FileEntry videoFile, int missingGrayPositions) =>
			videoFile.Flags.Has(EntryFlags.ThumbnailError) || missingGrayPositions == 0;

		/// <summary>True once native has switched itself off for the rest of the scan.</summary>
		internal static bool NativeDisabledForSession => _nativeDisabledForSession;

		/// <summary>True when a native FFmpeg operation should be attempted.</summary>
		static bool ShouldUseNativeBinding =>
			UseNativeBinding && !_nativeDisabledForSession && FFmpegNative.FFmpegHelper.CanLoadNativeLibraries;

		// Per-scan cap on the "decoded in software" log lines: when the hardware decoder fails on
		// every file, each one would otherwise log its own line.
		static int _softwareFallbackCount;
		const int SoftwareFallbackDetailLimit = 20;
		const int SoftwareFallbackSummaryEvery = 100;

		// A hardware decoder that never works is rescued in software on every file, so each one
		// pays a failed hardware attempt plus a second open, and the software success keeps native
		// from ever switching off. Counting stops at the first hardware success, as for native.
		static int _hardwareRescueCount;
		static volatile bool _hardwareHasSucceeded;
		static volatile bool _hardwareDisabledForSession;
		const int HardwareRescueThreshold = 5;

		/// <summary>True once hardware decoding has been switched off for the rest of the scan.</summary>
		internal static bool HardwareDisabledForSession => _hardwareDisabledForSession;

		internal static void RecordHardwareSuccess() => _hardwareHasSucceeded = true;

		internal static void RecordHardwareRescue() {
			if (_hardwareHasSucceeded)
				return;
			if (Interlocked.Increment(ref _hardwareRescueCount) == HardwareRescueThreshold) {
				_hardwareDisabledForSession = true;
				Logger.Instance.Warn(
					$"Hardware decoding failed on {HardwareRescueThreshold} files before decoding any this scan; decoding in software for the rest of this scan. " +
					"If this persists, set hardware acceleration to 'none'.");
			}
		}

		static void LogSoftwareFallback(string file, Exception hardwareFailure) {
			int n = Interlocked.Increment(ref _softwareFallbackCount);
			if (n <= SoftwareFallbackDetailLimit)
				Logger.Instance.Info($"Hardware decoding failed on '{file}' ({hardwareFailure.Message}); decoded it in software instead.");
			else if (n % SoftwareFallbackSummaryEvery == 0)
				Logger.Instance.Info($"Hardware decoding has failed on {n} files this scan, each decoded in software instead (per-file lines suppressed after the first {SoftwareFallbackDetailLimit}).");
		}

		static void RecordNativeSuccess() {
			_nativeHasSucceeded = true;
		}

		// Per-scan cap on native-failure log output. The circuit breaker above stops counting
		// once native has decoded a frame, so it never trips on a library where working files
		// sit among the bad ones, and a scan with many isolated bad files logged a full stack
		// trace per failure — one report (issue #861) reached an 820 MB log. Total-count tiers
		// instead: full detail for the first few, a compact line for a while, then only
		// periodic running-count summaries.
		static int _nativeFailureLogCount;
		const int NativeFailureFullDetailLimit = 20;
		const int NativeFailureCompactLimit = 200;
		const int NativeFailureSummaryEvery = 100;

		internal enum NativeFailureLogMode { Full, Compact, Summary, Suppressed }

		internal static NativeFailureLogMode GetNativeFailureLogMode(int totalFailures) {
			if (totalFailures <= NativeFailureFullDetailLimit)
				return NativeFailureLogMode.Full;
			if (totalFailures <= NativeFailureCompactLimit)
				return NativeFailureLogMode.Compact;
			return totalFailures % NativeFailureSummaryEvery == 0
				? NativeFailureLogMode.Summary
				: NativeFailureLogMode.Suppressed;
		}

		/// <summary>
		/// Counts a native failure towards switching native off, once the FFmpeg process has
		/// decoded the frames native could not: only then does the failure point at the binding
		/// rather than the file. Eligibility is checked now, not when native failed, because the
		/// process can take a while and native may have decoded something meanwhile.
		/// </summary>
		internal static void RecordNativeFailure(string file, Exception e, FfmpegErrorCategory category, bool isRetry) {
			if (_nativeDisabledForSession || !CountsTowardsSwitchOff(category, isRetry, _nativeHasSucceeded))
				return;
			if (Interlocked.Increment(ref _nativeConsecutiveFailures) == NativeFailureThreshold) {
				_nativeDisabledForSession = true;
				Logger.Instance.Warn(
					$"Native FFmpeg binding failed on {NativeFailureThreshold} files that the FFmpeg process could decode, before decoding any itself this scan; " +
					$"using process mode for the rest of this scan. Last error on '{file}': {e.GetType().Name}: {e.Message}. " +
					$"If this persists, set hardware acceleration to 'none' or disable 'Use native FFmpeg binding'.");
			}
		}

		static void LogNativeFailure(string file, Exception e) {
			if (_nativeDisabledForSession)
				return;
			int logged = Interlocked.Increment(ref _nativeFailureLogCount);
			switch (GetNativeFailureLogMode(logged)) {
				case NativeFailureLogMode.Full:
					Logger.Instance.Warn($"Failed using native FFmpeg binding on '{file}', switching to process mode. Exception: {e}{BuildNativeFailureDetail(e)}");
					break;
				case NativeFailureLogMode.Compact:
					Logger.Instance.Warn($"Failed using native FFmpeg binding on '{file}', switching to process mode ({logged} native failures this scan; stack traces suppressed after the first {NativeFailureFullDetailLimit}): {e.Message}{BuildNativeFailureDetail(e)}");
					break;
				case NativeFailureLogMode.Summary:
					Logger.Instance.Warn($"Native FFmpeg binding has failed on {logged} files this scan (per-file warnings suppressed after the first {NativeFailureCompactLimit}). Last: '{file}': {e.Message}");
					break;
			}
		}

		/// <summary>
		/// Same diagnostics combination BuildNativeFailureDetail logs, so the category always
		/// matches the hint the user sees for this failure.
		/// </summary>
		static FfmpegErrorCategory ClassifyNativeFailure(Exception e) {
			string diagnostics = FfmpegLogCapture.GetRecent();
			return FfmpegErrorClassifier.Categorize(diagnostics.Length > 0 ? $"{diagnostics} {e.Message}" : e.Message);
		}

		/// <summary>
		/// Builds the extra diagnostic suffix for a native failure: the FFmpeg log lines captured
		/// on this thread for the failed file (otherwise lost by the native binding) plus a
		/// classified, plain-language hint about the likely cause. Empty when nothing useful was
		/// captured and the cause is unknown.
		/// </summary>
		static string BuildNativeFailureDetail(Exception e) {
			string diagnostics = FfmpegLogCapture.GetRecent();
			string? hint = FfmpegErrorClassifier.Classify(
				diagnostics.Length > 0 ? $"{diagnostics} {e.Message}" : e.Message);
			string detail = string.Empty;
			if (diagnostics.Length > 0)
				detail += $" FFmpeg log: {diagnostics}.";
			if (hint != null)
				detail += $" Hint: {hint}";
			return detail;
		}

		const int DefaultJpegQuality = 90;


		// Vulkan hardware decoding through the native FFmpeg binding segfaults the whole
		// process on at least some NVIDIA setups (#799) — a native crash we cannot catch.
		// The CLI path runs FFmpeg out-of-process, so a crash there is isolated and merely
		// fails the file, but the native path takes the app down with it. Guard the native
		// binding by decoding in software when Vulkan is requested; the warning is emitted
		// once per scan instead of once per file.
		static bool _vulkanNativeWarningLogged;

		// -hwaccel honours the session switch-off too, so every decode path stops using hardware.
		internal static bool ShouldUseHwaccelArgument(bool softwareDecodeOnly) =>
			HardwareAccelerationMode != FFHardwareAccelerationMode.none && !softwareDecodeOnly && !_hardwareDisabledForSession;

		// 'auto' for the native binding: the first of the platform's usual decoders that opens on this
		// machine, else software. A file it rejects is still decoded in software, like in any other mode.
		static readonly Lazy<AVHWDeviceType> AutoHardwareDeviceType = new(() => {
			AVHWDeviceType picked = PickAutoHardwareDevice(AutoHardwareCandidates, CanOpenHardwareDevice);
			Logger.Instance.Info($"Hardware acceleration 'auto': using {(picked == AVHWDeviceType.AV_HWDEVICE_TYPE_NONE ? "software decoding" : ffmpeg.av_hwdevice_get_type_name(picked))}.");
			return picked;
		});

		// Never Vulkan: it can crash the process (#799).
		internal static AVHWDeviceType[] AutoHardwareCandidates =>
			OperatingSystem.IsMacOS() ? [AVHWDeviceType.AV_HWDEVICE_TYPE_VIDEOTOOLBOX] :
			OperatingSystem.IsWindows() ? [AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, AVHWDeviceType.AV_HWDEVICE_TYPE_DXVA2] :
			[AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI];

		internal static AVHWDeviceType PickAutoHardwareDevice(IEnumerable<AVHWDeviceType> candidates, Func<AVHWDeviceType, bool> canOpen) =>
			candidates.FirstOrDefault(canOpen, AVHWDeviceType.AV_HWDEVICE_TYPE_NONE);

		static unsafe bool CanOpenHardwareDevice(AVHWDeviceType type) {
			AVBufferRef* device = null;
			int ret = ffmpeg.av_hwdevice_ctx_create(&device, type, null, null, 0);
			ffmpeg.av_buffer_unref(&device);
			return ret >= 0;
		}

		internal static AVHWDeviceType GetConfiguredHardwareDeviceType() {
			if (_hardwareDisabledForSession)
				return AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
			if (HardwareAccelerationMode == FFHardwareAccelerationMode.vulkan) {
				if (!_vulkanNativeWarningLogged) {
					_vulkanNativeWarningLogged = true;
					Logger.Instance.Warn(
						"Vulkan hardware acceleration is not supported with the native FFmpeg binding " +
						"(it crashes the process on some drivers, #799); decoding in software instead. " +
						"Disable 'Use native FFmpeg binding' to run Vulkan via the CLI, or pick another " +
						"hardware acceleration mode such as 'cuda'.");
				}
				return AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
			}
			return HardwareAccelerationMode switch {
				FFHardwareAccelerationMode.vdpau => AVHWDeviceType.AV_HWDEVICE_TYPE_VDPAU,
				FFHardwareAccelerationMode.dxva2 => AVHWDeviceType.AV_HWDEVICE_TYPE_DXVA2,
				FFHardwareAccelerationMode.vaapi => AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI,
				FFHardwareAccelerationMode.qsv => AVHWDeviceType.AV_HWDEVICE_TYPE_QSV,
				FFHardwareAccelerationMode.cuda => AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA,
				FFHardwareAccelerationMode.videotoolbox => AVHWDeviceType.AV_HWDEVICE_TYPE_VIDEOTOOLBOX,
				FFHardwareAccelerationMode.d3d11va => AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA,
				FFHardwareAccelerationMode.drm => AVHWDeviceType.AV_HWDEVICE_TYPE_DRM,
				//FFHardwareAccelerationMode.opencl => AVHWDeviceType.AV_HWDEVICE_TYPE_OPENCL, OpenCL support is irrelevant for frame extraction
				FFHardwareAccelerationMode.mediacodec => AVHWDeviceType.AV_HWDEVICE_TYPE_MEDIACODEC,
				FFHardwareAccelerationMode.auto => AutoHardwareDeviceType.Value,
				_ => AVHWDeviceType.AV_HWDEVICE_TYPE_NONE
			};
		}

		/// <summary>
		/// Copies a 32x32 GRAY8 frame produced by <see cref="VideoFrameConverter"/> into a
		/// freshly-allocated 1024-byte buffer. swscale uses an aligned padded destination
		/// (linesize >= width); the common case is linesize == 32 because we asked for
		/// align=0 and 32 is already aligned, in which case a single copy is enough.
		/// </summary>
		/// <summary>
		/// A turned copy of a YUV 4:2:0 frame (the JPEG thumbnail format), each plane on its
		/// own; the caller frees it. Chroma planes are ceil(w/2) x ceil(h/2), which turns into
		/// exactly the chroma size of the turned frame.
		/// </summary>
		static unsafe AVFrame* TurnYuv420Frame(AVFrame source, FrameOrientation orientation) {
			AVFrame* turned = ffmpeg.av_frame_alloc();
			if (turned == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVFrame.");
			try {
				var (width, height) = orientation.Apply(source.width, source.height);
				turned->format = source.format;
				turned->width = width;
				turned->height = height;
				ffmpeg.av_frame_get_buffer(turned, 0).ThrowExceptionIfError();
				for (uint plane = 0; plane < 3; plane++) {
					int planeWidth = plane == 0 ? source.width : (source.width + 1) / 2;
					int planeHeight = plane == 0 ? source.height : (source.height + 1) / 2;
					orientation.ApplyPlane(source.data[plane], source.linesize[plane], planeWidth, planeHeight, 1,
						turned->data[plane], turned->linesize[plane]);
				}
				return turned;
			}
			catch {
				ffmpeg.av_frame_free(&turned);
				throw;
			}
		}

		static unsafe byte[] ExtractGray32FromFrame(AVFrame convertedFrame) {
			const int N = 32;
			int width = convertedFrame.width;
			int height = convertedFrame.height;
			if (width != N || height != N)
				throw new Exception($"Unexpected size {width}x{height}, expected {N}x{N}.");
			if (convertedFrame.data[0] == null)
				throw new Exception("Converted frame has no data[0] (null).");
			int srcStride = convertedFrame.linesize[0];
			if (srcStride < width)
				throw new Exception($"Invalid linesize ({srcStride}) for width {width}.");

			byte[] outBuf = new byte[width * height];
			fixed (byte* destPtr = outBuf) {
				byte* sourcePtr = convertedFrame.data[0];
				if (srcStride == width) {
					Buffer.MemoryCopy(sourcePtr, destPtr, width * height, width * height);
				}
				else {
					for (int y = 0; y < height; y++)
						Buffer.MemoryCopy(sourcePtr + (y * srcStride), destPtr + (y * width), width, width);
				}
			}
			return outBuf;
		}

		/// <summary>
		/// Copies a 224x224 RGB24 frame produced by <see cref="VideoFrameConverter"/> into a
		/// packed <see cref="AI.FramePool"/> buffer (these 150 KB frames are large-object
		/// allocations, and one per sampled frame churned the LOH badly — #878), dropping
		/// swscale's per-row alignment padding. The embedding pipeline recycles the buffer
		/// after use.
		/// </summary>
		static unsafe byte[] ExtractRgb224FromFrame(AVFrame convertedFrame) {
			int width = convertedFrame.width;
			int height = convertedFrame.height;
			if (width != AI.OnnxEmbedder.InputSide || height != AI.OnnxEmbedder.InputSide)
				throw new Exception($"Unexpected size {width}x{height}, expected {AI.OnnxEmbedder.InputSide}x{AI.OnnxEmbedder.InputSide}.");
			if (convertedFrame.data[0] == null)
				throw new Exception("Converted frame has no data[0] (null).");
			int rowBytes = width * 3;
			int srcStride = convertedFrame.linesize[0];
			if (srcStride < rowBytes)
				throw new Exception($"Invalid linesize ({srcStride}) for width {width}.");

			// Size is validated to exactly InputSide² * 3 above, so the pooled buffer fits.
			byte[] outBuf = AI.FramePool.Shared.Rent();
			fixed (byte* destPtr = outBuf) {
				byte* sourcePtr = convertedFrame.data[0];
				if (srcStride == rowBytes) {
					Buffer.MemoryCopy(sourcePtr, destPtr, outBuf.Length, outBuf.Length);
				}
				else {
					for (int y = 0; y < height; y++)
						Buffer.MemoryCopy(sourcePtr + (y * srcStride), destPtr + (y * rowBytes), rowBytes, rowBytes);
				}
			}
			return outBuf;
		}

		static int CountMissingGrayBytePositions(FileEntry videoFile, List<float> positions, double maxSamplingDurationSeconds) {
			int missing = 0;
			for (int i = 0; i < positions.Count; i++) {
				double position = videoFile.GetGrayBytesIndex(positions[i], maxSamplingDurationSeconds);
				if (!videoFile.grayBytes.ContainsKey(position))
					missing++;
			}
			return missing;
		}

		/// <summary>
		/// Source pixel format for scaling a decoded frame. The frame's own format is
		/// authoritative: the open-time codec-context value comes from container metadata,
		/// which corrupt files contradict (and mid-stream format changes never update it) —
		/// scaling with the stale value made swscale read out of bounds and crash the
		/// process (issue #861). The open-time value only remains as a fallback for frames
		/// that report no format.
		/// </summary>
		internal static AVPixelFormat ResolveSourcePixelFormat(int frameFormat, AVPixelFormat openTimeFormat) =>
			frameFormat >= 0 ? (AVPixelFormat)frameFormat : openTimeFormat;

		/// <summary>
		/// Opens a single <see cref="VideoStreamDecoder"/> and a single <see cref="VideoFrameConverter"/>
		/// for the file, then walks the requested positions reusing both. This avoids the per-position
		/// avformat_open_input + sws_getContext cost of looping <see cref="GetThumbnail"/>.
		///
		/// On any FFmpeg error we abort and return false; the caller falls back to the per-sample
		/// CLI/native path so partial extraction still succeeds. Already-cached positions are skipped.
		/// <paramref name="failureCategory"/> reports the classified cause of a failure so the
		/// caller can decide whether that fallback is worth attempting at all (#867).
		/// <paramref name="recordFailure"/> is false for an attempt the caller retries in software,
		/// so a file still logs one failure at most.
		/// </summary>
		static unsafe bool TryGetGrayBytesFromVideoNativeBatch(
			FileEntry videoFile,
			List<float> positions,
			double maxSamplingDurationSeconds,
			ref int tooDarkCounter,
			Action<int>? onSampleComplete,
			AVHWDeviceType deviceType,
			bool recordFailure,
			out FfmpegErrorCategory failureCategory,
			out Exception? failure,
			ref int decodedFrames,
			AI.IEmbeddingFrameSink? embeddingSink = null) {
			const int N = 32;
			failureCategory = FfmpegErrorCategory.Unknown;
			failure = null;
			try {
				FfmpegLogCapture.Reset();
				using var vsd = OpenNativeDecoder(videoFile.Path, deviceType);
				VideoFrameConverter? converter = null;
				VideoFrameConverter? aiConverter = null;
				Size converterSourceSize = default;
				AVPixelFormat converterSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;
				try {
					for (int i = 0; i < positions.Count; i++) {
						double position = videoFile.GetGrayBytesIndex(positions[i], maxSamplingDurationSeconds);
						bool needGray = !videoFile.grayBytes.ContainsKey(position);
						bool needEmbedding = embeddingSink?.WantsEmbedding(videoFile, position) == true;
						if (!needGray && !needEmbedding) {
							onSampleComplete?.Invoke(i + 1);
							continue;
						}

						if (!vsd.TryDecodeFrame(out var srcFrame, TimeSpan.FromSeconds(position)))
							throw new Exception($"TryDecodeFrame failed at pos={position} for '{videoFile.Path}'");

						Size sourceSize = new(
							srcFrame.width > 0 ? srcFrame.width : vsd.FrameSize.Width,
							srcFrame.height > 0 ? srcFrame.height : vsd.FrameSize.Height);
						AVPixelFormat srcPixFmt = ResolveSourcePixelFormat(srcFrame.format, vsd.PixelFormat);
						if (srcPixFmt < 0 || srcPixFmt >= AVPixelFormat.AV_PIX_FMT_NB)
							throw new Exception($"Invalid source pixel format {srcPixFmt}");
						if (sourceSize.Width <= 0 || sourceSize.Height <= 0)
							throw new Exception($"Invalid source frame dimensions {sourceSize.Width}x{sourceSize.Height}");

						// Reuse the SwsContext across positions when the source layout is unchanged.
						// In practice this is the common case for the same file; the rebuild branch
						// fires when a later frame reports a different resolution or pixel format
						// (mid-stream change, HW sw_format switch, corrupt file).
						if (converter == null || sourceSize != converterSourceSize || srcPixFmt != converterSrcFmt) {
							converter?.Dispose();
							converter = new VideoFrameConverter(
								sourceSize, srcPixFmt,
								new Size(N, N), AVPixelFormat.AV_PIX_FMT_GRAY8,
								VideoFrameConverter.ScaleQuality.Bicubic, bitExact: false);
							converterSourceSize = sourceSize;
							converterSrcFmt = srcPixFmt;
							// The AI converter shares the source-layout cache; rebuild in lockstep.
							aiConverter?.Dispose();
							aiConverter = null;
						}

						// Square outputs erase the aspect ratio, so turning the small result is the
						// same as turning the source first (#910).
						FrameOrientation orientation = vsd.GetOrientation(srcFrame);
						if (needGray) {
							AVFrame convertedFrame = converter.Convert(srcFrame);
							byte[] data = orientation.Apply(ExtractGray32FromFrame(convertedFrame), N, N, 1);

							if (!GrayBytesUtils.VerifyGrayScaleValues(data))
								tooDarkCounter++;
							videoFile.grayBytes.Add(position, data);
							videoFile.PHashes.Add(position, pHash.PerceptualHash.ComputePHashFromGray32x32(data));
						}

						if (needEmbedding) {
							aiConverter ??= new VideoFrameConverter(
								converterSourceSize, converterSrcFmt,
								new Size(AI.OnnxEmbedder.InputSide, AI.OnnxEmbedder.InputSide), AVPixelFormat.AV_PIX_FMT_RGB24,
								VideoFrameConverter.ScaleQuality.Bicubic, bitExact: false);
							embeddingSink!.SubmitFrame(videoFile, position, orientation.Apply(
								ExtractRgb224FromFrame(aiConverter.Convert(srcFrame)), AI.OnnxEmbedder.InputSide, AI.OnnxEmbedder.InputSide, 3));
						}
						// One decoded frame proves the binding works, and one frame from the GPU that
						// hardware decoding does. Waiting for the whole file let damaged files, which
						// fail fast, switch them off before a good file on a slow share had finished.
						// A hardware-configured decode that silently ran in software proves nothing
						// about the GPU.
						RecordNativeSuccess();
						if (vsd.DecodedOnGpu)
							RecordHardwareSuccess();

						onSampleComplete?.Invoke(i + 1);
					}
				}
				finally {
					converter?.Dispose();
					aiConverter?.Dispose();
				}
				decodedFrames += vsd.DecodedFrames;
				RecordNativeSuccess();
				return true;
			}
			catch (Exception e) {
				failureCategory = ClassifyNativeFailure(e);
				failure = e;
				// One failure logged per video file (not per position) (issues #793/#795). The
				// caller counts it towards the switch-off only if the process then decodes the file.
				if (recordFailure)
					LogNativeFailure(videoFile.Path, e);
				return false;
			}
		}

		/// <summary>
		/// Whether a failed native batch extraction must not be retried through the FFmpeg
		/// process. True only for a failure classified as a broken file while decoding in
		/// software: the process fallback runs the same libavcodec over the same bitstream,
		/// so it cannot succeed either — it only grinds through the damaged stream again,
		/// burning up to a full timeout per attempt and stalling the scan on every corrupt
		/// file (#867). Under hardware decode a corrupt-looking error can still be a
		/// GPU/driver quirk; sampling retries those natively in software first and passes the
		/// software attempt's result here.
		/// </summary>
		internal static bool ShouldSkipProcessRetryForCorruptFile(FfmpegErrorCategory failureCategory, AVHWDeviceType hardwareDeviceType) =>
			failureCategory == FfmpegErrorCategory.CorruptOrTruncated &&
			hardwareDeviceType == AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;

		/// <summary>
		/// Extracts one 32x32 grayscale frame per position, opening a single decoder and
		/// reusing one sws context for the whole file instead of paying the open/seek/teardown
		/// cost per frame. Returns an array aligned with <paramref name="positionsSeconds"/>;
		/// entries are null when that frame could not be decoded. Positions the native batch
		/// could not produce (or all of them, without the native binding) fall back to the
		/// per-frame <see cref="GetThumbnail"/> path, which itself falls back to the FFmpeg process.
		/// </summary>
		internal static byte[]?[] GetGrayFrames(string filePath, IReadOnlyList<double> positionsSeconds, bool extendedLogging) =>
			GetGrayFrames(filePath, positionsSeconds, extendedLogging, out _);

		/// <param name="source">How the frames were decoded: native and process output differ
		/// slightly, so a result computed from them is only reusable on the same path.</param>
		/// <param name="keepDecoding">Asked after every decoded frame (with its position's index)
		/// whether the others are still needed; once it says no, their entries stay null. A position
		/// that needs the fallback comes after the ones the native batch could decode.</param>
		internal static unsafe byte[]?[] GetGrayFrames(string filePath, IReadOnlyList<double> positionsSeconds, bool extendedLogging, out GrayFrameSource source,
			Func<int, byte[], bool>? keepDecoding = null) {
			const int N = 32;
			var frames = new byte[]?[positionsSeconds.Count];
			bool native = ShouldUseNativeBinding;
			bool fellBack = false;
			bool stopped = false;
			if (native) {
				try {
					FfmpegLogCapture.Reset();
					// Always decode in software here (#863): this path serves the partial-clip
					// visual gate, which samples 1-3 tiny frames per file - a hardware decode
					// session costs more to set up than it saves, and an access violation
					// inside the GPU driver (nvcuda64.dll on the reporter's machine) takes the
					// whole process down because this decode runs in-process. The per-frame
					// fallback below skips hardware acceleration for the same reason.
					using var vsd = OpenNativeDecoder(filePath, AVHWDeviceType.AV_HWDEVICE_TYPE_NONE);
					VideoFrameConverter? converter = null;
					Size converterSourceSize = default;
					AVPixelFormat converterSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;
					try {
						for (int i = 0; i < positionsSeconds.Count && !stopped; i++) {
							if (!vsd.TryDecodeFrame(out var srcFrame, TimeSpan.FromSeconds(positionsSeconds[i])))
								continue;

							Size sourceSize = new(
								srcFrame.width > 0 ? srcFrame.width : vsd.FrameSize.Width,
								srcFrame.height > 0 ? srcFrame.height : vsd.FrameSize.Height);
							AVPixelFormat srcPixFmt = ResolveSourcePixelFormat(srcFrame.format, vsd.PixelFormat);
							if (srcPixFmt < 0 || srcPixFmt >= AVPixelFormat.AV_PIX_FMT_NB ||
								sourceSize.Width <= 0 || sourceSize.Height <= 0)
								continue;

							if (converter == null || sourceSize != converterSourceSize || srcPixFmt != converterSrcFmt) {
								converter?.Dispose();
								converter = new VideoFrameConverter(
									sourceSize, srcPixFmt,
									new Size(N, N), AVPixelFormat.AV_PIX_FMT_GRAY8,
									VideoFrameConverter.ScaleQuality.Bicubic, bitExact: false);
								converterSourceSize = sourceSize;
								converterSrcFmt = srcPixFmt;
							}

							byte[] frame = vsd.GetOrientation(srcFrame).Apply(ExtractGray32FromFrame(converter.Convert(srcFrame)), N, N, 1);
							frames[i] = frame;
							stopped = keepDecoding?.Invoke(i, frame) == false;
						}
					}
					finally {
						converter?.Dispose();
					}
					RecordNativeSuccess();
				}
				catch (Exception e) {
					// One failure logged per video file; the per-frame fallback below still
					// re-attempts native but does not log (issues #793/#795). It never counts
					// towards the switch-off: a file the gate decodes is already fully sampled, so
					// a failure here comes from the file, as for any other re-open of a fully
					// sampled file (see IsRetry).
					LogNativeFailure(filePath, e);
				}
			}

			for (int i = 0; i < positionsSeconds.Count && !stopped; i++) {
				if (frames[i] != null) continue;
				fellBack = true;
				byte[]? frame = GetThumbnail(new FfmpegSettings {
					File = filePath,
					Position = TimeSpan.FromSeconds(positionsSeconds[i]),
					GrayScale = 1,
					SoftwareDecodeOnly = true
				}, extendedLogging);
				frames[i] = frame;
				stopped = frame != null && keepDecoding?.Invoke(i, frame) == false;
			}
			// A per-frame fallback may itself decode natively or through the process; which one
			// is not reported, so such frames are of unknown origin.
			source = !native ? GrayFrameSource.Process : fellBack ? GrayFrameSource.Mixed : GrayFrameSource.Native;
			return frames;
		}

		internal enum GrayFrameSource : byte { Native, Process, Mixed }

		/// <summary>The path <see cref="GetGrayFrames"/> would decode with right now.</summary>
		internal static GrayFrameSource CurrentGrayFrameSource => ShouldUseNativeBinding ? GrayFrameSource.Native : GrayFrameSource.Process;

		/// <summary>
		/// Identifies the FFmpeg build gray frames come from: frames can differ between FFmpeg
		/// versions (scaling, where a seek lands), and the custom arguments change process output.
		/// Null when the CLI banner cannot be read: the build is then unknown, not a build of its own.
		/// </summary>
		internal static string? GrayFrameDecoderBuild() {
			string native = FFmpegHelper.CanLoadNativeLibraries
				? $"{ffmpeg.avcodec_version()}/{ffmpeg.avformat_version()}/{ffmpeg.swscale_version()}"
				: "none";
			// Anything but the banner is a diagnostic whose wording varies (a timeout, an error message).
			string cli = FFToolsUtils.GetToolVersionLine(FFToolsUtils.FFTool.FFmpeg);
			if (!cli.StartsWith("ffmpeg version", StringComparison.OrdinalIgnoreCase))
				return null;
			return $"{cli}|{native}|{CustomFFArguments}";
		}

		public static unsafe byte[]? GetThumbnail(FfmpegSettings settings, bool extendedLogging) {

			const int N = 32;
			bool isRgbFrame = settings.Rgb224;
			bool isGrayByte = settings.GrayScale == 1 && !isRgbFrame;
			bool isRawOutput = isGrayByte || isRgbFrame;
			int expectedBytes = isRgbFrame
				? AI.OnnxEmbedder.InputSide * AI.OnnxEmbedder.InputSide * 3
				: N * N;

			AVHWDeviceType HWDevice = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
			try {
				if (ShouldUseNativeBinding) {

					FfmpegLogCapture.Reset();

					HWDevice = settings.SoftwareDecodeOnly
						? AVHWDeviceType.AV_HWDEVICE_TYPE_NONE
						: GetConfiguredHardwareDeviceType();

					using var vsd = OpenNativeDecoder(settings.File, HWDevice);

					// Tiled HEIF (Apple photos): the picture only exists as an assembled tile
					// grid; the native binding would decode one tile or an aux stream (#869).
					if (vsd.HasStreamGroups && FileUtils.IsHeifImageFile(settings.File))
						throw new Exception($"Tiled HEIF needs FFmpeg's grid assembly; using the process fallback for '{settings.File}'");

					// Decode first so we know the real source layout. The frame's own
					// dimensions and pixel format are authoritative — container metadata
					// (vsd.FrameSize / vsd.PixelFormat) can lie for corrupt files, and
					// scaling with the stale values crashes swscale (issue #861). For HW
					// decode the sw_format is only knowable post-decode anyway (NV12 for
					// 8-bit, P010LE for 10-bit HEVC, etc.).
					if (!vsd.TryDecodeFrame(out var srcFrame, settings.Position))
						throw new Exception($"TryDecodeFrame failed at pos={settings.Position} for '{settings.File}'. size={vsd.FrameSize.Width}x{vsd.FrameSize.Height}");

					Size sourceSize = new(
						srcFrame.width > 0 ? srcFrame.width : vsd.FrameSize.Width,
						srcFrame.height > 0 ? srcFrame.height : vsd.FrameSize.Height);
					AVPixelFormat srcPixFmt = ResolveSourcePixelFormat(srcFrame.format, vsd.PixelFormat);
					if (srcPixFmt < 0 || srcPixFmt >= AVPixelFormat.AV_PIX_FMT_NB)
						throw new Exception($"Invalid source pixel format {srcPixFmt}");

					if (sourceSize.Width <= 0 || sourceSize.Height <= 0)
						throw new Exception($"Invalid source frame dimensions {sourceSize.Width}x{sourceSize.Height}.");

					// Anamorphic streams store non-square pixels: widen the coded raster by
					// the sample aspect ratio for display thumbnails, or DVD-style content
					// (e.g. 720x576 16:9) is shown squished. Gray bytes are unaffected —
					// they are force-scaled to a fixed square, which erases aspect ratio.
					AVRational sar = vsd.StreamSampleAspectRatio;
					if (sar.num <= 0 || sar.den <= 0)
						sar = srcFrame.sample_aspect_ratio;
					// Raw comparison frames (gray bytes, AI frames) are force-scaled to a fixed
					// square that erases aspect ratio, so SAR correction only applies to thumbnails.
					Size displaySize = isRawOutput ? sourceSize : ApplySampleAspectRatio(sourceSize, sar.num, sar.den);

					// The picture the command line would show is the turned one (#910): thumbnails
					// are sized for it and turned after scaling; square raw outputs just turn.
					FrameOrientation orientation = vsd.GetOrientation(srcFrame);
					var (uprightWidth, uprightHeight) = orientation.Apply(displaySize.Width, displaySize.Height);
					Size uprightSize = new(uprightWidth, uprightHeight);

					Size destinationSize = isRgbFrame ? new Size(AI.OnnxEmbedder.InputSide, AI.OnnxEmbedder.InputSide) :
						isGrayByte ? new Size(N, N) :
						settings.Fullsize == 1 ?
							uprightSize :
							ScaleToMaxWidth(uprightSize, settings.MaxWidth > 0 ? settings.MaxWidth : 100);
					// Scaled in the source's orientation, turned afterwards.
					if (!isRawOutput && orientation.Transpose)
						destinationSize = new Size(destinationSize.Height, destinationSize.Width);

					AVPixelFormat destinationPixelFrmt = isRgbFrame ?
						AVPixelFormat.AV_PIX_FMT_RGB24 :
						isGrayByte ?
							AVPixelFormat.AV_PIX_FMT_GRAY8 :
							AVPixelFormat.AV_PIX_FMT_YUVJ420P;

					using var vfc = new VideoFrameConverter(
										sourceSize: sourceSize,
										sourcePixelFormat: srcPixFmt,
										destinationSize: destinationSize,
										destinationPixelFormat: destinationPixelFrmt,
										quality: VideoFrameConverter.ScaleQuality.Bicubic,
										bitExact: false);

					AVFrame convertedFrame = vfc.Convert(srcFrame);

					if (convertedFrame.data[0] == null)
						throw new Exception("Converted frame has no data[0] (null).");
					RecordNativeSuccess(); // a decoded frame proves the binding works

					if (isRgbFrame) {
						return orientation.Apply(ExtractRgb224FromFrame(convertedFrame), AI.OnnxEmbedder.InputSide, AI.OnnxEmbedder.InputSide, 3);
					}
					else if (isGrayByte) {
						int width = convertedFrame.width; // should be 32
						if (convertedFrame.linesize[0] < width)
							throw new Exception($"Invalid linesize ({convertedFrame.linesize[0]}) for width {width}.");
						int height = convertedFrame.height; // should be 32
						int srcStride = convertedFrame.linesize[0]; // can be >= width (padding)
						IntPtr srcPtr = (IntPtr)convertedFrame.data[0];

						if (width != N || height != N)
							throw new Exception($"Unexpected size {width}x{height}, expected {N}x{N}.");

						byte[] outBuf = new byte[width * height]; // 1024
						fixed (byte* destPtr = outBuf) {
							byte* sourcePtr = (byte*)srcPtr;
							for (int y = 0; y < height; y++) {
								// Source: y*stride bytes offset; Target: y*width bytes
								Buffer.MemoryCopy(sourcePtr + (y * srcStride), destPtr + (y * width), width, width);
							}
						}
						return orientation.Apply(outBuf, N, N, 1);
					}
					else {
						if (convertedFrame.width <= 0 || convertedFrame.height <= 0)
							throw new Exception($"Invalid converted frame dimensions {convertedFrame.width}x{convertedFrame.height}.");
						int jpegQuality = settings.JpegQuality > 0 ? settings.JpegQuality : DefaultJpegQuality;
						if (orientation.IsIdentity)
							return JpegFrameEncoder.Encode(convertedFrame, jpegQuality);
						AVFrame* upright = TurnYuv420Frame(convertedFrame, orientation);
						try {
							return JpegFrameEncoder.Encode(*upright, jpegQuality);
						}
						finally {
							ffmpeg.av_frame_free(&upright);
						}
					}
				}
			}
			catch (Exception e) when (HWDevice != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE) {
				// As in sampling: the hardware decoder rejects some files that decode fine in
				// software, and the process below would pass the same -hwaccel and fail the same
				// way. Retry the whole extraction in software, native first, then the process.
				FfmpegSettings software = settings;
				software.SoftwareDecodeOnly = true;
				byte[]? result = GetThumbnail(software, extendedLogging);
				if (result != null)
					LogSoftwareFallback(settings.File, e);
				return result;
			}
			catch (Exception e) {
				Logger.Instance.Warn($"Failed using native FFmpeg binding on '{settings.File}', try switching to process mode. Exception: {e}{BuildNativeFailureDetail(e)}");
			}

			// Parse CustomFFArguments up front so we can detect a user-supplied -vf and merge it
			// into our own filter chain rather than letting a second -vf silently override the
			// scale filter (last -vf wins in ffmpeg). See: https://github.com/0x90d/videoduplicatefinder/issues/588
			string? userVfFilter = null;
			var remainingCustomArgs = new List<string>();
			if (!string.IsNullOrWhiteSpace(CustomFFArguments)) {
				var tokens = TokenizeArgs(CustomFFArguments);
				for (int ti = 0; ti < tokens.Count; ti++) {
					if ((tokens[ti] == "-vf" || tokens[ti] == "-filter:v") && ti + 1 < tokens.Count)
						userVfFilter = tokens[++ti];
					else
						remainingCustomArgs.Add(tokens[ti]);
				}
			}

			// Filter chain (scale + gray/rgb) and output format, decided once — the HEIF
			// grid-assembly retry below reuses the same chain in a complex filtergraph.
			string? filterChain;
			var outputFormatArgs = new List<string>();
			if (isRgbFrame) {
				// Deliberately NO user -vf here: the native decode path cannot apply
				// CustomFFArguments, so embedding inputs must be uniformly unfiltered on
				// every path — mixing filtered CLI frames with unfiltered native frames
				// would silently sink AI similarity for exactly the files that fell back
				// to the CLI (the dense AI sweep is equally unfiltered).
				filterChain = $"scale={AI.OnnxEmbedder.InputSide}:{AI.OnnxEmbedder.InputSide}:flags=bicubic,format=rgb24";
				outputFormatArgs.AddRange(new[] { "-f", "rawvideo", "-pix_fmt", "rgb24" });
			}
			else if (isGrayByte) {
				string vfChain = $"scale={N}:{N}:flags=bicubic,format=gray";
				if (userVfFilter != null) vfChain = $"{userVfFilter},{vfChain}";
				filterChain = vfChain;
				outputFormatArgs.AddRange(new[] { "-f", "rawvideo", "-pix_fmt", "gray" });
			}
			else {
				// SAR normalization first, so anamorphic videos render at display width
				// and the bounding box below sees display dimensions (matching the native
				// path). sar==0 (unknown) counts as square pixels. Videos only — image
				// demuxer pipelines are fragile (#806) and images have square pixels.
				string? sarChain = BuildSarNormalizationFilter(settings.File);
				if (settings.Fullsize != 1) {
					int maxW = settings.MaxWidth > 0 ? settings.MaxWidth : 100;
					// Downscale-only fit into a maxW x maxW bounding box (matching the native
					// path and the old resize semantics) — small sources keep their size.
					string vfChain = $"scale=min({maxW}\\,iw):min({maxW}\\,ih):force_original_aspect_ratio=decrease";
					if (sarChain != null) vfChain = $"{sarChain},{vfChain}";
					if (userVfFilter != null) vfChain = $"{vfChain},{userVfFilter}";
					filterChain = vfChain;
				}
				else {
					string? vfChain = sarChain;
					if (userVfFilter != null) vfChain = vfChain != null ? $"{vfChain},{userVfFilter}" : userVfFilter;
					filterChain = vfChain;
				}
				outputFormatArgs.AddRange(new[] { "-f", "mjpeg" });
				// Map 1-100 quality onto MJPEG's 2-31 qscale (lower = better), same curve
				// as JpegFrameEncoder so CLI and native output comparable quality.
				int quality = settings.JpegQuality > 0 ? settings.JpegQuality : DefaultJpegQuality;
				outputFormatArgs.Add("-q:v");
				outputFormatArgs.Add(Math.Clamp(2 + (100 - quality) / 10, 2, 31).ToString(CultureInfo.InvariantCulture));
			}

			ProcessStartInfo BuildPsi(bool gridAssembly) {
				var psi = new ProcessStartInfo {
					FileName = FFmpegPath,
					CreateNoWindow = true,
					RedirectStandardInput = false,
					RedirectStandardOutput = true,
					WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!,
					// Always capture stderr: when FFmpeg fails, its error output is the only
					// diagnostic there is. Logged on failure regardless of the logging setting
					// (issue #780 — 'exited with: 134' with no further detail is undebuggable).
					RedirectStandardError = true,
					WindowStyle = ProcessWindowStyle.Hidden
				};

				psi.ArgumentList.Add("-hide_banner");
				psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("error");

				psi.ArgumentList.Add("-nostdin");

				if (ShouldUseHwaccelArgument(settings.SoftwareDecodeOnly)) {
					psi.ArgumentList.Add("-hwaccel");
					psi.ArgumentList.Add(HardwareAccelerationMode.ToString());
				}

				// -ss before -i (faster seek, may be less accurate; OK for frame sampling).
				// Skip it entirely for still images: they are a single frame with no seek position,
				// and an input -ss (even -ss 0) makes FFmpeg discard that frame on some JPEGs —
				// EOF before any frame reaches the filter graph, so it writes 0 bytes and exits 0
				// with no error, surfacing as "Failed to retrieve graybytes" (#801).
				TimeSpan leadIn = settings.LeadIn < settings.Position ? settings.LeadIn : settings.Position;
				if (!FileUtils.IsImageFile(settings.File)) {
					psi.ArgumentList.Add("-ss"); psi.ArgumentList.Add((settings.Position - leadIn).ToString(null, CultureInfo.InvariantCulture));
				}
				psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(FFToolsUtils.LongPathFix(settings.File));
				if (leadIn > TimeSpan.Zero) {
					psi.ArgumentList.Add("-ss"); psi.ArgumentList.Add(leadIn.ToString(null, CultureInfo.InvariantCulture));
				}

				if (filterChain != null) {
					if (gridAssembly) {
						// Tiled HEIF: read the tile-grid stream group directly ([0:g:0] = the
						// primary grid of an Apple photo) so FFmpeg assembles the full picture,
						// and run our chain in the same complex graph — a plain -vf on that
						// stream is rejected ("Simple and complex filtering cannot be used
						// together for the same stream") on FFmpeg 8.1+ (#869).
						psi.ArgumentList.Add("-filter_complex");
						psi.ArgumentList.Add($"[0:g:0]{filterChain}[vdf]");
						psi.ArgumentList.Add("-map"); psi.ArgumentList.Add("[vdf]");
					}
					else {
						psi.ArgumentList.Add("-vf"); psi.ArgumentList.Add(filterChain);
					}
				}
				foreach (string arg in outputFormatArgs)
					psi.ArgumentList.Add(arg);

				psi.ArgumentList.Add("-frames:v"); psi.ArgumentList.Add("1");

				foreach (var item in remainingCustomArgs)
					psi.ArgumentList.Add(item);
				psi.ArgumentList.Add("pipe:1"); // stdout
				return psi;
			}

			byte[]? RunGrab(ProcessStartInfo psi, ref string errOut) {
				string localErr = string.Empty;
				byte[]? bytes = null;
				try {
					// Bounded read + wait of both pipes (#865), see FFToolsUtils.RunCaptured.
					var output = FFToolsUtils.RunCaptured(psi, TimeoutDuration, "FFmpeg", settings.File);
					localErr = FFToolsUtils.FormatStderr(output.Stderr);
					if (output.ExitCode != 0)
						throw new FFInvalidExitCodeException($"FFmpeg exited with: {output.ExitCode}");

					bytes = output.Stdout;
					if (bytes.Length == 0)
						bytes = null;   // Makes subsequent checks easier
					else if (isRawOutput && bytes.Length != expectedBytes) {
						localErr += $"{Environment.NewLine}{(isGrayByte ? "graybytes" : "AI frame")} length != {expectedBytes} (got {bytes.Length})";
						bytes = null;
					}
				}
				catch (Exception e) {
					localErr += $"{Environment.NewLine}{e.Message}";
					bytes = null;
				}
				errOut += localErr;
				return bytes;
			}

			string errOut = string.Empty;
			ProcessStartInfo psiUsed = BuildPsi(gridAssembly: false);
			byte[]? bytes = RunGrab(psiUsed, ref errOut);
			// Tiled HEIF (Apple photos) on FFmpeg 8.1+: the picture FFmpeg selects is
			// assembled from tiles by an internal complex filtergraph, and the -vf above is
			// rejected against it, yielding no output. Retry once with the same chain as a
			// complex graph on the tile-grid stream group (#869). HEIF images only, so every
			// other format keeps the single-attempt behavior; single-stream HEICs succeed on
			// the first attempt and never get here.
			if (bytes == null && filterChain != null && FileUtils.IsHeifImageFile(settings.File)) {
				errOut += $"{Environment.NewLine}Retrying with HEIF tile-grid assembly ([0:g:0]):";
				psiUsed = BuildPsi(gridAssembly: true);
				bytes = RunGrab(psiUsed, ref errOut);
			}
			// When we still extracted the frame from a still image, drop FFmpeg's benign
			// demuxer chatter: its image2/png_pipe demuxer probes past the single frame and
			// misreads mid-stream PNG IDAT bytes as a second image, emitting bogus
			// "Invalid PNG signature"/"chunk too big" decode errors even though the frame
			// decoded fine (issues #805/#809/#815). Keep the full stderr on real failures.
			if (bytes != null && errOut.Length > 0 && FileUtils.IsImageFile(settings.File))
				errOut = FilterBenignImageDemuxerNoise(errOut);
			// Failures always log (including FFmpeg's stderr); success-with-warnings only
			// when extended logging is enabled, to avoid noise from benign decoder chatter.
			if (bytes == null || (extendedLogging && errOut.Length > 0)) {
				string message = $"{((bytes == null) ? "ERROR: Failed to retrieve" : "WARNING: Problems while retrieving")} {(isGrayByte ? "graybytes" : isRgbFrame ? "AI frame" : "thumbnail")} from: {settings.File}";
				if (extendedLogging) {
					var args = string.Join(" ", psiUsed.ArgumentList);
					message += $":{Environment.NewLine}{FFmpegPath} {args}";
				}
				// On an outright failure, classify FFmpeg's stderr into a plain-language hint so
				// users (and the maintainer triaging reports) can tell incompatible hardware from
				// a damaged file from a real bug without reproducing it.
				string? hint = bytes == null ? FfmpegErrorClassifier.Classify(errOut) : null;
				string hintSuffix = hint != null ? $"{Environment.NewLine}Hint: {hint}" : string.Empty;
				Logger.Instance.Warn($"{message}{errOut}{hintSuffix}");
			}
			return bytes;
		}

		/// <summary>
		/// CLI fallback fetching BOTH the 32x32 gray frame and the 224x224 RGB embedding
		/// frame from one FFmpeg invocation — one seek+decode instead of two full runs
		/// per sampled position. The filter graph splits the decoded frame into the exact
		/// chains the two single-output calls use, so the results are byte-identical.
		/// Gray arrives on stdout; RGB lands in a unique temp file, because two rawvideo
		/// outputs on one pipe have no deterministic framing (the write order of ffmpeg's
		/// muxers is not a contract across versions, and raw gray bytes cannot be told
		/// apart from RGB header bytes after the fact).
		/// Callers must ensure CustomFFArguments is empty: a user -vf belongs on the gray
		/// chain but embedding inputs must stay unfiltered on every path, and remaining
		/// custom args are ambiguous with two outputs — those scans keep the two-call path.
		/// </summary>
		internal static (byte[]? GrayBytes, byte[]? Rgb224) GetGrayAndRgb224Cli(string file, TimeSpan position, bool softwareDecodeOnly, bool extendedLogging) {
			const int N = 32;
			const int grayExpectedBytes = N * N;
			int rgbExpectedBytes = AI.OnnxEmbedder.InputSide * AI.OnnxEmbedder.InputSide * 3;
			string rgbTempPath = Path.Combine(Path.GetTempPath(), $"VDF.AiFrame.{Guid.NewGuid():N}.rgb");

			bool isImage = FileUtils.IsImageFile(file);
			// Tiled HEIF (Apple photos): [0:v] resolves to the first coded stream, which is a
			// single 512x512 tile — the full picture only exists as the tile-grid stream
			// group, read via [0:g:0] so FFmpeg assembles it (#869). Single-stream HEICs have
			// no groups (the specifier "matches no streams"), so they fall back to the plain
			// [0:v] attempt; every other format keeps the single [0:v] invocation.
			string[] inputLabels = isImage && FileUtils.IsHeifImageFile(file)
				? new[] { "0:g:0", "0:v" }
				: new[] { "0:v" };

			ProcessStartInfo BuildPsi(string inputLabel) {
				var psi = new ProcessStartInfo {
					FileName = FFmpegPath,
					CreateNoWindow = true,
					RedirectStandardInput = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!,
					WindowStyle = ProcessWindowStyle.Hidden
				};
				psi.ArgumentList.Add("-hide_banner");
				psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("error");
				psi.ArgumentList.Add("-nostdin");
				if (ShouldUseHwaccelArgument(softwareDecodeOnly)) {
					psi.ArgumentList.Add("-hwaccel");
					psi.ArgumentList.Add(HardwareAccelerationMode.ToString());
				}
				// No input -ss for still images — see the matching comment in GetThumbnail (#801).
				if (!isImage) {
					psi.ArgumentList.Add("-ss"); psi.ArgumentList.Add(position.ToString(null, CultureInfo.InvariantCulture));
				}
				psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(FFToolsUtils.LongPathFix(file));
				psi.ArgumentList.Add("-filter_complex");
				psi.ArgumentList.Add(
					$"[{inputLabel}]split=2[g][r];" +
					$"[g]scale={N}:{N}:flags=bicubic,format=gray[gout];" +
					$"[r]scale={AI.OnnxEmbedder.InputSide}:{AI.OnnxEmbedder.InputSide}:flags=bicubic,format=rgb24[rout]");
				psi.ArgumentList.Add("-map"); psi.ArgumentList.Add("[gout]");
				psi.ArgumentList.Add("-frames:v"); psi.ArgumentList.Add("1");
				psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("rawvideo");
				psi.ArgumentList.Add("-pix_fmt"); psi.ArgumentList.Add("gray");
				psi.ArgumentList.Add("pipe:1");
				psi.ArgumentList.Add("-map"); psi.ArgumentList.Add("[rout]");
				psi.ArgumentList.Add("-frames:v"); psi.ArgumentList.Add("1");
				psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("rawvideo");
				psi.ArgumentList.Add("-pix_fmt"); psi.ArgumentList.Add("rgb24");
				psi.ArgumentList.Add("-y");
				psi.ArgumentList.Add(rgbTempPath);
				return psi;
			}

			string errOut = string.Empty;
			byte[]? gray = null;
			byte[]? rgb = null;
			ProcessStartInfo psiUsed = null!;
			for (int attempt = 0; attempt < inputLabels.Length; attempt++) {
				if (attempt > 0)
					errOut += $"{Environment.NewLine}Retrying with input [{inputLabels[attempt]}]:";
				psiUsed = BuildPsi(inputLabels[attempt]);
				gray = null;
				rgb = null;
				try {
					// Bounded read + wait of both pipes (#865), see FFToolsUtils.RunCaptured.
					var output = FFToolsUtils.RunCaptured(psiUsed, TimeoutDuration, "FFmpeg", file);
					errOut += FFToolsUtils.FormatStderr(output.Stderr);
					if (output.ExitCode != 0)
						throw new FFInvalidExitCodeException($"FFmpeg exited with: {output.ExitCode}");

					gray = output.Stdout;
					if (gray.Length != grayExpectedBytes) {
						errOut += $"{Environment.NewLine}graybytes length != {grayExpectedBytes} (got {gray.Length})";
						gray = null;
					}
					if (File.Exists(rgbTempPath)) {
						rgb = File.ReadAllBytes(rgbTempPath);
						if (rgb.Length != rgbExpectedBytes) {
							errOut += $"{Environment.NewLine}AI frame length != {rgbExpectedBytes} (got {rgb.Length})";
							rgb = null;
						}
					}
				}
				catch (Exception e) {
					errOut += $"{Environment.NewLine}{e.Message}";
					gray = null;
					rgb = null;
				}
				finally {
					try { if (File.Exists(rgbTempPath)) File.Delete(rgbTempPath); } catch { }
				}
				if (gray != null)
					break;
			}
			// Same benign-demuxer-noise handling as GetThumbnail (#805/#809/#815).
			if (gray != null && errOut.Length > 0 && isImage)
				errOut = FilterBenignImageDemuxerNoise(errOut);
			if (gray == null || rgb == null || (extendedLogging && errOut.Length > 0)) {
				string what = gray == null ? "graybytes+AI frame" : "AI frame";
				string message = $"{(gray == null || rgb == null ? "ERROR: Failed to retrieve" : "WARNING: Problems while retrieving")} {what} from: {file}";
				if (extendedLogging) {
					var args = string.Join(" ", psiUsed.ArgumentList);
					message += $":{Environment.NewLine}{FFmpegPath} {args}";
				}
				string? hint = gray == null ? FfmpegErrorClassifier.Classify(errOut) : null;
				string hintSuffix = hint != null ? $"{Environment.NewLine}Hint: {hint}" : string.Empty;
				Logger.Instance.Warn($"{message}{errOut}{hintSuffix}");
			}
			return (gray, rgb);
		}

		/// <summary>What 'auto' has found out about the GPU and the CPU in this scan.</summary>
		internal static readonly HardwareAutoTuner AutoTuner = new();

		internal static bool GetGrayBytesFromVideo(FileEntry videoFile, List<float> positions, double maxSamplingDurationSeconds, bool extendedLogging, Action<int>? onSampleComplete = null, AI.IEmbeddingFrameSink? embeddingSink = null) {
			if (HardwareAccelerationMode != FFHardwareAccelerationMode.auto || _hardwareDisabledForSession)
				return SampleVideo(videoFile, positions, maxSamplingDurationSeconds, extendedLogging, softwareDecodeOnly: false, onSampleComplete, embeddingSink, out _);

			bool native = ShouldUseNativeBinding;
			// Looking for a GPU is not part of any video's time, so it comes first.
			bool hasGpu = !native || AutoHardwareDeviceType.Value != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
			int samples = positions.Count(p => {
				double position = videoFile.GetGrayBytesIndex(p, maxSamplingDurationSeconds);
				return !videoFile.grayBytes.ContainsKey(position) || embeddingSink?.WantsEmbedding(videoFile, position) == true;
			});
			if (!hasGpu || samples == 0 || HardwareAutoTuner.Kind.Of(videoFile.mediaInfo, native) is not { } kind)
				return SampleVideo(videoFile, positions, maxSamplingDurationSeconds, extendedLogging, softwareDecodeOnly: true, onSampleComplete, embeddingSink, out _);

			HardwareAutoTuner.Turn turn = AutoTuner.Next(kind);
			TimedSink? sink = embeddingSink == null ? null : new TimedSink(embeddingSink);
			double? seconds = null;
			double frames = 0;
			long start = Stopwatch.GetTimestamp();
			try {
				bool sampled = SampleVideo(videoFile, positions, maxSamplingDurationSeconds, extendedLogging, softwareDecodeOnly: !turn.OnGpu, onSampleComplete, sink, out int decodedFrames);
				if (sampled) {
					// A video the GPU rejects counts with the time of both attempts: that is what it costs.
					seconds = (Stopwatch.GetElapsedTime(start) - (sink?.Waited ?? TimeSpan.Zero)).TotalSeconds / samples;
					frames = (double)decodedFrames / samples;
				}
				return sampled;
			}
			finally {
				AutoTuner.Finished(turn, seconds, frames);
			}
		}

		/// <summary>
		/// Measures how long a video waits for the AI to take its frames. That says how busy the AI
		/// is, not how fast the video was decoded.
		/// </summary>
		sealed class TimedSink(AI.IEmbeddingFrameSink sink) : AI.IEmbeddingFrameSink {
			public TimeSpan Waited { get; private set; }

			public bool WantsEmbedding(FileEntry entry, double positionKey) => sink.WantsEmbedding(entry, positionKey);

			public void SubmitFrame(FileEntry entry, double positionKey, byte[] rgb224) {
				long start = Stopwatch.GetTimestamp();
				sink.SubmitFrame(entry, positionKey, rgb224);
				Waited += Stopwatch.GetElapsedTime(start);
			}
		}

		// For rescans: with every picture cached nothing is sampled, so the thumbnails are timed.
		internal static readonly HardwareAutoTuner ThumbnailTuner = new();

		/// <summary>
		/// The thumbnails of one video. 'auto' makes them where sampling that kind of video was
		/// faster, or, when this scan did not sample any, where the last thumbnails were.
		/// </summary>
		internal sealed class ThumbnailTurn : IDisposable {
			readonly HardwareAutoTuner.Turn? turn;
			readonly long start = Stopwatch.GetTimestamp();
			int pictures;
			public bool OnCpu { get; }

			public ThumbnailTurn(MediaInfo? info) {
				if (HardwareAccelerationMode != FFHardwareAccelerationMode.auto || HardwareAutoTuner.Kind.Of(info, ShouldUseNativeBinding) is not { } kind)
					return;
				if (AutoTuner.GpuIsFaster(kind) is { } gpuIsFaster) {
					OnCpu = !gpuIsFaster;
					return;
				}
				turn = ThumbnailTuner.Next(kind);
				OnCpu = !turn.Value.OnGpu;
			}

			public byte[]? Extract(string filePath, TimeSpan position, int maxWidth, bool extendedLogging) {
				byte[]? jpeg = ExtractThumbnailJpeg(filePath, position, maxWidth, extendedLogging, softwareDecodeOnly: OnCpu);
				if (jpeg is { Length: > 0 })
					pictures++;
				return jpeg;
			}

			public void Dispose() {
				if (turn != null)
					ThumbnailTuner.Finished(turn.Value, pictures > 0 ? Stopwatch.GetElapsedTime(start).TotalSeconds / pictures : null, 0);
			}
		}

		static bool SampleVideo(FileEntry videoFile, List<float> positions, double maxSamplingDurationSeconds, bool extendedLogging, bool softwareDecodeOnly, Action<int>? onSampleComplete, AI.IEmbeddingFrameSink? embeddingSink, out int decodedFrames) {
			decodedFrames = 0;
			// Count missing up front so the TooDark check below compares against samples
			// we actually extracted this run, not the total positions (which may already
			// be partially cached from a prior scan).
			int missingPositions = CountMissingGrayBytePositions(videoFile, positions, maxSamplingDurationSeconds);
			// A retry ("Always retry failed sampling") that decodes every missing frame proves the
			// file samples fine now; left set, ThumbnailError kept it out of every comparison and
			// retried it on every scan. Nothing decoded proves nothing: the crash quarantine marks
			// fully sampled files that took the process down later (#863), and those stay marked.
			bool decodesFrames = missingPositions > 0;
			bool isRetry = IsRetry(videoFile, missingPositions);
			bool missingEmbeddings = false;
			if (embeddingSink != null) {
				for (int i = 0; i < positions.Count && !missingEmbeddings; i++)
					missingEmbeddings = embeddingSink.WantsEmbedding(videoFile, videoFile.GetGrayBytesIndex(positions[i], maxSamplingDurationSeconds));
			}
			if (missingPositions == 0 && !missingEmbeddings) {
				for (int i = 0; i < positions.Count; i++)
					onSampleComplete?.Invoke(i + 1);
				return true;
			}

			int tooDarkCounter = 0;
			// Native's software-decode failure, counted once the process fallback shows the file decodes.
			Exception? nativeFailure = null;
			FfmpegErrorCategory nativeFailureCategory = FfmpegErrorCategory.Unknown;
			// The process would use the same hardware decoder and get no picture out of it either.
			bool processInSoftware = softwareDecodeOnly;
			bool ProcessFailed() {
				if (nativeFailure != null && nativeFailureCategory == FfmpegErrorCategory.CorruptOrTruncated)
					Interlocked.Increment(ref _confirmedCorruptFiles);
				videoFile.Flags.Set(EntryFlags.ThumbnailError);
				return false;
			}

			// Native batch path: open file + decoder + sws context once, walk all positions.
			// The for-loop fallback below recreates them per position, so on a 4-position scan
			// this avoids ~3x of the per-file FFmpeg setup cost.
			if (ShouldUseNativeBinding) {
				AVHWDeviceType deviceType = softwareDecodeOnly ? AVHWDeviceType.AV_HWDEVICE_TYPE_NONE : GetConfiguredHardwareDeviceType();
				bool hardware = deviceType != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
				// A software retry walks the positions again; only report progress past the
				// furthest point reached so the file's progress never goes backwards.
				int furthestReported = 0;
				Action<int>? reportProgress = onSampleComplete == null ? null : done => {
					if (done > furthestReported) {
						furthestReported = done;
						onSampleComplete(done);
					}
				};
				bool decoded = TryGetGrayBytesFromVideoNativeBatch(videoFile, positions, maxSamplingDurationSeconds, ref tooDarkCounter, reportProgress,
					deviceType, recordFailure: !hardware, out nativeFailureCategory, out Exception? hardwareFailure, ref decodedFrames, embeddingSink);
				if (!hardware)
					nativeFailure = hardwareFailure;
				if (!decoded && hardware) {
					// Hardware decoders reject individual files (a profile, resolution or stream
					// quirk) that decode fine in software, and the process fallback would use the
					// same hardware decoder and fail the same way. Whatever the failure's category:
					// with hardware decoding on, the diagnostics cannot tell such a file from a
					// damaged one.
					deviceType = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
					decoded = TryGetGrayBytesFromVideoNativeBatch(videoFile, positions, maxSamplingDurationSeconds, ref tooDarkCounter, reportProgress,
						deviceType, recordFailure: true, out nativeFailureCategory, out nativeFailure, ref decodedFrames, embeddingSink);
					if (decoded) {
						RecordHardwareRescue();
						LogSoftwareFallback(videoFile.Path, hardwareFailure!);
					}
				}
				if (decoded) {
					if (missingPositions > 0 && tooDarkCounter == missingPositions) {
						videoFile.Flags.Set(EntryFlags.TooDark);
						Logger.Instance.Warn($"Graybytes too dark of: {videoFile.Path}");
						return false;
					}
					if (decodesFrames)
						videoFile.Flags.Set(EntryFlags.ThumbnailError, false);
					return true;
				}
				processInSoftware |= hardware;
				if (ShouldSkipProcessRetryForCorruptFile(nativeFailureCategory, deviceType) && TrustsNativeCorruptVerdict(isRetry)) {
					// The gray frames may all be present (cached, or extracted before the
					// failure) with only AI embedding frames missing — then the file stays
					// fully comparable and the AI pass simply abstains for it.
					if (CountMissingGrayBytePositions(videoFile, positions, maxSamplingDurationSeconds) == 0)
						return true;
					videoFile.Flags.Set(EntryFlags.ThumbnailError);
					Logger.Instance.Warn(
						$"Skipping process-mode retry for '{videoFile.Path}': the decode failure above indicates a truncated or corrupt file, " +
						"and the FFmpeg process would fail the same way, only slower. The file is excluded from this scan " +
						"(and future scans, unless 'Always retry failed sampling' is enabled).");
					return false;
				}
			}

			// Re-count: the batch path may have populated some positions before throwing.
			missingPositions = CountMissingGrayBytePositions(videoFile, positions, maxSamplingDurationSeconds);

			tooDarkCounter = 0;
			for (int i = 0; i < positions.Count; i++) {
				double position = videoFile.GetGrayBytesIndex(positions[i], maxSamplingDurationSeconds);
				bool needGray = !videoFile.grayBytes.ContainsKey(position);
				bool needRgb = embeddingSink?.WantsEmbedding(videoFile, position) == true;

				// Both frames wanted: one seek+decode via the split filter instead of two
				// full FFmpeg runs. Not with CustomFFArguments — see GetGrayAndRgb224Cli.
				if (needGray && needRgb && string.IsNullOrWhiteSpace(CustomFFArguments)) {
					(byte[]? data, byte[]? rgb) = GetGrayAndRgb224Cli(videoFile.Path, TimeSpan.FromSeconds(position), softwareDecodeOnly: processInSoftware, extendedLogging);
					if (data == null)
						return ProcessFailed();
					if (!GrayBytesUtils.VerifyGrayScaleValues(data))
						tooDarkCounter++;
					videoFile.grayBytes.Add(position, data);
					videoFile.PHashes.Add(position, pHash.PerceptualHash.ComputePHashFromGray32x32(data));
					// RGB failure is not fatal — the entry simply stays without this
					// embedding and the AI pass abstains for it.
					if (rgb != null)
						embeddingSink!.SubmitFrame(videoFile, position, rgb);
					onSampleComplete?.Invoke(i + 1);
					continue;
				}

				if (needGray) {
					var data = GetThumbnail(new FfmpegSettings {
						File = videoFile.Path,
						Position = TimeSpan.FromSeconds(position),
						GrayScale = 1,
						SoftwareDecodeOnly = processInSoftware,
					}, extendedLogging);
					if (data == null)
						return ProcessFailed();
					if (!GrayBytesUtils.VerifyGrayScaleValues(data))
						tooDarkCounter++;
					videoFile.grayBytes.Add(position, data);
					videoFile.PHashes.Add(position, pHash.PerceptualHash.ComputePHashFromGray32x32(data));
				}

				// AI frame for the same position: its failure is not fatal — the entry
				// simply stays without this embedding and the AI pass abstains for it.
				if (needRgb) {
					byte[]? rgb = GetThumbnail(new FfmpegSettings {
						File = videoFile.Path,
						Position = TimeSpan.FromSeconds(position),
						Rgb224 = true,
						SoftwareDecodeOnly = processInSoftware,
					}, extendedLogging);
					if (rgb != null)
						embeddingSink!.SubmitFrame(videoFile, position, rgb);
				}
				onSampleComplete?.Invoke(i + 1);
			}
			// Every missing frame decoded after native failed on the file: native may be at fault.
			// Frames GetThumbnail decoded natively mark native as working, so they do not count.
			if (nativeFailure != null && missingPositions > 0)
				RecordNativeFailure(videoFile.Path, nativeFailure, nativeFailureCategory, isRetry);
			if (missingPositions > 0 && tooDarkCounter == missingPositions) {
				videoFile.Flags.Set(EntryFlags.TooDark);
				Logger.Instance.Warn($"Graybytes too dark of: {videoFile.Path}");
				return false;
			}
			if (decodesFrames)
				videoFile.Flags.Set(EntryFlags.ThumbnailError, false);
			return true;
		}

		// Markers for FFmpeg PNG demuxer false-positives that occur after a still frame
		// has already been decoded successfully (issues #805/#809/#815).
		static readonly string[] BenignImageDemuxerMarkers = {
			"Invalid PNG signature",
			"chunk too big",
		};

		/// <summary>
		/// Strips known-benign FFmpeg demuxer lines (and the png decoder's follow-up
		/// "Decoding error" line) from captured stderr. Only used for still images whose
		/// frame was nonetheless extracted, so a non-fatal decode line cannot hide a real
		/// failure. Returns the surviving lines with the original leading newline layout.
		/// </summary>
		static string FilterBenignImageDemuxerNoise(string errOut) {
			var lines = errOut.Split(Environment.NewLine);
			var kept = new List<string>(lines.Length);
			foreach (var line in lines) {
				if (line.Length == 0)
					continue;
				bool benign = false;
				foreach (var marker in BenignImageDemuxerMarkers)
					if (line.Contains(marker, StringComparison.OrdinalIgnoreCase)) {
						benign = true;
						break;
					}
				// The png decoder emits a paired "Decoding error: Invalid data ..." line
				// alongside the bogus signature; drop it too when it names the png decoder.
				if (!benign && line.Contains("/png @", StringComparison.Ordinal) &&
					line.Contains("Decoding error", StringComparison.Ordinal))
					benign = true;
				if (!benign)
					kept.Add(line);
			}
			return kept.Count == 0 ? string.Empty : Environment.NewLine + string.Join(Environment.NewLine, kept);
		}

		static List<string> TokenizeArgs(string args) {
			var tokens = new List<string>();
			var current = new System.Text.StringBuilder();
			bool inQuotes = false;
			foreach (char c in args) {
				if (c == '"') {
					inQuotes = !inQuotes;
				}
				else if (c == ' ' && !inQuotes) {
					if (current.Length > 0) {
						tokens.Add(current.ToString());
						current.Clear();
					}
				}
				else {
					current.Append(c);
				}
			}
			if (current.Length > 0)
				tokens.Add(current.ToString());
			return tokens;
		}

		/// <summary>
		/// Dense AI sampling for the visual partial-duplicate pass: decodes ONLY keyframes
		/// (<c>-skip_frame nokey</c>) and emits one 224x224 RGB24 frame per
		/// <paramref name="intervalSeconds"/> across the whole file in a single FFmpeg pass.
		/// Deliberately always the CLI, even when the native binding is enabled: a
		/// sequential keyframe sweep maps naturally onto one process run, and this pass is
		/// throughput-bound, not seek-bound — the same trade-off ChromaprintEngine makes
		/// for audio (which also means partial detection already requires the ffmpeg
		/// executable). Frames STREAM to <paramref name="onFrame"/> as they arrive - the
		/// old whole-file buffering held up to 60 MB per file (twice) and was the largest
		/// memory hotspot in the app (#878). Each callback receives an exact-size
		/// <see cref="AI.FramePool"/> buffer whose ownership transfers to the callback;
		/// frame k represents ≈ k·interval seconds. Returns the number of frames
		/// delivered, or -1 on failure (already logged) - the caller must then discard
		/// whatever the callbacks produced, matching the old all-or-nothing contract.
		/// </summary>
		internal static int StreamDenseAiFrames(string filePath, double intervalSeconds, int maxFrames, bool extendedLogging, Action<byte[]> onFrame, CancellationToken cancelToken = default, double? startSeconds = null) {
			const int frameBytes = AI.OnnxEmbedder.InputSide * AI.OnnxEmbedder.InputSide * 3;
			var psi = new ProcessStartInfo {
				FileName = FFmpegPath,
				CreateNoWindow = true,
				RedirectStandardInput = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!,
				WindowStyle = ProcessWindowStyle.Hidden
			};
			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("error");
			psi.ArgumentList.Add("-nostdin");
			if (startSeconds is { } start) {
				psi.ArgumentList.Add("-ss"); psi.ArgumentList.Add(FormattableString.Invariant($"{start:0.###}"));
			}
			else {
				psi.ArgumentList.Add("-skip_frame"); psi.ArgumentList.Add("nokey");
			}
			psi.ArgumentList.Add("-an"); psi.ArgumentList.Add("-sn"); psi.ArgumentList.Add("-dn");
			psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(FFToolsUtils.LongPathFix(filePath));
			psi.ArgumentList.Add("-vf");
			// round=up: with the keyframe-only stream, fps' default nearest-rounding emits
			// ZERO frames for videos whose only keyframe sits at t=0 (short clips) — the
			// single frame lands between output ticks and is dropped at EOF.
			// After a seek the first frame rarely sits exactly at 0, and rounding it up to the next
			// tick would drop tick 0 and move every frame by one interval: start_time keeps it.
			string timeline = startSeconds != null ? ":start_time=0" : string.Empty;
			psi.ArgumentList.Add(FormattableString.Invariant(
				$"fps=1/{intervalSeconds:0.###}:round=up{timeline},scale={AI.OnnxEmbedder.InputSide}:{AI.OnnxEmbedder.InputSide}:flags=bicubic,format=rgb24"));
			psi.ArgumentList.Add("-frames:v"); psi.ArgumentList.Add(maxFrames.ToString(CultureInfo.InvariantCulture));
			psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("rawvideo");
			psi.ArgumentList.Add("-pix_fmt"); psi.ArgumentList.Add("rgb24");
			psi.ArgumentList.Add("pipe:1");
			FFToolsUtils.DieWithVdf(psi);

			using var process = new Process { StartInfo = psi };
			string errOut = string.Empty;
			Task<int>? pendingRead = null;
			int frameCount = 0;
			try {
				process.Start();
				FFToolsUtils.LowerChildPriority(process);
				process.ErrorDataReceived += (_, e) => {
					// FFmpeg waits while its errors are taken in: a damaged video can report so many
					// that keeping all of the text stalls it and fills the memory with copies.
					if (e.Data?.Length > 0 && errOut.Length < ChromaprintEngine.MaxErrOutputChars)
						errOut += Environment.NewLine + e.Data;
				};
				process.BeginErrorReadLine();
				Stream stdout = process.StandardOutput.BaseStream;
				// Per-read inactivity budget. Reads are async so this bounded wait stays
				// authoritative: a synchronous read only returns once ffmpeg writes, which
				// never happens when the process stalls mid-decode (dead network share,
				// wedged demuxer) — timeout and Stop were unreachable in exactly those
				// cases (#865). A keyframe sweep of a multi-hour file takes minutes in
				// TOTAL, but a healthy ffmpeg keeps bytes flowing; only a wedged one is
				// silent this long. The clock deliberately does not run while the caller
				// is busy inside onFrame (embedding) and nobody is reading.
				int readTimeoutMs = (int)TimeSpan.FromMinutes(15).TotalMilliseconds;
				while (frameCount < maxFrames) {
					byte[] frame = AI.FramePool.Shared.Rent();
					int filled = 0;
					try {
						while (filled < frameBytes) {
							pendingRead = stdout.ReadAsync(frame, filled, frameBytes - filled, cancelToken);
							if (!pendingRead.Wait(readTimeoutMs, cancelToken))
								throw new TimeoutException($"FFmpeg timed out on file: {filePath}");
							int bytesRead = pendingRead.Result;
							pendingRead = null;
							if (bytesRead == 0)
								break; // EOF — a partial trailing frame is discarded
							filled += bytesRead;
						}
					}
					catch {
						AI.FramePool.Shared.Return(frame);
						throw;
					}
					if (filled < frameBytes) {
						AI.FramePool.Shared.Return(frame);
						break;
					}
					frameCount++;
					onFrame(frame); // ownership transfers to the callback
				}
				// Also the exit after maxFrames, where ffmpeg may still be decoding: killed if it
				// does not finish on its own, not left running.
				if (process.SafeHandle.WaitForExitOrKillOnTimeout(TimeSpan.FromSeconds(30)).Canceled)
					throw new TimeoutException($"FFmpeg did not exit after closing its output: {filePath}");
				process.WaitForExit(); // flush async stderr handlers

				if (process.ExitCode != 0)
					throw new FFInvalidExitCodeException($"FFmpeg exited with: {process.ExitCode}");
				if (frameCount == 0)
					throw new Exception("FFmpeg produced no frames");
				if (extendedLogging && errOut.Length > 0)
					Logger.Instance.Warn($"WARNING: Problems while dense-sampling AI frames from: {filePath}{errOut}");
				return frameCount;
			}
			catch (OperationCanceledException) {
				FFToolsUtils.KillAndDrain(process, pendingRead);
				throw;
			}
			catch (Exception e) {
				FFToolsUtils.KillAndDrain(process, pendingRead);
				string? hint = FfmpegErrorClassifier.Classify(errOut);
				Logger.Instance.Warn($"ERROR: Failed dense-sampling AI frames from: {filePath}{errOut}{Environment.NewLine}{e.Message}" +
					(hint != null ? $"{Environment.NewLine}Hint: {hint}" : string.Empty));
				return -1;
			}
		}

		/// <summary>
		/// Extracts a single JPEG thumbnail from a video or image file at the given
		/// position (ignored for images). FFmpeg does the scaling and encoding directly.
		/// Returns null if extraction fails.
		/// </summary>
		public static byte[]? ExtractThumbnailJpeg(string filePath, TimeSpan position, int maxWidth = 0, bool extendedLogging = false, int jpegQuality = 0, bool softwareDecodeOnly = false) {
			return GetThumbnail(new FfmpegSettings {
				File = filePath,
				Position = position,
				GrayScale = 0,
				Fullsize = (byte)(maxWidth == 0 ? 1 : 0),
				MaxWidth = maxWidth,
				JpegQuality = jpegQuality,
				SoftwareDecodeOnly = softwareDecodeOnly,
			}, extendedLogging);
		}

		/// <summary>
		/// Widens a coded frame size to its display size using the stream's sample
		/// (pixel) aspect ratio. Unknown (0), degenerate or implausible SARs leave the
		/// size unchanged — bad container metadata must not distort the thumbnail.
		/// </summary>
		internal static Size ApplySampleAspectRatio(Size codedSize, int sarNum, int sarDen) {
			if (sarNum <= 0 || sarDen <= 0 || sarNum == sarDen)
				return codedSize;
			long displayWidth = (long)Math.Round(codedSize.Width * (double)sarNum / sarDen);
			if (displayWidth <= 0 || displayWidth > 65536)
				return codedSize;
			return new Size((int)displayWidth, codedSize.Height);
		}

		/// <summary>
		/// The CLI <c>-vf</c> fragment that widens anamorphic video to its display width
		/// (<c>setsar=1</c>), or null for images (square pixels; the image2 demuxer pipeline
		/// is fragile — #806). Mirrors <see cref="ApplySampleAspectRatio"/>: an unknown SAR
		/// (0) is treated as square, and an implausible SAR that would push the display width
		/// past 65536 falls back to the coded width — bad container metadata must not ask
		/// ffmpeg for a multi-hundred-megapixel frame (which just OOMs / fails the thumbnail).
		/// </summary>
		internal static string? BuildSarNormalizationFilter(string file) {
			if (FileUtils.IsImageFile(file))
				return null;
			// SAR multiplier, unknown (0) treated as 1. Commas inside the expression are
			// escaped so the filtergraph parser doesn't read them as filter separators.
			const string sarMul = "if(eq(sar\\,0)\\,1\\,sar)";
			return $"scale=if(gt(iw*{sarMul}\\,65536)\\,iw\\,trunc(iw*{sarMul})):ih,setsar=1";
		}

		/// <summary>Downscale-only fit into a maxDim x maxDim bounding box, preserving aspect ratio.</summary>
		static Size ScaleToMaxWidth(Size source, int maxDim) {
			if (source.Width <= maxDim && source.Height <= maxDim)
				return source;
			double factor = Math.Max(source.Width / (double)maxDim, source.Height / (double)maxDim);
			return new Size(
				Math.Max(1, (int)Math.Round(source.Width / factor)),
				Math.Max(1, (int)Math.Round(source.Height / factor)));
		}

		/// <summary>
		/// Native fast path for hashing a still image: decodes the (single) frame once and
		/// returns both the 32x32 gray bytes and the source dimensions, avoiding a separate
		/// ffprobe call. Returns false when the native binding is unavailable or decoding
		/// fails — callers fall back to the CLI path.
		/// </summary>
		internal static unsafe bool TryGetImageInfoAndGrayBytes(string path, out byte[]? grayBytes, out int width, out int height, bool extendedLogging) {
			const int N = 32;
			grayBytes = null;
			width = 0;
			height = 0;
			if (!ShouldUseNativeBinding)
				return false;
			try {
				// Stills never benefit from HW decoders (and some HW paths reject them).
				using var vsd = new VideoStreamDecoder(path);
				// Tiled HEIF (Apple photos): the real picture only exists as an assembled
				// tile grid, which the native binding cannot produce — decoding the "best"
				// stream would silently hash a single tile or an aux depth/gain map (#869).
				if (vsd.HasStreamGroups && FileUtils.IsHeifImageFile(path))
					throw new Exception($"Tiled HEIF needs FFmpeg's grid assembly; using the process fallback for '{path}'");
				if (!vsd.TryDecodeFrame(out var srcFrame, TimeSpan.Zero))
					throw new Exception($"TryDecodeFrame failed for image '{path}'");

				Size sourceSize = new(
					srcFrame.width > 0 ? srcFrame.width : vsd.FrameSize.Width,
					srcFrame.height > 0 ? srcFrame.height : vsd.FrameSize.Height);
				AVPixelFormat srcPixFmt = ResolveSourcePixelFormat(srcFrame.format, vsd.PixelFormat);
				if (srcPixFmt < 0 || srcPixFmt >= AVPixelFormat.AV_PIX_FMT_NB)
					throw new Exception($"Invalid source pixel format {srcPixFmt}");
				if (sourceSize.Width <= 0 || sourceSize.Height <= 0)
					throw new Exception($"Invalid source dimensions {sourceSize.Width}x{sourceSize.Height}");

				using var converter = new VideoFrameConverter(
					sourceSize, srcPixFmt,
					new Size(N, N), AVPixelFormat.AV_PIX_FMT_GRAY8,
					VideoFrameConverter.ScaleQuality.Bicubic, bitExact: false);
				AVFrame convertedFrame = converter.Convert(srcFrame);
				// A phone photo stored sideways with an orientation tag hashes upright, as on
				// the command line (#910). The dimensions stay the stored ones, as ffprobe reports.
				grayBytes = vsd.GetOrientation(srcFrame).Apply(ExtractGray32FromFrame(convertedFrame), N, N, 1);
				width = sourceSize.Width;
				height = sourceSize.Height;
				return true;
			}
			catch (Exception e) {
				if (extendedLogging)
					Logger.Instance.Warn($"Native image decode failed on '{path}', falling back to process mode. Exception: {e}");
				return false;
			}
		}

		/// <summary>
		/// Encodes raw BGRA pixels into a JPEG, optionally downscaling to
		/// <paramref name="maxWidth"/>. Used by the GUI to encode composed thumbnail
		/// strips for the on-disk cache. Native binding preferred; falls back to an
		/// FFmpeg process fed via stdin.
		/// </summary>
		public static unsafe byte[]? EncodeJpegFromBgra(byte[] bgra, int width, int height, int maxWidth = 0, int quality = 0) {
			if (bgra == null || width <= 0 || height <= 0 || bgra.Length < (long)width * height * 4)
				return null;
			if (quality <= 0) quality = DefaultJpegQuality;
			Size destSize = maxWidth > 0 ? ScaleToMaxWidth(new Size(width, height), maxWidth) : new Size(width, height);

			if (ShouldUseNativeBinding) {
				try {
					AVFrame* srcFrame = ffmpeg.av_frame_alloc();
					if (srcFrame == null) throw new FFInvalidExitCodeException("Failed to allocate AVFrame.");
					try {
						srcFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
						srcFrame->width = width;
						srcFrame->height = height;
						ffmpeg.av_frame_get_buffer(srcFrame, 0).ThrowExceptionIfError();
						int srcStride = srcFrame->linesize[0];
						int rowBytes = width * 4;
						fixed (byte* src = bgra) {
							for (int y = 0; y < height; y++)
								Buffer.MemoryCopy(src + (long)y * rowBytes, srcFrame->data[0] + (long)y * srcStride, rowBytes, rowBytes);
						}
						using var converter = new VideoFrameConverter(
							new Size(width, height), AVPixelFormat.AV_PIX_FMT_BGRA,
							destSize, AVPixelFormat.AV_PIX_FMT_YUVJ420P,
							VideoFrameConverter.ScaleQuality.Bicubic, bitExact: false);
						AVFrame converted = converter.Convert(*srcFrame);
						return JpegFrameEncoder.Encode(converted, quality);
					}
					finally {
						ffmpeg.av_frame_free(&srcFrame);
					}
				}
				catch (Exception e) {
					Logger.Instance.Warn($"Native BGRA->JPEG encode failed, falling back to process mode. Exception: {e}");
				}
			}

			// CLI fallback: raw BGRA via stdin -> mjpeg via stdout.
			var psi = new ProcessStartInfo {
				FileName = FFmpegPath,
				CreateNoWindow = true,
				WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!,
				WindowStyle = ProcessWindowStyle.Hidden
			};
			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("quiet");
			psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("rawvideo");
			psi.ArgumentList.Add("-pix_fmt"); psi.ArgumentList.Add("bgra");
			psi.ArgumentList.Add("-video_size"); psi.ArgumentList.Add($"{width}x{height}");
			psi.ArgumentList.Add("-i"); psi.ArgumentList.Add("pipe:0");
			if (destSize.Width != width)
				{ psi.ArgumentList.Add("-vf"); psi.ArgumentList.Add($"scale={destSize.Width}:-1"); }
			psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("mjpeg");
			psi.ArgumentList.Add("-q:v"); psi.ArgumentList.Add(Math.Clamp(2 + (100 - quality) / 10, 2, 31).ToString(CultureInfo.InvariantCulture));
			psi.ArgumentList.Add("-frames:v"); psi.ArgumentList.Add("1");
			psi.ArgumentList.Add("pipe:1");

			// A composed strip is tens of MB at full frame size, many times a pipe's buffer, and
			// writing it into stdin before any wait began blocked forever on a child that stopped
			// reading. The pixels go through a pipe the child gets as its stdin handle (.NET 11),
			// written on the side while RunCaptured holds the deadline.
			SafeFileHandle.CreateAnonymousPipe(out SafeFileHandle stdinRead, out SafeFileHandle stdinWrite);
			psi.StandardInputHandle = stdinRead;
			int length = width * height * 4;
			Task writer = Task.Run(() => {
				using var input = new FileStream(stdinWrite, FileAccess.Write, bufferSize: 0);
				input.Write(bgra, 0, length);
			});
			try {
				var output = FFToolsUtils.RunCaptured(psi, TimeoutDuration, "FFmpeg", "a JPEG from raw pixels");
				if (output.ExitCode != 0)
					throw new FFInvalidExitCodeException($"FFmpeg exited with: {output.ExitCode}");
				return output.Stdout.Length > 0 ? output.Stdout : null;
			}
			catch (Exception e) {
				Logger.Instance.Warn($"BGRA->JPEG encode via FFmpeg process failed: {e.Message}");
				return null;
			}
			finally {
				// The child is gone (done, or killed at the timeout). With VDF's read end closed
				// too, a write still in flight fails with a broken pipe instead of waiting for a
				// reader that never comes; its fault is observed, not left to the finalizer.
				stdinRead.Dispose();
				try { writer.Wait(2000); } catch { }
				if (!writer.IsCompleted)
					FFToolsUtils.ObserveAbandonedRead(writer);
			}
		}
	}

	internal struct FfmpegSettings {
		public byte GrayScale;
		public byte Fullsize;
		public string File;
		public TimeSpan Position;
		/// <summary>Target max width for non-fullsize thumbnails; 0 = default (100). Downscale only.</summary>
		public int MaxWidth;
		/// <summary>JPEG quality 1-100; 0 = default (90).</summary>
		public int JpegQuality;
		/// <summary>Skip hardware acceleration (used for still images).</summary>
		public bool SoftwareDecodeOnly;
		/// <summary>
		/// Produce a raw 224×224 RGB24 frame (the AI embedding input) instead of gray
		/// bytes or a JPEG thumbnail. Like gray bytes it is force-scaled to a fixed
		/// square, so aspect ratio is erased identically on both sides of a comparison.
		/// </summary>
		public bool Rgb224;
		/// <summary>
		/// Start reading this much before <see cref="Position"/> and drop what comes earlier, see
		/// <see cref="FFToolsUtils.SeekLeadIn"/>. Only the FFmpeg process needs it.
		/// </summary>
		public TimeSpan LeadIn;
	}
}
