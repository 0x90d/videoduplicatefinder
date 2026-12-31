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

namespace VDF.Core.Utils {
	/// <summary>
	/// Remembers the audio partial-clip comparison results of the last completed scan, so a
	/// rescan only compares pairs that involve a new or changed video. A pair's result is a
	/// pure function of both fingerprints, both durations, both paths (folder gate) and the
	/// settings below, so reusing it is exact whenever all of those are unchanged.
	/// A stale file (after a database cleanup or "clear database") is harmless for the same
	/// reason: every entry is looked up by path + fingerprint hash + length + duration, so an
	/// entry that changed or vanished is simply not covered and is compared afresh.
	/// Unlike the visual cache, a save keeps only the files of its own scan: "covered" means
	/// every pair among the covered files was compared, so carrying over a file that was
	/// absent from a scan would make its pairs with files added since look compared.
	/// A pair just below the threshold is only settled once its clip's audio was read a second time
	/// (<see cref="ScanEngine.PartialClipNearMissSimilarity"/>). Settled ones are matches or nothing;
	/// the others are stored as open, so the next scan still gives them their second look.
	/// A comparison that was interrupted is kept too, in a second file (<see cref="SaveInterrupted"/>):
	/// there only the pairs of the sources it finished count as compared.
	/// </summary>
	internal sealed class PartialClipCache {
		/// <summary>
		/// Bump whenever <see cref="ScanEngine.SlidingWindowCompare"/>, the pair prefilters in
		/// <see cref="ScanEngine.ScanForPartialDuplicates"/>, the near-miss check
		/// (<see cref="ScanEngine.PartialClipNearMissSimilarity"/>,
		/// <see cref="ScanEngine.CompareShiftedFingerprints"/>), the folder check
		/// (<see cref="ScanEngine.SameFolderAtDepth"/>) or the shared candidate loop change
		/// behaviour: cached results from the old behaviour would otherwise be reused.
		/// Not bumped when the shifted fingerprints of the near-miss check came to be made from the frames
		/// of one pass over the audio (<see cref="FFTools.ChromaprintEngine.ShiftedFingerprints"/>) instead of
		/// one pass per shift: they describe the same audio at starts at most 0.01 seconds apart, so a pair
		/// settled either way is as valid as one settled now, and settling them all again takes hours.
		/// </summary>
		internal const int FormatVersion = 4;

		const int Magic = 0x43435056; // "VPCC"
		internal const string FileName = "PartialClipCache.bin";

		// What interrupted scans compared, in a file of its own: writing it can never cost the complete
		// cache, and that one keeps its format. Holds several comparisons, because a scan stopped soon
		// after files were added, removed or a setting changed knows less than the one before it.
		const int InterruptedMagic = 0x49435056; // "VPCI"
		internal const string InterruptedFileName = "PartialClipCache.interrupted.bin";
		// Each is about as large as the complete cache. Scans that go on where another one stopped
		// replace it, so more than two or three are rare; those that got least far go first.
		const int MaxInterrupted = 8;

		internal readonly record struct Identity(string Path, ulong FingerprintHash, int FingerprintLength, long DurationTicks);

		/// <summary>Everything besides the identities that decides which pairs are compared and what counts as a match.</summary>
		internal readonly record struct SettingsKey(float Threshold, double MinRatio, int FolderMatchMode, int SameFolderDepth);

		/// <summary>
		/// Files in the order they were compared, longest first, and what came out. A file's flag in
		/// <paramref name="SourceDone"/> says that it was compared, as the source, with every file after it.
		/// The complete cache is one of these with every flag set; an interrupted scan leaves one with some.
		/// </summary>
		sealed record Comparison(SettingsKey Key, Identity[] Files, bool[] SourceDone,
			List<(int sourceIdx, int clipIdx, float sim, double offsetSec)> Matches, List<(int sourceIdx, int clipIdx)> OpenNearMisses);

		readonly Identity[] current;
		readonly Dictionary<Identity, int> currentIndex;
		// One bit per comparison mapped onto the current files, the first being the complete cache's.
		// A pair is known when one comparison holds both files and finished the source, which is one
		// AND for billions of pairs, however many comparisons there are.
		readonly ulong[] heldBy;
		readonly ulong[] sourceDoneIn;
		readonly bool[] settled;
		int comparisonCount;
		readonly Dictionary<long, (float sim, double offsetSec)> matches = new();
		readonly HashSet<long> openNearMisses = new();
		readonly List<Comparison> interrupted = new();
		int sourcesSaved;

		PartialClipCache(Identity[] current) {
			this.current = current;
			currentIndex = UniqueIdentityIndex(current);
			heldBy = new ulong[current.Length];
			sourceDoneIn = new ulong[current.Length];
			settled = new bool[current.Length];
		}

		/// <summary>Whether the file is in the complete cache: its pairs with all others in there are known.</summary>
		internal bool IsCovered(int index) => (heldBy[index] & 1) != 0;

		/// <summary>Whether the pair's result is known, from the complete cache or an interrupted scan.</summary>
		internal bool IsCompared(int sourceIdx, int clipIdx) => (sourceDoneIn[sourceIdx] & heldBy[clipIdx]) != 0;

		/// <summary>Whether the results of all pairs with this source are known.</summary>
		internal bool IsSourceSettled(int index) => settled[index];

		internal bool TryGetMatch(int sourceIdx, int clipIdx, out (float sim, double offsetSec) match) =>
			matches.TryGetValue(PairKey(sourceIdx, clipIdx), out match);

		/// <summary>Whether the pair scored just below the threshold and never got its second look.</summary>
		internal bool IsOpenNearMiss(int sourceIdx, int clipIdx) => openNearMisses.Contains(PairKey(sourceIdx, clipIdx));

		/// <summary>Maps a stored comparison onto the current files.</summary>
		/// <param name="complete">Every source was compared, so a pair is known whichever of the two came first.</param>
		void Add(Comparison comparison, bool complete) {
			var mapped = new int[comparison.Files.Length]; // stored index -> current index, -1 when gone
			var isHeld = new bool[current.Length];
			int last = -1;
			for (int k = 0; k < mapped.Length; k++) {
				// "Compared with every file after it" only holds in the order it was compared in.
				if (currentIndex.TryGetValue(comparison.Files[k], out int idx) && (complete || idx > last)) {
					mapped[k] = last = idx;
					isHeld[idx] = true;
				}
				else
					mapped[k] = -1;
			}
			// What an earlier comparison knows stays as it is: there the near miss may be settled.
			bool IsNew(int si, int ci) => mapped[si] >= 0 && mapped[ci] >= 0 && comparison.SourceDone[si] && !IsCompared(mapped[si], mapped[ci]);
			foreach (var m in comparison.Matches)
				if (IsNew(m.sourceIdx, m.clipIdx))
					matches[OrderedPairKey(mapped[m.sourceIdx], mapped[m.clipIdx])] = (m.sim, mapped[m.sourceIdx] < mapped[m.clipIdx] ? m.offsetSec : 0);
			foreach (var m in comparison.OpenNearMisses)
				if (IsNew(m.sourceIdx, m.clipIdx))
					openNearMisses.Add(OrderedPairKey(mapped[m.sourceIdx], mapped[m.clipIdx]));

			ulong bit = 1UL << comparisonCount++;
			int lastMissing = Array.LastIndexOf(isHeld, false);
			for (int k = 0; k < mapped.Length; k++) {
				if (mapped[k] < 0)
					continue;
				heldBy[mapped[k]] |= bit;
				if (!comparison.SourceDone[k])
					continue;
				sourceDoneIn[mapped[k]] |= bit;
				settled[mapped[k]] |= mapped[k] > lastMissing;
			}
		}

		static long PairKey(int sourceIdx, int clipIdx) => ((long)sourceIdx << 32) | (uint)clipIdx;

		/// <summary>
		/// The source always comes first in the scan's order. Only equally long videos can be stored the
		/// other way round: earlier versions took them in the order of the database.
		/// </summary>
		static long OrderedPairKey(int a, int b) => PairKey(Math.Min(a, b), Math.Max(a, b));

		internal static string FilePath => System.IO.Path.Combine(DatabaseUtils.GetDatabaseFolderPath(), FileName);
		internal static string InterruptedFilePath => System.IO.Path.Combine(DatabaseUtils.GetDatabaseFolderPath(), InterruptedFileName);

		/// <summary>
		/// Deterministic (FNV-1a over the uints): string/HashCode hashes are randomized per
		/// process and would never match across runs.
		/// </summary>
		internal static ulong HashFingerprint(uint[] fingerprint) {
			ulong h = 14695981039346656037UL;
			foreach (uint v in fingerprint) {
				h ^= v;
				h *= 1099511628211UL;
			}
			return h;
		}

		internal static Identity[] BuildIdentities(List<FileEntry> videos) {
			var ids = new Identity[videos.Count];
			for (int i = 0; i < ids.Length; i++) {
				var fp = videos[i].AudioFingerprint!;
				ids[i] = new Identity(videos[i].Path, HashFingerprint(fp), fp.Length, (videos[i].mediaInfo?.Duration ?? TimeSpan.Zero).Ticks);
			}
			return ids;
		}

		/// <summary>
		/// Identities occurring more than once cannot be told apart, so they are never treated
		/// as covered (and never saved): their cached matches would be ambiguous.
		/// </summary>
		static Dictionary<Identity, int> UniqueIdentityIndex(Identity[] ids) {
			var index = new Dictionary<Identity, int>(ids.Length);
			var duplicates = new HashSet<Identity>();
			for (int i = 0; i < ids.Length; i++)
				if (!index.TryAdd(ids[i], i))
					duplicates.Add(ids[i]);
			foreach (var d in duplicates)
				index.Remove(d);
			return index;
		}

		/// <summary>
		/// Reads the cache and maps it onto <paramref name="current"/>. Any problem (missing,
		/// unreadable, other version, other settings) yields an empty cache and a reason.
		/// </summary>
		internal static PartialClipCache Load(string file, SettingsKey key, Identity[] current, out string status) {
			var cache = new PartialClipCache(current);
			cache.comparisonCount = 1; // the first bit stays the complete cache's when there is none
			if (!File.Exists(file)) {
				status = "no cache file yet";
				return cache;
			}
			try {
				using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
				using var r = new BinaryReader(stream);
				if (r.ReadInt32() != Magic || r.ReadInt32() != FormatVersion) {
					status = "cache file has a different version";
					return cache;
				}
				var stored = ReadKey(r);
				if (stored != key) {
					status = "partial clip settings changed since the cache was written";
					return cache;
				}
				Comparison complete = ReadComparison(r, stored, complete: true);
				cache.comparisonCount = 0;
				cache.Add(complete, complete: true);
				status = "loaded";
			}
			catch (Exception ex) when (IsUnreadable(ex)) {
				status = "cache file is unreadable";
			}
			return cache;
		}

		/// <summary>
		/// Adds what interrupted scans compared. Returns whether any of it was compared with the
		/// current settings; the rest is only kept for the next save.
		/// </summary>
		internal bool AddInterrupted(string file, SettingsKey key) {
			if (!File.Exists(file))
				return false;
			try {
				using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
				using var r = new BinaryReader(stream);
				if (r.ReadInt32() != InterruptedMagic || r.ReadInt32() != FormatVersion)
					return false;
				int count = ReadCount(r);
				if (count > MaxInterrupted)
					throw new InvalidDataException("bad comparison count");
				for (int k = 0; k < count; k++)
					interrupted.Add(ReadComparison(r, ReadKey(r), complete: false));
			}
			catch (Exception ex) when (IsUnreadable(ex)) {
				interrupted.Clear();
				return false;
			}
			foreach (Comparison comparison in interrupted.Where(c => c.Key == key))
				Add(comparison, complete: false);
			return interrupted.Any(c => c.Key == key);
		}

		static bool IsUnreadable(Exception ex) =>
			ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OutOfMemoryException or FormatException;

		/// <summary>Each counted item needs at least a byte, so a count beyond the file size is corrupt.</summary>
		static int ReadCount(BinaryReader r) {
			int count = r.ReadInt32();
			if (count < 0 || count > r.BaseStream.Length)
				throw new InvalidDataException("bad count");
			return count;
		}

		static SettingsKey ReadKey(BinaryReader r) => new(r.ReadSingle(), r.ReadDouble(), r.ReadInt32(), r.ReadInt32());

		static void WriteKey(BinaryWriter w, SettingsKey key) {
			w.Write(key.Threshold);
			w.Write(key.MinRatio);
			w.Write(key.FolderMatchMode);
			w.Write(key.SameFolderDepth);
		}

		/// <param name="complete">The complete cache's layout: no flags, every source is done.</param>
		static Comparison ReadComparison(BinaryReader r, SettingsKey key, bool complete) {
			int count = ReadCount(r);
			var files = new Identity[count];
			var sourceDone = new bool[count];
			for (int k = 0; k < count; k++) {
				files[k] = new Identity(r.ReadString(), r.ReadUInt64(), r.ReadInt32(), r.ReadInt64());
				sourceDone[k] = complete || r.ReadBoolean();
			}
			(int si, int ci) ReadPair() {
				int si = r.ReadInt32(), ci = r.ReadInt32();
				if ((uint)si >= (uint)count || (uint)ci >= (uint)count)
					throw new InvalidDataException("bad pair index");
				return (si, ci);
			}
			var matches = new List<(int, int, float, double)>();
			for (int left = ReadCount(r); left > 0; left--) {
				var (si, ci) = ReadPair();
				matches.Add((si, ci, r.ReadSingle(), r.ReadDouble()));
			}
			var openNearMisses = new List<(int, int)>();
			for (int left = ReadCount(r); left > 0; left--)
				openNearMisses.Add(ReadPair());
			return new Comparison(key, files, sourceDone, matches, openNearMisses);
		}

		static void WriteComparison(BinaryWriter w, Comparison comparison, bool complete) {
			w.Write(comparison.Files.Length);
			for (int k = 0; k < comparison.Files.Length; k++) {
				Identity id = comparison.Files[k];
				w.Write(id.Path);
				w.Write(id.FingerprintHash);
				w.Write(id.FingerprintLength);
				w.Write(id.DurationTicks);
				if (!complete)
					w.Write(comparison.SourceDone[k]);
			}
			w.Write(comparison.Matches.Count);
			foreach (var m in comparison.Matches) {
				w.Write(m.sourceIdx);
				w.Write(m.clipIdx);
				w.Write(m.sim);
				w.Write(m.offsetSec);
			}
			w.Write(comparison.OpenNearMisses.Count);
			foreach (var m in comparison.OpenNearMisses) {
				w.Write(m.sourceIdx);
				w.Write(m.clipIdx);
			}
		}

		/// <summary>The comparison as it is stored: without the files that <see cref="UniqueIdentityIndex"/> leaves out.</summary>
		static Comparison BuildComparison(SettingsKey key, Identity[] current, Func<int, bool> sourceDone,
			IEnumerable<(int sourceIdx, int clipIdx, float sim, double offsetSec)> matches,
			IEnumerable<(int sourceIdx, int clipIdx)> openNearMisses) {
			var unique = UniqueIdentityIndex(current);
			var savedIndex = new int[current.Length]; // current index -> position in the file, -1 when not saved
			var saved = new List<Identity>(unique.Count);
			var savedDone = new List<bool>(unique.Count);
			for (int i = 0; i < current.Length; i++) {
				if (unique.ContainsKey(current[i])) {
					savedIndex[i] = saved.Count;
					saved.Add(current[i]);
					savedDone.Add(sourceDone(i));
				}
				else
					savedIndex[i] = -1;
			}
			bool IsSaved(int si, int ci) => sourceDone(si) && savedIndex[si] >= 0 && savedIndex[ci] >= 0;
			return new Comparison(key, saved.ToArray(), savedDone.ToArray(),
				matches.Where(m => IsSaved(m.sourceIdx, m.clipIdx)).Select(m => (savedIndex[m.sourceIdx], savedIndex[m.clipIdx], m.sim, m.offsetSec)).ToList(),
				openNearMisses.Where(m => IsSaved(m.sourceIdx, m.clipIdx)).Select(m => (savedIndex[m.sourceIdx], savedIndex[m.clipIdx])).ToList());
		}

		/// <summary>
		/// Writes the cache atomically (temp file, then move over the old one). The covered set
		/// is <paramref name="current"/>, the matches are this run's candidate matches before
		/// the visual gate and the near misses still without a second look, as indices into
		/// <paramref name="current"/>. Returns whether it was written.
		/// </summary>
		internal static bool Save(string file, SettingsKey key, Identity[] current,
			IEnumerable<(int sourceIdx, int clipIdx, float sim, double offsetSec)> matches,
			IEnumerable<(int sourceIdx, int clipIdx)> openNearMisses) {
			Comparison complete = BuildComparison(key, current, _ => true, matches, openNearMisses);
			return Write(file, w => {
				w.Write(Magic);
				w.Write(FormatVersion);
				WriteKey(w, key);
				WriteComparison(w, complete, complete: true);
			});
		}

		/// <summary>
		/// Writes what a comparison still running has finished, so that a later scan goes on from there.
		/// <paramref name="sourceDone"/> must have been read before the two lists are: they may hold
		/// results of other sources, which are left out. Earlier interrupted comparisons stay in the
		/// file until this one knows as much. Writes nothing when it knows nothing new.
		/// </summary>
		internal void SaveInterrupted(string file, SettingsKey key, bool[] sourceDone,
			IEnumerable<(int sourceIdx, int clipIdx, float sim, double offsetSec)> found,
			IEnumerable<(int sourceIdx, int clipIdx)> foundNearMisses) {
			// The last file is never a source.
			int sources = Enumerable.Range(0, current.Length - 1).Count(i => sourceDone[i] && !settled[i]);
			if (sources == sourcesSaved)
				return;
			// A settled source counts from the start, with its stored results: the running comparison may
			// not have come past it yet, and stopping then must not lose it.
			static (int, int) Pair(long pairKey) => ((int)(pairKey >> 32), (int)pairKey);
			bool IsDone(int i) => settled[i] || sourceDone[i];
			Comparison running = BuildComparison(key, current, IsDone,
				matches.Select(m => (pair: Pair(m.Key), m.Value)).Where(m => settled[m.pair.Item1])
					.Select(m => (m.pair.Item1, m.pair.Item2, m.Value.sim, m.Value.offsetSec))
					.Concat(found.Where(m => !settled[m.sourceIdx])),
				openNearMisses.Select(Pair).Where(m => settled[m.Item1])
					.Concat(foundNearMisses.Where(m => !settled[m.sourceIdx])));
			bool IsReplaced(Comparison old) => old.Key == key && old.Files.Zip(old.SourceDone)
				.All(f => currentIndex.TryGetValue(f.First, out int i) && (!f.Second || IsDone(i)));
			var kept = interrupted.Where(old => !IsReplaced(old))
				.OrderByDescending(old => old.SourceDone.Count(done => done)).Take(MaxInterrupted - 1).ToList();
			if (Write(file, w => {
				w.Write(InterruptedMagic);
				w.Write(FormatVersion);
				w.Write(kept.Count + 1);
				foreach (Comparison comparison in kept.Prepend(running)) {
					WriteKey(w, comparison.Key);
					WriteComparison(w, comparison, complete: false);
				}
			}))
				sourcesSaved = sources;
		}

		/// <summary>Once the complete cache is written, it knows all that interrupted scans did.</summary>
		internal static void DeleteInterrupted(string file) {
			try { File.Delete(file); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // still correct, only no longer needed
		}

		static bool Write(string file, Action<BinaryWriter> write) {
			string temp = file + ".tmp";
			try {
				using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
				using (var w = new BinaryWriter(stream))
					write(w);
				File.Move(temp, file, overwrite: true);
				return true;
			}
			catch (Exception ex) {
				Logger.Instance.Warn($"Partial clip detection: could not save the comparison cache: {ex.Message}");
				try { File.Delete(temp); } catch (Exception) { }
				return false;
			}
		}

		/// <summary>
		/// Drops the files that are not in <paramref name="keepOnly"/> (database paths) and returns how
		/// many. What is left was still compared with each other. A file that cannot be read is left alone.
		/// </summary>
		internal static int Trim(string file, IReadOnlySet<string> keepOnly) {
			if (!File.Exists(file))
				return 0;
			bool complete;
			var comparisons = new List<Comparison>();
			try {
				using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
				using var r = new BinaryReader(stream);
				int magic = r.ReadInt32();
				if (magic != Magic && magic != InterruptedMagic || r.ReadInt32() != FormatVersion)
					return 0;
				complete = magic == Magic;
				for (int left = complete ? 1 : ReadCount(r); left > 0; left--)
					comparisons.Add(ReadComparison(r, ReadKey(r), complete));
			}
			catch (Exception ex) when (IsUnreadable(ex)) {
				return 0;
			}
			int removed = comparisons.Sum(c => c.Files.Count(f => !keepOnly.Contains(f.Path)));
			if (removed == 0)
				return 0;
			return Write(file, w => {
				w.Write(complete ? Magic : InterruptedMagic);
				w.Write(FormatVersion);
				if (!complete)
					w.Write(comparisons.Count);
				foreach (Comparison comparison in comparisons) {
					WriteKey(w, comparison.Key);
					WriteComparison(w, Without(comparison, keepOnly), complete);
				}
			}) ? removed : 0;
		}

		static Comparison Without(Comparison comparison, IReadOnlySet<string> keepOnly) {
			var kept = Enumerable.Range(0, comparison.Files.Length).Where(i => keepOnly.Contains(comparison.Files[i].Path)).ToArray();
			var newIndex = new int[comparison.Files.Length]; // -1 when dropped
			Array.Fill(newIndex, -1);
			for (int k = 0; k < kept.Length; k++)
				newIndex[kept[k]] = k;
			return new Comparison(comparison.Key, kept.Select(i => comparison.Files[i]).ToArray(), kept.Select(i => comparison.SourceDone[i]).ToArray(),
				comparison.Matches.Where(m => newIndex[m.sourceIdx] >= 0 && newIndex[m.clipIdx] >= 0)
					.Select(m => (newIndex[m.sourceIdx], newIndex[m.clipIdx], m.sim, m.offsetSec)).ToList(),
				comparison.OpenNearMisses.Where(m => newIndex[m.sourceIdx] >= 0 && newIndex[m.clipIdx] >= 0)
					.Select(m => (newIndex[m.sourceIdx], newIndex[m.clipIdx])).ToList());
		}
	}
}
