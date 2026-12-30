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

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace VDF.Core.Utils {
	internal static class FileUtils {
		internal static readonly string[] ImageExtensions = {
			".jpg",
			".jpeg",
			".png",
			".gif",
			".bmp",
			".tiff",
			".webp",
			".heic",
			".heif"};
		static readonly string[] VideoExtensions = {
			".mp4",
			".wmv",
			".avi",
			".mkv",
			".flv",
			".mov",
			".mpg",
			".mpeg",
			".m4v",
			".asf",
			".f4v",
			".webm",
			".divx",
			".m2t",
			".m2ts",
			".mts",
			".vob",
			".ts",
			".rmvb",
			".rm"
		};
		static readonly FrozenSet<string> VideoExtensionSet = VideoExtensions.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
		static readonly FrozenSet<string> ImageExtensionSet = ImageExtensions.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
		static readonly FrozenSet<string> AllExtensionSet = VideoExtensions.Concat(ImageExtensions).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
		internal static bool IsVideoExtension(string extension) => VideoExtensionSet.Contains(extension);
		internal static bool IsMediaExtension(string extension) => AllExtensionSet.Contains(extension);
		/// <summary>True when the file path has a still-image extension (decoded as a single frame by FFmpeg).</summary>
		internal static bool IsImageFile(string path) => ImageExtensionSet.Contains(Path.GetExtension(path));
		/// <summary>
		/// True for HEIF-family images (.heic/.heif). Apple photos store the full-resolution
		/// picture as a tile-grid stream group that FFmpeg assembles via an internal
		/// filtergraph, which needs different CLI plumbing than plain one-stream images (#869).
		/// </summary>
		internal static bool IsHeifImageFile(string path) {
			string extension = Path.GetExtension(path);
			return extension.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
				extension.Equals(".heif", StringComparison.OrdinalIgnoreCase);
		}
		// Folders the OS owns ($RECYCLE.BIN, System Volume Information, Config.Msi, Recovery)
		// carry Hidden AND System. System alone is user content: Explorer honours a folder's
		// desktop.ini icon only when the folder has the read-only or system attribute, so people
		// mark whole libraries +S, and an unconditional System skip hid every one of them (#876).
		// Hidden alone has been scanned since 2021 (a1c4806).
		const FileAttributes HiddenSystemFolder = FileAttributes.Hidden | FileAttributes.System;
		/// <param name="onFolder">
		/// Called before a folder is read, from several threads when <paramref name="maxParallelFolders"/> is above 1.
		/// Then also when one is done while others are still being read, with one of those: the last
		/// call always names a folder the walk is waiting for.
		/// </param>
		/// <param name="onFileFound">Called for every file found, from the same threads.</param>
		internal static List<FileInfo> GetFilesRecursive(string initial, bool ignoreReadonly, bool ignoreReparsePoints, bool recursive, bool includeImages, List<string> excludeFolders, CancellationToken cancellationToken, int maxParallelFolders = 1,
			Action<string>? onFolder = null, Action? onFileFound = null) {
			// Nothing is skipped by attribute here: a video marked +S or +H is still a video, and
			// subfolders are filtered explicitly (below) so skipped folders can be counted and
			// logged; an attribute-skipped folder silently hides its entire subtree otherwise (#876).
			// The files' ReadOnly/ReparsePoint options are applied in the listing's predicate.
			EnumerationOptions listingOptions = new() {
				IgnoreInaccessible = true,
				AttributesToSkip = FileAttributes.None
			};

			// Span-based extension probe: non-matching files are rejected before any
			// FileInfo (or even file-name string) is allocated.
			var extensionLookup = (includeImages ? AllExtensionSet : VideoExtensionSet)
				.GetAlternateLookup<ReadOnlySpan<char>>();

			int skippedHiddenSystem = 0, skippedReadonly = 0, skippedReparse = 0;

			bool IsExcluded(DirectoryInfo d) => excludeFolders.Any(x => {
				if (x.IndexOfAny(['*', '?']) < 0)
					return d.FullName.Equals(x, StringComparison.OrdinalIgnoreCase);
				bool hasSeparator = x.Contains(Path.DirectorySeparatorChar) || x.Contains(Path.AltDirectorySeparatorChar);
				return hasSeparator
					? System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(x, d.FullName)
					: System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(x, d.Name);
			});

			// One listing per folder yields files and subfolders together: on a network share every
			// opendir is a round trip, so reading each folder twice doubled the walk time.
			void ProcessFolder(DirectoryInfo currentFolder, List<FileInfo> found, Action<DirectoryInfo> enqueue) {
				onFolder?.Invoke(currentFolder.FullName);
				List<DirectoryInfo> discovered = new();
				bool listingFailed = false;
				// File listing and subfolder discovery fail independently: a single
				// unreadable entry aborting the enumeration (e.g. filesystem
				// corruption on an external drive) must not cost the whole subtree —
				// that turned "Include subfolders" into a no-op with only the root
				// folder's files partially found and no per-subfolder hint (#876).
				try {
					foreach (FileSystemInfo entry in new FileSystemEnumerable<FileSystemInfo>(currentFolder.FullName,
						(ref FileSystemEntry e) => e.ToFileSystemInfo(),
						listingOptions) {
						ShouldIncludePredicate = (ref FileSystemEntry e) => {
							if (e.IsDirectory)
								return recursive;
							if (!extensionLookup.Contains(Path.GetExtension(e.FileName)))
								return false;
							FileAttributes fileAttributes = e.Attributes;
							return !((ignoreReadonly && (fileAttributes & FileAttributes.ReadOnly) != 0) ||
								(ignoreReparsePoints && (fileAttributes & FileAttributes.ReparsePoint) != 0));
						}
					}) {
						if (cancellationToken.IsCancellationRequested)
							break;
						if (entry is DirectoryInfo directory)
							discovered.Add(directory);
						else {
							found.Add((FileInfo)entry);
							onFileFound?.Invoke();
						}
					}
				}
				catch (DirectoryNotFoundException) {
					// Deleted between discovery and enumeration — the initial folder's
					// existence is checked by the caller.
					return;
				}
				catch (Exception e) {
					listingFailed = true;
					Logger.Instance.Warn($"Failed to list '{currentFolder.FullName}' (files found before the error are kept, subfolders are still scanned): {e}");
				}

				if (!recursive)
					return;
				if (listingFailed) {
					// The combined pass died partway, so its subfolder list is incomplete:
					// list them separately, so one unreadable entry cannot hide the whole subtree (#876).
					discovered.Clear();
					try {
						discovered.AddRange(currentFolder.EnumerateDirectories("*", listingOptions));
					}
					catch (DirectoryNotFoundException) { }
					catch (Exception e) {
						Logger.Instance.Warn($"Failed to list the subfolders of '{currentFolder.FullName}': {e}");
					}
				}

				try {
					foreach (DirectoryInfo subFolder in discovered) {
						if (cancellationToken.IsCancellationRequested)
							break;
						if (IsExcluded(subFolder))
							continue;
						// Attributes come prepopulated from the enumeration — no extra syscall.
						FileAttributes attributes = subFolder.Attributes;
						// Hidden AND System only (see HiddenSystemFolder); System alone is scanned.
						// Linux has no such attributes; a drive's trash is known by its name there.
						if ((attributes & HiddenSystemFolder) == HiddenSystemFolder ||
							IsDriveTrashFolder(subFolder.Name)) {
							Interlocked.Increment(ref skippedHiddenSystem);
							continue;
						}
						if (ignoreReadonly && (attributes & FileAttributes.ReadOnly) != 0) {
							Interlocked.Increment(ref skippedReadonly);
							continue;
						}
						if (ignoreReparsePoints && (attributes & FileAttributes.ReparsePoint) != 0) {
							Interlocked.Increment(ref skippedReparse);
							continue;
						}
						enqueue(subFolder);
					}
				}
				catch (Exception e) {
					Logger.Instance.Warn($"Failed to list the subfolders of '{currentFolder.FullName}': {e}");
				}
			}

			List<FileInfo> files = new();
			DirectoryInfo root = new(initial);
			if (maxParallelFolders <= 1) {
				Queue<DirectoryInfo> subFolders = new();
				subFolders.Enqueue(root);
				while (subFolders.Count > 0) {
					if (cancellationToken.IsCancellationRequested)
						break;
					ProcessFolder(subFolders.Dequeue(), files, subFolders.Enqueue);
				}
			}
			else {
				using BlockingCollection<DirectoryInfo> queue = new();
				// Folders queued or being listed; the last one finishing ends the workers.
				int pending = 1;
				queue.Add(root);
				void Enqueue(DirectoryInfo folder) {
					Interlocked.Increment(ref pending);
					queue.Add(folder);
				}
				// Dedicated threads: the workers block on network I/O and would starve the thread pool.
				Task<List<FileInfo>>[] workers = new Task<List<FileInfo>>[maxParallelFolders];
				string?[] reading = new string?[maxParallelFolders];
				void FolderDone(int worker) {
					lock (reading) {
						reading[worker] = null;
						if (Array.Find(reading, f => f != null) is { } other)
							onFolder?.Invoke(other);
					}
				}
				for (int i = 0; i < workers.Length; i++) {
					int worker = i;
					workers[i] = Task.Factory.StartNew(() => {
						List<FileInfo> local = new();
						try {
							foreach (DirectoryInfo folder in queue.GetConsumingEnumerable(cancellationToken)) {
								try {
									lock (reading)
										reading[worker] = folder.FullName;
									ProcessFolder(folder, local, Enqueue);
								}
								finally {
									FolderDone(worker);
									if (Interlocked.Decrement(ref pending) == 0)
										queue.CompleteAdding();
								}
							}
						}
						catch (OperationCanceledException) { }
						return local;
					}, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
				}
				Task.WaitAll(workers);
				foreach (Task<List<FileInfo>> worker in workers)
					files.AddRange(worker.Result);
			}

			// Worker timing must not change the result: relinking moved files later picks the first
			// match in processing order, so the order has to be deterministic.
			files.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));

			if (skippedHiddenSystem + skippedReadonly + skippedReparse > 0) {
				var reasons = new List<string>(3);
				if (skippedHiddenSystem > 0)
					reasons.Add($"{skippedHiddenSystem} hidden system folder(s), the signature of folders the OS owns such as the recycle bin");
				if (skippedReadonly > 0)
					reasons.Add($"{skippedReadonly} read-only ('Ignore read-only folders' is enabled)");
				if (skippedReparse > 0)
					reasons.Add($"{skippedReparse} reparse points/links ('Exclude reparse points' is enabled)");
				Logger.Instance.Info($"Skipped {skippedHiddenSystem + skippedReadonly + skippedReparse} subfolder(s) of '{initial}' including everything inside them: {string.Join(", ", reasons)}.");
			}

			return files;

		}

		/// <summary>
		/// Get safe path on all systems ignoring slashes
		/// </summary>
		/// <param name="path1"></param>
		/// <param name="path2"></param>
		/// <returns></returns>
		internal static string SafePathCombine(string path1, string path2) {
			if (!Path.IsPathRooted(path2))
				return Path.Combine(path1, path2);

			path2 = path2.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			return Path.Combine(path1, path2);
		}

		// NTFS allows arbitrary UTF-16 in filenames, including lone surrogates
		// (e.g. files dropped from a browser/messenger that mangled an emoji into a
		// half-pair). FFmpeg expects a UTF-8 path, but lone surrogates have no UTF-8
		// encoding — .NET's default UTF-8 encoder silently substitutes '?', and the
		// path FFmpeg receives no longer matches the file on disk. We reject those
		// up front so the native binding never sees an unrepresentable string.
		internal static bool IsPathFFmpegSafe(string path) {
			if (string.IsNullOrEmpty(path))
				return true;
			try {
				_ = strictUtf8.GetByteCount(path);
				return true;
			}
			catch (System.Text.EncoderFallbackException) {
				return false;
			}
		}

		static readonly System.Text.UTF8Encoding strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

		/// <summary>
		/// Possible flags for the SHFileOperation method.
		/// </summary>
		[Flags]
		internal enum FileOperationFlags : ushort {
			/// <summary>
			/// Do not show a dialog during the process
			/// </summary>
			FOF_SILENT = 0x0004,
			/// <summary>
			/// Do not ask the user to confirm selection
			/// </summary>
			FOF_NOCONFIRMATION = 0x0010,
			/// <summary>
			/// Delete the file to the recycle bin.  (Required flag to send a file to the bin
			/// </summary>
			FOF_ALLOWUNDO = 0x0040,
			/// <summary>
			/// Do not show the names of the files or folders that are being recycled.
			/// </summary>
			FOF_SIMPLEPROGRESS = 0x0100,
			/// <summary>
			/// Surpress errors, if any occur during the process.
			/// </summary>
			FOF_NOERRORUI = 0x0400,
			/// <summary>
			/// Warn if files are too big to fit in the recycle bin and will need
			/// to be deleted completely.
			/// </summary>
			FOF_WANTNUKEWARNING = 0x4000,
		}

		/// <summary>
		/// File Operation Function Type for SHFileOperation
		/// </summary>
		internal enum FileOperationType : uint {
			/// <summary>
			/// Move the objects
			/// </summary>
			FO_MOVE = 0x0001,
			/// <summary>
			/// Copy the objects
			/// </summary>
			FO_COPY = 0x0002,
			/// <summary>
			/// Delete (or recycle) the objects
			/// </summary>
			FO_DELETE = 0x0003,
			/// <summary>
			/// Rename the object(s)
			/// </summary>
			FO_RENAME = 0x0004,
		}

		[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
		internal struct SHFILEOPSTRUCT {

			public IntPtr hwnd;
			[MarshalAs(UnmanagedType.U4)]
			public FileOperationType wFunc;
			public string pFrom;
			public string pTo;
			public FileOperationFlags fFlags;
			[MarshalAs(UnmanagedType.Bool)]
			public bool fAnyOperationsAborted;
			public IntPtr hNameMappings;
			public string lpszProgressTitle;
		}

		[DllImport("shell32.dll", CharSet = CharSet.Auto)]
		internal static extern int SHFileOperation(ref SHFILEOPSTRUCT FileOp);

		[DllImport("libc", EntryPoint = "realpath")]
		static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolvedPath);

		[DllImport("libc", EntryPoint = "geteuid")]
		static extern uint GetEffectiveUserId();

		/// <summary>
		/// Moves a file to the system trash/recycle bin on Linux and macOS.
		/// Returns true if the file was successfully moved to trash, false if trash is unavailable
		/// (caller should fall back to permanent deletion).
		/// Not intended for Windows — use SHFileOperation there.
		/// </summary>
		internal static bool MoveToTrash(string filePath) {
			if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
				return MoveToTrashMacOS(filePath);
			if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
				return MoveToTrashLinux(filePath);
			return false;
		}

		/// <summary>
		/// Windows has no recycle bin on network drives: the shell deletes files there for good and
		/// reports success, so a file that must not be lost has to be asked about before.
		/// </summary>
		internal static bool HasNoRecycleBin(string path) => DriveScanPlanner.IsNetworkRoot(Path.GetPathRoot(Path.GetFullPath(path)) ?? path);

		/// <summary>True for the folders Linux keeps a drive's trashed files in: .Trash and .Trash-$uid.</summary>
		internal static bool IsDriveTrashFolder(ReadOnlySpan<char> name) => OperatingSystem.IsLinux() &&
			(name is ".Trash" || (name.StartsWith(".Trash-") && uint.TryParse(name[7..], NumberStyles.None, null, out _)));

		/// <summary>
		/// Directory.EnumerateFiles without the files in a drive's trash: deleted files must not be
		/// counted, or offered as the new place of a missing one.
		/// </summary>
		internal static IEnumerable<string> EnumerateFilesOutsideTrash(string root, EnumerationOptions options) =>
			new FileSystemEnumerable<string>(root, (ref FileSystemEntry e) => e.ToSpecifiedFullPath(), options) {
				ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory,
				ShouldRecursePredicate = (ref FileSystemEntry e) => !IsDriveTrashFolder(e.FileName)
			};

		// Freedesktop.org Trash specification: https://specifications.freedesktop.org/trash/latest/
		[SupportedOSPlatform("linux")]
		static bool MoveToTrashLinux(string filePath) {
			string dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME")
				?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
			return MoveToTrashLinux(filePath, Path.Combine(dataHome, "Trash"));
		}

		[SupportedOSPlatform("linux")]
		internal static bool MoveToTrashLinux(string filePath, string homeTrash) {
			try {
				filePath = Path.GetFullPath(filePath);
				// Only the folder is resolved: a file that is itself a symlink is trashed as the link.
				string realDir = ResolveSymlinks(Path.GetDirectoryName(filePath)!);
				string realPath = Path.Combine(realDir, Path.GetFileName(filePath));
				var drives = DriveInfo.GetDrives();
				string topDir = GetTopDir(realDir, drives);

				bool homeUsable = TryCreateTrash(homeTrash);
				if (homeUsable && GetTopDir(ResolveSymlinks(homeTrash), drives) == topDir)
					return TryMoveIntoTrash(realPath, homeTrash, filePath);

				// Network files are not trashed; the delete confirmation tells the user so.
				// .NET counts fuseblk as network too, but those are local disks (NTFS through ntfs-3g).
				var drive = new DriveInfo(topDir);
				if ((drive.DriveType != DriveType.Network || drive.DriveFormat == "fuseblk") && MoveToTopDirTrash(realPath, topDir))
					return true;
				// A path that only looks like it is on the home partition is copied: false means permanent deletion.
				return homeUsable && IsOnSameFileSystem(filePath, homeTrash) && TryMoveIntoTrash(realPath, homeTrash, filePath);
			}
			catch {
				return false;
			}
		}

		/// <summary>
		/// Moves a file to the trash of the partition mounted at <paramref name="topDir"/>:
		/// the administrator's .Trash/$uid if .Trash passes the checks the specification
		/// demands (sticky bit set, not a symlink), otherwise .Trash-$uid.
		/// </summary>
		[SupportedOSPlatform("linux")]
		internal static bool MoveToTopDirTrash(string realPath, string topDir) {
			uint uid = GetEffectiveUserId();
			string originalPath = Path.GetRelativePath(topDir, realPath);
			var shared = new DirectoryInfo(Path.Combine(topDir, ".Trash"));
			if (shared.Exists && shared.LinkTarget == null && (shared.UnixFileMode & UnixFileMode.StickyBit) != 0 &&
				TryMoveIntoTopDir(Path.Combine(shared.FullName, $"{uid}")))
				return true;
			return TryMoveIntoTopDir(Path.Combine(topDir, $".Trash-{uid}"));

			// Others may be able to write to topDir, so folders they planted there must not receive the file.
			bool TryMoveIntoTopDir(string trashDir) =>
				TryCreateTrash(trashDir) &&
				HardLinkUtils.IsDirectoryOwnedBy(trashDir, uid) &&
				HardLinkUtils.IsDirectoryOwnedBy(Path.Combine(trashDir, "files"), uid) &&
				HardLinkUtils.IsDirectoryOwnedBy(Path.Combine(trashDir, "info"), uid) &&
				TryMoveIntoTrash(realPath, trashDir, originalPath);
		}

		[SupportedOSPlatform("linux")]
		static bool TryCreateTrash(string trashDir) {
			try {
				// The mode only applies to the last folder of a path, so each one is created on its own.
				foreach (string dir in new[] { trashDir, Path.Combine(trashDir, "files"), Path.Combine(trashDir, "info") })
					Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
				return true;
			}
			catch {
				return false;
			}
		}

		[SupportedOSPlatform("linux")]
		static bool TryMoveIntoTrash(string filePath, string trashDir, string originalPath) {
			string fileName = Path.GetFileName(filePath);
			string newName = fileName;
			string destPath, infoPath;
			FileStream info;
			try {
				for (int counter = 1; ; counter++) {
					destPath = Path.Combine(trashDir, "files", newName);
					infoPath = Path.Combine(trashDir, "info", newName + ".trashinfo");
					try {
						if (!File.Exists(destPath)) {
							// Creating the info file reserves the name, also against other programs.
							info = new FileStream(infoPath, FileMode.CreateNew);
							break;
						}
					}
					catch (IOException) when (File.Exists(infoPath)) { }
					newName = $"{Path.GetFileNameWithoutExtension(fileName)}_{counter}{Path.GetExtension(fileName)}";
				}
			}
			catch {
				return false;
			}

			// The specification wants the path escaped as in URLs.
			string escapedPath = Uri.EscapeDataString(originalPath).Replace("%2F", "/");
			string trashInfo = $"[Trash Info]\nPath={escapedPath}\nDeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n";
			try {
				using (var writer = new StreamWriter(info))
					writer.Write(trashInfo);
				File.Move(filePath, destPath);
				return true;
			}
			catch {
				try { File.Delete(infoPath); } catch { /* ignore */ }
				return false;
			}
		}

		/// <summary>
		/// Checks whether two paths reside on the same mounted filesystem by comparing
		/// their mount points from <see cref="DriveInfo.GetDrives"/>.
		/// </summary>
		internal static bool IsOnSameFileSystem(string path1, string path2) {
			try {
				string fullPath1 = Path.GetFullPath(path1);
				string fullPath2 = Path.GetFullPath(path2);
				var drives = DriveInfo.GetDrives();
				return GetMountPoint(fullPath1, drives) == GetMountPoint(fullPath2, drives);
			}
			catch {
				return true; // assume same filesystem on error — let File.Move decide
			}
		}

		/// <summary>
		/// True when <paramref name="path"/> and <paramref name="other"/> differ only by case and/or
		/// Unicode normalization form (NFC vs NFD) and <paramref name="path"/> is the stale spelling
		/// left behind by such a rename of a file or folder. File.Exists can't tell: on case- and
		/// normalization-insensitive volumes (default APFS, SMB shares) it still resolves the old
		/// spelling. Only the segments where the two paths differ are checked against the real
		/// directory entries, so a differently spelled shared prefix (e.g. the include folder typed
		/// in another case) doesn't count against either path. Normalization never adds or removes
		/// separators, so both paths have the same segments. A scan checks every new file, so it can
		/// pass <paramref name="folderListings"/> to list each folder only once.
		/// </summary>
		internal static bool IsStaleSpellingOf(string path, string other, Dictionary<string, HashSet<string>>? folderListings = null) {
			if (path.Equals(other, StringComparison.Ordinal) ||
				!NormalizeOrSelf(path).Equals(NormalizeOrSelf(other), StringComparison.OrdinalIgnoreCase))
				return false;
			// Missing (deleted, or the drive is offline) is not a spelling question.
			if (!File.Exists(path))
				return false;
			// IgnoreInaccessible would turn a folder that can't be listed (permissions, or macOS
			// withholding network-volume access) into an empty listing, which reads as "renamed".
			var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
			string? p = path, o = other;
			while (p != null && o != null && !p.Equals(o, StringComparison.Ordinal)) {
				string? parent = Path.GetDirectoryName(p);
				if (parent == null)
					return false;
				string name = Path.GetFileName(p);
				if (!name.Equals(Path.GetFileName(o), StringComparison.Ordinal)) {
					try {
						if (folderListings == null || !folderListings.TryGetValue(parent, out var names)) {
							// Enumerate rather than pass `name` as a search pattern: '*' and '?' are legal
							// in macOS/Linux file names and would act as wildcards.
							names = Directory.EnumerateFileSystemEntries(parent, "*", options)
								.Select(e => Path.GetFileName(e)).ToHashSet(StringComparer.Ordinal);
							if (folderListings != null)
								folderListings[parent] = names;
						}
						if (!names.Contains(name))
							return true;
					}
					catch {
						return false;
					}
				}
				p = parent;
				o = Path.GetDirectoryName(o);
			}
			return false;
		}

		/// <summary>
		/// <paramref name="path"/> with each segment spelled as its directory listing spells it.
		/// Segments that don't exist, already match exactly, or match more than one entry are left
		/// as given; a segment is only respelled when the volume resolves the given spelling to the
		/// same entry, so a case-sensitive volume never redirects to a different folder. A drive
		/// letter becomes upper case, as Windows and its folder pickers show it.
		/// </summary>
		internal static string ResolveOnDiskSpelling(string path) {
			string? root = Path.GetPathRoot(path);
			if (string.IsNullOrEmpty(root))
				return path;
			var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
			string current = root.Length > 1 && root[1] == ':' && Path.VolumeSeparatorChar == ':' ? root.ToUpperInvariant() : root;
			string[] segments = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
			for (int i = 0; i < segments.Length; i++) {
				string segment = segments[i];
				string given = Path.Combine(current, segment);
				string spelled = segment;
				try {
					// Nothing below a missing folder exists either, and asking an unreachable server
					// again for every further segment could wait for the same timeout each time.
					if (!Path.Exists(given))
						return Path.Combine([current, .. segments[i..]]);
					var names = Directory.EnumerateFileSystemEntries(current, "*", options).Select(e => Path.GetFileName(e)).ToList();
					if (!names.Contains(segment, StringComparer.Ordinal)) {
						string key = NormalizeOrSelf(segment);
						var matches = names.Where(n => NormalizeOrSelf(n).Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
						if (matches.Count == 1)
							spelled = matches[0];
					}
				}
				catch { /* unreadable: keep the given spelling */ }
				current = Path.Combine(current, spelled);
			}
			return current;
		}

		/// <summary>
		/// <paramref name="s"/> in Unicode normalization form C, or unchanged when it holds invalid
		/// UTF-16 (a lone surrogate from a mangled emoji, see <see cref="IsPathFFmpegSafe"/>), which
		/// makes string.Normalize throw. Such names are compared as they are, so they are not
		/// matched across normalization forms.
		/// </summary>
		internal static string NormalizeOrSelf(string s) {
			try {
				return s.Normalize();
			}
			catch (ArgumentException) {
				return s;
			}
		}

		static string ResolveSymlinks(string path) {
			IntPtr resolved = RealPath(path, IntPtr.Zero);
			if (resolved == IntPtr.Zero)
				throw new IOException($"Failed to resolve '{path}'");
			string result = Marshal.PtrToStringUTF8(resolved)!;
			Marshal.FreeHGlobal(resolved); // free(3) on Unix
			return result;
		}

		/// <summary>The highest folder a file in <paramref name="realDir"/> can be renamed to without copying it.</summary>
		internal static string GetTopDir(string realDir, DriveInfo[] drives) {
			// Whole folder names only: /home2 is not on the partition mounted at /home.
			string mountPoint = drives.Select(d => d.Name)
				.Where(name => (realDir + "/").StartsWith(name + "/", StringComparison.Ordinal))
				.MaxBy(name => name.Length) ?? "/";
			// A nested btrfs subvolume is not a mount, but has its own device number and needs a copy to leave.
			string topDir = realDir;
			while (topDir != mountPoint && Path.GetDirectoryName(topDir) is string parent && HardLinkUtils.AreOnSameDevice(topDir, parent))
				topDir = parent;
			return topDir;
		}

		static string GetMountPoint(string fullPath, DriveInfo[] drives) {
			string bestMatch = "/";
			foreach (var drive in drives) {
				if (fullPath.StartsWith(drive.Name, StringComparison.Ordinal) && drive.Name.Length > bestMatch.Length)
					bestMatch = drive.Name;
			}
			return bestMatch;
		}

		static bool MoveToTrashMacOS(string filePath) {
			// ~/.Trash is the standard macOS trash for the home volume.
			// For files on other volumes, macOS uses <volume>/.Trashes/<uid>/ — but that
			// requires cross-volume copy+delete. Fall back to permanent deletion in that case.
			string trashDir = Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");

			try {
				Directory.CreateDirectory(trashDir);
			}
			catch {
				return false;
			}

			// If the file is on a different volume, skip trash to avoid cross-volume copy.
			if (!IsOnSameFileSystem(filePath, trashDir))
				return false;

			string fileName = Path.GetFileName(filePath);
			string destPath = Path.Combine(trashDir, fileName);

			// Resolve name conflicts
			int counter = 1;
			while (File.Exists(destPath)) {
				destPath = Path.Combine(trashDir,
					$"{Path.GetFileNameWithoutExtension(fileName)}_{counter++}{Path.GetExtension(fileName)}");
			}

			try {
				File.Move(filePath, destPath);
				return true;
			}
			catch {
				return false;
			}
		}
	}
}
