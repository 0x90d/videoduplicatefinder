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
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Web.Services {
	/// <summary>
	/// What the compare window plays. Like the pictures (<see cref="ThumbnailEndpoints"/>), only
	/// files of the current results are served. Nothing is written to the disk.
	/// </summary>
	internal static class PlaybackEndpoints {
		/// <summary>A file on a drive that has gone away: FFmpeg never answers.</summary>
		static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);
		/// <summary>The page stops a stream long before this. It is for a page that is gone without a word.</summary>
		static readonly TimeSpan WriteTimeout = TimeSpan.FromMinutes(10);

		/// <summary>The file as it is. The browser asks for the parts it needs.</summary>
		public static async Task File(HttpContext ctx, ScanService scan) {
			if (!TryFindFile(ctx, scan, out var item)) return;
			if (Playback.ContainerOf(item) is not { } type) { ctx.Response.StatusCode = 415; return; }
			AllowSlowReaders(ctx);
			// Shared with everyone: a file that is being watched can still be moved and deleted.
			FileStream stream;
			try {
				stream = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				Logger.Instance.Warn($"Cannot open '{item.Path}' for playback: {e.Message}");
				ctx.Response.StatusCode = 404;
				return;
			}
			await Results.Stream(stream, type, lastModified: System.IO.File.GetLastWriteTimeUtc(item.Path), enableRangeProcessing: true).ExecuteAsync(ctx);
		}

		/// <summary>The file from second "from" on, repacked or converted while it is read.</summary>
		public static async Task Stream(HttpContext ctx, ScanService scan, WebSettingsService webSettings) {
			if (!TryFindFile(ctx, scan, out var item)) return;
			bool convert = ctx.Request.Query["how"] == "convert";
			if (convert && !webSettings.ConvertForPlayback) { ctx.Response.StatusCode = 403; return; }
			if (FfmpegEngine.FFmpegPath.Length == 0) { ctx.Response.StatusCode = 503; return; }
			if (!double.TryParse(ctx.Request.Query["from"], NumberStyles.Float, CultureInfo.InvariantCulture, out double from) || !double.IsFinite(from))
				from = 0;
			from = Math.Clamp(from, 0, Math.Max(0, item.Duration.TotalSeconds));
			AllowSlowReaders(ctx);

			var psi = new ProcessStartInfo {
				FileName = FfmpegEngine.FFmpegPath,
				WorkingDirectory = Path.GetDirectoryName(FfmpegEngine.FFmpegPath)!,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
			};
			foreach (string arg in Playback.Arguments(item, from, convert)) psi.ArgumentList.Add(arg);
			FFToolsUtils.DieWithVdf(psi);

			using var process = new Process { StartInfo = psi };
			var errors = new Queue<string>();
			process.ErrorDataReceived += (_, e) => {
				if (string.IsNullOrEmpty(e.Data)) return;
				lock (errors) {
					errors.Enqueue(e.Data);
					if (errors.Count > 10) errors.Dequeue();
				}
			};
			using var ended = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
			try {
				process.Start();
				process.BeginErrorReadLine();
				// Ends a read that is waiting, too.
				using var killing = ended.Token.Register(() => Kill(process));
				var source = process.StandardOutput.BaseStream;

				// Nothing is answered before FFmpeg has: the type depends on it, and so does whether there is a video at all.
				var buffer = new byte[1 << 16];
				int filled = 0, read;
				string? type = null;
				ended.CancelAfter(ReadTimeout);
				while ((read = await source.ReadAsync(buffer.AsMemory(filled))) > 0) {
					filled += read;
					if (Mp4Header.Length(buffer.AsSpan(0, filled)) is > 0 and int length) {
						type = Mp4Header.ContentType(buffer.AsSpan(0, length));
						break;
					}
					if (filled == buffer.Length) {
						if (filled >= 1 << 22) break;
						Array.Resize(ref buffer, filled * 2);
					}
				}
				if (type == null) {
					if (!ctx.RequestAborted.IsCancellationRequested) {
						Log("cannot be played");
						ctx.Response.StatusCode = 500;
					}
					return;
				}

				ctx.Response.ContentType = type;
				ctx.Response.Headers.CacheControl = "no-store";
				ctx.Response.Headers["X-Accel-Buffering"] = "no"; // nginx would collect the stream first
				do {
					ended.CancelAfter(WriteTimeout);
					await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, filled), ended.Token);
					await ctx.Response.Body.FlushAsync(ended.Token);
					ended.CancelAfter(ReadTimeout);
				} while ((filled = await source.ReadAsync(buffer)) > 0);
				if (!ended.IsCancellationRequested) {
					process.WaitForExit(2000);
					if (process.HasExited && process.ExitCode != 0) Log("could not be read to its end");
				}
			}
			catch (OperationCanceledException) { } // the page has what it wanted
			catch (Exception e) when (ended.IsCancellationRequested && e is IOException or ObjectDisposedException) { }
			finally {
				Kill(process);
				// Kill only asks for it: until FFmpeg has ended, Windows lets nobody move or delete the file.
				// Unlike WaitForExit this also waits for the end of its messages, so for one behind a launcher.
				using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
				try { await process.WaitForExitAsync(limit.Token); }
				catch (Exception e) when (e is OperationCanceledException or InvalidOperationException) { } // still there, or never started
			}

			void Log(string what) {
				lock (errors)
					Logger.Instance.Warn($"'{item.Path}' {what} ({(convert ? "converted" : "repacked")}):{Environment.NewLine}{string.Join(Environment.NewLine, errors)}");
			}
		}

		static void Kill(Process process) {
			// With what it started: Chocolatey's ffmpeg.exe is a launcher, and FFmpeg itself goes on without it.
			try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
			catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { } // never started, or just ended
		}

		/// <summary>The player reads some seconds ahead and then waits, which Kestrel takes for a dead connection.</summary>
		static void AllowSlowReaders(HttpContext ctx) {
			if (ctx.Features.Get<IHttpMinResponseDataRateFeature>() is { } rate) rate.MinDataRate = null;
		}

		static bool TryFindFile(HttpContext ctx, ScanService scan, out DuplicateItem item) {
			if (!ThumbnailEndpoints.TryFindItem(ctx, scan, out item)) return false;
			if (!item.IsImage && System.IO.File.Exists(item.Path)) return true;
			ctx.Response.StatusCode = 404;
			return false;
		}
	}
}
