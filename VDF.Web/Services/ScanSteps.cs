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

using VDF.Core;
using VDF.Core.Utils;

namespace VDF.Web.Services {
	public enum StepState { Done, Running, Waiting }

	/// <param name="Took">How long a finished step took; null when there was nothing for it to do.</param>
	public sealed record ScanStep(string Name, StepState State, TimeSpan? Took);

	/// <summary>
	/// The steps of a running scan, from the settings (what will come) and from the stages the
	/// engine reports (what is going on). Times come from the engine's clock, which stands still
	/// while the scan is paused.
	/// </summary>
	public sealed class ScanSteps {
		enum Step { Analyze, Compare, Validate, PartialClips, AiClips, Languages }

		static readonly Dictionary<string, Step> StepOfStage = new() {
			["Scan.Stage.ComparingDuplicates"] = Step.Compare,
			["Scan.Stage.ValidatingGroups"] = Step.Validate,
			["Scan.Stage.PartialCompare"] = Step.PartialClips,
			["Scan.Stage.PartialNearMiss"] = Step.PartialClips,
			["Scan.Stage.PartialVisualVerify"] = Step.PartialClips,
			["Scan.Stage.AiPrepare"] = Step.AiClips,
			["Scan.Stage.AiDenseSampling"] = Step.AiClips,
			["Scan.Stage.AiPersist"] = Step.AiClips,
			["Scan.Stage.AiPartialCompare"] = Step.AiClips,
			["Scan.Stage.AiPartialVerify"] = Step.AiClips,
			["Scan.Stage.TrackLanguages"] = Step.Languages,
		};

		readonly object _sync = new();
		readonly Dictionary<string, Step> _stepOfText; // the engine reports the stage in words
		readonly List<Step> _planned;
		readonly Dictionary<Step, TimeSpan> _took = [];
		Step _current = Step.Analyze;
		string _stage = string.Empty;
		TimeSpan _since;

		public ScanSteps(Settings settings) {
			_stepOfText = StepOfStage.ToDictionary(s => LanguageService.Instance.Get(settings.LanguageCode, s.Key), s => s.Value);
			_planned = [Step.Analyze, Step.Compare, Step.Validate];
			if (settings.EnablePartialClipDetection) _planned.Add(Step.PartialClips);
			if (settings.EnableAiPartialDetection) _planned.Add(Step.AiClips);
		}

		public void ComparisonStarted(TimeSpan elapsed) {
			lock (_sync) Enter(Step.Compare, elapsed);
		}

		public void Report(string stage, TimeSpan elapsed) {
			lock (_sync) {
				// While files are analyzed the stage is what happens to one file.
				if (_current == Step.Analyze || !_stepOfText.TryGetValue(stage, out var step)) return;
				_stage = stage;
				Enter(step, elapsed);
			}
		}

		void Enter(Step step, TimeSpan elapsed) {
			if (step == _current) return;
			_took[_current] = _took.GetValueOrDefault(_current) + (elapsed - _since);
			if (!_planned.Contains(step)) _planned.Add(step);
			_current = step;
			_since = elapsed;
		}

		/// <summary>What the progress counts right now: files in all steps but one.</summary>
		public string Unit { get { lock (_sync) return _current == Step.Validate ? "comparison" : "file"; } }

		public IReadOnlyList<ScanStep> All {
			get {
				lock (_sync) {
					int now = _planned.IndexOf(_current);
					return _planned.Select((step, i) => new ScanStep(
						i == now && _stage.Length > 0 && _stepOfText[_stage] == step ? char.ToUpperInvariant(_stage[0]) + _stage[1..] : NameOf(step),
						i < now ? StepState.Done : i == now ? StepState.Running : StepState.Waiting,
						_took.TryGetValue(step, out var took) ? took : null)).ToList();
				}
			}
		}

		static string NameOf(Step step) => step switch {
			Step.Analyze => "Analyzing files",
			Step.Compare => "Comparing duplicates",
			Step.Validate => "Validating duplicate groups",
			Step.PartialClips => "Comparing partial clips",
			Step.AiClips => "Matching clips with AI",
			_ => "Reading track languages",
		};
	}
}
