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
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI {
	public class App : Application {
		public static LanguageService Lang { get; } = new();

		public override void Initialize() {
			Lang.LoadLanguage("en");
			AvaloniaXamlLoader.Load(this);
		}

		public override void OnFrameworkInitializationCompleted() {
			if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
				// Crash logging must be wired BEFORE the window is constructed: an exception
				// escaping the MainWindow/MainWindowVM constructors used to terminate the
				// process without leaving any trace in log.txt (#830).
				AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
				Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
				TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
				MacAppDataCopy.Run(desktop);
				desktop.MainWindow = new MainWindow {
					DataContext = new MainWindowVM(),
				};
				CleanUpOnExit(desktop);
				AppDomain.CurrentDomain.ProcessExit += (_, __) => SafeCleanup();
			}

			base.OnFrameworkInitializationCompleted();
		}
		/// <summary>
		/// ShutdownRequested is only a question: when Windows shuts down, the main window refuses
		/// first to ask about saving, and the user may cancel the shutdown. The app then goes on
		/// and still needs its thumbnails and temporary files, so those go away at the real exit.
		/// Only the crash journal is cleared at once: Windows may end the process while the
		/// question is still open, and that is not a crash either (#861).
		/// </summary>
		internal static void CleanUpOnExit(IClassicDesktopStyleApplicationLifetime desktop) {
			desktop.ShutdownRequested += (_, _) => VDF.Core.Utils.ScanCrashJournal.ClearOnCleanShutdown();
			desktop.Exit += (_, _) => SafeCleanup();
		}
		static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e) {
			try {
				string detail = e.ExceptionObject is Exception ex ? ex.ToString() : e.ExceptionObject?.ToString() ?? "<null>";
				VDF.Core.Utils.Logger.Instance.Error($"FATAL: Unhandled exception (terminating={e.IsTerminating}): {detail}");
			}
			catch { /* never let logging failure mask the original crash */ }
			SafeCleanup();
		}
		static void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e) {
			try {
				VDF.Core.Utils.Logger.Instance.Error($"Unhandled dispatcher exception: {e.Exception}");
			}
			catch { /* never let logging failure mask the original error */ }
			// Keep the app alive so the user can save state and the log contains a stack trace.
			e.Handled = true;
		}
		static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e) {
			try {
				VDF.Core.Utils.Logger.Instance.Error($"Unobserved task exception: {e.Exception}");
			}
			catch { /* never let logging failure mask the original error */ }
			e.SetObserved();
		}
		static void SafeCleanup() {
			try {
				try { VDF.GUI.Utils.ThumbCacheHelpers.Provider?.Dispose(); }
				catch { /* ignore */ }
				VDF.GUI.Utils.ThumbCacheHelpers.Provider = null;

				try { TempExtractionManager.DisposeAll(); }
				catch { /* ignore */ }

				// This exit is not a native crash — files a scan still had in flight are
				// innocent and must not be quarantined at the next scan (#861).
				try { VDF.Core.Utils.ScanCrashJournal.ClearOnCleanShutdown(); }
				catch { /* ignore */ }
			}
			catch { /* last resort */ }
		}
	}
}
