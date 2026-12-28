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
using System.Numerics.Tensors;
using VDF.Core.FFTools;
using VDF.Core.Utils;

namespace VDF.Core.AI {
	/// <summary>
	/// Confirms that a clip the keyframe matching found really shows the source's footage (#947).
	/// Keyframes are seconds apart, so that pass knows the clip's position only roughly, and at a
	/// position that is a few seconds off, a real clip looks no more like its source than another
	/// scene from the same studio does. Two steps instead:
	/// <list type="number">
	/// <item>Align: a few clip frames against the source second by second around the rough position.</item>
	/// <item>Check: other frames of the clip at that one exact position. They took no part in choosing
	/// it, so a coincidence that produced a good alignment has to happen a second time.</item>
	/// </list>
	/// </summary>
	internal sealed class AiPartialVerifier {
		/// <summary>
		/// Reads up to <c>count</c> 224x224 RGB frames, <c>interval</c> seconds apart, from
		/// <c>startSeconds</c> on. Replaceable so tests run without FFmpeg.
		/// </summary>
		internal delegate List<byte[]> FrameReader(string path, double startSeconds, int count, double interval, CancellationToken token);

		/// <param name="OffsetSeconds">Where the clip starts in the source, to half a second.</param>
		/// <param name="Embedding">Mean embedding similarity of the check frames, or of the alignment
		/// frames when that was too low to go on.</param>
		/// <param name="Lead">How far the best alignment stands out from an ordinary one nearby.</param>
		/// <param name="Motion">How alike the movement around the check frames is, from -1 to 1. Where hardly
		/// anything moves, how alike the changes over the whole clip are; 1 for a still picture.</param>
		/// <param name="Frames">Clip frames that could be checked.</param>
		internal readonly record struct Measurement(double OffsetSeconds, float Embedding, float Lead, float Motion, int Frames);

		// Relative positions in the part of the clip that lies inside the source. The check
		// positions avoid the alignment ones.
		static readonly double[] AlignAt = { 0.2, 0.4, 0.6, 0.8 };
		static readonly double[] CheckAt = { 0.05, 0.13, 0.28, 0.35, 0.5, 0.66, 0.72, 0.9 };
		internal const int MinCheckedFrames = 4;
		const double FineInterval = 0.5;
		const int Proposals = 3;
		const int Background = 6;

		// Calibrated on real footage; AiPartialVerifierTests has the measured values.
		internal const float SameEmbedding = 0.80f;
		internal const float EditedEvidence = 1.1f;
		/// <summary>Below this at its best position, no check could still confirm the pair.</summary>
		const float WorthChecking = 0.68f;
		internal const float SameMotion = 0.5f;
		internal const float SomeMotion = 0.15f;
		/// <summary>Average change, in gray levels, up to which a picture counts as still: compression noise.</summary>
		const float StillPicture = 1f;
		const int MinMovingSamples = 3;

		readonly Func<IReadOnlyList<byte[]>, byte[][]> embed;
		readonly FrameReader read;

		internal AiPartialVerifier(Func<IReadOnlyList<byte[]>, byte[][]> embed, FrameReader? read = null) {
			this.embed = embed;
			this.read = read ?? ReadFrames;
		}

		/// <summary>
		/// Looking alike is not enough: two recordings of one room do, at every position. The same footage
		/// also moves the same way. In a cropped copy the movement agrees only in part, so that one must
		/// fit this position better than its surroundings as well: by 0.3 at the lowest similarity, by 0.2 at 0.9.
		/// </summary>
		internal static bool Passes(Measurement m) =>
			m.Frames >= MinCheckedFrames &&
			m.Embedding >= SameEmbedding &&
			(m.Motion >= SameMotion || m.Motion >= SomeMotion && m.Embedding + m.Lead >= EditedEvidence);

		/// <param name="reach">Seconds the rough offset can be wrong by, in either direction.</param>
		/// <returns>Null when too few frames could be read or are bright enough to compare.</returns>
		internal Measurement? Measure(string source, double sourceSeconds, string clip, double clipSeconds,
				double offsetSeconds, double reach, CancellationToken token = default) {
			var pictures = new List<byte[]>();
			try {
				// Align. Embeddings are the expensive part (20 ms and more per frame), so small gray
				// pictures, which cost next to nothing, propose the positions they are asked about.
				int steps = (int)Math.Ceiling(reach);
				var samples = ReadSamples(AlignAt, offsetSeconds, steps, 1);
				if (samples.Count < 2)
					return null;
				// A shift only some of the samples could be compared at (the others fall outside the
				// source) would win or lose for that reason alone.
				int needed = samples.Count - 1;
				var shifts = Enumerable.Range(0, 2 * steps + 1)
					.Where(i => samples.Count(x => x.Around[i] != null) >= needed).ToList();
				if (shifts.Count == 0)
					return null;
				float[] motion = ChangeAgreement(samples);
				var proposed = new List<int>();
				// Equally good ones (a slide that stays for a while): the closest to the rough position.
				foreach (int shift in shifts.OrderByDescending(i => MathF.Round(motion[i], 2)).ThenBy(i => Math.Abs(i - steps))) {
					if (proposed.All(other => Math.Abs(other - shift) > 1))
						proposed.Add(shift);
					if (proposed.Count == Proposals)
						break;
				}
				// The rest of the neighborhood, for how an ordinary position scores here.
				var ordinary = Enumerable.Range(0, Background).Select(k => shifts[k * (shifts.Count - 1) / (Background - 1)])
					.Where(i => proposed.All(other => Math.Abs(other - i) > 1)).Distinct().ToList();

				float[] similarity = Similarities(samples, proposed.Concat(ordinary).ToList());
				int best = Enumerable.Range(0, proposed.Count).MaxBy(i => similarity[i] + MotionBonus(motion[proposed[i]]));
				float[] others = similarity.Skip(ordinary.Count > 0 ? proposed.Count : 0).Order().ToArray();
				float lead = similarity[best] - others[others.Length / 2];
				double exact = offsetSeconds + proposed[best] - steps;
				if (similarity[best] < WorthChecking)
					return new Measurement(Math.Max(0, exact), similarity[best], lead, 0, 0);

				// Check, at half-second steps: a second is still too coarse for footage in motion.
				// Around each clip frame, a second to either side is read as well, for the movement.
				const int FineSteps = 3, Moment = 2;
				samples = ReadSamples(CheckAt, exact, FineSteps + Moment, FineInterval, Moment);
				var fine = Enumerable.Range(0, 2 * (FineSteps + Moment) + 1).ToList();
				var frames = fine.Select(i => samples.Count(x => x.Around[i] != null)).ToList();
				if (frames.Max() == 0)
					return null;
				var near = fine.Skip(Moment).SkipLast(Moment).Where(i => frames[i] > 0 && frames[i] >= frames.Max() - 1).ToList();
				if (near.Count == 0)
					return null;
				similarity = new float[fine.Count];
				foreach (var (i, value) in near.Zip(Similarities(samples, near)))
					similarity[i] = value;
				motion = MovementAgreement(samples, Moment) ?? ChangeAgreement(samples);
				best = near.MaxBy(i => similarity[i] + MotionBonus(motion[i]));
				return new Measurement(Math.Max(0, exact + (best - FineSteps - Moment) * FineInterval), similarity[best], lead, motion[best], frames[best]);
			}
			finally {
				foreach (byte[] picture in pictures)
					FramePool.Shared.Return(picture);
			}

			// The clip frames at the given relative positions, each with the source frames around the
			// same moment. A frame is missing (null) outside the file and where it is too dark to tell anything.
			List<Sample> ReadSamples(double[] positions, double offset, int steps, double interval, int moment = 0) {
				double from = Math.Max(0, -offset);
				double length = Math.Min(clipSeconds, sourceSeconds - offset) - from;
				var samples = new List<Sample>();
				if (length <= 0)
					return samples;
				foreach (double position in positions) {
					double time = from + length * position;
					byte[]?[] here = Read(clip, clipSeconds, time, moment, interval);
					if (here[moment] is { } picture)
						samples.Add(new Sample(picture, here, Read(source, sourceSeconds, offset + time, steps, interval)));
				}
				return samples;
			}

			byte[]?[] Read(string path, double duration, double center, int steps, double interval) {
				token.ThrowIfCancellationRequested();
				var result = new byte[]?[2 * steps + 1];
				double start = center - steps * interval;
				int skip = start < 0 ? (int)Math.Ceiling(-start / interval) : 0;
				start += skip * interval;
				// Nothing within the last moments of the file: a seek there finds no frame.
				int count = result.Length - skip;
				while (count > 0 && start + (count - 1) * interval > duration - 0.2)
					count--;
				if (count <= 0)
					return result;
				List<byte[]> frames = read(path, start, count, interval, token);
				pictures.AddRange(frames);
				for (int i = 0; i < Math.Min(frames.Count, count); i++)
					if (GrayBytesUtils.VerifyRgbFrameValues(frames[i]))
						result[skip + i] = frames[i];
				return result;
			}
		}

		/// <param name="Clip">A clip frame.</param>
		/// <param name="Moment">The clip frames right before and after it, with it in the middle.</param>
		/// <param name="Around">The source frames around the same moment.</param>
		readonly record struct Sample(byte[] Clip, byte[]?[] Moment, byte[]?[] Around);

		/// <summary>Mean embedding similarity of the samples at each of the given shifts.</summary>
		float[] Similarities(List<Sample> samples, List<int> shifts) {
			var frames = new List<byte[]>();
			foreach (var (clip, _, around) in samples) {
				frames.Add(clip);
				frames.AddRange(shifts.Where(i => around[i] != null).Select(i => around[i]!));
			}
			var embeddings = frames.Chunk(OnnxEmbedder.MaxBatch).SelectMany(batch => embed(batch)).ToList();
			var sum = new double[shifts.Count];
			var seen = new int[shifts.Count];
			int next = 0;
			foreach (var (_, _, around) in samples) {
				byte[] clip = embeddings[next++];
				for (int k = 0; k < shifts.Count; k++)
					if (around[shifts[k]] != null) {
						sum[k] += EmbeddingMath.CosineSimilarity(clip, embeddings[next++]);
						seen[k]++;
					}
			}
			return sum.Select((total, k) => seen[k] == 0 ? 0f : (float)(total / seen[k])).ToArray();
		}

		/// <summary>
		/// In front of a fixed camera the embeddings are alike at every position, and only the motion
		/// tells which one is right.
		/// </summary>
		static float MotionBonus(float motion) => 0.1f * Math.Max(0, motion);

		/// <summary>
		/// Compares what changes in the picture, for every shift. A camera that does not move shows the
		/// same room at any time, so whole pictures agree at every position and even in recordings of
		/// different days. Without the part that stays the same, only the people in it are left.
		/// </summary>
		static float[] ChangeAgreement(List<Sample> samples) {
			var gray = samples.Select(x => (Clip: ToGray32(x.Clip), Around: x.Around.Select(f => f == null ? null : ToGray32(f)).ToArray())).ToList();
			var result = new float[gray.Count == 0 ? 0 : gray[0].Around.Length];
			for (int shift = 0; shift < result.Length; shift++) {
				var pairs = gray.Where(g => g.Around[shift] != null).Select(g => (g.Clip, Source: g.Around[shift]!)).ToList();
				if (pairs.Count < 2)
					continue;
				result[shift] = Agreement(pairs.Select(x => x.Clip).ToList(), pairs.Select(x => x.Source).ToList()) ?? 1;
			}
			return result;
		}

		/// <summary>
		/// The same within a second to either side of every sample. Two recordings that cut between the same
		/// cameras at the same times change alike as a whole, but the people in them do not move alike.
		/// The median, because one such cut next to a sample outweighs all the movement in it. Only samples in
		/// which the clip moves count; null when those are too few to go by.
		/// </summary>
		static float[]? MovementAgreement(List<Sample> samples, int moment) {
			var gray = samples.Select(x => (Clip: x.Moment.Select(f => f == null ? null : ToGray32(f)).ToArray(), Source: x.Around.Select(f => f == null ? null : ToGray32(f)).ToArray()))
				.Where(x => !IsStill(Changes(x.Clip.Where(f => f != null).Select(f => f!).ToList()))).ToList();
			if (gray.Count < MinMovingSamples)
				return null;
			var result = new float[samples[0].Around.Length];
			for (int shift = moment; shift < result.Length - moment; shift++) {
				var agreement = new List<float>();
				foreach (var (clip, source) in gray) {
					var pairs = Enumerable.Range(0, 2 * moment + 1).Where(i => clip[i] != null && source[shift - moment + i] != null)
						.Select(i => (Clip: clip[i]!, Source: source[shift - moment + i]!)).ToList();
					if (pairs.Count > moment)
						agreement.Add(Agreement(pairs.Select(x => x.Clip).ToList(), pairs.Select(x => x.Source).ToList()) ?? 0);
				}
				if (agreement.Count < MinMovingSamples)
					continue;
				agreement.Sort();
				result[shift] = (agreement[agreement.Count / 2] + agreement[(agreement.Count - 1) / 2]) / 2;
			}
			return result;
		}

		/// <summary>Correlation of what changes within two series of pictures, null when neither changes.</summary>
		static float? Agreement(List<byte[]> clipPictures, List<byte[]> sourcePictures) {
			float[] clip = Changes(clipPictures), source = Changes(sourcePictures);
			float clipEnergy = TensorPrimitives.SumOfSquares(clip), sourceEnergy = TensorPrimitives.SumOfSquares(source);
			if (IsStill(clip) && IsStill(source))
				return null;
			return TensorPrimitives.Dot(clip, source) / MathF.Sqrt(Math.Max(1f, clipEnergy) * Math.Max(1f, sourceEnergy));
		}

		static bool IsStill(float[] changes) => TensorPrimitives.SumOfSquares(changes) < StillPicture * StillPicture * changes.Length;

		/// <summary>The pictures one after the other, each as its difference from their average.</summary>
		static float[] Changes(List<byte[]> pictures) {
			int size = pictures[0].Length;
			var changes = new float[size * pictures.Count];
			for (int i = 0; i < size; i++) {
				float mean = (float)pictures.Average(x => (double)x[i]);
				for (int k = 0; k < pictures.Count; k++)
					changes[k * size + i] = pictures[k][i] - mean;
			}
			return changes;
		}

		/// <summary>224 is 7 times 32, so every gray value is the average of a 7x7 block.</summary>
		static byte[] ToGray32(byte[] rgb) {
			const int Side = 32, Block = OnnxEmbedder.InputSide / Side;
			var sums = new int[Side * Side];
			for (int y = 0; y < Side * Block; y++)
				for (int x = 0; x < Side * Block; x++) {
					int p = (y * Side * Block + x) * 3;
					sums[y / Block * Side + x / Block] += (299 * rgb[p] + 587 * rgb[p + 1] + 114 * rgb[p + 2]) / 1000;
				}
			var gray = new byte[sums.Length];
			for (int i = 0; i < gray.Length; i++)
				gray[i] = (byte)(sums[i] / (Block * Block));
			return gray;
		}

		static List<byte[]> ReadFrames(string path, double startSeconds, int count, double interval, CancellationToken token) {
			var frames = new List<byte[]>(count);
			FfmpegEngine.StreamDenseAiFrames(path, interval, count, extendedLogging: false, frames.Add, token, startSeconds);
			return frames;
		}
	}
}
