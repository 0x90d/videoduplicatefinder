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
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VDF.Core.Utils {
	/// <summary>
	/// Sidecar file with the per-frame audio fingerprints the database's one-second blocks are made
	/// of (<see cref="FFTools.ChromaprintEngine.ExtractFrameFingerprints"/>), so that the second look at
	/// near misses does not have to read a clip's audio again. NOT part of the scan database: about
	/// 116 KB per hour of footage would have to be loaded into memory for the few files that need it.
	/// Here only an index is in memory, and frames are read from the disk one file at a time.
	///
	/// Records are looked up by the content of the entry's <see cref="FileEntry.AudioFingerprint"/>:
	/// one whose fingerprint changed no longer finds its old frames, and one that was renamed, moved
	/// or relinked still does, without the store having to hear about it.
	///
	/// Records are only ever appended, straight to the file, so whatever ends the process costs at most
	/// the record being written. The file is rewritten only by <see cref="Prune"/>. Best effort: every
	/// failure is a warning, and the caller reads the video instead. Thread-safe.
	///
	/// A stopped scan can still be finishing when the next one starts, and the file cannot be opened
	/// twice, so everyone in this process who opens it gets the same store. It is closed when the last
	/// of them has disposed it, which each does exactly once.
	/// </summary>
	internal sealed class AudioFrameStore : IDisposable {
		[StructLayout(LayoutKind.Sequential, Pack = 4)]
		struct RecordHeader {
			public uint Marker;
			public int FingerprintLength;
			public ulong FingerprintHash;
			public ulong FramesHash;
			public int FrameCount;
		}

		readonly record struct Key(ulong FingerprintHash, int FingerprintLength);

		static ReadOnlySpan<byte> Magic => "VDFAF001"u8;
		const uint RecordMarker = 0x4D524641; // "AFRM"
		const int HeaderSize = 28;
		const int MaxFrameCount = 1 << 26; // three months of audio
		internal const string FileName = "AudioFrames.bin";

		static readonly Dictionary<string, AudioFrameStore> openStores = new(CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

		readonly object sync = new();
		readonly string path;
		readonly Dictionary<Key, (long Offset, int FrameCount)> index = new();
		SafeFileHandle? file; // null once disposed, or when the file could not be reopened
		long end; // where the next record goes
		bool writeFailed;
		volatile bool rewriting;
		int users = 1; // guarded by openStores

		internal static string FilePath => Path.Combine(DatabaseUtils.GetDatabaseFolderPath(), FileName);

		internal int Count { get { lock (sync) return index.Count; } }

		AudioFrameStore(string path) {
			this.path = path;
			OpenFile();
		}

		/// <summary>Null, with a warning, when the file cannot be used, e.g. because another VDF process has it open.</summary>
		internal static AudioFrameStore? Open(string path) {
			try {
				path = Path.GetFullPath(path);
				lock (openStores) {
					if (openStores.TryGetValue(path, out AudioFrameStore? store) && store.TryShare())
						return store;
					return openStores[path] = new AudioFrameStore(path);
				}
			}
			catch (Exception e) {
				Logger.Instance.Warn($"Partial clip detection: the stored audio frames cannot be used, near misses are read from the videos ({e.Message}): {path}");
				return null;
			}
		}

		bool TryShare() {
			lock (sync) {
				if (file == null)
					return false;
				writeFailed = false; // the disk may have space again
			}
			users++;
			return true;
		}

		void OpenFile() {
			// Not shared: two processes appending at once would overwrite each other's records.
			SafeFileHandle handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
			try {
				BuildIndex(handle);
				file = handle;
			}
			catch {
				handle.Dispose();
				throw;
			}
		}

		/// <summary>
		/// Reads the record headers, and drops what a write that never finished left at the end. Damage
		/// further up costs the records it hit: the ones behind it are searched for.
		/// </summary>
		void BuildIndex(SafeFileHandle handle) {
			index.Clear();
			long length = RandomAccess.GetLength(handle);
			var buffer = new byte[1 << 16];
			int buffered = ReadUpTo(handle, buffer, 0);
			if (!buffer.AsSpan(0, buffered).StartsWith(Magic)) {
				if (length > 0)
					Logger.Instance.Warn($"Partial clip detection: the stored audio frames are unreadable, starting over: {path}");
				RandomAccess.SetLength(handle, 0);
				RandomAccess.Write(handle, Magic, 0);
				end = Magic.Length;
				return;
			}

			end = Magic.Length;
			long bufferStart = 0, position = Magic.Length, searchFrom = Magic.Length;
			while (position + HeaderSize <= length) {
				if (position + HeaderSize > bufferStart + buffered) {
					bufferStart = position;
					buffered = ReadUpTo(handle, buffer, position);
					if (buffered < HeaderSize)
						throw new EndOfStreamException();
				}
				var header = MemoryMarshal.Read<RecordHeader>(buffer.AsSpan((int)(position - bufferStart)));
				long next = position + HeaderSize + header.FrameCount * (long)sizeof(uint);
				if (header.Marker != RecordMarker || header.FrameCount is <= 0 or > MaxFrameCount || next > length) {
					// The record before may be the damaged one, with a length that led here: the search
					// starts inside it, and where the last search ended at the earliest.
					if (FindRecord(handle, searchFrom, length) is not { } found)
						break;
					Logger.Instance.Warn($"Partial clip detection: the stored audio frames are damaged, some videos may have to be read again: {path}");
					position = found;
					searchFrom = found + HeaderSize;
					bufferStart = buffered = 0; // the buffer may be behind the record found
					continue;
				}
				index[new Key(header.FingerprintHash, header.FingerprintLength)] = (position, header.FrameCount);
				searchFrom = position + HeaderSize;
				end = position = next;
			}
			if (end < length) {
				Logger.Instance.Warn($"Partial clip detection: the stored audio frames end in an unfinished record, dropped {length - end} byte(s): {path}");
				RandomAccess.SetLength(handle, end);
			}
		}

		/// <summary>The next record at or after <paramref name="from"/> whose frames are intact; null when there is none.</summary>
		static long? FindRecord(SafeFileHandle handle, long from, long length) {
			var buffer = new byte[1 << 16];
			// Everything in the file is a multiple of 4 bytes long.
			for (long start = from; start + HeaderSize <= length; start += buffer.Length) {
				ReadOnlySpan<uint> values = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan(0, ReadUpTo(handle, buffer, start) & ~3));
				for (int i = 0; i < values.Length; i++) {
					int skip = values[i..].IndexOf(RecordMarker);
					if (skip < 0)
						break;
					i += skip;
					// Frames can hold the marker's value too, so only a record that proves to be one counts.
					long offset = start + i * (long)sizeof(uint);
					if (IsIntact(handle, offset, length))
						return offset;
				}
			}
			return null;
		}

		static bool IsIntact(SafeFileHandle handle, long offset, long length) {
			Span<byte> bytes = stackalloc byte[HeaderSize];
			if (ReadUpTo(handle, bytes, offset) != HeaderSize)
				return false;
			var header = MemoryMarshal.Read<RecordHeader>(bytes);
			return header.Marker == RecordMarker && header.FrameCount is > 0 and <= MaxFrameCount &&
				offset + HeaderSize + header.FrameCount * (long)sizeof(uint) <= length &&
				ReadFrames(handle, offset, header.FrameCount) != null;
		}

		/// <summary>The frames of the record at <paramref name="offset"/>; null when they are not the ones written.</summary>
		static uint[]? ReadFrames(SafeFileHandle handle, long offset, int frameCount) {
			byte[] bytes = new byte[HeaderSize + frameCount * sizeof(uint)];
			if (ReadUpTo(handle, bytes, offset) != bytes.Length)
				return null;
			uint[] frames = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(HeaderSize)).ToArray();
			return PartialClipCache.HashFingerprint(frames) == MemoryMarshal.Read<RecordHeader>(bytes).FramesHash ? frames : null;
		}

		static int ReadUpTo(SafeFileHandle handle, Span<byte> buffer, long offset) {
			int total = 0;
			while (total < buffer.Length) {
				int read = RandomAccess.Read(handle, buffer[total..], offset + total);
				if (read == 0)
					break;
				total += read;
			}
			return total;
		}

		static Key KeyOf(uint[] fingerprint) => new(PartialClipCache.HashFingerprint(fingerprint), fingerprint.Length);

		internal bool Contains(uint[] fingerprint) {
			Key key = KeyOf(fingerprint);
			lock (sync)
				return index.ContainsKey(key);
		}

		/// <summary>The frames stored for an entry's audio fingerprint; null when there are none or they are damaged.</summary>
		internal uint[]? TryGet(uint[] fingerprint) {
			Key key = KeyOf(fingerprint);
			lock (sync) {
				if (file == null || !index.TryGetValue(key, out var record))
					return null;
				try {
					if (ReadFrames(file, record.Offset, record.FrameCount) is { } frames)
						return frames;
					Logger.Instance.Warn($"Partial clip detection: a record of stored audio frames is damaged, the video is read again: {path}");
				}
				catch (Exception e) {
					Logger.Instance.Warn($"Partial clip detection: could not read stored audio frames, the video is read again: {e.Message}");
				}
				index.Remove(key); // so that the frames of the new read are stored
				return null;
			}
		}

		internal void Put(uint[] fingerprint, uint[] frames) {
			if (frames.Length is 0 or > MaxFrameCount)
				return;
			Key key = KeyOf(fingerprint);
			byte[] record = new byte[HeaderSize + frames.Length * sizeof(uint)];
			MemoryMarshal.Write(record, new RecordHeader {
				Marker = RecordMarker,
				FingerprintLength = key.FingerprintLength,
				FingerprintHash = key.FingerprintHash,
				FramesHash = PartialClipCache.HashFingerprint(frames),
				FrameCount = frames.Length,
			});
			MemoryMarshal.AsBytes(frames.AsSpan()).CopyTo(record.AsSpan(HeaderSize));
			lock (sync) {
				if (file == null || writeFailed || index.ContainsKey(key))
					return;
				try {
					RandomAccess.Write(file, record, end);
					index[key] = (end, frames.Length);
					end += record.Length;
				}
				catch (Exception e) {
					// Most likely a full disk: one warning instead of one per video.
					writeFailed = true;
					Logger.Instance.Warn($"Partial clip detection: could not store audio frames, no more are stored in this scan: {e.Message}");
				}
			}
		}

		/// <summary>Makes everything stored so far survive a power loss too. Callable at any time, also after Dispose.</summary>
		internal void Flush() {
			// Prune flushes what it writes. Waiting for it would hold up whoever saves the progress, e.g.
			// the closing app, and lock up if Prune in turn waits for that thread to show its progress.
			if (rewriting)
				return;
			lock (sync) {
				if (file == null)
					return;
				try {
					RandomAccess.FlushToDisk(file);
				}
				catch (Exception e) {
					Logger.Instance.Warn($"Partial clip detection: could not flush the stored audio frames: {e.Message}");
				}
			}
		}

		/// <summary>
		/// Drops the records of fingerprints that are not in <paramref name="databaseFingerprints"/>, which
		/// should be those of the whole database, not only of the current scan. That rewrites the file, up
		/// to several GB for a large library, so it waits until a quarter of the file can go.
		/// </summary>
		/// <param name="onRecord">Called with the records done and their total, first with 0 before the
		/// rewriting starts. Not called when there is nothing to rewrite.</param>
		/// <param name="always">Do not wait for a quarter.</param>
		/// <returns>How many records were dropped.</returns>
		internal int Prune(IEnumerable<uint[]> databaseFingerprints, Action<int, int>? onRecord = null, CancellationToken ct = default, bool always = false) {
			var known = databaseFingerprints.Select(KeyOf).ToHashSet();
			lock (sync) {
				if (file == null)
					return 0;
				int before = index.Count;
				var kept = index.Where(r => known.Contains(r.Key)).Select(r => r.Value).OrderBy(r => r.Offset).ToList();
				long keptLength = Magic.Length + kept.Sum(r => HeaderSize + r.FrameCount * (long)sizeof(uint));
				if (keptLength == end || !always && end - keptLength < end / 4)
					return 0;

				string temp = path + ".tmp";
				rewriting = true;
				try {
					using (SafeFileHandle target = File.OpenHandle(temp, FileMode.Create, FileAccess.Write, FileShare.None)) {
						RandomAccess.Write(target, Magic, 0);
						long written = Magic.Length;
						int done = 0;
						onRecord?.Invoke(done, kept.Count);
						foreach (var (offset, frameCount) in kept) {
							ct.ThrowIfCancellationRequested();
							byte[] record = new byte[HeaderSize + frameCount * sizeof(uint)];
							if (ReadUpTo(file, record, offset) != record.Length)
								throw new EndOfStreamException();
							RandomAccess.Write(target, record, written);
							written += record.Length;
							onRecord?.Invoke(++done, kept.Count);
						}
						RandomAccess.FlushToDisk(target);
					}
					file.Dispose(); // Windows does not replace an open file
					file = null;
					File.Move(temp, path, overwrite: true);
				}
				catch (OperationCanceledException) {
					try { File.Delete(temp); } catch (Exception) { }
				}
				catch (Exception e) {
					Logger.Instance.Warn($"Partial clip detection: could not remove the stored audio frames of removed videos: {e.Message}");
					try { File.Delete(temp); } catch (Exception) { }
				}
				finally {
					rewriting = false;
				}
				if (file != null)
					return 0;
				try {
					OpenFile();
				}
				catch (Exception e) {
					Logger.Instance.Warn($"Partial clip detection: could not reopen the stored audio frames: {e.Message}");
				}
				return before - kept.Count;
			}
		}

		/// <summary>Drops the records of videos that left the database, and returns how many.</summary>
		internal static int Trim(string path, IEnumerable<uint[]> databaseFingerprints) {
			if (!File.Exists(path))
				return 0;
			using AudioFrameStore? store = Open(path);
			return store?.Prune(databaseFingerprints, always: true) ?? 0;
		}

		public void Dispose() {
			Flush();
			lock (openStores) {
				if (users == 0 || --users > 0)
					return;
				if (openStores.GetValueOrDefault(path) == this)
					openStores.Remove(path);
				lock (sync) {
					file?.Dispose();
					file = null;
				}
			}
		}
	}
}
