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

using VDF.GUI.Data;

namespace VDF.GUI.Tests;

/// <summary>#999: the data an earlier version kept inside the Mac app is copied out of it once.</summary>
public class MacAppDataTests : IDisposable {
	static readonly DateTime Old = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), New = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
	const string Db = "ScannedFiles.db", TempDb = "ScannedFiles_new.db", Cache = "PartialClipCache.bin", Marks = "BlacklistedGroups.json", Settings = "Settings.json";

	readonly string root = Directory.CreateTempSubdirectory("vdf-app-data-").FullName;
	readonly string state, settings, app;
	string? otherInstance;

	public MacAppDataTests() {
		state = Directory.CreateDirectory(Path.Combine(root, "Application Support")).FullName;
		settings = Directory.CreateDirectory(Path.Combine(root, "Preferences")).FullName;
		app = MakeApp(root, "VDF.app");
	}
	public void Dispose() => Directory.Delete(root, recursive: true);

	static string MakeApp(string folder, string name, string id = "com.test.vdf") {
		string programFolder = Directory.CreateDirectory(Path.Combine(folder, name, "Contents", "MacOS")).FullName;
		File.WriteAllText(Path.Combine(folder, name, "Contents", "Info.plist"), $"<key>CFBundleIdentifier</key>\n\t<string>{id}</string>");
		return programFolder;
	}

	static void Write(string folder, string name, string text, DateTime? time = null) {
		string path = Path.Combine(folder, name);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, text);
		File.SetLastWriteTimeUtc(path, time ?? Old);
	}

	static string? Read(params string[] path) => File.Exists(Path.Combine(path)) ? File.ReadAllText(Path.Combine(path)) : null;

	/// <summary>Every file below a folder with its content and date.</summary>
	static string[] Snapshot(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order()
		.Select(f => $"{f}|{File.GetLastWriteTimeUtc(f):O}|{File.ReadAllText(f)}").ToArray();

	MacAppData Create(params string[] sources) => new(state, settings, sources.Length > 0 ? sources : [app], () => otherInstance);

	string Marker => Path.Combine(state, MacAppData.MarkerName);
	string Previous => Path.Combine(state, MacAppData.PreviousName);

	void FillApp(DateTime time) {
		Write(app, Db, "app db", time);
		Write(app, Cache, "app cache", time);
		Write(app, Marks, "app marks", time);
		Write(app, Settings, "app settings", time);
		Write(app, Path.Combine("ai", "model.onnx"), "model", time);
		Write(app, "log.txt", "log", time);
		Write(app, "VDF.GUI", "program", time);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void FirstStart_CopiesEverything_AndLeavesTheAppAsItWas(bool canClone) {
		FillApp(New);
		string[] before = Snapshot(app);
		var data = Create();
		long reported = 0, total = 0;
		data.Progress = (d, t) => (reported, total) = (d, t);
		data.Clone = (from, to) => {
			if (canClone) File.Copy(from, to);
			return canClone;
		};

		var outcome = data.Run();

		Assert.Equal(new(MacAppData.Result.Copied, app), outcome);
		Assert.Equal("app db", Read(state, Db));
		Assert.Equal(New, File.GetLastWriteTimeUtc(Path.Combine(state, Db)));
		Assert.Equal("app cache", Read(state, Cache));
		Assert.Equal("app marks", Read(state, Marks));
		Assert.Equal("model", Read(state, "ai", "model.onnx"));
		Assert.Equal("app settings", Read(settings, Settings));
		Assert.Null(Read(state, "log.txt"));
		Assert.Null(Read(state, "VDF.GUI"));
		Assert.Equal(before, Snapshot(app));
		Assert.True(File.Exists(Marker));
		Assert.False(Directory.Exists(Path.Combine(state, MacAppData.CopiedName)));
		Assert.Equal(!canClone, total > 0);
		Assert.Equal(total, reported);
	}

	[Theory]
	[InlineData("PartialClipCache.interrupted.bin")]
	[InlineData("AudioFrames.bin")]
	public void FilesOfTheScanDatabase_AreCopiedWithIt(string name) {
		FillApp(New);
		Write(app, name, "app data", New);

		Create().Run();

		Assert.Equal("app data", Read(state, name));
	}

	[Fact]
	public void SecondStart_LeavesTheDataAlone_EvenWhenTheAppsIsNewer() {
		FillApp(Old);
		Create().Run();
		FillApp(New);
		File.Delete(Path.Combine(state, Db)); // the user's own decision

		Assert.Equal(MacAppData.Result.NothingToDo, Create().Run().Result);
		Assert.Null(Read(state, Db));
	}

	[Fact]
	public void NoData_WritesNothing() {
		Write(app, "VDF.GUI", "program");
		Assert.Equal(new(MacAppData.Result.NothingToDo), Create().Run());
		Assert.Empty(Directory.GetFileSystemEntries(state));
	}

	[Fact]
	public void NewerDatabaseInTheApp_Wins_AndTheOtherLibraryIsSetAside() {
		FillApp(New);
		Write(state, Db, "web db", Old);
		Write(state, TempDb, "web temp db", Old); // would be loaded in place of the copied one
		Write(state, "UnionEmbeddings.db", "web embeddings", Old);
		Write(state, "web-results.json", "web results", Old);
		Write(settings, Settings, "other settings", New.AddDays(9)); // saved at every exit, so says nothing

		var outcome = Create().Run();

		Assert.Equal(new(MacAppData.Result.Copied, app, true, Previous), outcome);
		Assert.Equal("app db", Read(state, Db));
		Assert.Null(Read(state, TempDb));
		Assert.Null(Read(state, "UnionEmbeddings.db"));
		Assert.Equal("app settings", Read(settings, Settings));
		Assert.Equal("web results", Read(state, "web-results.json"));
		Assert.Equal("web db", Read(Previous, Db));
		Assert.Equal("web temp db", Read(Previous, TempDb));
		Assert.Equal("web embeddings", Read(Previous, "UnionEmbeddings.db"));
		Assert.Equal("other settings", Read(Previous, Settings));
	}

	[Fact]
	public void OlderDatabaseInTheApp_IsKeptAside_AndOnlyWhatIsMissingIsTakenOver() {
		FillApp(Old);
		Write(state, Db, "current db", New);
		Write(settings, Settings, "current settings", Old);

		var outcome = Create().Run();

		Assert.Equal(new(MacAppData.Result.Copied, app, false, Previous), outcome);
		Assert.Equal("current db", Read(state, Db));
		Assert.Equal("current settings", Read(settings, Settings));
		Assert.Null(Read(state, Cache)); // belongs to the other database
		Assert.Equal("app marks", Read(state, Marks));
		Assert.Equal("model", Read(state, "ai", "model.onnx"));
		// The app may be replaced next, so its library has to be out of it.
		Assert.Equal("app db", Read(Previous, Db));
		Assert.Equal("app cache", Read(Previous, Cache));
		Assert.Equal("app settings", Read(Previous, Settings));
	}

	[Fact]
	public void MarksOfTheOtherLibrary_StayWhenTheAppHasNone() {
		Write(app, Db, "app db", New);
		Write(state, Marks, "web marks");
		Create().Run();
		Assert.Equal("web marks", Read(state, Marks));
	}

	[Fact]
	public void UnfinishedSave_CountsForTheAge_ButAnEmptyFileDoesNot() {
		Write(app, Db, "x", Old);
		Assert.Equal(Old, MacAppData.DatabaseTime(app));
		Write(app, TempDb, "", New);
		Assert.Equal(Old, MacAppData.DatabaseTime(app));
		Write(app, TempDb, "x", New);
		Assert.Equal(New, MacAppData.DatabaseTime(app));
		Assert.Null(MacAppData.DatabaseTime(state));
	}

	[Fact]
	public void SeveralApps_TheNewestDatabaseIsTaken_AndSettingsAloneDoNotHideIt() {
		Write(app, Settings, "just opened once", New);
		string older = MakeApp(root, "VDF 2.app"), newer = MakeApp(root, "VDF 3.app");
		Write(older, Db, "older", Old);
		Write(newer, Db, "newer", New);

		Assert.Equal(newer, Create(app, older, newer).Run().Source);
		Assert.Equal("newer", Read(state, Db));
	}

	[Fact]
	public void SettingsAlone_AreCopied() {
		Write(app, Settings, "app settings");
		Assert.Equal(new(MacAppData.Result.Copied, app, false), Create().Run());
		Assert.Equal("app settings", Read(settings, Settings));
	}

	[Fact]
	public void AnotherVdfRunning_NothingIsCopied_UntilItIsClosed() {
		FillApp(New);
		otherInstance = "VDF.Web";
		var outcome = Create().Run();
		Assert.Equal(MacAppData.Result.Failed, outcome.Result);
		Assert.Equal(app, outcome.Source);
		Assert.Empty(Directory.GetFileSystemEntries(state));

		otherInstance = null;
		Assert.Equal(MacAppData.Result.Copied, Create().Run().Result);
	}

	[Fact]
	public void NotEnoughSpace_FailsBeforeWriting_AndLeavesTheOtherLibraryInPlace() {
		FillApp(New);
		Write(state, Db, "web db", Old);
		var data = Create();
		data.Clone = (_, _) => false;
		data.FreeSpace = _ => 100 << 20; // the reserve alone

		Assert.Equal(MacAppData.Result.Failed, data.Run().Result);
		Assert.Equal("web db", Read(state, Db));
		Assert.Equal(new[] { Path.Combine(state, Db) }, Directory.GetFileSystemEntries(state));
	}

	/// <summary>Noticed only after the copy counts as finished, every start would end with the same error.</summary>
	[Fact]
	public void SettingsFolderNotWritable_FailsBeforeAnythingIsFinal_AndIsCopiedOnceItIs() {
		FillApp(New);
		Write(state, Db, "web db", Old);
		Directory.Delete(settings);

		var outcome = Create().Run();

		Assert.Equal((MacAppData.Result.Failed, app, true), (outcome.Result, outcome.Source, outcome.AppWon));
		Assert.Contains(settings, outcome.Error);
		Assert.Equal(new[] { Path.Combine(state, Db) }, Directory.GetFileSystemEntries(state));
		Assert.Equal("web db", Read(state, Db));

		Directory.CreateDirectory(settings);
		Assert.Equal(MacAppData.Result.Copied, Create().Run().Result);
		Assert.Equal("app settings", Read(settings, Settings));
	}

	[Fact]
	public void SettingsFolderNotWritable_DoesNotMatterWithoutSettings() {
		Write(app, Db, "app db", New);
		Directory.Delete(settings);
		Assert.Equal(MacAppData.Result.Copied, Create().Run().Result);
		Assert.Equal("app db", Read(state, Db));
	}

	[Fact]
	public void DataFolderNotUsable_NamesTheAppTheLibraryIsIn() {
		FillApp(New);
		string another = MakeApp(root, "VDF 2.app");
		Directory.Delete(state);

		var data = Create(another, app);
		var outcome = data.Run();

		Assert.Equal((MacAppData.Result.Failed, app, true), (outcome.Result, outcome.Source, outcome.AppWon));
		data.GoOnWithoutLibrary(app); // cannot be noted down there, which must not end in an error
	}

	/// <summary>Even the folder to copy to cannot be had: only the app with the library can be named.</summary>
	[Fact]
	public void NoFolderToCopyTo_NamesTheAppTheLibraryIsIn() {
		string another = MakeApp(root, "VDF 2.app");
		Assert.Equal(new(MacAppData.Result.Failed, Error: "denied"), MacAppData.NoFolder([another, app], "denied"));
		FillApp(New);
		Assert.Equal(new(MacAppData.Result.Failed, app, Error: "denied"), MacAppData.NoFolder([another, app], "denied"));

		using var inUse = new FileStream(Path.Combine(app, Settings), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
		Assert.Null(MacAppData.NoFolder([another, app], "denied").Source); // must not end in an error
	}

	[Fact]
	public void SourceChangedWhileCopying_Fails() {
		FillApp(New);
		var data = Create();
		data.Clone = (from, to) => {
			File.Copy(from, to);
			if (from.EndsWith(Db)) File.AppendAllText(from, "more");
			return true;
		};
		Assert.Equal(MacAppData.Result.Failed, data.Run().Result);
		Assert.Empty(Directory.GetFileSystemEntries(state));
	}

	[Fact]
	public void InterruptedCopy_StartsOver() {
		FillApp(New);
		Write(Path.Combine(state, MacAppData.CopyingName), Db, "half a d");
		Assert.Equal(MacAppData.Result.Copied, Create().Run().Result);
		Assert.Equal("app db", Read(state, Db));
	}

	/// <summary>Stops putting the files in place before each step in turn; the next start ends in the same state.</summary>
	[Fact]
	public void InterruptedWhilePuttingInPlace_IsFinishedByTheNextStart_WithoutTheApp() {
		string previous = Previous, copied = Path.Combine(state, MacAppData.CopiedName);
		var manifest = new MacAppData.Manifest(app, true, previous, [Db, TempDb]);
		for (int stop = 0; stop <= 3; stop++) {
			Write(copied, Db, "app db", New);
			Write(copied, Settings, "app settings", New);
			File.WriteAllText(Path.Combine(copied, MacAppData.MarkerName),
				System.Text.Json.JsonSerializer.Serialize(manifest, GuiJsonContext.Default.Manifest));
			Write(state, Db, "web db", Old);
			Write(state, TempDb, "web temp db", Old);
			if (stop >= 1) {
				Directory.CreateDirectory(previous);
				File.Move(Path.Combine(state, Db), Path.Combine(previous, Db));
			}
			if (stop >= 2)
				File.Move(Path.Combine(state, TempDb), Path.Combine(previous, TempDb));
			if (stop >= 3)
				File.Move(Path.Combine(copied, Db), Path.Combine(state, Db));

			Assert.Equal(new(MacAppData.Result.Copied, app, true, previous), Create(Path.Combine(root, "gone")).Run());
			Assert.Equal("app db", Read(state, Db));
			Assert.Null(Read(state, TempDb));
			Assert.Equal("app settings", Read(settings, Settings));
			Assert.Equal("web db", Read(previous, Db));
			Assert.Equal("web temp db", Read(previous, TempDb));

			Directory.Delete(previous, true);
			File.Delete(Marker);
			File.Delete(Path.Combine(state, Db));
		}
	}

	[Theory]
	[InlineData("")] // the disk lost power before it was written
	[InlineData("null")]
	public void UnreadableManifest_KeepsTheCopy_AndStartsOver(string manifest) {
		FillApp(New);
		Write(Path.Combine(state, MacAppData.CopiedName), Db, "copied db", New);
		Write(Path.Combine(state, MacAppData.CopiedName), MacAppData.MarkerName, manifest);

		Assert.Equal(MacAppData.Result.Copied, Create().Run().Result);
		Assert.Equal("app db", Read(state, Db));
		Assert.Equal("copied db", Read(Previous, Db));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void Failure_SaysWhoseLibraryIsTheCurrentOne(bool appIsNewer) {
		FillApp(appIsNewer ? New : Old);
		Write(state, Db, "web db", appIsNewer ? Old : New);
		otherInstance = "VDF.Web";
		var outcome = Create().Run();
		Assert.Equal((MacAppData.Result.Failed, appIsNewer), (outcome.Result, outcome.AppWon));
	}

	[Fact]
	public void Failure_WithNothingOutsideTheApp_LeavesTheAppsSettingsInUse() {
		Write(app, Settings, "app settings");
		otherInstance = "VDF.Web";
		Assert.True(Create().Run().AppWon);
	}

	[Fact]
	public void StartedWithoutTheLibrary_ItStillWinsNextTime() {
		FillApp(Old);
		otherInstance = "VDF.Web";
		var data = Create();
		Assert.Equal(MacAppData.Result.Failed, data.Run().Result);
		data.GoOnWithoutLibrary(app);
		Write(state, Db, "started without", New);

		otherInstance = null;
		Assert.Equal(new(MacAppData.Result.Copied, app, true, Previous), Create().Run());
		Assert.Equal("app db", Read(state, Db));
		Assert.Equal("started without", Read(Previous, Db));
		Assert.False(File.Exists(Path.Combine(state, MacAppData.SkippedName)));
	}

	[Fact]
	public void StartedWithoutTheLibrary_AnotherOldAppDoesNotWinLater() {
		FillApp(Old);
		otherInstance = "VDF.Web";
		var data = Create();
		data.Run();
		data.GoOnWithoutLibrary(app);
		Directory.Delete(app, true);
		Write(state, Db, "used since", New);
		string another = MakeApp(root, "VDF 2.app");
		Write(another, Db, "another", Old);

		otherInstance = null;
		Assert.False(Create(another).Run().AppWon);
		Assert.Equal("used since", Read(state, Db));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)] // its disk is not connected: the settings were saved when the app was last used
	public void SettingsWithACustomDatabaseFolder_AreNotPassedOver(bool connected) {
		string custom = Path.Combine(root, "other disk"), forgotten = MakeApp(root, "VDF 2.app");
		if (connected) Write(custom, Db, "custom db", New);
		string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["CustomDatabaseFolder"] = custom });
		Write(app, Settings, json, connected ? Old : New);
		Write(forgotten, Db, "forgotten", Old);
		Write(state, Db, "web db", Old);

		Assert.Equal(app, Create(app, forgotten).Run().Source);
		Assert.Equal(json, Read(settings, Settings));
		Assert.Equal("web db", Read(state, Db)); // the app has none to put there
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void DatabaseLeftInTheApp_BesideACustomFolder_OnlyReplacesAnOlderOne(bool leftoverIsNewer) {
		string custom = Path.Combine(root, "other disk");
		Write(custom, Db, "custom db", New.AddDays(9));
		string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["CustomDatabaseFolder"] = custom });
		Write(app, Settings, json);
		Write(app, Db, "leftover", leftoverIsNewer ? New : Old);
		Write(app, Cache, "leftover cache");
		Write(state, Db, "web db", leftoverIsNewer ? Old : New);

		Assert.Equal(new(MacAppData.Result.Copied, app, true, Previous), Create().Run());

		Assert.Equal(json, Read(settings, Settings));
		Assert.Equal(leftoverIsNewer ? "leftover" : "web db", Read(state, Db));
		Assert.Equal(leftoverIsNewer ? "web db" : "leftover", Read(Previous, Db));
		Assert.Equal("leftover cache", leftoverIsNewer ? Read(state, Cache) : Read(Previous, Cache));
	}

	[Fact]
	public void SavedLanguage_IsThatOfTheSettingsSavedLast() {
		Assert.Null(MacAppData.SavedLanguage([settings, app]));
		Write(settings, Settings, "{\"LanguageCode\":\"de\"}", Old);
		Write(app, Settings, "{\"LanguageCode\":\"fr\"}", New);
		Assert.Equal("fr", MacAppData.SavedLanguage([settings, app]));
		Write(app, Settings, "damaged", New);
		Assert.Equal("de", MacAppData.SavedLanguage([settings, app]));
		using var inUse = new FileStream(Path.Combine(settings, Settings), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
		Assert.Null(MacAppData.SavedLanguage([settings, app]));
	}

	[Fact]
	public void LinkedDatabase_IsCopiedByItsContent() {
		if (OperatingSystem.IsWindows()) return; // links need a privilege there
		Write(root, "elsewhere.db", "linked database", New);
		File.CreateSymbolicLink(Path.Combine(app, Db), Path.Combine(root, "elsewhere.db"));
		Assert.Equal(New, MacAppData.DatabaseTime(app));
		Assert.Equal(MacAppData.Result.Copied, Create().Run().Result);
		Assert.Equal("linked database", Read(state, Db));
		Assert.Null(new FileInfo(Path.Combine(state, Db)).LinkTarget);
	}

	[Fact]
	public async Task TwoStartsAtOnce_CopyOnce() {
		FillApp(New);
		var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Create().Run().Result)));
		Assert.Single(results, MacAppData.Result.Copied);
		Assert.Equal(3, results.Count(r => r == MacAppData.Result.NothingToDo));
		Assert.Equal("app db", Read(state, Db));
	}

	[Fact]
	public void FindApps_GoesByBundleId_NotByName() {
		string applications = Path.Combine(root, "Applications");
		string renamed = MakeApp(applications, "Video Duplicate Finder 2.app");
		MakeApp(applications, "VDF.app", "com.someone.else");
		string running = Path.Combine(root, "VDF.app");

		Assert.Equal(new[] { app, renamed }, MacAppData.FindApps(running, [applications, Path.Combine(root, "missing")]));
		Assert.Equal(new[] { renamed, app }, MacAppData.FindApps(Path.Combine(applications, "Video Duplicate Finder 2.app"), [applications, root]));
	}

	[Fact]
	public void FindApps_LeavesOutAnotherUsersApp() {
		if (OperatingSystem.IsWindows()) return;
		File.SetUnixFileMode(app, UnixFileMode.UserRead | UnixFileMode.UserExecute);
		try {
			Assert.Empty(MacAppData.FindApps(Path.Combine(root, "VDF.app"), []));
		}
		finally {
			File.SetUnixFileMode(app, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		}
	}

	[Fact]
	public void IsInsideApp() {
		Assert.True(MacAppData.IsInsideApp(app));
		Assert.True(MacAppData.IsInsideApp(Path.Combine(app, "data")));
		Assert.False(MacAppData.IsInsideApp(state));
		Assert.False(MacAppData.IsInsideApp(Directory.CreateDirectory(Path.Combine(root, "just a name.app", "data")).FullName));
		Assert.False(MacAppData.IsInsideApp(null));
		Assert.False(MacAppData.IsInsideApp(""));
	}
}
