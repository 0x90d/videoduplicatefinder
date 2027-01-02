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
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using VDF.GUI.Utils;

namespace VDF.GUI.Tests;

public class SleepPreventionTests {
	/// <summary>The system's own tool lists the request while it holds, and no longer once it ended.</summary>
	[Fact]
	public void Start_HoldsUntilDisposed() {
		string reason = $"VDF test {Guid.NewGuid():N}";
		(string, string)? tool = OperatingSystem.IsMacOS() ? ("pmset", "-g assertions")
			: OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess ? ("powercfg", "/requests")
			: null;
		if (tool is not var (file, arguments)) return; // no tool, or one that needs an administrator

		using (SleepPrevention.Start(reason))
			Assert.Contains(reason, Run(file, arguments));
		Assert.DoesNotContain(reason, Run(file, arguments));
	}

	static string Run(string file, string arguments) {
		using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true })!;
		string output = process.StandardOutput.ReadToEnd();
		process.WaitForExit();
		return output;
	}

	/// <summary>
	/// What the desktop portal is asked on Linux, and that the connection stays open until the end:
	/// the portal drops the request with it. A stand-in for the session bus takes the call.
	/// </summary>
	[Fact]
	public async Task Linux_AsksThePortalAndKeepsTheConnectionOpen() {
		string path = Path.Combine(Path.GetTempPath(), $"vdf-{Guid.NewGuid():N}"[..16]);
		using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
		listener.Bind(new UnixDomainSocketEndPoint(path));
		listener.Listen();
		try {
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
			IDisposable hold = SleepPrevention.StartLinux($"unix:path={path}", "a reason");
			using var stream = new NetworkStream(await listener.AcceptAsync(timeout.Token), ownsSocket: true);
			await LogIn(stream, timeout.Token);

			Assert.Contains("Hello", await ReadCall(stream, timeout.Token));
			await Answer(stream, 's', ":1.1", timeout.Token);
			string call = await ReadCall(stream, timeout.Token);
			Assert.Contains("org.freedesktop.portal.Inhibit", call);
			Assert.Contains("a reason", call);
			// The body: an empty string (length 0, terminator, padding), then the flag for suspend.
			Assert.Contains("\0\0\0\0\0\0\0\0\u0004\0\0\0", call);
			await Answer(stream, 'o', "/request", timeout.Token);

			Task closed = ReadUntilClosed(stream, timeout.Token);
			await Task.Delay(200);
			Assert.False(closed.IsCompleted);
			hold.Dispose();
			await closed;
		}
		finally {
			File.Delete(path);
		}
	}

	[Fact]
	public async Task Linux_WithoutABus_CanStillBeEnded() {
		IDisposable hold = SleepPrevention.StartLinux($"unix:path={Path.Combine(Path.GetTempPath(), "vdf-no-bus")}", "a reason");
		await Task.Delay(200); // the failure closes the connection on its own
		hold.Dispose();
	}

	uint serial;

	static async Task LogIn(Stream stream, CancellationToken ct) {
		while (true) {
			var line = new StringBuilder();
			var one = new byte[1];
			while (!line.ToString().EndsWith("\r\n")) {
				await stream.ReadExactlyAsync(one, ct);
				line.Append((char)one[0]);
			}
			string command = line.ToString().Trim('\0', '\r', '\n');
			if (command == "BEGIN") return;
			string answer = command.StartsWith("AUTH") ? $"OK {Guid.NewGuid():N}\r\n" : "ERROR\r\n";
			await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), ct);
		}
	}

	static async Task ReadUntilClosed(Stream stream, CancellationToken ct) {
		try {
			Assert.Equal(0, await stream.ReadAsync(new byte[1], ct));
		}
		catch (IOException) { } // Windows reports the closed connection as a reset
	}

	/// <summary>The whole message as text, one character per byte.</summary>
	async Task<string> ReadCall(Stream stream, CancellationToken ct) {
		var header = new byte[16];
		await stream.ReadExactlyAsync(header, ct);
		Assert.Equal((byte)'l', header[0]); // little endian
		int body = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
		serial = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
		int fields = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
		var rest = new byte[(fields + 7) / 8 * 8 + body];
		await stream.ReadExactlyAsync(rest, ct);
		return Encoding.Latin1.GetString(rest);
	}

	/// <summary>A method return with one string or object path, to the call read last.</summary>
	async Task Answer(Stream stream, char type, string value, CancellationToken ct) {
		var message = new MemoryStream();
		var writer = new BinaryWriter(message);
		writer.Write("l\u0002\u0001\u0001"u8);
		writer.Write(4 + value.Length + 1);
		writer.Write(1u);
		writer.Write(15);
		writer.Write("\u0005\u0001u\0"u8);
		writer.Write(serial);
		writer.Write("\b\u0001g\0\u0001"u8);
		writer.Write((byte)type);
		writer.Write((short)0); // end of the signature, padding
		writer.Write(value.Length);
		writer.Write(Encoding.ASCII.GetBytes(value + '\0'));
		await stream.WriteAsync(message.ToArray(), ct);
	}
}
