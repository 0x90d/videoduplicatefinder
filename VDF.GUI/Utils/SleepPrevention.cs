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

using System.ComponentModel;
using System.Reactive.Disposables;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;
using VDF.Core.Utils;

namespace VDF.GUI.Utils;

/// <summary>
/// Asks the system not to go to sleep by itself. The display may still turn off, and the user can
/// still put the computer to sleep. A request also ends with the process, so a crash leaves none behind.
/// </summary>
static partial class SleepPrevention {

	/// <summary>
	/// Holds until the returned object is disposed. Never throws: where the system cannot be asked,
	/// the work goes on without it. The reason is shown by the system's own tools.
	/// </summary>
	public static IDisposable Start(string reason) {
		try {
			if (OperatingSystem.IsWindows()) return StartWindows(reason);
			if (OperatingSystem.IsMacOS()) return StartMac(reason);
			if (OperatingSystem.IsLinux() && DBusAddress.Session is { } bus) return StartLinux(bus, reason);
		}
		catch (Exception ex) {
			LogFailure(ex);
		}
		return Disposable.Empty;
	}

	static void LogFailure(Exception ex) => Logger.Instance.Info($"Could not keep the computer awake: {ex.Message}");

	// A power request, because SetThreadExecutionState belongs to the thread that called it.
	// Closing the handle ends the request.
	[SupportedOSPlatform("windows")]
	static SafeFileHandle StartWindows(string reason) {
		IntPtr text = Marshal.StringToHGlobalUni(reason);
		try {
			SafeFileHandle request = PowerCreateRequest(new ReasonContext { Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING, SimpleReasonString = text });
			if (!request.IsInvalid && PowerSetRequest(request, PowerRequestSystemRequired))
				return request;
			var error = new Win32Exception(Marshal.GetLastPInvokeError());
			request.Dispose();
			throw error;
		}
		finally {
			Marshal.FreeHGlobal(text);
		}
	}

	const uint POWER_REQUEST_CONTEXT_SIMPLE_STRING = 1;
	const int PowerRequestSystemRequired = 1;

	// REASON_CONTEXT. The string shares its place with a longer structure, hence the size.
	[StructLayout(LayoutKind.Sequential, Size = 32)]
	struct ReasonContext {
		public uint Version;
		public uint Flags;
		public IntPtr SimpleReasonString;
	}

	[LibraryImport("kernel32.dll", SetLastError = true)]
	private static partial SafeFileHandle PowerCreateRequest(in ReasonContext context);

	[LibraryImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static partial bool PowerSetRequest(SafeFileHandle request, int type);

	[SupportedOSPlatform("macos")]
	static IDisposable StartMac(string reason) {
		IntPtr type = CFStringCreateWithCString(IntPtr.Zero, "PreventUserIdleSystemSleep", kCFStringEncodingUTF8);
		IntPtr name = CFStringCreateWithCString(IntPtr.Zero, reason, kCFStringEncodingUTF8);
		try {
			int result = IOPMAssertionCreateWithName(type, kIOPMAssertionLevelOn, name, out uint assertion);
			if (result != 0)
				throw new InvalidOperationException($"IOPMAssertionCreateWithName returned 0x{result:X8}");
			return Disposable.Create(() => IOPMAssertionRelease(assertion));
		}
		finally {
			CFRelease(type);
			CFRelease(name);
		}
	}

	const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
	const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
	const uint kCFStringEncodingUTF8 = 0x08000100;
	const uint kIOPMAssertionLevelOn = 255;

	[LibraryImport(CoreFoundation, StringMarshalling = StringMarshalling.Utf8)]
	private static partial IntPtr CFStringCreateWithCString(IntPtr allocator, string text, uint encoding);

	[LibraryImport(CoreFoundation)]
	private static partial void CFRelease(IntPtr value);

	[LibraryImport(IOKit)]
	private static partial int IOPMAssertionCreateWithName(IntPtr type, uint level, IntPtr name, out uint assertion);

	[LibraryImport(IOKit)]
	private static partial int IOPMAssertionRelease(uint assertion);

	/// <summary>
	/// The desktop portal, which GNOME, KDE and Flatpak have in common. It keeps the request for as
	/// long as the connection that made it is open, so this one is not shared with anything else.
	/// </summary>
	internal static IDisposable StartLinux(string bus, string reason) {
		var connection = new DBusConnection(bus);
		bool ended = false;
		_ = Task.Run(async () => {
			try {
				await connection.ConnectAsync();
				await connection.CallMethodAsync(InhibitSuspend(connection, reason));
			}
			catch (Exception ex) {
				if (!Volatile.Read(ref ended)) // otherwise it was closed before the answer came
					LogFailure(ex);
				connection.Dispose();
			}
		});
		return Disposable.Create(() => {
			Volatile.Write(ref ended, true);
			connection.Dispose();
		});
	}

	static MessageBuffer InhibitSuspend(DBusConnection connection, string reason) {
		const uint suspend = 4;
		using MessageWriter message = connection.GetMessageWriter();
		message.WriteMethodCallHeader("org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop",
			"org.freedesktop.portal.Inhibit", "Inhibit", "sua{sv}");
		message.WriteString(string.Empty); // no parent window
		message.WriteUInt32(suspend);
		message.WriteDictionary(new Dictionary<string, VariantValue> { ["reason"] = reason });
		return message.CreateMessage();
	}
}
