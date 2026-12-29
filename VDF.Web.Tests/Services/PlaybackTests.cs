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

using System.Buffers.Binary;
using System.Text;
using Microsoft.AspNetCore.Http;
using VDF.Core;
using VDF.Core.ViewModels;
using VDF.Web.Services;

namespace VDF.Web.Tests.Services;

public sealed class PlaybackTests {
	static DuplicateItem Video(string name, string? video, string? sound, string size = "1920x1080", double seconds = 60) => new() {
		Path = Path.Combine(Path.GetTempPath(), name), Format = video, AudioFormat = sound, FrameSize = size, Duration = TimeSpan.FromSeconds(seconds), Fps = 25,
	};

	[Theory]
	[InlineData("a.mp4", "h264", "aac", "file,repack,convert")]
	[InlineData("a.MOV", "h264", null, "file,repack,convert")]
	[InlineData("a.webm", "vp9", "opus", "file,repack,convert")]
	[InlineData("a.webm", "vp8", "vorbis", "file,convert")]
	[InlineData("a.mkv", "h264", "aac", "repack,convert")]
	[InlineData("a.ts", "hevc", "ac3", "repack,convert")]
	[InlineData("a.avi", "h264", "mp3", "convert")] // no usable times
	[InlineData("a.avi", "mpeg4", "mp3", "convert")]
	[InlineData("a.mp4", "h264", "pcm_s16le", "repack,convert")] // played as it is, it would be silent
	[InlineData("a.mp4", null, null, "convert")]
	public void Methods_BestFirst(string name, string? video, string? sound, string expected) {
		Assert.Equal(expected, string.Join(',', Playback.MethodsFor(Video(name, video, sound), convert: true).Select(m => m.How)));
		Assert.DoesNotContain(Playback.MethodsFor(Video(name, video, sound), convert: false), m => m.How == "convert");
	}

	[Theory]
	[InlineData("a.mkv", "aac", "Plays repacked, without loss")]
	[InlineData("a.mkv", null, "Plays repacked, without loss")]
	[InlineData("a.mkv", "ac3", "Plays repacked, only the sound is converted")]
	[InlineData("a.ts", "aac", "Plays repacked, only the sound is converted")]
	public void Repacking_SaysWhatHappensToTheSound(string name, string? sound, string expected) {
		var item = Video(name, "h264", sound);
		Assert.Equal(expected, Playback.MethodsFor(item, false).Single().Text);
		// ...and does what it says.
		bool copied = Playback.Arguments(item, 0, convert: false) is var args && args[args.IndexOf("-c:a") + 1] == "copy";
		Assert.Equal(expected.Contains("sound"), sound != null && !copied);
	}

	[Theory]
	[InlineData("3840x2160", "720p")]
	[InlineData("1080x1920", "720p")]
	[InlineData("640x360", "360p")]
	[InlineData(null, "720p")]
	public void Converting_NeverEnlarges(string? size, string expected) =>
		Assert.EndsWith(expected, Playback.MethodsFor(Video("a.avi", "mpeg4", null, size!), true).Single().Text);

	[Fact]
	public void Types_NameTheSoundOnlyWhenThereIsSome() {
		Assert.Equal("video/mp4; codecs=\"avc1.640028, mp4a.40.2\"", Playback.MethodsFor(Video("a.mp4", "h264", "aac"), true)[0].Type);
		Assert.Equal("video/mp4; codecs=\"avc1.640028\"", Playback.MethodsFor(Video("a.mp4", "h264", null), true)[0].Type);
	}

	[Fact]
	public void Pair_OfTwoCopies_StartsBothAtZero() {
		var pair = Playback.Pair(Video("a.mp4", "h264", null, seconds: 100), Video("b.mp4", "h264", null, seconds: 120), new Settings { ThumbnailCount = 3 }, true);

		Assert.Equal((0, 0, false, 1), (pair.A.Offset, pair.B.Offset, pair.Clip, pair.Frame));
		// The scan compared the same relative position, which is not the same second here.
		Assert.Equal([(25, 25, 30), (50, 50, 60), (75, 75, 90)], pair.Frames.Select(f => ((int)f.At, (int)f.A, (int)f.B)));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Pair_WithAPartialClip_PutsItWhereItBelongs(bool clipFirst) {
		var source = Video("source.mp4", "h264", null, seconds: 600);
		var clip = Video("clip.mp4", "h264", null, seconds: 60);
		clip.Flags = DuplicateFlags.PartialClip;
		clip.PartialClipOffset = TimeSpan.FromSeconds(42);

		var pair = clipFirst ? Playback.Pair(clip, source, new Settings(), true) : Playback.Pair(source, clip, new Settings(), true);

		var (atSource, atClip) = clipFirst ? (pair.B, pair.A) : (pair.A, pair.B);
		Assert.Equal((0, 42, true), (atSource.Offset, atClip.Offset, pair.Clip));
		var middle = pair.Frames[pair.Frame];
		Assert.Equal((72, clipFirst ? 30 : 72, clipFirst ? 72 : 30), ((int)middle.At, (int)middle.A, (int)middle.B));
	}

	[Fact]
	public void Pair_OfTwoClipsOfOneSource_LeavesOutWhatBothMiss() {
		var one = Video("one.mp4", "h264", null, seconds: 60);
		var two = Video("two.mp4", "h264", null, seconds: 60);
		one.Flags = two.Flags = DuplicateFlags.PartialClip;
		(one.PartialClipOffset, two.PartialClipOffset) = (TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(320));

		var pair = Playback.Pair(one, two, new Settings(), true);
		Assert.Equal((0, 20), (pair.A.Offset, pair.B.Offset));
		Assert.All(pair.Frames, f => Assert.Equal(f.A, f.B + 20, 3));

		// Nothing in common: nothing to line up.
		two.PartialClipOffset = TimeSpan.FromSeconds(500);
		pair = Playback.Pair(one, two, new Settings(), true);
		Assert.Equal((0, 0, false), (pair.A.Offset, pair.B.Offset, pair.Clip));
	}

	[Fact]
	public void Pair_WithoutAFrameRate_HasAUsableOne() {
		var item = Video("a.mp4", "h264", null);
		item.Fps = float.NaN; // JSON has no NaN: the window would not open
		Assert.Equal(25, Playback.Pair(item, item, new Settings(), true).A.Fps);
	}

	[Fact]
	public void Arguments_StartEarlierWhereASeekIsNotExact() {
		static string From(DuplicateItem item, double from) { var a = Playback.Arguments(item, from, true); return a[a.IndexOf("-ss") + 1]; }
		Assert.Equal("33.25", From(Video("a.mkv", "h264", null), 33.25));
		Assert.Equal("28.25", From(Video("a.ts", "h264", null), 33.25));
		Assert.Equal("0", From(Video("a.ts", "h264", null), 3));
	}

	// === What the server says about a stream ===

	static byte[] Box(string type, params byte[][] content) {
		var body = content.SelectMany(c => c).ToArray();
		var box = new byte[8 + body.Length];
		BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
		Encoding.Latin1.GetBytes(type, box.AsSpan(4));
		body.CopyTo(box, 8);
		return box;
	}
	static byte[] Track(byte[] entry) => Box("trak", Box("tkhd", new byte[20]), Box("mdia", Box("minf", Box("stbl", Box("stsd", new byte[8], entry)))));
	static byte[] Header(params byte[][] entries) => [.. Box("ftyp", new byte[12]), .. Box("moov", [Box("mvhd", new byte[30]), .. entries.Select(Track)])];
	static byte[] Picture(string type, string details, string hex) => Box(type, new byte[78], Box("btrt", new byte[4]), Box(details, Convert.FromHexString(hex)));

	[Theory]
	[InlineData("avc1", "avcC", "0164001FFFE1", "avc1.64001F")]
	[InlineData("avc1", "avcC", "016E0028FFE1", "avc1.6E0028")] // 10 bit: some browsers cannot
	[InlineData("hvc1", "hvcC", "0101600000009000000000005D", "hvc1.1.6.L93.90")]
	[InlineData("hvc1", "hvcC", "0122200000009000000000009900", "hvc1.2.4.H153.90")]
	[InlineData("av01", "av1C", "81084C00", "av01.0.08M.10")]
	[InlineData("vp09", "vpcC", "010000000028820202", "vp09.00.40.08")]
	public void Mp4Header_NamesTheProfile(string type, string details, string hex, string expected) {
		var header = Header(Picture(type, details, hex), Box("mp4a", new byte[28]));
		Assert.Equal($"video/mp4; codecs=\"{expected},mp4a.40.2\"", Mp4Header.ContentType(header));
	}

	[Fact]
	public void Mp4Header_WaitsForAllOfIt() {
		var header = Header(Picture("avc1", "avcC", "0164001FFFE1"));
		byte[] stream = [.. header, .. Box("moof", new byte[50])];
		for (int n = 0; n < header.Length; n++) Assert.Equal(0, Mp4Header.Length(stream.AsSpan(0, n)));
		for (int n = header.Length; n <= stream.Length; n++) Assert.Equal(header.Length, Mp4Header.Length(stream.AsSpan(0, n)));
	}

	[Fact]
	public void Mp4Header_DoesNotGuess() {
		Assert.Null(Mp4Header.ContentType(Header(Box("mp4v", new byte[78]))));
		Assert.Null(Mp4Header.ContentType(Header()));
		Assert.Null(Mp4Header.ContentType(Header(Box("avc1", new byte[5]))));
		Assert.Equal(0, Mp4Header.Length("no video at all, but long enough"u8));
	}
}

[Collection("WebSettingsOverride")]
public sealed class PlaybackEndpointAccessTests : IDisposable {
	readonly WebTestFolder folder = new();
	readonly ScanService scan;
	readonly WebSettingsService settings;

	public PlaybackEndpointAccessTests() => (scan, settings) = folder.NewScan();
	public void Dispose() => folder.Dispose();

	string Add(string name, bool image = false) {
		string path = folder.In(name);
		File.WriteAllText(path, "0123456789");
		scan.Seed(new DuplicateItem { Path = path, Folder = folder.Root, IsImage = image, Duration = TimeSpan.FromSeconds(9), GroupId = Guid.NewGuid() });
		return path;
	}

	async Task<(int Status, string Body)> Get(Func<HttpContext, Task> endpoint, string path, string more = "", string? range = null) {
		var ctx = new DefaultHttpContext { RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(new Microsoft.Extensions.DependencyInjection.ServiceCollection())) };
		ctx.Request.Method = "GET";
		ctx.Request.QueryString = new QueryString("?path=" + Uri.EscapeDataString(path) + more);
		if (range != null) ctx.Request.Headers.Range = range;
		var body = new MemoryStream();
		ctx.Response.Body = body;
		await endpoint(ctx);
		return (ctx.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
	}

	[Fact]
	public async Task OnlyVideosOfTheResultsAreServed() {
		string secret = folder.In("secret.mp4");
		File.WriteAllText(secret, "not a result");
		string gone = Add("gone.mp4"), picture = Add("picture.jpg", image: true);
		File.Delete(gone);

		foreach (string path in new[] { secret, gone, picture }) {
			Assert.Equal((404, ""), await Get(c => PlaybackEndpoints.File(c, scan), path));
			Assert.Equal((404, ""), await Get(c => PlaybackEndpoints.Stream(c, scan, settings), path));
		}
		Assert.Equal(415, (await Get(c => PlaybackEndpoints.File(c, scan), Add("old.avi"))).Status);
	}

	[Fact]
	public async Task File_SendsThePartTheBrowserAsksFor() {
		string path = Add("a.mp4");
		Assert.Equal((200, "0123456789"), await Get(c => PlaybackEndpoints.File(c, scan), path));
		Assert.Equal((206, "234"), await Get(c => PlaybackEndpoints.File(c, scan), path, range: "bytes=2-4"));
	}

	[Fact]
	public async Task Stream_DoesNotConvertWhenThatIsTurnedOff() {
		settings.ConvertForPlayback = false;
		Assert.Equal((403, ""), await Get(c => PlaybackEndpoints.Stream(c, scan, settings), Add("a.avi"), "&how=convert"));
	}
}
