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

using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using MemoryPack;

namespace VDF.Core.Utils {
	static class DatabaseUtils {
		static DatabaseUtils() => MemoryPackRegistration.Register();

		// Database on-disk formats, newest first:
		//   "VDFDB002" – streaming MemoryPack: header ints followed by one
		//               length-prefixed FileEntry payload at a time (see
		//               SerializeDatabaseStreaming). Bounds peak memory so saving a
		//               multi-million-entry library no longer OOM-kills the process
		//               mid-save (#814).
		//   "VDFDB001" – whole-graph MemoryPack payload (still read for existing DBs).
		//   no magic  – protobuf-net database from 3.x / early 4.x, decoded by
		//               LegacyDatabaseReader.
		// Any older format is migrated to the newest on the next save.
		static ReadOnlySpan<byte> FormatMagic => "VDFDB001"u8;
		static ReadOnlySpan<byte> FormatMagicStreaming => "VDFDB002"u8;

		internal static HashSet<FileEntry> Database => DbWrapper.Entries;
		internal static int DbVersion => DbWrapper.Version;
		static DatabaseWrapper DbWrapper = new();
		internal static string? CustomDatabaseFolder;
		static string? _resolvedDatabaseFolder;

		static string ResolveDatabaseFolder() => CoreUtils.ResolveDatabaseFolder(CustomDatabaseFolder);

		internal static void InvalidateDatabaseFolder() => _resolvedDatabaseFolder = null;

		static string DatabaseFolder => _resolvedDatabaseFolder ??= ResolveDatabaseFolder();

		/// <summary>Resolved folder the database (and its sidecar files) live in.</summary>
		internal static string GetDatabaseFolderPath() => DatabaseFolder;

		const string DatabaseName = "ScannedFiles.db";
		const string TempDatabaseName = "ScannedFiles_new.db";
		static string CurrentDatabasePath => FileUtils.SafePathCombine(DatabaseFolder, DatabaseName);
		internal static bool DatabaseFileExists => File.Exists(CurrentDatabasePath) || File.Exists(TempDatabasePath);
		static string TempDatabasePath => FileUtils.SafePathCombine(DatabaseFolder, TempDatabaseName);

		internal static bool LoadDatabase() {
			// A change still on its way to the disk would otherwise be undone by reading the old file.
			FinishPendingSave();
			lock (saveLock)
				return ReadDatabase();
		}
		static bool ReadDatabase() {
			FileInfo databaseFile = new(TempDatabasePath);
			if (!databaseFile.Exists)
				databaseFile = new(CurrentDatabasePath);

			if (databaseFile.Exists && databaseFile.Length == 0) //invalid data
			{
				bool unfinishedSave = databaseFile.FullName == new FileInfo(TempDatabasePath).FullName;
				databaseFile.Delete();
				if (unfinishedSave) // the main file is still the one saved before
					return ReadDatabase();
				MigrateImageHashesIfNeeded();
				return true;
			}
			if (!databaseFile.Exists) {
				MigrateImageHashesIfNeeded();
				return true;
			}

			Logger.Instance.Info("Found previously scanned files, importing...");
			var st = Stopwatch.StartNew();
			try {
				using var file = new FileStream(databaseFile.FullName, FileMode.Open, FileAccess.Read);
				Span<byte> header = stackalloc byte[8];
				int headerRead = file.Read(header);
				if (headerRead == FormatMagicStreaming.Length && header.SequenceEqual(FormatMagicStreaming)) {
					DbWrapper = DeserializeDatabaseStreaming(file);
				}
				else if (headerRead == FormatMagic.Length && header.SequenceEqual(FormatMagic)) {
					// A non-empty file that deserializes to null is corrupt, not empty —
					// throw so the catch below quarantines it instead of silently
					// replacing the user's database with an empty one (#814).
					DbWrapper = MemoryPackSerializer.DeserializeAsync<DatabaseWrapper>(file)
						.AsTask().GetAwaiter().GetResult()
						?? throw new InvalidDataException("Database payload deserialized to null.");
				}
				else {
					// Legacy protobuf-net database (3.x / early 4.x).
					file.Position = 0;
					byte[] raw = new byte[file.Length];
					file.ReadExactly(raw);
					DbWrapper = LegacyDatabaseReader.Read(raw);
					Logger.Instance.Info("Legacy database format detected — it will be stored in the new format on the next save.");
				}
			}
			catch (Exception ex) {
				st.Stop();
				// A broken temp file (e.g. a crash mid-save) must not block startup:
				// drop it and retry with the real database file.
				if (databaseFile.FullName == new FileInfo(TempDatabasePath).FullName) {
					Logger.Instance.Warn($"Importing previously scanned files from '{databaseFile.FullName}' has failed; retrying with the main database file.");
					try { databaseFile.Delete(); } catch (Exception) { }
					return ReadDatabase();
				}
				Logger.Instance.Error($"Importing previously scanned files has failed because of: {ex}");
				try {
					File.Move(databaseFile.FullName, Path.ChangeExtension(databaseFile.FullName, "_DAMAGED.db"), true);
				}
				catch (Exception) { }
				return false;
			}

			st.Stop();
			Logger.Instance.Info($"Previously scanned files imported. {Database.Count:N0} files in {st.Elapsed}");
			MigrateImageHashesIfNeeded();
			HealPoisonedFingerprintsIfNeeded();
			return true;
		}

		// Stopping a scan on builds before the Stop-cancellation fix (fa902d3) could leave entries
		// "poisoned": AudioFingerprintError set plus an empty fingerprint although the file itself is
		// fine, permanently blocking every retry gate. That state is byte-identical to a genuine
		// extraction failure, so the two cannot be told apart per entry — instead every flagged entry
		// gets exactly ONE automatic retry: the flag is cleared once per database (tracked by a sidecar
		// marker), the next scan re-extracts, and genuinely broken files simply fail and re-flag once.
		static string FingerprintHealMarkerPath => FileUtils.SafePathCombine(DatabaseFolder, "ScannedFiles.fpheal1");
		static bool pendingFingerprintHealMarker;

		static void HealPoisonedFingerprintsIfNeeded() {
			if (File.Exists(FingerprintHealMarkerPath))
				return;
			int healed = 0;
			foreach (FileEntry entry in DbWrapper.Entries) {
				if (!entry.Flags.Has(EntryFlags.AudioFingerprintError))
					continue;
				entry.Flags.Set(EntryFlags.AudioFingerprintError, false);
				// The poisoned signature is an empty-but-not-null fingerprint; reset it to
				// "not yet extracted" unless another flag legitimately explains the emptiness.
				if (entry.AudioFingerprint is { Length: 0 } &&
					!entry.Flags.Any(EntryFlags.NoAudioTrack | EntryFlags.SilentAudioTrack))
					entry.AudioFingerprint = null;
				healed++;
			}
			// The marker is written by SaveDatabase once the cleared flags are persisted; writing it
			// here would strand the on-disk database unhealed if the app exits without saving.
			pendingFingerprintHealMarker = true;
			if (healed > 0)
				Logger.Instance.Info($"Audio fingerprint repair: cleared the error flag on {healed:N0} entries (possibly poisoned by stopping a scan in an older version) — they will be retried on the next scan.");
		}

		/// <summary>
		/// One-time migration: image gray bytes/pHashes produced by the old ImageSharp
		/// pipeline are not comparable with the FFmpeg pipeline (different luma weights
		/// and resampler), so clear them and let the next scan recompute. Cheap — images
		/// re-hash at one decode per file. Videos are unaffected (always FFmpeg-hashed).
		/// </summary>
		internal const int CurrentImageHashPipeline = 1;
		static void MigrateImageHashesIfNeeded() {
			if (DbWrapper.ImageHashPipeline >= CurrentImageHashPipeline)
				return;
			int cleared = 0;
			foreach (FileEntry entry in DbWrapper.Entries) {
				if (!entry.IsImage)
					continue;
				if (entry.grayBytes.Count > 0 || entry.PHashes.Count > 0 || entry.Flags.Has(EntryFlags.TooDark)) {
					entry.grayBytes.Clear();
					entry.PHashes.Clear();
					entry.Flags.Set(EntryFlags.TooDark, false);
					cleared++;
				}
			}
			DbWrapper.ImageHashPipeline = CurrentImageHashPipeline;
			if (cleared > 0)
				Logger.Instance.Info($"Image hash migration: cleared cached hashes of {cleared:N0} image(s) — they will be re-hashed with the FFmpeg pipeline on the next scan.");
		}
		const int fileCheckProgressInterval = 100;
		/// <summary>Checks as many files at once as a scan lists folders on the same drive.</summary>
		internal static HashSet<FileEntry> FindMissingFiles(int maxDegreeOfParallelism, IProgress<(int Checked, int Total)>? progress, Func<string, bool>? fileExists = null) {
			fileExists ??= File.Exists;
			int total = Database.Count;
			int done = 0;
			var reporting = new object();
			var missing = new ConcurrentBag<FileEntry>();
			foreach (var drive in DriveScanPlanner.PartitionByDrive(Database)) {
				int parallelism = ScanEngine.FolderWalkParallelism(DriveScanPlanner.IsNetworkRoot(drive.Root), maxDegreeOfParallelism);
				Parallel.ForEach(drive.Entries, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, entry => {
					if (!fileExists(entry.Path))
						missing.Add(entry);
					lock (reporting) // or a lower count could be reported after a higher one
						if (++done % fileCheckProgressInterval == 0 && done < total)
							progress?.Report((done, total));
				});
			}
			progress?.Report((total, total));
			return missing.ToHashSet();
		}
		internal static void CleanupDatabase(bool preserveDeletedContentMemory = false, int maxDegreeOfParallelism = -1, IProgress<(int Checked, int Total)>? progress = null) {
			int oldCount = Database.Count;
			var st = Stopwatch.StartNew();
			var missing = FindMissingFiles(maxDegreeOfParallelism, progress);

			if (!preserveDeletedContentMemory) {
				Database.RemoveWhere(a => missing.Contains(a) || a.Flags.Any(EntryFlags.MetadataError | EntryFlags.ThumbnailError));
			}
			else {
				// Remember-deleted-content mode: a missing file on a mounted drive whose entry
				// still carries comparable data is a tombstone — the memory that recognizes
				// re-downloads — and a missing file on an unmounted drive is merely offline.
				// Neither is removed. What still goes: error-flagged entries (excluded from
				// comparison anyway, so they hold no re-download memory) and entries gone from
				// a mounted drive with no comparable data at all (can never match, never heal).
				var driveReady = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
				Database.RemoveWhere(a => {
					if (a.Flags.Any(EntryFlags.MetadataError | EntryFlags.ThumbnailError))
						return true;
					if (!missing.Contains(a))
						return false;
					bool hasComparableData = a.AudioFingerprint != null;
					if (!hasComparableData && a.grayBytes != null)
						foreach (var v in a.grayBytes.Values)
							if (v != null) { hasComparableData = true; break; }
					if (hasComparableData)
						return false;                                   // tombstone (or offline) — keep
					string root = Path.GetPathRoot(a.Path) ?? string.Empty;
					if (!driveReady.TryGetValue(root, out bool ready))
						driveReady[root] = ready = ScanEngine.IsDriveReady(a.Path);
					return ready;                                       // ghost on a mounted drive — remove
				});
			}

			st.Stop();
			Logger.Instance.Info(
				$"Database cleanup has finished in: {st.Elapsed}, {oldCount - Database.Count} entries have been removed");
			SaveDatabase();
		}
		/// <summary>The database as it was when a save was asked for: the set may change while it is written.</summary>
		sealed record Snapshot(long Number, string Folder, int Version, int ImageHashPipeline, FileEntry[] Entries);

		/// <summary>Held while the database file is read or written: all saves share one temp file.</summary>
		internal static readonly object saveLock = new();
		static long snapshotCount;
		static (string? Folder, long Number) lastWritten; // guarded by saveLock

		static readonly object pendingLock = new();
		static Snapshot? pendingSave;       // guarded by pendingLock, as are the next two
		static bool pendingSaveRunning;
		static Task backgroundSave = Task.CompletedTask;

		static Snapshot TakeSnapshot() =>
			new(Interlocked.Increment(ref snapshotCount), DatabaseFolder, DbWrapper.Version, DbWrapper.ImageHashPipeline, Database.ToArray());

		internal static void SaveDatabase() => WriteSnapshot(TakeSnapshot());

		/// <summary>
		/// Saves the database as it is now without waiting for it. Call it from the thread that
		/// changes the database. Requests made while a save is running are answered by one more
		/// save of the newest state. The task fails when that state could not be written.
		/// </summary>
		internal static Task SaveDatabaseInBackground() {
			lock (pendingLock) {
				pendingSave = TakeSnapshot();
				if (!pendingSaveRunning) {
					pendingSaveRunning = true;
					backgroundSave = Task.Run(WritePendingSaves);
				}
				return backgroundSave;
			}
		}

		static void WritePendingSaves() {
			Exception? error = null;
			while (true) {
				Snapshot snapshot;
				lock (pendingLock) {
					if (pendingSave == null) {
						pendingSaveRunning = false;
						break;
					}
					snapshot = pendingSave;
					pendingSave = null;
				}
				try {
					WriteSnapshot(snapshot);
					error = null;
				}
				catch (Exception ex) {
					error = ex; // a newer state may still get through
				}
			}
			if (error != null)
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
		}

		/// <summary>Waits for a background save. Its failure is the business of whoever asked for it.</summary>
		internal static void FinishPendingSave() {
			Task save;
			lock (pendingLock)
				save = backgroundSave;
			try { save.Wait(); }
			catch (AggregateException ex) { Logger.Instance.Warn($"Saving the database failed: {ex.InnerException?.Message}"); }
		}

		static void WriteSnapshot(Snapshot snapshot) {
			lock (saveLock) {
				// A newer state got here first: writing this one would undo it.
				if (lastWritten.Folder == snapshot.Folder && lastWritten.Number > snapshot.Number)
					return;
				WriteDatabase(snapshot);
				lastWritten = (snapshot.Folder, snapshot.Number);
			}
		}

		static void WriteDatabase(Snapshot snapshot) {
			Logger.Instance.Info($"Save scanned files to disk ({snapshot.Entries.Length:N0} files).");

			string tempPath = FileUtils.SafePathCombine(snapshot.Folder, TempDatabaseName);
			// The entries are written one by one; the default 4 KB buffer made every save
			// several times slower for a large database (#952).
			using (FileStream stream = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.Read, 128 * 1024))
				SerializeDatabaseStreaming(stream, snapshot);
			//Reason: https://github.com/0x90d/videoduplicatefinder/issues/247
			File.Move(tempPath, FileUtils.SafePathCombine(snapshot.Folder, DatabaseName), true);

			if (pendingFingerprintHealMarker) {
				try {
					File.WriteAllText(FingerprintHealMarkerPath, "Fingerprint error flags were reset once after the Stop-poisoning fix. Delete this file to run the reset again on next load.");
					pendingFingerprintHealMarker = false;
				}
				catch (Exception) { }
			}
		}

		/// <summary>
		/// Writes the database one <see cref="FileEntry"/> at a time so peak memory stays
		/// at a single serialized entry regardless of how many entries there are. The old
		/// whole-graph <c>SerializeAsync(stream, wrapper)</c> buffered the entire payload
		/// (multiple GB for libraries past ~1M files) in memory on top of the live object
		/// graph, which got the process OOM-killed mid-save (#814).
		///
		/// Layout: magic | Version (int32 LE) | ImageHashPipeline (int32 LE) |
		///         repeated [ entryLength (int32 LE >= 0) | MemoryPack(FileEntry) ] |
		///         terminator (int32 LE == -1).
		/// </summary>
		static void SerializeDatabaseStreaming(Stream stream, Snapshot snapshot) {
			stream.Write(FormatMagicStreaming);
			Span<byte> intBuf = stackalloc byte[sizeof(int)];
			BinaryPrimitives.WriteInt32LittleEndian(intBuf, snapshot.Version);
			stream.Write(intBuf);
			BinaryPrimitives.WriteInt32LittleEndian(intBuf, snapshot.ImageHashPipeline);
			stream.Write(intBuf);

			// A checkpoint save runs while scan threads are still populating per-entry hash
			// dictionaries. The set itself is not structurally modified during a scan.
			var buffer = new ArrayBufferWriter<byte>(1 << 16);
			int skipped = 0;
			foreach (FileEntry entry in snapshot.Entries) {
				buffer.ResetWrittenCount();
				try {
					MemoryPackSerializer.Serialize(buffer, entry);
				}
				catch (Exception) {
					// A periodic checkpoint can catch an entry whose hash dictionary is
					// being mutated by a worker thread ("Collection was modified"). Skip it
					// for this snapshot — it stays in memory and lands in the next save. The
					// final end-of-scan save runs with no concurrency, so it never skips.
					skipped++;
					continue;
				}
				BinaryPrimitives.WriteInt32LittleEndian(intBuf, buffer.WrittenCount);
				stream.Write(intBuf);
				stream.Write(buffer.WrittenSpan);
			}
			BinaryPrimitives.WriteInt32LittleEndian(intBuf, -1);
			stream.Write(intBuf);

			if (skipped > 0)
				Logger.Instance.Info($"Database checkpoint skipped {skipped:N0} entries still being hashed; they will be saved on the next checkpoint.");
		}

		/// <summary>
		/// Reads the streaming format written by <see cref="SerializeDatabaseStreaming"/>.
		/// A truncated file (e.g. a crash mid-save) runs out of bytes before the terminator
		/// and throws, which the caller treats as a load failure — so a half-written temp
		/// file never masquerades as an empty database.
		/// </summary>
		static DatabaseWrapper DeserializeDatabaseStreaming(Stream stream) {
			var wrapper = new DatabaseWrapper { Entries = new() };
			Span<byte> intBuf = stackalloc byte[sizeof(int)];
			stream.ReadExactly(intBuf);
			wrapper.Version = BinaryPrimitives.ReadInt32LittleEndian(intBuf);
			stream.ReadExactly(intBuf);
			wrapper.ImageHashPipeline = BinaryPrimitives.ReadInt32LittleEndian(intBuf);

			byte[] buffer = new byte[1 << 16];
			while (true) {
				stream.ReadExactly(intBuf);
				int length = BinaryPrimitives.ReadInt32LittleEndian(intBuf);
				if (length == -1)
					break;
				if (length < 0)
					throw new InvalidDataException($"Corrupt database: negative entry length {length}.");
				if (length > buffer.Length)
					buffer = new byte[length];
				stream.ReadExactly(buffer.AsSpan(0, length));
				FileEntry entry = MemoryPackSerializer.Deserialize<FileEntry>(buffer.AsSpan(0, length))
					?? throw new InvalidDataException("Corrupt database: an entry deserialized to null.");
				wrapper.Entries.Add(entry);
			}
			return wrapper;
		}
		internal static void ClearDatabase() {
			Database.Clear();
			SaveDatabase();
		}
		internal static void BlacklistFileEntry(string filePath) {
			// Matched by path alone: new FileEntry(path) reads the file's size and threw when
			// excluding a result whose file had been moved or deleted since the scan.
			if (!Database.TryGetValue(new FileEntry { _Path = filePath }, out FileEntry? actualValue))
				return;
			actualValue.Flags.Set(EntryFlags.ManuallyExcluded);
		}
		internal static void UpdateFilePath(string newPath, FileEntry dbEntry) {
			Database.Remove(dbEntry);
			dbEntry.Path = newPath;
			// Whatever was stored under the new path describes a file that is gone (renamed over, or
			// deleted before). Add alone would keep it and drop the moved file's analysis (#952).
			Database.Remove(dbEntry);
			Database.Add(dbEntry);
		}
		// Typed JsonTypeInfo overloads only: the generic overloads carry
		// RequiresUnreferencedCode/RequiresDynamicCode and pollute Native AOT publish
		// logs even though metadata is source-generated. WriteIndented is the only
		// caller-supplied option that matters here; everything else is fixed by the
		// contexts (IncludeFields, case-insensitive names).
		internal static bool ExportDatabaseToJson(string jsonFile, JsonSerializerOptions options) {
			try {
				// File.Create, not OpenWrite: overwriting a previously larger export with
				// OpenWrite leaves trailing garbage that breaks re-import.
				using var stream = File.Create(jsonFile);
				JsonSerializer.Serialize(stream, DbWrapper, options.WriteIndented
					? CoreJsonPrettyContext.Default.DatabaseWrapper
					: CoreJsonContext.Default.DatabaseWrapper);
				stream.Close();
			}
			catch (JsonException e) {
				Logger.Instance.Error($"Failed to serialize database to json because: {e}");
				return false;
			}
			catch (Exception e) {
				Logger.Instance.Error($"Failed to export database to json because: {e}");
				return false;
			}
			return true;
		}
		/// <summary>
		/// Writes a privacy-preserving graybytes dump for bug reports: the 32x32 grayscale
		/// hashes and pHashes VDF computed for every entry, but <b>no file paths or names</b>
		/// (entries are anonymized to a running id). Lets maintainers diagnose extraction bugs
		/// (e.g. degenerate/duplicate graybytes producing false matches) from the actual stored
		/// data without the user having to hand over their library's paths. Written with
		/// Utf8JsonWriter so it stays AOT/trim safe.
		/// </summary>
		internal static bool ExportGrayBytesDiagnostic(string jsonFile) {
			try {
				using var stream = File.Create(jsonFile);
				using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false });
				w.WriteStartObject();
				w.WriteString("note", "Path-scrubbed VDF graybytes diagnostic. Contains NO file paths or names. " +
					"grayFrames are base64-encoded 32x32 grayscale buffers (1024 bytes each), ordered by sample position.");
				w.WriteNumber("entryCount", Database.Count);
				w.WriteStartArray("entries");
				int id = 0;
				foreach (FileEntry e in Database) {
					w.WriteStartObject();
					w.WriteNumber("id", id++);
					w.WriteBoolean("isImage", e.IsImage);
					var stream0 = e.mediaInfo?.Streams?.FirstOrDefault(s => s.Width > 0 && s.Height > 0);
					w.WriteNumber("width", stream0?.Width ?? 0);
					w.WriteNumber("height", stream0?.Height ?? 0);
					w.WriteNumber("durationSeconds", e.mediaInfo?.Duration.TotalSeconds ?? 0d);
					w.WriteBoolean("tooDark", e.IsTooDark);
					w.WriteBoolean("thumbnailError", e.HasThubmanilError);
					w.WriteStartArray("grayFrames");
					foreach (var kv in e.grayBytes.OrderBy(k => k.Key)) {
						if (kv.Value == null)
							w.WriteNullValue();
						else
							w.WriteBase64StringValue(kv.Value);
					}
					w.WriteEndArray();
					w.WriteStartArray("pHashes");
					foreach (var kv in e.PHashes.OrderBy(k => k.Key)) {
						if (kv.Value == null)
							w.WriteNullValue();
						else
							w.WriteNumberValue(kv.Value.Value);
					}
					w.WriteEndArray();
					w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteEndObject();
				w.Flush();
				return true;
			}
			catch (Exception e) {
				Logger.Instance.Error($"Failed to export graybytes diagnostic: {e}");
				return false;
			}
		}

		internal static bool ImportDatabaseFromJson(string jsonFile, JsonSerializerOptions options) {
			try {
				using var stream = File.OpenRead(jsonFile);
				DbWrapper = JsonSerializer.Deserialize(stream, CoreJsonContext.Default.DatabaseWrapper)!;
				stream.Close();
			}
			catch (JsonException e) {
				Logger.Instance.Error($"Failed to deserialize database from json because: {e}");
				return false;
			}
			catch (Exception e) {
				Logger.Instance.Error($"Failed to import database from json because: {e}");
				return false;
			}
			return true;
		}
	}
}
