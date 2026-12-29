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

using VDF.Core.AI;

namespace VDF.Core.Tests.AI;

/// <summary>
/// #947: keyframes that look alike do not make a clip; the footage has to be the same. The videos
/// here are drawn: a room in the background and people moving through it, both decided by a seed.
/// </summary>
[Collection("DatabaseUtils")] // returns frames to the pool that OnnxEmbedderTests counts
public class AiPartialVerifierTests {

	/// <summary>Drawn videos by path, read the way the verifier reads real ones.</summary>
	internal sealed class Videos {
		readonly Dictionary<string, (double Seconds, Func<double, byte[]> Picture)> videos = new();
		int embedded;
		internal int Embedded => embedded;

		internal Videos Add(string path, double seconds, Func<double, byte[]> picture) {
			videos[path] = (seconds, picture);
			return this;
		}

		internal List<byte[]> Read(string path, double start, int count, double interval, CancellationToken token) {
			var (seconds, picture) = videos[path];
			Assert.InRange(start, 0, seconds);
			Assert.True(start + (count - 1) * interval <= seconds, $"{path}: asked for {start + (count - 1) * interval}s of {seconds}s");
			return Enumerable.Range(0, count).Select(i => picture(start + i * interval)).ToList();
		}

		/// <summary>Stands in for the model: average colors of 8x16 blocks, as a unit vector.</summary>
		internal byte[][] Embed(IReadOnlyList<byte[]> pictures) {
			Interlocked.Add(ref embedded, pictures.Count);
			return pictures.Select(picture => {
				var v = new float[EmbeddingMath.Dimensions];
				for (int i = 0; i < picture.Length; i++) {
					int pixel = i / 3, x = pixel % Side, y = pixel / Side;
					v[(y / 28 * 16 + x / 14) * 3 + i % 3] += picture[i];
				}
				float mean = v.Average();
				float length = MathF.Sqrt(v.Sum(f => (f - mean) * (f - mean)));
				return EmbeddingMath.QuantizeUnitVector(v.Select(f => (f - mean) / length).ToArray());
			}).ToArray();
		}

		internal AiPartialVerifier.Measurement? Measure(string source, string clip, double offset, double reach = 8, CancellationToken token = default) =>
			new AiPartialVerifier(Embed, Read).Measure(source, videos[source].Seconds, clip, videos[clip].Seconds, offset, reach, token);
	}

	const int Side = OnnxEmbedder.InputSide;

	/// <summary>One moment of a recording: <paramref name="room"/> is what the camera sees all the time,
	/// <paramref name="people"/> decides how the two people in it move.</summary>
	internal static byte[] Room(int room, int people, double time) {
		var picture = new byte[Side * Side * 3];
		var random = new Random(room);
		var walls = Enumerable.Range(0, 8 * 8 * 3).Select(_ => (byte)random.Next(60, 256)).ToArray();
		for (int y = 0; y < Side; y++)
			for (int x = 0; x < Side; x++)
				Array.Copy(walls, (y / 28 * 8 + x / 28) * 3, picture, (y * Side + x) * 3, 3);
		random = new Random(people);
		for (int person = 0; person < 2; person++) {
			double speed = 0.13 + random.NextDouble() * 0.1, phase = random.NextDouble() * 6;
			int left = (int)(96 + 90 * Math.Sin(time * speed + phase)), top = (int)(96 + 60 * Math.Sin(time * speed * 1.7 + phase * 2));
			byte shade = (byte)(person == 0 ? 40 : 250);
			for (int y = top; y < top + 20; y++)
				Array.Fill(picture, shade, (y * Side + left) * 3, 20 * 3);
		}
		return picture;
	}

	/// <summary>
	/// Measured with the real model: four episodes of a TV show and two council meetings, against
	/// clips cut from them and against other parts of the same recording.
	/// </summary>
	[Theory]
	[InlineData("re-encoded clip", 0.977f, 0.435f, 0.906f, true)]
	[InlineData("re-encoded clip, fast cuts", 0.878f, 0.526f, 0.432f, true)]
	[InlineData("clip of a fixed camera", 0.984f, 0.001f, 0.927f, true)]
	[InlineData("clip with a banner over a fifth of it", 0.852f, 0.185f, 0.869f, true)]
	[InlineData("cropped clip", 0.913f, 0.278f, 0.293f, true)]
	[InlineData("cropped clip, less alike", 0.815f, 0.541f, 0.249f, true)]
	[InlineData("same studio, other scene", 0.769f, 0.187f, 0.020f, false)]
	[InlineData("fixed camera, another minute", 0.979f, 0.008f, 0.131f, false)]
	[InlineData("two fixed cameras, cut at the same times", 0.947f, 0.609f, -0.020f, false)]
	public void TheLimits_SeparateRealClipsFromLookAlikes(string what, float embedding, float lead, float motion, bool expected) {
		var measured = new AiPartialVerifier.Measurement(0, embedding, lead, motion, 8);
		Assert.True(AiPartialVerifier.Passes(measured) == expected, what);
		// Three frames are too few, however well they agree.
		Assert.False(AiPartialVerifier.Passes(measured with { Frames = 3 }));
	}

	[Theory]
	[InlineData(43.5, 50)]
	[InlineData(43.5, 38)]
	[InlineData(0, 6)]
	[InlineData(150, 144)] // ends with the source
	public void ARealClip_IsConfirmedAtItsExactPosition(double start, double roughOffset) {
		var videos = new Videos()
			.Add("source", 180, t => Room(1, 1, t))
			.Add("clip", 30, t => Room(1, 1, start + t));

		var m = videos.Measure("source", "clip", roughOffset);

		Assert.NotNull(m);
		Assert.Equal(start, m.Value.OffsetSeconds, 0.5);
		Assert.True(m.Value.Motion > 0.8, m.ToString());
		Assert.True(AiPartialVerifier.Passes(m.Value), m.ToString());
	}

	/// <summary>
	/// A lecture, a stream, a council meeting: the camera stands still, so another part of the
	/// recording shows almost the same picture. Only what moves tells the two apart.
	/// </summary>
	[Fact]
	public void AnotherPartOfAFixedCameraRecording_IsNotAClip() {
		var videos = new Videos()
			.Add("source", 180, t => Room(1, 1, t))
			.Add("other", 30, t => Room(1, 2, t));

		var m = videos.Measure("source", "other", 60);

		Assert.NotNull(m);
		// The trap: by its embedding, this is the same footage.
		Assert.True(m.Value.Embedding >= 0.95f, m.ToString());
		Assert.False(AiPartialVerifier.Passes(m.Value), m.ToString());
	}

	/// <summary>
	/// An interview cut between two cameras: when another one happens to cut at the same times, all
	/// scene changes agree, and this position fits far better than any other.
	/// </summary>
	[Fact]
	public void TheSameCutsBetweenTheSameCameras_AreNotAClip() {
		static byte[] Interview(int people, double time) => Room(1 + (int)(time / 7) % 2, people, time);
		var videos = new Videos()
			.Add("source", 180, t => Interview(1, t))
			.Add("other", 42, t => Interview(2, t))
			.Add("clip", 42, t => Interview(1, 70 + t));

		var other = videos.Measure("source", "other", 70);
		var clip = videos.Measure("source", "clip", 70);

		Assert.True(other!.Value.Embedding + other.Value.Lead >= AiPartialVerifier.EditedEvidence, other.ToString());
		Assert.False(AiPartialVerifier.Passes(other.Value), other.ToString());
		Assert.True(AiPartialVerifier.Passes(clip!.Value), clip.ToString());
	}

	/// <summary>Slides: hardly anything moves near a frame, but they change over the clip, and in the same way.</summary>
	[Fact]
	public void ASlideShow_IsComparedByItsSlides() {
		static byte[] Slide(int talk, double time) => Room(100 * talk + (int)(time / 25), 1, 0);
		var videos = new Videos()
			.Add("source", 180, t => Slide(1, t))
			.Add("clip", 60, t => Slide(1, 60 + t))
			.Add("other", 60, t => Slide(2, t));

		var clip = videos.Measure("source", "clip", 58);

		Assert.Equal(60, clip!.Value.OffsetSeconds, 2d); // a slide looks the same for a while
		Assert.True(AiPartialVerifier.Passes(clip.Value), clip.ToString());
		Assert.False(AiPartialVerifier.Passes(videos.Measure("source", "other", 58)!.Value));
	}

	[Fact]
	public void APictureInWhichNothingMoves_IsTheSameEverywhere() {
		var videos = new Videos()
			.Add("source", 180, _ => Room(1, 1, 0))
			.Add("clip", 30, _ => Room(1, 1, 0));

		var m = videos.Measure("source", "clip", 60);

		Assert.NotNull(m);
		Assert.Equal(1f, m.Value.Motion);
		Assert.True(AiPartialVerifier.Passes(m.Value), m.ToString());
	}

	[Fact]
	public void AStillPictureAgainstTheSameRoomWithPeople_IsNotAClip() {
		var videos = new Videos()
			.Add("source", 180, t => Room(1, 1, t))
			.Add("still", 30, _ => Room(1, 1, 60));

		var m = videos.Measure("source", "still", 60);

		Assert.NotNull(m);
		Assert.False(AiPartialVerifier.Passes(m.Value), m.ToString());
	}

	[Fact]
	public void AnotherScene_IsGivenUpAfterTheFirstLook() {
		var videos = new Videos()
			.Add("source", 180, t => Room(1, 1, t))
			.Add("other", 30, t => Room(7, 2, t));

		var m = videos.Measure("source", "other", 60);

		Assert.NotNull(m);
		Assert.Equal(0, m.Value.Frames);
		Assert.False(AiPartialVerifier.Passes(m.Value), m.ToString());
		Assert.InRange(videos.Embedded, 1, 40); // the 8 check frames alone would be 64
	}

	[Fact]
	public void DarkFramesProveNothing() {
		static byte[] Dark() => new byte[Side * Side * 3];
		var videos = new Videos()
			.Add("source", 180, _ => Dark())
			.Add("dark", 30, _ => Dark())
			// Only its first second is bright enough to compare.
			.Add("fades", 30, t => t < 1 ? Room(1, 1, 60 + t) : Dark());

		Assert.Null(videos.Measure("source", "dark", 60));
		Assert.Null(videos.Add("source", 180, t => Room(1, 1, t)).Measure("source", "fades", 60));
	}

	[Fact]
	public void AFileThatGivesNoFrames_IsNotConfirmed() {
		var verifier = new AiPartialVerifier(new Videos().Embed, (_, _, _, _, _) => new List<byte[]>());

		Assert.Null(verifier.Measure("source", 180, "clip", 30, 60, 8));
	}

	[Fact]
	public void Stopping_EndsTheMeasurement() {
		var videos = new Videos()
			.Add("source", 180, t => Room(1, 1, t))
			.Add("clip", 30, t => Room(1, 1, 60 + t));

		Assert.Throws<OperationCanceledException>(() => videos.Measure("source", "clip", 60, token: new CancellationToken(true)));
	}
}
