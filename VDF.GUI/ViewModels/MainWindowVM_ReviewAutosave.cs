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
using System.Text.Json;
using Avalonia.Threading;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.Utils;
using VDF.GUI.Views;

namespace VDF.GUI.ViewModels {
	/// <summary>Saves the results list every few minutes while it is being reviewed (#978).</summary>
	public partial class MainWindowVM {
		/// <summary>
		/// The results list alone, written next to the full backup when only the list has changed
		/// since. The full backup holds every preview image, gigabytes on a large library, which
		/// is too much to write again every few minutes for a few ticked files.
		/// </summary>
		internal string ReviewProgressFile => BackupScanResultsFile + ".progress";

		internal ReviewAutosave reviewAutosave = new();
		readonly DispatcherTimer reviewAutosaveTimer = new();
		bool autosaveFailureShown;
		bool closing;

		/// <summary>The full backup on disk and the size of the preview pack inside it.</summary>
		(string File, long PackLength)? fullBackup;

		/// <summary>How often to look whether a save is due; replaceable for tests.</summary>
		internal static TimeSpan ReviewAutosaveTick = TimeSpan.FromSeconds(30);

		void InitReviewAutosave() {
			reviewAutosaveTimer.Interval = ReviewAutosaveTick;
			reviewAutosaveTimer.Tick += async (_, _) => {
				try { await AutosaveReview(); }
				catch (Exception ex) { Logger.Instance.Error($"Saving the results list failed: {ex}"); }
			};
			reviewAutosaveTimer.Start();
		}

		/// <summary>
		/// Saves the results list when it is due. Shows no overlay, so it never interrupts the
		/// review. A failure is shown once, not every few minutes: it usually means the drive with
		/// the database is gone, and finding out after a day of work is too late.
		/// </summary>
		internal async Task AutosaveReview() {
			if (closing || IsScanning || IsBusy || Duplicates.Count == 0) return;
			var interval = TimeSpan.FromMinutes(SettingsFile.Instance.DatabaseCheckpointIntervalMinutes);
			if (!reviewAutosave.IsDue(interval)) return;
			if (!scanResultsExportGate.Wait(0)) return; // another save is running
			string target = BackupScanResultsFile;
			string? error = null;
			try {
				long version = reviewAutosave.Version;
				var envelope = new ScanResultsEnvelope { Items = Duplicates.ToList() };
				var pack = ThumbCacheHelpers.Provider;
				// While previews are still loading, the pack grows between any two saves.
				bool listOnly = ShowThumbnailRetrievalProgressBar || IsFullBackupCurrent(target, pack);
				await Task.Run(() => {
					if (listOnly)
						WriteReviewProgress(ReviewProgressFile, envelope);
					else
						WriteFullBackup(target, envelope, pack);
				});
				reviewAutosave.MarkSaved(version);
				autosaveFailureShown = false;
			}
			catch (Exception ex) {
				reviewAutosave.MarkFailed();
				Logger.Instance.Warn($"Saving the results list to '{target}' failed: {ex.Message}");
				error = ex.Message;
			}
			finally {
				scanResultsExportGate.Release();
			}
			if (error == null || autosaveFailureShown) return;
			autosaveFailureShown = true;
			await MessageBoxService.Show(string.Format(App.Lang["Message.AutosaveFailed"], Bidi.Isolate(target), error));
		}

		bool IsFullBackupCurrent(string file, ThumbPack? pack) =>
			fullBackup is { } backup && backup.File == file && backup.PackLength == (pack?.PackLength ?? 0) && File.Exists(file);

		void WriteFullBackup(string file, ScanResultsEnvelope envelope, ThumbPack? pack) {
			long packLength = WriteScanResults(file, envelope, GuiJsonFieldsContext.Default.ScanResultsEnvelope, includeThumbnails: true, pack);
			FullBackupWritten(file, packLength);
		}

		/// <summary>A new full backup holds the current list, so an earlier list-only save is outdated.</summary>
		void FullBackupWritten(string file, long packLength) {
			fullBackup = (file, packLength);
			File.Delete(file + ".progress");
		}

		static void WriteReviewProgress(string file, ScanResultsEnvelope envelope) {
			string tmp = file + ".tmp";
			try {
				using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024)) {
					JsonSerializer.Serialize(fs, envelope, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
					fs.Flush(flushToDisk: true); // before it replaces the last good one
				}
				File.Move(tmp, file, overwrite: true);
			}
			finally {
				try { File.Delete(tmp); } catch { }
			}
		}

		/// <summary>
		/// The list-only save next to a backup, or null when there is none, it is older than the
		/// backup, or it cannot be read: the backup alone is used then.
		/// </summary>
		static List<DuplicateItemVM>? ReadReviewProgress(string backupFile) {
			string file = backupFile + ".progress";
			try {
				if (!File.Exists(file)) return null;
				if (File.Exists(backupFile) && File.GetLastWriteTimeUtc(file) < File.GetLastWriteTimeUtc(backupFile))
					return null;
				using var stream = File.OpenRead(file);
				using var doc = JsonDocument.Parse(stream);
				var items = ReadScanResultsItems(doc.RootElement);
				return items.Count > 0 ? items : null;
			}
			catch (Exception ex) {
				Logger.Instance.Warn($"'{file}' could not be read, using the last full backup: {ex.Message}");
				return null;
			}
		}

		/// <summary>Removes the saved results once the user has closed VDF without wanting to keep them.</summary>
		void DeleteResultBackups() {
			foreach (string file in new[] { BackupScanResultsFile, ReviewProgressFile }) {
				try { File.Delete(file); }
				catch (Exception ex) { Logger.Instance.Warn($"Could not delete '{file}': {ex.Message}"); }
			}
			fullBackup = null;
		}
	}
}
