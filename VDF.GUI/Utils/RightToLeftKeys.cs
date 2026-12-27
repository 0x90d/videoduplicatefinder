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

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace VDF.GUI.Utils;

/// <summary>
/// Avalonia mirrors sliders and menus for right to left languages, but not what the arrow keys
/// do in them: Left moved the thumb to the right, and a submenu that opens on the left opened
/// with Right. In a mirrored slider or menu, the two keys trade places.
/// </summary>
static class RightToLeftKeys {
	static bool registered, resending;

	public static void Register() {
		if (registered) return;
		registered = true;
		InputElement.KeyDownEvent.AddClassHandler<Slider>(OnKeyDown, RoutingStrategies.Tunnel);
		InputElement.KeyDownEvent.AddClassHandler<MenuItem>(OnKeyDown, RoutingStrategies.Tunnel);
	}

	static void OnKeyDown(Control control, KeyEventArgs e) {
		if (resending || e.Handled || e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right)) return;
		// Looked up on the control: a slider in a part pinned to left to right is not mirrored.
		if (control.FlowDirection != FlowDirection.RightToLeft || e.Source is not Interactive source) return;
		e.Handled = true;
		resending = true;
		try {
			source.RaiseEvent(new KeyEventArgs {
				RoutedEvent = InputElement.KeyDownEvent,
				Source = source,
				Key = e.Key == Key.Left ? Key.Right : Key.Left,
				KeyDeviceType = e.KeyDeviceType,
			});
		}
		finally {
			resending = false;
		}
	}
}
