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

using System.Linq;

namespace VDF.Core.FFTools {
	/// <summary>
	/// Decides for hardware acceleration 'auto' whether the GPU or the CPU decodes a video. Which
	/// one is faster depends on codec, bit depth, resolution, machine, and on what both are busy
	/// with, so it is measured while scanning: every kind of video goes to whichever was faster
	/// lately, and now and then to the other one to see if that still holds. No video is decoded
	/// twice for it.
	/// </summary>
	internal sealed class HardwareAutoTuner {
		/// <summary>Videos that are about equally hard to decode.</summary>
		/// <param name="SizeClass">Each step is twice as many pixels; 720p is 0, 1080p is 1, 4K is 3.</param>
		/// <param name="Native">The FFmpeg process starts anew for every frame, so it is timed apart.</param>
		internal readonly record struct Kind(string Codec, string PixelFormat, int SizeClass, bool Native) {
			internal static Kind? Of(MediaInfo? info, bool native) {
				if (info?.Streams is not { Length: > 0 } streams)
					return null;
				int i = ViewModels.DuplicateItem.SelectVideoStream(streams);
				if (i < 0 || streams[i] is not { Width: > 0, Height: > 0, CodecName.Length: > 0 } video)
					return null;
				int sizeClass = (int)Math.Round(Math.Log2((double)video.Width * video.Height / (1280 * 720)));
				return new Kind(video.CodecName, video.PixelFormat ?? string.Empty, Math.Max(sizeClass, -1), native);
			}

			public override string ToString() => $"{Codec} {PixelFormat}, {SizeClass switch {
				< 0 => "SD", 0 => "720p", 1 => "1080p", 2 => "1440p", 3 => "4K", _ => "above 4K"
			}}";
		}

		/// <summary>Timings each of the two needs before they are compared, and how many of the latest count.</summary>
		internal const int MinTimings = 2, RecentTimings = 6;
		/// <summary>The GPU has to be this much faster. A tie goes to the CPU, which depends on no driver.</summary>
		const double GpuMargin = 1.1;

		internal sealed class Decoder {
			public readonly Queue<(double Frames, double Seconds)> Recent = new();
			public int Running, Videos, VideosAtLastTurn;

			public void Add(double frames, double seconds) {
				if (Recent.Count == RecentTimings)
					Recent.Dequeue();
				Recent.Enqueue((frames, seconds));
			}
		}

		sealed class State {
			public readonly Decoder Gpu = new(), Cpu = new();

			/// <summary>How many times as fast the GPU is; null before both have enough timings.</summary>
			public double? SpeedUp {
				get {
					if (Math.Min(Gpu.Recent.Count, Cpu.Recent.Count) < MinTimings)
						return null;
					double frames = Gpu.Recent.Concat(Cpu.Recent).Average(t => t.Frames);
					return TimeFor(frames, Cpu.Recent) / TimeFor(frames, Gpu.Recent);
				}
			}
		}

		readonly Dictionary<Kind, State> kinds = new();
		// The first videos on the GPU also wait for it to start, half a second in which a whole
		// 1080p video can be done. That says nothing about the videos after them.
		bool gpuHasStarted;

		/// <summary>One video, decoded by the GPU or the CPU. Ends with <see cref="Finished"/>.</summary>
		/// <param name="Timed">Whether the time it takes is worth comparing.</param>
		internal readonly record struct Turn(Decoder Decoder, bool OnGpu, bool Timed);

		/// <summary>Chooses who decodes the next video of this kind.</summary>
		internal Turn Next(Kind kind) {
			lock (kinds) {
				if (!kinds.TryGetValue(kind, out State? state))
					kinds.Add(kind, state = new State());
				bool onGpu = Choose(kind, state);
				Decoder decoder = onGpu ? state.Gpu : state.Cpu;
				decoder.Running++;
				decoder.Videos++;
				decoder.VideosAtLastTurn = state.Gpu.Videos + state.Cpu.Videos;
				return new Turn(decoder, onGpu, Timed: !onGpu || gpuHasStarted);
			}
		}

		static bool Choose(Kind kind, State state) {
			if (state.SpeedUp is not { } speedUp) {
				// Until something is known: the GPU pays off for 4K more often than below. The other
				// one starts with the third video: fewer do not pay for a comparison that only more of
				// them would gain from.
				bool guess = kind.SizeClass >= 3;
				Decoder other = guess ? state.Cpu : state.Gpu;
				int turns = other.Recent.Count + other.Running;
				return turns < MinTimings && state.Gpu.Videos + state.Cpu.Videos >= 2 + 2 * turns ? !guess : guess;
			}
			bool gpuIsFaster = speedUp >= GpuMargin;
			Decoder slower = gpuIsFaster ? state.Cpu : state.Gpu;
			// The slower one gets a turn the more rarely the slower it is: every 8 videos when they
			// are even, every 72 when it takes three times as long.
			double lead = Math.Max(speedUp, 1 / speedUp);
			bool checkOther = slower.Running == 0 && state.Gpu.Videos + state.Cpu.Videos - slower.VideosAtLastTurn >= 8 * lead * lead;
			return gpuIsFaster != checkOther;
		}

		/// <param name="seconds">For each picture taken; null when the video could not be decoded.</param>
		/// <param name="decodedFrames">Frames decoded for each picture taken; 0 when that is not known.</param>
		internal void Finished(Turn turn, double? seconds, double decodedFrames) {
			lock (kinds) {
				gpuHasStarted |= turn.OnGpu;
				turn.Decoder.Running--;
				if (turn.Timed && seconds != null)
					turn.Decoder.Add(decodedFrames, seconds.Value);
			}
		}

		/// <summary>Whether the GPU is the faster one for this kind; null while that is not known.</summary>
		internal bool? GpuIsFaster(Kind kind) {
			lock (kinds)
				return kinds.TryGetValue(kind, out State? state) && state.SpeedUp is { } speedUp ? speedUp >= GpuMargin : null;
		}

		/// <summary>
		/// Who got the videos, one line for every kind. Not who decoded them: what the GPU cannot
		/// decode, FFmpeg decodes on the CPU after all.
		/// </summary>
		internal List<string> Summary() {
			lock (kinds)
				return kinds.Select(k => $"{k.Key}: {k.Value.Gpu.Videos} sent to the GPU, {k.Value.Cpu.Videos} to the CPU").ToList();
		}

		internal void Reset() {
			lock (kinds) {
				kinds.Clear();
				gpuHasStarted = false;
			}
		}

		/// <summary>
		/// How long a picture takes that needs this many frames decoded, by the line that fits the
		/// timings best. A picture needs every frame since the last keyframe, from 1 to hundreds, so
		/// averages alone mostly told who had been given the easier videos.
		/// </summary>
		static double TimeFor(double frames, IEnumerable<(double Frames, double Seconds)> timings) {
			double meanFrames = timings.Average(t => t.Frames), meanSeconds = timings.Average(t => t.Seconds);
			double spread = timings.Sum(t => (t.Frames - meanFrames) * (t.Frames - meanFrames));
			double slope = spread > 0 ? timings.Sum(t => (t.Frames - meanFrames) * (t.Seconds - meanSeconds)) / spread : 0;
			double estimate = meanSeconds + Math.Max(0, slope) * (frames - meanFrames);
			// Few and noisy timings can put the line below zero.
			return Math.Max(estimate, timings.Min(t => t.Seconds));
		}
	}
}
