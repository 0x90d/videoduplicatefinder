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

using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using VDF.Core.ViewModels;
using VDF.GUI.ViewModels;

namespace VDF.GUI.HeadlessTests;

/// <summary>How the comparer loads and keeps the frames of a video (#931).</summary>
public class ComparerFrameLoadingTests {

	static readonly PixelSize FrameSize = new(64, 36);

	/// <summary>The real loading code; only the FFmpeg call behind it is replaced.</summary>
	sealed class Video(Func<TimeSpan, bool>? readable = null) : LargeThumbnailDuplicateItem(new DuplicateItemVM(new DuplicateItem {
		Path = @"Z:\does\not\exist\clip.mp4", GroupId = Guid.NewGuid(), IsImage = false, Fps = 25, Duration = TimeSpan.FromSeconds(60),
		ThumbnailTimestamps = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30)],
	})) {
		public int Grabs;
		protected override Bitmap? GrabFrame(TimeSpan position) {
			Interlocked.Increment(ref Grabs);
			return readable?.Invoke(position) == false ? null
				: new WriteableBitmap(FrameSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
		}
	}

	[Fact]
	public Task ThePanePicture_IsTheFirstFrame_NotAStripOfAllOfThem() => HeadlessUi.Run(() => {
		var video = new Video();
		video.LoadThumbnail();

		Assert.Equal(3, video.Frames.Count);
		Assert.Same(video.Frames[0], video.Thumbnail);
		Assert.Equal(FrameSize, video.Thumbnail!.PixelSize);
		return Task.CompletedTask;
	});

	[Fact]
	public Task AnUnreadableFrame_IsLeftOut() => HeadlessUi.Run(() => {
		var video = new Video(position => position != TimeSpan.FromSeconds(10));
		video.LoadThumbnail();

		Assert.Equal(2, video.Frames.Count);
		Assert.Same(video.Frames[0], video.Thumbnail);
		return Task.CompletedTask;
	});

	[Fact]
	public Task NoReadableFrame_CountsAsFailed() => HeadlessUi.Run(() => {
		var video = new Video(_ => false);
		video.LoadThumbnail();

		Assert.Empty(video.Frames);
		Assert.Null(video.Thumbnail); // what the retry goes by
		Assert.False(video.IsLoadingThumbnail);
		return Task.CompletedTask;
	});

	// After a cancel the window reads the frames while a stranded worker is still adding some.
	[Fact]
	public Task FramesBeingRead_DoNotChangeUnderTheReader() => HeadlessUi.Run(() => {
		var video = new Video();
		video.LoadThumbnail();

		int read = 0;
		foreach (var _ in video.Frames) {
			video.LoadThumbnail();
			read++;
		}
		Assert.Equal(3, read);
		return Task.CompletedTask;
	});

	[Fact]
	public Task ASteppedFrame_IsReadOnce_AndFoundAgain() => HeadlessUi.Run(() => {
		var video = new Video();
		video.LoadThumbnail();
		Assert.Null(video.GetCachedOffsetFrame(1, 2));

		var stepped = video.ExtractFrameAtOffset(1, 2);
		Assert.NotNull(stepped);
		Assert.Same(stepped, video.ExtractFrameAtOffset(1, 2));
		Assert.Same(stepped, video.GetCachedOffsetFrame(1, 2));
		Assert.Equal(4, video.Grabs);
		return Task.CompletedTask;
	});
}
