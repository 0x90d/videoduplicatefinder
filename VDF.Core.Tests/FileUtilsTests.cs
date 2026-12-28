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

using VDF.Core.Utils;

namespace VDF.Core.Tests;

public class FileUtilsTests {
	[Fact]
	public void IsPathFFmpegSafe_Empty_True() =>
		Assert.True(FileUtils.IsPathFFmpegSafe(string.Empty));

	[Fact]
	public void IsPathFFmpegSafe_AsciiPath_True() =>
		Assert.True(FileUtils.IsPathFFmpegSafe(@"C:\videos\clip.mp4"));

	[Fact]
	public void IsPathFFmpegSafe_BmpNonAscii_True() {
		// U+2019 RIGHT SINGLE QUOTATION MARK — the curly apostrophe in "Y'all"
		string path = "C:\\videos\\Y’all.mp4";
		Assert.True(FileUtils.IsPathFFmpegSafe(path));
	}

	[Fact]
	public void IsPathFFmpegSafe_ValidSurrogatePair_True() {
		// U+1F49A GREEN HEART, encoded in UTF-16 as the surrogate pair D83D DC9A
		string path = "C:\\videos\\💚.mp4";
		Assert.True(FileUtils.IsPathFFmpegSafe(path));
	}

	[Fact]
	public void IsPathFFmpegSafe_TwoAdjacentValidPairs_True() {
		// U+1F49A GREEN HEART followed by U+1FAF6 HEART HANDS
		string path = "C:\\videos\\💚🫶.mp4";
		Assert.True(FileUtils.IsPathFFmpegSafe(path));
	}

	[Fact]
	public void IsPathFFmpegSafe_LoneHighSurrogate_False() {
		// U+D83D high surrogate without a following low surrogate
		string path = "C:\\videos\\bad\uD83D.mp4";
		Assert.False(FileUtils.IsPathFFmpegSafe(path));
	}

	[Fact]
	public void IsPathFFmpegSafe_LoneLowSurrogate_False() {
		// U+DC9A low surrogate without a preceding high surrogate
		string path = "C:\\videos\\bad\uDC9A.mp4";
		Assert.False(FileUtils.IsPathFFmpegSafe(path));
	}

	[Fact]
	public void IsPathFFmpegSafe_HighSurrogateFollowedByNonLow_False() {
		// High surrogate followed by an ASCII letter (not a low surrogate)
		string path = "C:\\videos\\bad\uD83DA.mp4";
		Assert.False(FileUtils.IsPathFFmpegSafe(path));
	}

	[Theory]
	[InlineData("C:\\pics\\photo.jpg")]
	[InlineData("C:\\pics\\photo.JPEG")]
	[InlineData("/home/user/pics/photo.png")]
	[InlineData("photo.webp")]
	[InlineData("scan.heic")]
	public void IsImageFile_ImageExtensions_True(string path) =>
		Assert.True(FileUtils.IsImageFile(path));

	[Theory]
	[InlineData("C:\\videos\\clip.mp4")]
	[InlineData("clip.mkv")]
	[InlineData("noextension")]
	[InlineData("archive.zip")]
	public void IsImageFile_NonImage_False(string path) =>
		Assert.False(FileUtils.IsImageFile(path));

	// AVCHD camcorder footage: same MPEG-TS container as .m2ts, camcorders name it
	// .MTS (uppercase on the card). Requested in discussion #766.
	[Theory]
	[InlineData(".mts")]
	[InlineData(".MTS")]
	[InlineData(".m2ts")]
	[InlineData(".ts")]
	public void IsVideoExtension_TransportStreamVariants_True(string extension) =>
		Assert.True(FileUtils.IsVideoExtension(extension));

	[Fact]
	public void GetFilesRecursive_FindsMtsFiles() {
		string dir = Path.Combine(Path.GetTempPath(), $"VDF.Test.{Guid.NewGuid():N}");
		Directory.CreateDirectory(dir);
		try {
			File.WriteAllBytes(Path.Combine(dir, "camcorder.MTS"), new byte[] { 0x47 });
			File.WriteAllBytes(Path.Combine(dir, "notes.txt"), new byte[] { 0x00 });
			var files = FileUtils.GetFilesRecursive(dir, ignoreReadonly: false, ignoreReparsePoints: false,
				recursive: true, includeImages: false, new List<string>(), CancellationToken.None);
			Assert.Equal("camcorder.MTS", Assert.Single(files).Name);
		}
		finally {
			Directory.Delete(dir, recursive: true);
		}
	}

	// ---- Subfolder attribute policy (#876): skips must stay policy-equivalent to the ----
	// ---- old AttributesToSkip behavior now that they are counted and logged instead. ----

	static string NewTempTree() {
		string dir = Path.Combine(Path.GetTempPath(), $"VDF.Test.{Guid.NewGuid():N}");
		Directory.CreateDirectory(dir);
		return dir;
	}

	static void DeleteTempTree(string dir) {
		// Clear ReadOnly/System attributes so cleanup never fails.
		foreach (string sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories))
			File.SetAttributes(sub, FileAttributes.Directory);
		Directory.Delete(dir, recursive: true);
	}

	static List<FileInfo> Scan(string dir, bool ignoreReadonly = false, bool ignoreReparsePoints = false) =>
		FileUtils.GetFilesRecursive(dir, ignoreReadonly, ignoreReparsePoints,
			recursive: true, includeImages: false, new List<string>(), CancellationToken.None);

	[Fact]
	public void GetFilesRecursive_RecursesIntoNestedSubfolders() {
		string dir = NewTempTree();
		try {
			Directory.CreateDirectory(Path.Combine(dir, "a", "b"));
			File.WriteAllBytes(Path.Combine(dir, "root.mp4"), new byte[] { 1 });
			File.WriteAllBytes(Path.Combine(dir, "a", "mid.mp4"), new byte[] { 1 });
			File.WriteAllBytes(Path.Combine(dir, "a", "b", "deep.mp4"), new byte[] { 1 });
			Assert.Equal(3, Scan(dir).Count);
		}
		finally {
			DeleteTempTree(dir);
		}
	}

	// Attribute rule for subfolders (#876): only Hidden AND System together marks a folder the
	// OS owns ($RECYCLE.BIN, System Volume Information). System alone is user content: Explorer
	// honours a folder's desktop.ini icon only with the read-only or system attribute, so whole
	// libraries get marked +S. Hidden alone has been scanned since 2021.

	[Fact]
	public void GetFilesRecursive_SystemOnlySubfolder_IsScanned() {
		if (!OperatingSystem.IsWindows()) return; // Windows attribute semantics
		string dir = NewTempTree();
		try {
			string showFolder = Path.Combine(dir, "show");
			Directory.CreateDirectory(showFolder);
			File.WriteAllBytes(Path.Combine(showFolder, "inside.mp4"), new byte[] { 1 });
			File.SetAttributes(showFolder, FileAttributes.Directory | FileAttributes.System);

			Assert.Equal("inside.mp4", Assert.Single(Scan(dir)).Name);
		}
		finally {
			DeleteTempTree(dir);
		}
	}

	[Fact]
	public void GetFilesRecursive_HiddenOnlySubfolder_IsScanned() {
		if (!OperatingSystem.IsWindows()) return;
		string dir = NewTempTree();
		try {
			string hiddenFolder = Path.Combine(dir, "hidden");
			Directory.CreateDirectory(hiddenFolder);
			File.WriteAllBytes(Path.Combine(hiddenFolder, "inside.mp4"), new byte[] { 1 });
			File.SetAttributes(hiddenFolder, FileAttributes.Directory | FileAttributes.Hidden);

			Assert.Single(Scan(dir));
		}
		finally {
			DeleteTempTree(dir);
		}
	}

	[Fact]
	public void GetFilesRecursive_HiddenSystemSubfolder_IsSkippedAndLogged_ButScannedWhenIncludedDirectly() {
		if (!OperatingSystem.IsWindows()) return;
		string dir = NewTempTree();
		var messages = new List<string>();
		void Handler(LogEntry entry) {
			lock (messages)
				if (entry.Message.Contains(dir)) messages.Add(entry.Message);
		}
		Logger.Instance.LogEntryAdded += Handler;
		try {
			string osFolder = Path.Combine(dir, "System Volume Information");
			Directory.CreateDirectory(osFolder);
			File.WriteAllBytes(Path.Combine(osFolder, "inside.mp4"), new byte[] { 1 });
			File.SetAttributes(osFolder, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);

			Assert.Empty(Scan(dir));
			string skipped;
			lock (messages)
				skipped = Assert.Single(messages);
			Assert.Contains("Skipped 1 subfolder(s)", skipped);
			Assert.Contains("1 hidden system folder(s)", skipped);
			// The starting folder's own attributes are never checked: explicitly included
			// folders are always scanned (adding a folder individually always works).
			Assert.Single(Scan(osFolder));
		}
		finally {
			Logger.Instance.LogEntryAdded -= Handler;
			DeleteTempTree(dir);
		}
	}

	[Fact]
	public void GetFilesRecursive_SystemAttributedFile_IsFound() {
		if (!OperatingSystem.IsWindows()) return;
		string dir = NewTempTree();
		string file = Path.Combine(dir, "marked.mp4");
		try {
			File.WriteAllBytes(file, new byte[] { 1 });
			File.SetAttributes(file, FileAttributes.System);

			Assert.Equal("marked.mp4", Assert.Single(Scan(dir)).Name);
		}
		finally {
			if (File.Exists(file))
				File.SetAttributes(file, FileAttributes.Normal);
			DeleteTempTree(dir);
		}
	}

	[Fact]
	public void GetFilesRecursive_ReadOnlySubfolder_SkippedOnlyWhenIgnoreReadonly() {
		if (!OperatingSystem.IsWindows()) return; // ReadOnly on directories is a Windows concept
		string dir = NewTempTree();
		try {
			string roFolder = Path.Combine(dir, "ro");
			Directory.CreateDirectory(roFolder);
			File.WriteAllBytes(Path.Combine(roFolder, "inside.mp4"), new byte[] { 1 });
			File.SetAttributes(roFolder, FileAttributes.Directory | FileAttributes.ReadOnly);

			Assert.Single(Scan(dir, ignoreReadonly: false));
			Assert.Empty(Scan(dir, ignoreReadonly: true));
		}
		finally {
			DeleteTempTree(dir);
		}
	}

	[Fact]
	public void GetFilesRecursive_SymlinkedSubfolder_SkippedWhenIgnoreReparsePoints_AndLogged() {
		if (OperatingSystem.IsWindows()) return; // symlinks need admin rights there; the junction test covers Windows
		string dir = NewTempTree();
		string target = NewTempTree();
		var messages = new List<string>();
		void Handler(LogEntry entry) {
			lock (messages)
				if (entry.Message.Contains(dir)) messages.Add(entry.Message);
		}
		Logger.Instance.LogEntryAdded += Handler;
		try {
			File.WriteAllBytes(Path.Combine(target, "inside.mp4"), new byte[] { 1 });
			Directory.CreateSymbolicLink(Path.Combine(dir, "link"), target);

			Assert.Single(Scan(dir, ignoreReparsePoints: false));
			Assert.Empty(Scan(dir, ignoreReparsePoints: true));
			// Skipped folders must be counted and logged, not silently dropped (#876).
			string skipped;
			lock (messages)
				skipped = Assert.Single(messages);
			Assert.Contains("Skipped 1 subfolder(s)", skipped);
		}
		finally {
			Logger.Instance.LogEntryAdded -= Handler;
			Directory.Delete(dir, recursive: true);
			Directory.Delete(target, recursive: true);
		}
	}

	[Fact]
	public void GetFilesRecursive_JunctionSubfolder_SkippedOnlyWhenIgnoreReparsePoints() {
		if (!OperatingSystem.IsWindows()) return; // junction creation
		string dir = NewTempTree();
		string target = NewTempTree();
		try {
			File.WriteAllBytes(Path.Combine(target, "inside.mp4"), new byte[] { 1 });
			string junction = Path.Combine(dir, "link");
			// Junctions need no admin rights, unlike symlinks.
			var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{target}\"") {
				CreateNoWindow = true,
				UseShellExecute = false,
			};
			using (var proc = System.Diagnostics.Process.Start(psi)!)
				proc.WaitForExit();
			if (!Directory.Exists(junction)) return; // couldn't create a junction here — nothing to assert

			Assert.Single(Scan(dir, ignoreReparsePoints: false));
			Assert.Empty(Scan(dir, ignoreReparsePoints: true));
		}
		finally {
			// Remove the junction itself first — recursive delete refuses to traverse it.
			string junction = Path.Combine(dir, "link");
			if (Directory.Exists(junction))
				Directory.Delete(junction, recursive: false);
			Directory.Delete(dir, recursive: true);
			DeleteTempTree(target);
		}
	}

	[Theory]
	[InlineData(true, -1, 8)]
	[InlineData(true, 4, 8)]
	[InlineData(true, 1, 1)] // "one file at a time"
	[InlineData(false, -1, 1)]
	public void FolderWalkParallelism_ReadsOneFolderAtATime_WhenAskedTo(bool network, int setting, int expected) =>
		Assert.Equal(expected, ScanEngine.FolderWalkParallelism(network, setting));

	[Fact]
	public void GetFilesRecursive_ParallelWalk_ReturnsSamePathsInSameOrderAsSingleThread() {
		string dir = NewTempTree();
		try {
			string[] extensions = { ".mp4", ".mkv", ".txt", ".jpg" };
			int n = 0;
			for (int a = 0; a < 4; a++)
				for (int b = 0; b < 4; b++)
					for (int c = 0; c < 3; c++) {
						string folder = Path.Combine(dir, $"a{a}", $"b{b}", $"c{c}");
						Directory.CreateDirectory(folder);
						for (int f = 0; f < 6; f++)
							File.WriteAllBytes(Path.Combine(folder, $"f{n++}{extensions[n % extensions.Length]}"), new byte[] { 1 });
					}
			string excluded = Path.Combine(dir, "a0", "skipme");
			Directory.CreateDirectory(excluded);
			File.WriteAllBytes(Path.Combine(excluded, "hidden.mp4"), new byte[] { 1 });
			string osFolder = Path.Combine(dir, "a1", "System Volume Information");
			Directory.CreateDirectory(osFolder);
			File.WriteAllBytes(Path.Combine(osFolder, "os.mp4"), new byte[] { 1 });
			if (OperatingSystem.IsWindows())
				File.SetAttributes(osFolder, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);

			List<string> exclude = new() { excluded };
			List<string> Walk(int parallel) => FileUtils.GetFilesRecursive(dir, ignoreReadonly: false, ignoreReparsePoints: false,
				recursive: true, includeImages: false, exclude, CancellationToken.None, maxParallelFolders: parallel)
				.Select(f => f.FullName).ToList();

			List<string> single = Walk(1);
			List<string> parallel8 = Walk(8);
			Assert.True(single.Count > 100);
			Assert.DoesNotContain(single, p => p.Contains("skipme"));
			Assert.DoesNotContain(single, p => p.EndsWith(".txt") || p.EndsWith(".jpg"));
			Assert.Equal(single, parallel8);
			Assert.Equal(single.OrderBy(p => p, StringComparer.Ordinal), single);
		}
		finally {
			DeleteTempTree(dir);
		}
	}

	[Fact]
	public async Task GetFilesRecursive_ParallelWalk_Cancelled_ReturnsPromptly() {
		string dir = NewTempTree();
		try {
			const int folderCount = 4000;
			for (int i = 0; i < folderCount; i++) {
				string folder = Path.Combine(dir, $"a{i % 20}", $"b{i}");
				Directory.CreateDirectory(folder);
				File.WriteAllBytes(Path.Combine(folder, "f.mp4"), new byte[] { 1 });
			}
			using var cts = new CancellationTokenSource();
			using var started = new ManualResetEventSlim();
			Task<List<FileInfo>> walk = Task.Run(() => {
				started.Set();
				return FileUtils.GetFilesRecursive(dir, false, false, true, false, new List<string>(), cts.Token, maxParallelFolders: 8);
			});
			// The walk reports nothing while running, so the cancel can only be timed from its start.
			// Whether it lands mid-walk depends on the filesystem's speed, so only the return is checked.
			Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
			await Task.Delay(2);
			cts.Cancel();
			// A deadlock between the workers and the queue fails the test here instead of hanging the run.
			await walk.WaitAsync(TimeSpan.FromSeconds(10));
		}
		finally {
			DeleteTempTree(dir);
		}
	}

	/// <summary>A folder on another filesystem than the temp folder, or null when there is none.</summary>
	static string? NewTempTreeOnOtherFileSystem() {
		if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm") ||
			FileUtils.IsOnSameFileSystem("/dev/shm", Path.GetTempPath()))
			return null;
		return Directory.CreateDirectory(Path.Combine("/dev/shm", $"vdf-trash-{Guid.NewGuid():N}")).FullName;
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void MoveToTrash_FileBehindSymlinkToOtherFileSystem_StaysOnThatFileSystem(bool homeTrashUsable) {
		if (!OperatingSystem.IsLinux()) return;
		string? other = NewTempTreeOnOtherFileSystem();
		if (other == null) return; // no second filesystem here
		string dir = NewTempTree();
		string name = $"{Guid.NewGuid():N} 100%.mp4";
		string homeTrash = Path.Combine(dir, "home", "Trash");
		if (!homeTrashUsable)
			File.WriteAllText(Path.Combine(dir, "home"), ""); // a file where the folder should be
		string? trashDir = null;
		try {
			File.WriteAllBytes(Path.Combine(other, name), new byte[] { 1 });
			string link = Path.Combine(dir, "data");
			Directory.CreateSymbolicLink(link, other);

			Assert.True(FileUtils.MoveToTrashLinux(Path.Combine(link, name), homeTrash));

			Assert.False(File.Exists(Path.Combine(other, name)));
			Assert.Empty(Directory.GetFiles(dir, "*.mp4*", SearchOption.AllDirectories));
			string trashed = Assert.Single(Directory.GetFiles("/dev/shm", name,
				new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }));
			trashDir = Path.GetDirectoryName(Path.GetDirectoryName(trashed))!;
			string[] info = File.ReadAllLines(Path.Combine(trashDir, "info", name + ".trashinfo"));
			Assert.Equal("[Trash Info]", info[0]);
			Assert.Equal($"Path={Path.GetFileName(other)}/{name.Replace(" ", "%20").Replace("100%", "100%25")}", info[1]);
		}
		finally {
			if (trashDir != null) {
				File.Delete(Path.Combine(trashDir, "files", name));
				File.Delete(Path.Combine(trashDir, "info", name + ".trashinfo"));
				if (Directory.GetFiles(trashDir, "*", SearchOption.AllDirectories).Length == 0)
					Directory.Delete(trashDir, recursive: true);
			}
			Directory.Delete(other, recursive: true);
			Directory.Delete(dir, recursive: true);
		}
	}

	[Fact]
	public void MoveToTrash_FileIsSymlinkToOtherFileSystem_TrashesTheLink() {
		if (!OperatingSystem.IsLinux()) return;
		string? other = NewTempTreeOnOtherFileSystem();
		if (other == null) return; // no second filesystem here
		string dir = NewTempTree();
		try {
			string target = Path.Combine(other, "target.mp4");
			File.WriteAllBytes(target, new byte[] { 1 });
			string link = Path.Combine(dir, "link.mp4");
			File.CreateSymbolicLink(link, target);
			string homeTrash = Path.Combine(dir, "Trash");

			Assert.True(FileUtils.MoveToTrashLinux(link, homeTrash));

			Assert.True(File.Exists(target));
			Assert.Equal(target, new FileInfo(Path.Combine(homeTrash, "files", "link.mp4")).LinkTarget);
			Assert.Contains($"Path={link}", File.ReadAllLines(Path.Combine(homeTrash, "info", "link.mp4.trashinfo")));
		}
		finally {
			Directory.Delete(other, recursive: true);
			Directory.Delete(dir, recursive: true);
		}
	}

	[Fact]
	public void GetTopDir_StopsWhereTheDeviceChanges() {
		string? other = NewTempTreeOnOtherFileSystem();
		if (other == null) return; // no second filesystem here
		try {
			// Not listed as a mount, like a nested btrfs subvolume.
			Assert.Equal("/dev/shm", FileUtils.GetTopDir(other, Array.Empty<DriveInfo>()));
		}
		finally {
			Directory.Delete(other, recursive: true);
		}
	}

	[Fact]
	public void GetFilesRecursive_SkipsOnlyTheTrashFoldersOfLinuxDrives() {
		if (!OperatingSystem.IsLinux()) return;
		string dir = NewTempTree();
		try {
			foreach (string folder in new[] { ".Trash", ".Trash-1000", ".Trash-videos" }) {
				Directory.CreateDirectory(Path.Combine(dir, folder));
				File.WriteAllBytes(Path.Combine(dir, folder, "a.mp4"), new byte[] { 1 });
			}

			Assert.Equal(".Trash-videos", Assert.Single(Scan(dir)).Directory!.Name);
		}
		finally {
			Directory.Delete(dir, recursive: true);
		}
	}

	[Theory]
	[InlineData("absent", false)]
	[InlineData("sticky", true)]
	[InlineData("notSticky", false)]
	[InlineData("symlink", false)]
	public void MoveToTopDirTrash_UsesSharedTrashOnlyWhenItPassesTheChecks(string sharedTrash, bool expectShared) {
		if (!OperatingSystem.IsLinux()) return;
		string topDir = NewTempTree();
		try {
			const UnixFileMode all = (UnixFileMode)0b111_111_111;
			string shared = Path.Combine(topDir, ".Trash");
			string real = sharedTrash == "symlink" ? Path.Combine(topDir, "elsewhere") : shared;
			if (sharedTrash != "absent") {
				Directory.CreateDirectory(real);
				File.SetUnixFileMode(real, sharedTrash == "notSticky" ? all : all | UnixFileMode.StickyBit);
			}
			if (sharedTrash == "symlink")
				Directory.CreateSymbolicLink(shared, real);
			string file = Path.Combine(topDir, "a.mp4");
			File.WriteAllBytes(file, new byte[] { 1 });

			Assert.True(FileUtils.MoveToTopDirTrash(file, topDir));

			Assert.False(File.Exists(file));
			string trashed = Assert.Single(Directory.GetFiles(topDir, "a.mp4",
				new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }));
			Assert.StartsWith(expectShared ? shared + "/" : shared + "-", trashed);
			Assert.Empty(Scan(topDir)); // trashed files must not come back as duplicates
		}
		finally {
			Directory.Delete(topDir, recursive: true);
		}
	}

	[Theory]
	[InlineData("")]
	[InlineData("files")]
	[InlineData("info")]
	public void MoveToTopDirTrash_TrashFolderIsASymlink_LeavesTheFile(string planted) {
		if (!OperatingSystem.IsLinux()) return;
		string elsewhere = NewTempTree();
		try {
			AssertRefused(planted, folder => Directory.CreateSymbolicLink(folder, elsewhere));
			Assert.Empty(Directory.GetFiles(elsewhere, "*", SearchOption.AllDirectories));
		}
		finally {
			Directory.Delete(elsewhere, recursive: true);
		}
	}

	[Theory]
	[InlineData("")]
	[InlineData("files")]
	[InlineData("info")]
	public void MoveToTopDirTrash_TrashFolderBelongsToSomeoneElse_LeavesTheFile(string planted) {
		if (!OperatingSystem.IsLinux() || !Environment.IsPrivilegedProcess) return; // only root can give a folder away
		AssertRefused(planted, folder => {
			Directory.CreateDirectory(folder);
			using var chown = System.Diagnostics.Process.Start("chown", ["65534", folder]);
			chown.WaitForExit();
			Assert.Equal(0, chown.ExitCode);
		});
	}

	[System.Runtime.Versioning.SupportedOSPlatform("linux")]
	static void AssertRefused(string planted, Action<string> plant) {
		string topDir = NewTempTree();
		try {
			string file = Path.Combine(topDir, "a.mp4");
			File.WriteAllBytes(file, new byte[] { 1 });
			Assert.True(FileUtils.MoveToTopDirTrash(file, topDir));
			string trashDir = Assert.Single(Directory.GetDirectories(topDir));
			Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(trashDir));

			string folder = Path.Combine(trashDir, planted);
			Directory.Delete(folder, recursive: true);
			plant(folder);
			File.WriteAllBytes(file, new byte[] { 1 });

			Assert.False(FileUtils.MoveToTopDirTrash(file, topDir));
			Assert.True(File.Exists(file));
		}
		finally {
			Directory.Delete(topDir, recursive: true);
		}
	}
}
