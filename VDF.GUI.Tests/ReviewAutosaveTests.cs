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

using VDF.GUI.Utils;

namespace VDF.GUI.Tests;

/// <summary>When the results list under review is saved (#978).</summary>
public class ReviewAutosaveTests {
	static readonly TimeSpan Five = TimeSpan.FromMinutes(5);
	DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
	ReviewAutosave New() => new(() => now);

	[Fact]
	public void NothingChanged_NothingToSave() {
		var autosave = New();
		now += TimeSpan.FromDays(1);
		Assert.False(autosave.IsDue(Five));
	}

	[Fact]
	public void AChange_IsSavedOncePerInterval() {
		var autosave = New();
		autosave.MarkChanged();
		Assert.True(autosave.IsDue(Five));
		autosave.MarkSaved(autosave.Version);
		autosave.MarkChanged();
		now += TimeSpan.FromMinutes(4.9);
		Assert.False(autosave.IsDue(Five));
		now += TimeSpan.FromMinutes(0.1);
		Assert.True(autosave.IsDue(Five));
	}

	[Fact]
	public void AChangeMadeWhileSaving_IsStillUnsaved() {
		var autosave = New();
		autosave.MarkChanged();
		long copied = autosave.Version;
		autosave.MarkChanged(); // the user keeps working while the file is written
		autosave.MarkSaved(copied);
		now += Five;
		Assert.True(autosave.IsDue(Five));
	}

	[Fact]
	public void AFailedSave_IsTriedAgainAfterTheInterval() {
		var autosave = New();
		autosave.MarkChanged();
		autosave.MarkFailed();
		Assert.False(autosave.IsDue(Five));
		now += Five;
		Assert.True(autosave.IsDue(Five));
	}

	[Theory]
	[InlineData(0)]
	[InlineData(-1)]
	public void ZeroSwitchesItOff(int minutes) {
		var autosave = New();
		autosave.MarkChanged();
		Assert.False(autosave.IsDue(TimeSpan.FromMinutes(minutes)));
	}
}
