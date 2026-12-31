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
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Threading;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.Utils;

namespace VDF.GUI.Views {
	/// <summary>Runs <see cref="MacAppData"/> at startup, and shows what the user has to know about it.</summary>
	internal static class MacAppDataCopy {
		/// <summary>To be shown once the main window is up.</summary>
		internal static readonly List<string> Messages = new();
		internal static string? LogText { get; private set; }

		/// <summary>
		/// Blocks until the data is in place: settings, log and database all look for their folder right
		/// after this, and the main window has to exist when the lifetime starts.
		/// </summary>
		internal static void Run(IClassicDesktopStyleApplicationLifetime desktop) {
			if (CoreUtils.MacApp is not { } app)
				return;
			// Closing a window shown here would end the app otherwise. The main window sets the same.
			desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
			List<string> sources = [];
			try {
				string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
				sources = MacAppData.FindApps(app, new[] { "/Applications", Path.Combine(home, "Applications") });
				Run(app, sources);
			}
			catch (Exception e) {
				// The Library folders cannot be used, for example: as before, the app's own folder can.
				CoreUtils.KeepDataInMacApp = true;
				Handle(MacAppData.NoFolder(sources, e.Message), null, app, string.Empty);
			}
		}

		static void Run(string app, List<string> sources) {
			string state = CoreUtils.GetDefaultStateFolder(), settings = CoreUtils.GetDefaultSettingsFolder();
			var data = new MacAppData(state, settings, sources, MacAppData.FindOtherInstance);

			// The settings are not loaded yet, and it is not decided which ones will be.
			App.Lang.CurrentLanguage = App.Lang.ToAvailableLanguage(
				MacAppData.SavedLanguage(sources.Prepend(settings)) ?? new SettingsFile().LanguageCode);

			var progress = new ProgressBar { IsIndeterminate = true };
			data.Progress = (done, total) => Dispatcher.UIThread.Post(() => {
				progress.IsIndeterminate = false;
				progress.Value = 100d * done / total;
			});
			Task<MacAppData.Outcome> copy = Task.Run(data.Run);
			if (!copy.Wait(500)) {
				Window window = CreateProgressWindow(progress);
				window.Show();
				PumpUntil(copy);
				window.Close();
			}
			Handle(copy.GetAwaiter().GetResult(), data, app, state);
		}

		static void Handle(MacAppData.Outcome outcome, MacAppData? data, string app, string state) {
			switch (outcome.Result) {
			case MacAppData.Result.Copied:
				LogText = $"Copied library and settings from {outcome.Source} to {state}";
				if (outcome.Previous != null)
					Messages.Add(TwoLibrariesText(outcome, state));
				break;
			case MacAppData.Result.Failed when !outcome.AppWon:
				LogText = $"The older library in {outcome.Source} could not be copied: {outcome.Error}";
				break;
			case MacAppData.Result.Failed when outcome.Source == null || outcome.Source == Path.Combine(app, "Contents", "MacOS"):
				CoreUtils.KeepDataInMacApp = true;
				Messages.Add(string.Format(App.Lang["MacData.KeptInApp"], outcome.Error));
				break;
			case MacAppData.Result.Failed:
				if (Ask(string.Format(App.Lang["MacData.NotCopied"], Bidi.Isolate(outcome.Source), outcome.Error), MessageBoxButtons.Yes | MessageBoxButtons.No) != MessageBoxButtons.Yes)
					Environment.Exit(0);
				data?.GoOnWithoutLibrary(outcome.Source);
				break;
			case MacAppData.Result.FailedAfterCommit:
				Ask(string.Format(App.Lang["MacData.NotFinished"], outcome.Error), MessageBoxButtons.Ok);
				Environment.Exit(1);
				break;
			}
		}

		internal static string TwoLibrariesText(MacAppData.Outcome outcome, string state) =>
			string.Format(App.Lang[outcome.AppWon ? "MacData.OlderSetAside" : "MacData.OlderInApp"],
				Bidi.Isolate(state), Bidi.Isolate(outcome.Previous!), Bidi.Isolate(outcome.Source!));

		// MessageBoxService waits for the main window, which does not exist yet.
		static MessageBoxButtons? Ask(string message, MessageBoxButtons buttons) {
			var box = new MessageBoxView(message, buttons) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
			var closed = new TaskCompletionSource();
			box.Closed += (_, _) => closed.SetResult();
			box.Show();
			PumpUntil(closed.Task);
			return box.Answer;
		}

		/// <summary>Keeps windows alive before the app's main loop has started.</summary>
		static void PumpUntil(Task task) {
			var frame = new DispatcherFrame();
			task.ContinueWith(_ => Dispatcher.UIThread.Post(() => frame.Continue = false), TaskScheduler.Default);
			Dispatcher.UIThread.PushFrame(frame);
		}

		internal static Window CreateProgressWindow(ProgressBar progress) {
			AutomationProperties.SetName(progress, App.Lang["MacData.Copying"]);
			var window = new Window {
				Title = "Video Duplicate Finder",
				Width = 420,
				SizeToContent = SizeToContent.Height,
				CanResize = false,
				WindowStartupLocation = WindowStartupLocation.CenterScreen,
				Content = new StackPanel {
					Margin = new Thickness(16),
					Spacing = 12,
					Children = { new TextBlock { Text = App.Lang["MacData.Copying"], TextWrapping = TextWrapping.Wrap }, progress },
				},
			};
			Appearance.Attach(window);
			return window;
		}
	}
}
