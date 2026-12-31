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
using System.Linq;
using System.Text;
using VDF.Core.Utils;

namespace VDF.Core.AI {
	/// <summary>
	/// Keeps what <see cref="AiPartialVerifier"/> measured for a pair, so a rescan does not decode
	/// the same frames again. The measured values are stored, not the verdict: changing the limits
	/// needs no decoding. Keyed by size and modification time of both files, like
	/// <see cref="DenseEmbeddingStore"/>, and losing the file only costs time.
	/// </summary>
	internal sealed class AiPartialVerifyCache {
		// Bump the number whenever AiPartialVerifier measures something else for the same files.
		static ReadOnlySpan<byte> Magic => "VDFAV001"u8;
		internal const string FileName = "AiPartialVerifyCache.bin";

		internal readonly record struct Identity(string Path, long Size, long ModifiedTicks);
		internal readonly record struct PairKey(Identity Source, Identity Clip, int OffsetSeconds, int Reach);

		readonly ConcurrentDictionary<PairKey, AiPartialVerifier.Measurement> results = new();
		readonly object saveLock = new();

		internal static string FilePath => TestOverridePath ?? Path.Combine(DatabaseUtils.GetDatabaseFolderPath(), FileName);

		/// <summary>Test seam: redirects the cache away from the real database folder.</summary>
		internal static string? TestOverridePath;

		/// <summary>The file could not be loaded this time and is not written either (<see cref="AiDataFile"/>).</summary>
		internal bool LoadFailed { get; private set; }

		internal int Count => results.Count;
		internal bool TryGet(PairKey key, out AiPartialVerifier.Measurement measurement) => results.TryGetValue(key, out measurement);
		internal void Put(PairKey key, AiPartialVerifier.Measurement measurement) => results[key] = measurement;

		internal static AiPartialVerifyCache Load(string file) {
			var cache = new AiPartialVerifyCache();
			if (!File.Exists(file))
				return cache;
			try {
				using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
				using var r = new BinaryReader(stream, Encoding.UTF8);
				if (!r.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
					return cache;
				Identity ReadIdentity() => new(r.ReadString(), r.ReadInt64(), r.ReadInt64());
				while (stream.Position < stream.Length)
					cache.results[new PairKey(ReadIdentity(), ReadIdentity(), r.ReadInt32(), r.ReadInt32())] =
						new AiPartialVerifier.Measurement(r.ReadDouble(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadInt32());
			}
			catch (Exception e) {
				cache.results.Clear();
				cache.LoadFailed = AiDataFile.HasToStay(e, file);
			}
			return cache;
		}

		/// <param name="keepOnly">Every path in the scan database; pairs with another file are dropped. Null keeps all.</param>
		/// <param name="current">This scan's files: pairs of an earlier version of one of them are dropped.</param>
		internal void Save(string file, IReadOnlySet<string>? keepOnly, IReadOnlyDictionary<string, Identity>? current = null) {
			if (LoadFailed)
				return;
			string temp = file + ".tmp";
			try {
				lock (saveLock) {
					bool Stale(Identity id) => keepOnly != null && !keepOnly.Contains(id.Path) ||
						current != null && current.TryGetValue(id.Path, out var now) && now != id;
					foreach (var key in results.Keys.Where(k => Stale(k.Source) || Stale(k.Clip)).ToList())
						results.TryRemove(key, out _);
					using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
					using (var w = new BinaryWriter(stream, Encoding.UTF8)) {
						void WriteIdentity(Identity id) {
							w.Write(id.Path);
							w.Write(id.Size);
							w.Write(id.ModifiedTicks);
						}
						w.Write(Magic);
						foreach (var (key, m) in results) {
							WriteIdentity(key.Source);
							WriteIdentity(key.Clip);
							w.Write(key.OffsetSeconds);
							w.Write(key.Reach);
							w.Write(m.OffsetSeconds);
							w.Write(m.Embedding);
							w.Write(m.Lead);
							w.Write(m.Motion);
							w.Write(m.Frames);
						}
					}
					File.Move(temp, file, overwrite: true);
				}
			}
			catch (Exception e) {
				Logger.Instance.Warn($"AI partial detection: could not save the verification cache: {e.Message}");
				try { File.Delete(temp); } catch { }
			}
		}

		/// <summary>Drops the pairs with a file that is not in <paramref name="keepOnly"/> (database paths) and returns how many.</summary>
		internal static int Trim(string file, IReadOnlySet<string> keepOnly) {
			var cache = Load(file);
			int stale = cache.results.Keys.Count(k => !keepOnly.Contains(k.Source.Path) || !keepOnly.Contains(k.Clip.Path));
			if (stale > 0)
				cache.Save(file, keepOnly);
			return stale;
		}
	}
}
