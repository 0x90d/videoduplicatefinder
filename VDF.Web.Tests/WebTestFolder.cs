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

using System.Text.Json;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.Web.Services;

namespace VDF.Web.Tests;

/// <summary>
/// A folder of its own for settings, scan database, saved results and media files, so that no
/// test touches those of whoever runs it. <see cref="NewScan"/> twice is a restart of VDF.
/// </summary>
sealed class WebTestFolder : IDisposable {
	public string Root { get; } = Directory.CreateTempSubdirectory("vdf-web-").FullName;
	public string Database { get; }
	readonly List<ScanService> scans = [];

	public WebTestFolder() {
		Database = Directory.CreateDirectory(Path.Combine(Root, "db")).FullName;
		WebSettingsService.TestOverrideSettingsPath = Path.Combine(Root, "settings.json");
		File.WriteAllText(WebSettingsService.TestOverrideSettingsPath, JsonSerializer.Serialize(new { CustomDatabaseFolder = Database, IncludeList = new[] { Root } }));
		UseDatabase(Database);
	}

	static void UseDatabase(string? folder) {
		DatabaseUtils.FinishPendingSave();
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = folder;
		DatabaseUtils.InvalidateDatabaseFolder(); // it is remembered after the first use
	}

	public string In(string name) => Path.Combine(Root, name);

	public (ScanService Scan, WebSettingsService Settings) NewScan() {
		var settings = new WebSettingsService();
		var scan = new ScanService(settings);
		scans.Add(scan);
		return (scan, settings);
	}

	/// <summary>What is left after VDF has been stopped and started: only the files.</summary>
	public async Task<(ScanService Scan, WebSettingsService Settings)> Restart() {
		foreach (var scan in scans) scan.Dispose();
		scans.Clear();
		UseDatabase(Database);
		var started = NewScan();
		await started.Scan.RestoreResultsAsync();
		return started;
	}

	public void Dispose() {
		foreach (var scan in scans) scan.Dispose();
		UseDatabase(null);
		WebSettingsService.TestOverrideSettingsPath = null;
		try { Directory.Delete(Root, true); } catch (IOException) { }
	}
}

static class SeedExtensions {
	/// <summary>Adds a result as if the scan had found it too.</summary>
	public static DuplicateItem Seed(this ScanService scan, DuplicateItem item) {
		scan.Results.Set([.. scan.Duplicates, item], new DateTimeOffset(2026, 12, 28, 21, 40, 0, TimeSpan.FromHours(1)));
		return item;
	}
	/// <summary>What the engine does when a scan ends.</summary>
	public static void Raise(this ScanEngine engine, string scanEvent) =>
		((EventHandler?)typeof(ScanEngine).GetField(scanEvent, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(engine))
			?.Invoke(engine, EventArgs.Empty);
}
