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

namespace VDF.Core.FFTools.FFmpegNative {
	unsafe class VideoStreamDecoder : IDisposable {
		AVCodecContext* _pCodecContext;
		AVFormatContext* _pFormatContext;
		AVFrame* _pFrame;
		AVPacket* _pPacket;
		AVFrame* _pReceivedFrame;
		readonly int _streamIndex;
		readonly bool _isImage;
		readonly AVIOInterruptCB_callback _interruptCbDelegate;
		readonly long _timeoutTicks;
		readonly long _positionTimeoutTicks;
		long _deadlineTicks;
		long _positionDeadlineTicks;
		// Open software decoders of videos, which share the cores between them.
		static int s_openSoftwareDecoders;
		bool _sharesCores;
		// Hardware decoding was asked for, but the decoder handed out a frame it decoded itself.
		bool _hardwareUnused;

		public VideoStreamDecoder(string url, AVHWDeviceType HWDeviceType = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE, int timeoutMs = 15_000, int positionTimeoutMs = 60_000) {
			_pFormatContext = ffmpeg.avformat_alloc_context();
			if (_pFormatContext == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVFormatContext.");

			// Set up an interrupt callback so FFmpeg aborts blocking I/O when the
			// timeout expires.  This lets Dispose() run normally and release the
			// file handle — unlike killing a thread, which would leak it.
			// The deadline is re-armed at the start of every TryDecodeFrame: the same
			// decoder serves all sampled positions of a file (batch extraction), and a
			// single construction-time deadline made the TOTAL decode time of the batch
			// count against one 15 s budget — long/slow files tripped the interrupt
			// halfway through and every remaining position failed to CLI fallback.
			// timeoutMs is the longest wait for the next packet; positionTimeoutMs caps one
			// position as a whole, however steadily its packets arrive.
			_timeoutTicks = (long)(timeoutMs / 1000.0 * Stopwatch.Frequency);
			_positionTimeoutTicks = (long)(positionTimeoutMs / 1000.0 * Stopwatch.Frequency);
			_deadlineTicks = Stopwatch.GetTimestamp() + _timeoutTicks;
			_interruptCbDelegate = _ => Stopwatch.GetTimestamp() > _deadlineTicks ? 1 : 0;
			_pFormatContext->interrupt_callback = new AVIOInterruptCB { callback = _interruptCbDelegate };

			_pReceivedFrame = ffmpeg.av_frame_alloc();
			if (_pReceivedFrame == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVFrame for received frame.");
			// avformat_open_input frees the context and nulls the local on failure.
			// Sync the field with the local before checking the result so the finalizer
			// does not later see a dangling pointer if the open fails.
			var pFormatContext = _pFormatContext;
			int openRet = ffmpeg.avformat_open_input(&pFormatContext, url, null, null);
			_pFormatContext = pFormatContext;
			openRet.ThrowExceptionIfError();
			ffmpeg.avformat_find_stream_info(_pFormatContext, null).ThrowExceptionIfError();
			AVCodec* codec = null;

			_streamIndex = ffmpeg.av_find_best_stream(_pFormatContext,
				AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0).ThrowExceptionIfError();
			// Skip audio/subtitle/data packets at the demuxer level so slow/network storage
			// doesn't waste I/O reading streams we never decode (mirrors AudioStreamDecoder).
			for (int i = 0; i < (int)_pFormatContext->nb_streams; i++) {
				if (i != _streamIndex)
					_pFormatContext->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
			}
			_isImage = Utils.FileUtils.IsImageFile(url);
			OpenCodec(codec, HWDeviceType);

			CodecName = ffmpeg.avcodec_get_name(codec->id);
			AVCodecParameters* codecpar = _pFormatContext->streams[_streamIndex]->codecpar;
			AVPacketSideData* matrixSideData = ffmpeg.av_packet_side_data_get(codecpar->coded_side_data, codecpar->nb_coded_side_data,
				AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX);
			if (matrixSideData != null && matrixSideData->size >= 9 * sizeof(int))
				StreamOrientation = FrameOrientation.FromDisplayMatrix(new ReadOnlySpan<int>(matrixSideData->data, 9));
			// Container-level pixel aspect ratio for anamorphic content; 0/1 when unknown.
			StreamSampleAspectRatio = _pFormatContext->streams[_streamIndex]->sample_aspect_ratio;
			FrameSize = new Size(_pCodecContext->width, _pCodecContext->height);
			if (FrameSize.Width <= 0 || FrameSize.Height <= 0)
				throw new FFInvalidExitCodeException($"Invalid frame dimensions {FrameSize.Width}x{FrameSize.Height}.");
			// For HW decode we intentionally defer the source pixel format until the
			// first frame has been downloaded with av_hwframe_transfer_data — only then
			// do we know the real sw_format (e.g. P010LE for 10-bit HEVC vs NV12 for
			// 8-bit). Guessing before decode breaks 10-bit content.
			PixelFormat = HWDeviceType == AVHWDeviceType.AV_HWDEVICE_TYPE_NONE
				? _pCodecContext->pix_fmt
				: AVPixelFormat.AV_PIX_FMT_NONE;
			IsHardwareDecode = HWDeviceType != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;

			_pPacket = ffmpeg.av_packet_alloc();
			if (_pPacket == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVPacket.");
			_pFrame = ffmpeg.av_frame_alloc();
			if (_pFrame == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVFrame.");
		}

		void OpenCodec(AVCodec* codec, AVHWDeviceType deviceType) {
			_pCodecContext = ffmpeg.avcodec_alloc_context3(codec);
			if (_pCodecContext == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVCodecContext.");
			if (deviceType != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
				ffmpeg.av_hwdevice_ctx_create(&_pCodecContext->hw_device_ctx, deviceType, null, null, 0).ThrowExceptionIfError();
			ffmpeg.avcodec_parameters_to_context(_pCodecContext, _pFormatContext->streams[_streamIndex]->codecpar).ThrowExceptionIfError();
			// libavcodec's own default is a single thread. A sampled frame needs everything from the
			// keyframe before it decoded, and on one thread that made native decoding several times
			// slower than process mode when few files are read at once (a network share or hard disk
			// gets 2 workers). Hardware decoding gains nothing from threads but memory, and a still
			// image is a single frame.
			int threads = 1;
			if (deviceType == AVHWDeviceType.AV_HWDEVICE_TYPE_NONE && !_isImage) {
				_sharesCores = true;
				threads = SoftwareDecodeThreads(Interlocked.Increment(ref s_openSoftwareDecoders), Environment.ProcessorCount);
			}
			_pCodecContext->thread_count = threads;
			int openCodecRet = ffmpeg.avcodec_open2(_pCodecContext, codec, null);
			if (openCodecRet < 0)
				ReleaseCoreShare();
			openCodecRet.ThrowExceptionIfError();
		}

		/// <summary>
		/// Replaces a hardware-configured decoder that decodes in software anyway (a codec or profile
		/// the GPU cannot handle, such as 10-bit H.264) with a plain software one. The first was
		/// opened with a single thread and took up to eight times as long. Its state is lost, so a
		/// seek has to follow.
		/// </summary>
		void ReopenInSoftware() {
			_hardwareUnused = false;
			AVCodec* codec = _pCodecContext->codec;
			AVCodecContext* pCodecContext = _pCodecContext;
			ffmpeg.avcodec_free_context(&pCodecContext);
			_pCodecContext = null;
			OpenCodec(codec, AVHWDeviceType.AV_HWDEVICE_TYPE_NONE);
		}

		public string CodecName { get; }
		/// <summary>
		/// Decoding threads for a video opened as the <paramref name="openDecoders"/>th at the same
		/// time. Every thread keeps frames of its own, so a full set per file took four times the
		/// memory (6 GB for eight 4K files on 32 cores) and was no faster than sharing the cores.
		/// More than 16 is what libavcodec itself never picks.
		/// </summary>
		internal static int SoftwareDecodeThreads(int openDecoders, int processorCount) =>
			Math.Clamp((processorCount + openDecoders / 2) / Math.Max(1, openDecoders), 1, 16);

		void ReleaseCoreShare() {
			if (!_sharesCores)
				return;
			_sharesCores = false;
			Interlocked.Decrement(ref s_openSoftwareDecoders);
		}

		/// <summary>Decoding threads libavcodec settled on when it opened the codec.</summary>
		internal int ThreadCount => _pCodecContext->thread_count;
		/// <summary>The stream's display matrix, as far as it says how to turn the picture (#910).</summary>
		public FrameOrientation StreamOrientation { get; }

		/// <summary>
		/// How to turn <paramref name="frame"/> upright: its own display matrix when the decoder
		/// attached one (EXIF orientation of a still, a per-frame matrix), else the stream's.
		/// </summary>
		public FrameOrientation GetOrientation(AVFrame frame) {
			AVFrameSideData* sideData = ffmpeg.av_frame_get_side_data(&frame, AVFrameSideDataType.AV_FRAME_DATA_DISPLAYMATRIX);
			if (sideData != null && sideData->size >= 9 * sizeof(int))
				return FrameOrientation.FromDisplayMatrix(new ReadOnlySpan<int>(sideData->data, 9));
			return StreamOrientation;
		}
		public Size FrameSize { get; }
		public AVPixelFormat PixelFormat { get; }
		public bool IsHardwareDecode { get; }
		/// <summary>
		/// True once any frame was transferred from GPU memory. <see cref="IsHardwareDecode"/> only says
		/// hardware was requested; the decoder may still hand back software frames for a codec or profile
		/// it cannot decode.
		/// </summary>
		public bool DecodedOnGpu { get; private set; }
		/// <summary>Frames decoded so far, with those on the way from a keyframe to a position.</summary>
		public int DecodedFrames { get; private set; }
		public AVRational StreamSampleAspectRatio { get; }
		/// <summary>
		/// True when the container carries stream groups (e.g. the HEIF tile grid of an Apple
		/// photo). av_find_best_stream can only pick a single coded stream — for a tiled photo
		/// that is one 512x512 tile or an auxiliary depth/gain-map stream, never the assembled
		/// picture, so callers decoding such images must use the FFmpeg process instead (#869).
		/// </summary>
		public bool HasStreamGroups => _pFormatContext != null && _pFormatContext->nb_stream_groups > 0;

		protected virtual void Dispose(bool disposing) {
			ReleaseUnmanaged();
		}

		~VideoStreamDecoder() {
			Dispose(false);
		}

		public void Dispose() {
			Dispose(true);
			GC.SuppressFinalize(this);
		}

		public void ReleaseUnmanaged() {
			ReleaseCoreShare();
			// Null each field after freeing so a partially-constructed object's finalizer
			// or a double-Dispose can't pass dangling pointers back to FFmpeg.
			if (_pFrame != null) {
				AVFrame* pFrame = _pFrame;
				ffmpeg.av_frame_free(&pFrame);
				_pFrame = null;
			}
			if (_pReceivedFrame != null) {
				AVFrame* pReceivedFrame = _pReceivedFrame;
				ffmpeg.av_frame_free(&pReceivedFrame);
				_pReceivedFrame = null;
			}
			if (_pPacket != null) {
				AVPacket* pPacket = _pPacket;
				ffmpeg.av_packet_free(&pPacket);
				_pPacket = null;
			}
			if (_pCodecContext != null) {
				AVCodecContext* pCodecContext = _pCodecContext;
				ffmpeg.avcodec_free_context(&pCodecContext);
				_pCodecContext = null;
			}
			if (_pFormatContext != null) {
				AVFormatContext* pFormatContext = _pFormatContext;
				ffmpeg.avformat_close_input(&pFormatContext);
				_pFormatContext = null;
			}
		}

		internal enum SendPacketAction { Sent, RetryAfterDrain, SkipCorruptPacket, Error }

		/// <summary>
		/// Classifies an <c>avcodec_send_packet</c> return code so <see cref="TryDecodeFrame"/>
		/// drains buffered frames on <c>EAGAIN</c> and retries the packet instead of throwing.
		/// </summary>
		internal static SendPacketAction ClassifySendPacketResult(int sendErr) {
			if (sendErr >= 0)
				return SendPacketAction.Sent;
			if (sendErr == ffmpeg.AVERROR(ffmpeg.EAGAIN))
				return SendPacketAction.RetryAfterDrain;
			if (sendErr == ffmpeg.AVERROR_INVALIDDATA || sendErr == ffmpeg.AVERROR(ffmpeg.EINVAL))
				return SendPacketAction.SkipCorruptPacket;
			return SendPacketAction.Error;
		}

		/// <summary>
		/// Allows another full wait for the next packet, but never past the position's own limit:
		/// with a keyframe minutes before the target, steady reads alone would go on for minutes,
		/// and a scan cannot be stopped inside a decode.
		/// </summary>
		void ResetStallDeadline() =>
			_deadlineTicks = Math.Min(Stopwatch.GetTimestamp() + _timeoutTicks, _positionDeadlineTicks);

		void SeekTo(long targetPts) {
			if (ffmpeg.av_seek_frame(_pFormatContext, _streamIndex, targetPts, ffmpeg.AVSEEK_FLAG_BACKWARD) < 0)
				ffmpeg.av_seek_frame(_pFormatContext, _streamIndex, targetPts, ffmpeg.AVSEEK_FLAG_ANY).ThrowExceptionIfError();

			ffmpeg.avcodec_flush_buffers(_pCodecContext);
		}

		public bool TryDecodeFrame(out AVFrame frame, TimeSpan position) {
			// Fresh timeout budget per position — see the constructor note.
			_positionDeadlineTicks = Stopwatch.GetTimestamp() + _positionTimeoutTicks;
			ResetStallDeadline();
			ffmpeg.av_frame_unref(_pFrame);
			ffmpeg.av_frame_unref(_pReceivedFrame);

			AVRational timebase = _pFormatContext->streams[_streamIndex]->time_base;
			double AV_TIME_BASE = (double)timebase.den / timebase.num;
			long targetPts = Convert.ToInt64(position.TotalSeconds * AV_TIME_BASE);

			// Only seek when a non-zero position is requested. Seeking to the start is at best a
			// no-op and on single-frame image demuxers (image2/mjpeg) it overshoots the lone
			// packet, leaving nothing to decode — which silently broke native still-image decode
			// and forced a CLI fallback for every JPEG (native analogue of the #801 -ss-on-stills
			// bug). For position 0 we just decode forward from the start, matching the CLI grabber.
			if (targetPts > 0) {
				if (_hardwareUnused)
					ReopenInSoftware();
				SeekTo(targetPts);
			}

			// Decode forward from keyframe until we reach the target PTS.
			// Cap iterations to prevent infinite loops on corrupt files.
			const int maxIterations = 10_000;
			// AVERROR_INVALIDDATA on the first read(s) after seek is normal: the demuxer
			// can hand us partial packets between the seek target and the next keyframe.
			// Skip them silently rather than tearing down the decoder and falling back
			// to the CLI process — see issue #731. Cap so a truly corrupt file still bails.
			const int maxBadPackets = 64;
			int badPacketCount = 0;
			// Once the demuxer is exhausted we send a single null packet to put the decoder
			// into draining mode. Intra single-frame codecs (e.g. MJPEG still images) buffer
			// their only frame and emit it only after a flush; without draining that frame is
			// never received and still-image decoding fails outright, forcing a CLI fallback
			// (native analogue of the #801 -ss-on-stills bug).
			bool draining = false;
			bool hasPendingPacket = false;
			bool foundFrame = false;
			try {
				for (int iter = 0; iter < maxIterations; iter++) {
					// The interrupt callback only runs when FFmpeg reads from the file. Packets
					// it has already buffered can keep the decoder busy without a single read.
					if (Stopwatch.GetTimestamp() > _positionDeadlineTicks)
						ffmpeg.AVERROR_EXIT.ThrowExceptionIfError();
					if (!draining) {
						if (!hasPendingPacket) {
							int error;
							while (true) {
								ffmpeg.av_packet_unref(_pPacket);
								error = ffmpeg.av_read_frame(_pFormatContext, _pPacket);
								if (error == ffmpeg.AVERROR_EOF) {
									// No more packets — flush the decoder rather than giving up.
									ffmpeg.av_packet_unref(_pPacket);
									int flushErr = ffmpeg.avcodec_send_packet(_pCodecContext, null);
									if (flushErr == ffmpeg.AVERROR(ffmpeg.EAGAIN)) {
										// Decoder output buffer is full; drain a frame first before flushing.
										break;
									}
									flushErr.ThrowExceptionIfError();
									draining = true;
									break;
								}
								if (error == ffmpeg.AVERROR_INVALIDDATA) {
									if (++badPacketCount > maxBadPackets) {
										frame = *_pFrame;
										return false;
									}
									continue;
								}
								error.ThrowExceptionIfError();
								// Reset the stall deadline whenever forward packet I/O succeeds, so slow
								// network shares making steady progress don't trip the timeout (#793).
								ResetStallDeadline();
								if (_pPacket->stream_index == _streamIndex) {
									hasPendingPacket = true;
									break;
								}
							}
						}

						if (hasPendingPacket) {
							int sendErr = ffmpeg.avcodec_send_packet(_pCodecContext, _pPacket);
							switch (ClassifySendPacketResult(sendErr)) {
								case SendPacketAction.RetryAfterDrain:
									// Decoder input queue is full; keep _pPacket intact, drain via
									// avcodec_receive_frame below, and retry sending it next iteration.
									break;
								case SendPacketAction.SkipCorruptPacket:
									ffmpeg.av_packet_unref(_pPacket);
									hasPendingPacket = false;
									if (++badPacketCount > maxBadPackets) {
										frame = *_pFrame;
										return false;
									}
									continue;
								case SendPacketAction.Error:
									ffmpeg.av_packet_unref(_pPacket);
									hasPendingPacket = false;
									sendErr.ThrowExceptionIfError();
									break;
								default:
									ffmpeg.av_packet_unref(_pPacket);
									hasPendingPacket = false;
									break;
							}
						}
					}

					int recvErr = ffmpeg.avcodec_receive_frame(_pCodecContext, _pFrame);
					if (recvErr == ffmpeg.AVERROR(ffmpeg.EAGAIN)) {
						// In draining mode EAGAIN cannot occur; if it somehow does, the decoder
						// has nothing left to give, so bail rather than spin to maxIterations.
						if (draining) {
							frame = *_pFrame;
							return false;
						}
						continue;
					}
					if (recvErr < 0) { // includes AVERROR_EOF: decoder fully drained, no frame at target
						frame = *_pFrame;
						return false;
					}

					DecodedFrames++;
					if (_pCodecContext->hw_device_ctx != null && _pFrame->hw_frames_ctx == null && !DecodedOnGpu)
						_hardwareUnused = true;

					// Check if we've reached or passed the target position. Containers without
					// presentation timestamps (AVI, some WMV) leave pts unset on many frames,
					// keyframes included; stopping at those returned the keyframe's picture,
					// seconds early. FFmpeg's best-effort timestamp fills them in from the packet
					// timing, as the FFmpeg CLI does when it seeks.
					long framePts = _pFrame->best_effort_timestamp;
					if (framePts >= targetPts || framePts == ffmpeg.AV_NOPTS_VALUE) {
						foundFrame = true;
						break;
					}

					// Not at target yet - discard this frame and decode the next
					ffmpeg.av_frame_unref(_pFrame);
					if (_hardwareUnused && targetPts > 0) {
						// The rest of the way goes faster with a decoder that uses the CPU cores.
						ffmpeg.av_packet_unref(_pPacket);
						ReopenInSoftware();
						SeekTo(targetPts);
						hasPendingPacket = false;
						draining = false;
					}
				}
			}
			finally {
				ffmpeg.av_packet_unref(_pPacket);
			}

			if (!foundFrame) {
				frame = *_pFrame;
				return false;
			}

			// Only download when the frame actually lives in GPU memory. Hardware
			// decoders can silently fall back to software frames (unsupported
			// profile/level); calling av_hwframe_transfer_data on those returns
			// EINVAL and needlessly failed the whole file to the CLI fallback.
			// Callers already read the source format from the frame itself when
			// hardware decode was requested, so a software frame flows through fine.
			if (_pCodecContext->hw_device_ctx != null && _pFrame->hw_frames_ctx != null) {
				ffmpeg.av_hwframe_transfer_data(_pReceivedFrame, _pFrame, 0).ThrowExceptionIfError();
				DecodedOnGpu = true;
				// The transfer copies only pixel data; frame properties live on the source
				// hw frame and must be carried across explicitly. Notably sample_aspect_ratio,
				// which the display-thumbnail path reads to widen anamorphic content — without
				// this the SAR correction silently no-ops under hardware decode.
				ffmpeg.av_frame_copy_props(_pReceivedFrame, _pFrame);
				frame = *_pReceivedFrame;
			}
			else
				frame = *_pFrame;

			return true;
		}

	}
}
