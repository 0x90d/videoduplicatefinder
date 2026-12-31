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
using VDF.Core.FFTools;
using VDF.GUI.Data;

namespace VDF.GUI.Tests {
	public class HardwareAccelerationDefaultTests {
		/// <summary>The GPU is slower than the CPU for most libraries, so it is something to turn on.</summary>
		[Fact]
		public void NewSettings_DecodeOnTheCpu() {
			Assert.Equal(FFHardwareAccelerationMode.none, new SettingsFile().HardwareAccelerationMode);
			Assert.Equal(FFHardwareAccelerationMode.none, JsonSerializer.Deserialize("{}", GuiJsonContext.Default.SettingsFile)!.HardwareAccelerationMode);
		}

		/// <summary>Whoever has 'auto' saved, chosen or not, keeps it.</summary>
		[Fact]
		public void ASavedMode_IsKept() {
			string json = JsonSerializer.Serialize(new SettingsFile { HardwareAccelerationMode = FFHardwareAccelerationMode.auto }, GuiJsonContext.Default.SettingsFile);
			Assert.Equal(FFHardwareAccelerationMode.auto, JsonSerializer.Deserialize(json, GuiJsonContext.Default.SettingsFile)!.HardwareAccelerationMode);
		}
	}
}
