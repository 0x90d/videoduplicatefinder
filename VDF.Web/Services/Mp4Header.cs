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

using System.Buffers.Binary;
using System.Text;

namespace VDF.Web.Services {
	/// <summary>
	/// Reads the formats out of the start of an MP4 stream, as browsers want them named. The file
	/// name and the scan only tell "H.264"; whether a browser can play it depends on the profile.
	/// </summary>
	public static class Mp4Header {
		/// <summary>The length of everything up to the end of the "moov" box, 0 as long as that is not complete.</summary>
		public static int Length(ReadOnlySpan<byte> data) {
			for (int at = 0; TryBox(data[at..], out string type, out int size);) {
				at += size;
				if (at > data.Length) return 0;
				if (type == "moov") return at;
			}
			return 0;
		}

		/// <summary>"video/mp4; codecs="avc1.640028,mp4a.40.2"", or null when a format is not one this knows.</summary>
		public static string? ContentType(ReadOnlySpan<byte> header) {
			var codecs = new List<string>();
			var moov = Find(header, "moov");
			while (TryBox(moov, out string type, out int size) && size <= moov.Length) {
				if (type == "trak") {
					var entries = Find(Find(Find(Find(moov[8..size], "mdia"), "minf"), "stbl"), "stsd");
					if (entries.Length < 16 || Codec(entries[8..]) is not { } codec) return null;
					codecs.Add(codec);
				}
				moov = moov[size..];
			}
			return codecs.Count == 0 ? null : $"video/mp4; codecs=\"{string.Join(',', codecs)}\"";
		}

		static bool TryBox(ReadOnlySpan<byte> data, out string type, out int size) {
			type = string.Empty;
			size = 0;
			if (data.Length < 8) return false;
			size = BinaryPrimitives.ReadInt32BigEndian(data);
			type = Encoding.Latin1.GetString(data.Slice(4, 4));
			return size >= 8;
		}

		/// <summary>The content of the first box of that type, empty when there is none.</summary>
		static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> data, string wanted) {
			while (TryBox(data, out string type, out int size) && size <= data.Length) {
				if (type == wanted) return data[8..size];
				data = data[size..];
			}
			return [];
		}

		static string? Codec(ReadOnlySpan<byte> entry) {
			if (!TryBox(entry, out string type, out int size) || size > entry.Length) return null;
			if (type == "mp4a") return "mp4a.40.2";
			const int PictureFields = 86; // of every video entry, before the boxes with the details
			if (size < PictureFields) return null;
			var details = entry[PictureFields..size];
			switch (type) {
			case "avc1":
				var avc = Find(details, "avcC");
				return avc.Length < 4 ? null : $"avc1.{avc[1]:X2}{avc[2]:X2}{avc[3]:X2}";
			case "hvc1":
				var hevc = Find(details, "hvcC");
				return hevc.Length < 13 ? null : "hvc1." + Hevc(hevc);
			case "av01":
				var av1 = Find(details, "av1C");
				return av1.Length < 4 ? null
					: $"av01.{av1[1] >> 5}.{av1[1] & 31:00}{(av1[2] >> 7 == 1 ? 'H' : 'M')}.{((av1[2] & 64) == 0 ? 8 : (av1[2] & 32) == 0 ? 10 : 12):00}";
			case "vp09":
				var vp9 = Find(details, "vpcC");
				return vp9.Length < 7 ? null : $"vp09.{vp9[4]:00}.{vp9[5]:00}.{vp9[6] >> 4:00}";
			default:
				return null;
			}
		}

		// ISO/IEC 14496-15, annex E: profile, compatibility flags with their bits reversed, tier and level, constraints.
		static string Hevc(ReadOnlySpan<byte> config) {
			uint flags = BinaryPrimitives.ReadUInt32BigEndian(config[2..]), reversed = 0;
			for (int bit = 0; bit < 32; bit++)
				reversed |= (flags >> bit & 1) << 31 - bit;
			string space = (config[1] >> 6) switch { 1 => "A", 2 => "B", 3 => "C", _ => "" };
			var text = new StringBuilder($"{space}{config[1] & 31}.{reversed:X}.{((config[1] & 32) == 0 ? 'L' : 'H')}{config[12]}");
			foreach (byte constraint in config[6..12].TrimEnd((byte)0))
				text.Append($".{constraint:X}");
			return text.ToString();
		}
	}
}
