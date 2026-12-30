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

using VDF.Core.Utils;

namespace VDF.Core.Tests;

public class PickExistingTests {
	static string Longest(List<string> items) => items.MaxBy(i => i.Length)!;

	[Fact]
	public void SkipsWhatIsGone_InTheOrderOfThePick() {
		string[] items = ["a", "bb", "ccc", "dddd"];
		Assert.Equal("dddd", QualityRanker.PickExisting(items, Longest, _ => false));
		Assert.Equal("bb", QualityRanker.PickExisting(items, Longest, i => i.Length > 2));
		Assert.Equal(["a", "bb", "ccc", "dddd"], items);
	}

	[Fact]
	public void NothingExists_ThePlainPickStands() =>
		Assert.Equal("ccc", QualityRanker.PickExisting(["a", "ccc"], Longest, _ => true));

	[Fact]
	public void LooksUpOnlyWhatItPicked() {
		var asked = new List<string>();
		QualityRanker.PickExisting(["a", "bb", "ccc"], Longest, i => { asked.Add(i); return i == "ccc"; });
		Assert.Equal(["ccc", "bb"], asked);
	}
}
