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

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using ReactiveUI;
using VDF.Core.AI;
using VDF.GUI.Data;
using VDF.GUI.Views;

namespace VDF.GUI.ViewModels {
	// AI component (ONNX Runtime + embedding model) download flow — the FFmpeg
	// downloader's little sibling: same busy-overlay pattern, but the URL planning,
	// extraction and integrity checks live in Core (AiComponents) so the CLI can
	// download headlessly with the identical logic.
	public partial class MainWindowVM : ReactiveObject {
		public bool IsAiDownloadInProgress {
			get;
			set => this.RaiseAndSetIfChanged(ref field, value);
		}

		public string AiComponentsStatusText {
			get {
				if (string.IsNullOrEmpty(field))
					field = BuildAiComponentsStatusText();
				return field;
			}
			set => this.RaiseAndSetIfChanged(ref field, value);
		} = string.Empty;

		static string BuildAiComponentsStatusText() => AiComponents.GetState() switch {
			AiComponentsState.Ready => string.Format(CultureInfo.InvariantCulture, App.Lang["Settings.AiComponents.Ready"], AiComponents.RuntimeVersion),
			AiComponentsState.RuntimeMissing => App.Lang["Settings.AiComponents.RuntimeMissing"],
			AiComponentsState.ModelMissing => App.Lang["Settings.AiComponents.ModelMissing"],
			AiComponentsState.Unsupported => App.Lang["Settings.AiComponents.Unsupported"],
			_ => App.Lang["Settings.AiComponents.Missing"],
		};

		/// <summary>False on Intel Macs, where no download can make AI matching work.</summary>
		public bool AiComponentsSupported => AiComponents.IsSupported;

		/// <summary>
		/// Before a scan with an AI option on: offers the download when something is missing or
		/// outdated, and on a system without ONNX Runtime a scan without AI matching. False when
		/// the scan must not start.
		/// </summary>
		internal async Task<bool> PrepareAiForScanAsync() {
			SettingsFile settings = SettingsFile.Instance;
			if (!settings.NeedsAiComponents || AiComponents.IsReady)
				return true;
			if (!AiComponents.IsSupported) {
				if (await MessageBoxService.Show(App.Lang["Message.AiNotSupportedPrompt"], MessageBoxButtons.Yes | MessageBoxButtons.No) != MessageBoxButtons.Yes)
					return false;
				settings.UseAiMatching = false;
				settings.EnableAiPartialDetection = false;
				return true;
			}
			if (await MessageBoxService.Show(App.Lang["Message.AiComponentsMissingPrompt"], MessageBoxButtons.Yes | MessageBoxButtons.No) != MessageBoxButtons.Yes)
				return false;
			await DownloadAiComponentsAsync();
			return AiComponents.IsReady;
		}

		void RefreshAiComponentsStatus() => AiComponentsStatusText = BuildAiComponentsStatusText();

		public ReactiveCommand<Unit, Unit> DownloadAiComponentsCommand => ReactiveCommand.CreateFromTask(async () => {
			await DownloadAiComponentsAsync();
		});

		internal async Task DownloadAiComponentsAsync() {
			if (IsAiDownloadInProgress) return;
			if (AiComponents.IsReady) {
				RefreshAiComponentsStatus();
				await MessageBoxService.Show(AiComponentsStatusText);
				return;
			}
			IsAiDownloadInProgress = true;
			IsBusy = true;
			IsBusyOverlayText = App.Lang["Message.AiDownloadPreparing"];
			CancellationToken cancelToken = BeginCancelableBusyOperation();
			try {
				// The runtime and the model download concurrently; render one line per
				// step (keyed by step name) instead of flickering between the two.
				// Progress<T> posts to the UI thread, so the dictionary needs no lock.
				var stepProgress = new Dictionary<string, (long Done, long? Total)>();
				var progress = new Progress<AiDownloadProgress>(p => {
					stepProgress[p.Step] = (p.BytesDone, p.BytesTotal);
					IsBusyOverlayText = string.Join("\n", stepProgress.Select(s =>
						string.Format(CultureInfo.InvariantCulture,
							App.Lang["Message.AiDownloadProgress"], s.Key,
							VDF.Core.Utils.DownloadUtils.FormatBytes(s.Value.Done), VDF.Core.Utils.DownloadUtils.FormatBytes(s.Value.Total))));
				});
				await AiComponents.DownloadAsync(progress, cancelToken);
				await MessageBoxService.Show(string.Format(CultureInfo.InvariantCulture,
					App.Lang["Message.AiDownloadDone"], AiComponents.AiFolder));
			}
			catch (OperationCanceledException) {
				// User pressed the overlay's Cancel button — back to idle, no message box.
				// Callers re-check AiComponents.IsReady, so a canceled first-use download
				// simply keeps the scan from starting.
			}
			catch (Exception ex) {
				await MessageBoxService.Show(string.Format(CultureInfo.InvariantCulture,
					App.Lang["Message.AiDownloadFailed"], ex.Message));
			}
			finally {
				EndCancelableBusyOperation();
				IsBusy = false;
				IsBusyOverlayText = string.Empty;
				IsAiDownloadInProgress = false;
				RefreshAiComponentsStatus();
			}
		}
	}
}
