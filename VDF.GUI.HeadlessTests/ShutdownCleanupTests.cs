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

using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using VDF.GUI.Data;
using VDF.GUI.Utils;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

public class ShutdownCleanupTests {
	/// <summary>
	/// Windows asks every app before it shuts down, and VDF first refuses, to ask about saving
	/// the results. The thumbnails and temporary files were already gone by then, so after a
	/// cancelled shutdown VDF went on without them. The real exit still has to remove them.
	/// </summary>
	[Fact]
	public Task CancelledSystemShutdown_KeepsThumbnailsUntilTheRealExit() => HeadlessUi.Run(() => {
		ThumbPack? before = ThumbCacheHelpers.Provider;
		string thumbnails = Path.Combine(Path.GetTempPath(), $"vdf_{Guid.NewGuid():N}");
		Directory.CreateDirectory(thumbnails);
		var temporary = TempExtractionManager.Register(new TempDir());
		var lifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
		Invoke(lifetime, "SubscribeGlobalEvents"); // the lifetime only knows windows shown after this
		var window = new Window();
		bool asking = true;
		window.Closing += (_, e) => e.Cancel = asking;
		try {
			ThumbCacheHelpers.Provider = ThumbPack.Open(thumbnails);
			ThumbCacheHelpers.Provider.AppendIfMissing("key", stream => stream.Write([1, 2, 3]));
			App.CleanUpOnExit(lifetime);
			lifetime.MainWindow = window;
			window.Show();
			HeadlessUi.Pump();

			// What Avalonia calls when Windows announces the shutdown.
			var question = new ShutdownRequestedEventArgs();
			Invoke(lifetime, "OnShutdownRequested", null, question);
			HeadlessUi.Pump();

			Assert.True(question.Cancel, "the window did not refuse, so this tests nothing");
			Assert.True(window.IsVisible);
			using (var stored = ThumbCacheHelpers.Provider?.OpenKey("key"))
				Assert.NotNull(stored);
			Assert.True(Directory.Exists(temporary.Path));

			// Only the event of the real exit: a full Shutdown() disturbs the session all tests
			// of this project share, and keyboard tests running after it fail.
			((Delegate)typeof(ClassicDesktopStyleApplicationLifetime)
				.GetField(nameof(lifetime.Exit), BindingFlags.Instance | BindingFlags.NonPublic)!
				.GetValue(lifetime)!).DynamicInvoke(lifetime, new ControlledApplicationLifetimeExitEventArgs(0));

			Assert.Null(ThumbCacheHelpers.Provider);
			Assert.False(Directory.Exists(temporary.Path));
		}
		finally {
			asking = false;
			window.Close();
			lifetime.Dispose();
			ThumbCacheHelpers.Provider?.Dispose();
			ThumbCacheHelpers.Provider = before;
			temporary.Dispose();
			Directory.Delete(thumbnails, recursive: true);
		}
	});

	static void Invoke<T>(T target, string method, params object?[] arguments) =>
		typeof(T)
			.GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(target, arguments);

	/// <summary>A scan can still be running or paused when the app is closed.</summary>
	[Fact]
	public Task ClosingTheApp_SavesTheScansProgress() => HeadlessUi.Run(() => {
		var (window, vm) = HeadlessUi.Shell();
		string settings = Path.Combine(Path.GetTempPath(), $"vdf_{Guid.NewGuid():N}.json");
		var hasExited = typeof(MainWindow).GetField("hasExited", BindingFlags.Instance | BindingFlags.NonPublic)!;
		int saves = 0;
		Action registered = vm.Scanner.BeginProgressSaves(() => saves++);
		SettingsFile.SetSettingsPath(settings); // closing saves them too
		try {
			// Not a full Shutdown(), see above.
			Invoke(window, "MainWindow_Exit", null, new ControlledApplicationLifetimeExitEventArgs(0));
			Assert.Equal(1, saves);
		}
		finally {
			SettingsFile.SetSettingsPath(null);
			vm.Scanner.FinishProgressSaves(registered, () => { });
			hasExited.SetValue(window, false);
			File.Delete(settings);
		}
	});
}
