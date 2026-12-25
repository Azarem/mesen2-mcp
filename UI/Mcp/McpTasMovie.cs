using Mesen.Config;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mesen.Mcp
{
	/// <summary>Button naming and the text encodings of a TAS input row (12-bit SNES pad mask per port).</summary>
	internal static class TasButtons
	{
		public const int PortCount = 8;

		/// <summary>Mask bit n = this button (same layout as the set_input mask).</summary>
		public static readonly string[] MaskOrder = { "a", "b", "x", "y", "l", "r", "up", "down", "left", "right", "select", "start" };

		/// <summary>BizHawk SNES pad order: Up Down Left Right Select Start Y B X A L R.</summary>
		public const string Bk2Chars = "UDLRsSYBXAlr";
		private static readonly int[] Bk2Bits = { 6, 7, 8, 9, 10, 11, 3, 1, 2, 0, 4, 5 };

		/// <summary>Mesen movie (.msm) pad order: A B X Y L R Select sTart Up Down Left Right, bit n of the mask.</summary>
		public const string MsmChars = "ABXYLRSTUDLR";

		public static int IndexOf(string name)
		{
			string key = name.Trim().ToLowerInvariant();
			key = key switch { "u" => "up", "d" => "down", "sel" => "select", "back" => "select", _ => key };
			return Array.IndexOf(MaskOrder, key);
		}

		public static ushort FromNames(IEnumerable<string> names)
		{
			int mask = 0;
			foreach(string name in names) {
				int index = IndexOf(name);
				if(index < 0) {
					throw new McpToolException("invalid_argument", $"Unknown button '{name}'. Buttons: {string.Join(", ", MaskOrder)}.");
				}
				mask |= 1 << index;
			}
			return (ushort)mask;
		}

		public static List<string> ToNames(ushort mask)
		{
			List<string> names = new List<string>();
			for(int i = 0; i < MaskOrder.Length; i++) {
				if((mask & (1 << i)) != 0) {
					names.Add(MaskOrder[i]);
				}
			}
			return names;
		}

		public static bool LooksLikeBk2(string text)
		{
			return text.Length == Bk2Chars.Length && text.All(c => c == '.' || Bk2Chars.IndexOf(c) >= 0);
		}

		public static string ToBk2(ushort mask)
		{
			char[] chars = new char[Bk2Chars.Length];
			for(int i = 0; i < chars.Length; i++) {
				chars[i] = (mask & (1 << Bk2Bits[i])) != 0 ? Bk2Chars[i] : '.';
			}
			return new string(chars);
		}

		public static ushort FromBk2(string text)
		{
			int mask = 0;
			for(int i = 0; i < Bk2Chars.Length && i < text.Length; i++) {
				if(text[i] != '.' && text[i] != ' ' && text[i] != '0') {
					mask |= 1 << Bk2Bits[i];
				}
			}
			return (ushort)mask;
		}

		public static string ToMsm(ushort mask)
		{
			char[] chars = new char[MsmChars.Length];
			for(int i = 0; i < chars.Length; i++) {
				chars[i] = (mask & (1 << i)) != 0 ? MsmChars[i] : '.';
			}
			return new string(chars);
		}

		public static ushort FromMsm(string text)
		{
			int mask = 0;
			for(int i = 0; i < MsmChars.Length && i < text.Length; i++) {
				if(text[i] != '.') {
					mask |= 1 << i;
				}
			}
			return (ushort)mask;
		}

		/// <summary>Parses a button set: names array, comma separated names, a 12 character BK2 string or an integer mask.</summary>
		public static ushort ParseMask(JsonElement element)
		{
			switch(element.ValueKind) {
				case JsonValueKind.Number:
					return (ushort)(element.GetInt32() & 0xFFF);
				case JsonValueKind.Array:
					return FromNames(element.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
				case JsonValueKind.String: {
					string text = element.GetString() ?? "";
					if(LooksLikeBk2(text)) {
						return FromBk2(text);
					}
					return FromNames(text.Split(new[] { ',', ' ', '+', '|' }, StringSplitOptions.RemoveEmptyEntries));
				}
				case JsonValueKind.Object: {
					int mask = 0;
					foreach(JsonProperty p in element.EnumerateObject()) {
						bool on = p.Value.ValueKind == JsonValueKind.True || (p.Value.ValueKind == JsonValueKind.Number && p.Value.GetInt32() != 0);
						if(on) {
							int index = IndexOf(p.Name);
							if(index < 0) {
								throw new McpToolException("invalid_argument", $"Unknown button '{p.Name}'.");
							}
							mask |= 1 << index;
						}
					}
					return (ushort)mask;
				}
				case JsonValueKind.Null:
					return 0;
				default:
					throw new McpToolException("invalid_argument", "A button set must be a list of names, a mask, a 12 character BK2 string or a {button: bool} map.");
			}
		}
	}

	/// <summary>
	/// The emulation settings that influence whether a run is reproducible. They are stored with the movie and applied before a
	/// power cycle. Mesen's default power-on RAM state is random, which makes every power-on different, so TAS sessions default to all zeros.
	/// </summary>
	internal sealed class TasSyncSettings
	{
		public string RamPowerOnState = "allZeros";
		public bool EnableRandomPowerOnState;
		public string Region = "auto";
		public int SpcClockSpeedAdjustment = 40;
		public uint PpuExtraScanlinesBeforeNmi;
		public uint PpuExtraScanlinesAfterNmi;
		public uint GsuClockSpeed = 100;
		public bool AllowInvalidInput;
		public bool EnableStrictBoardMappings;
		/// <summary>snesController | none. The pads must exist for the movie input to reach the game and for lag detection to work.</summary>
		public string Port1 = "snesController";
		public string Port2 = "snesController";

		private static string PortName(ControllerType type) => type == ControllerType.SnesController ? "snesController" : "none";

		private static ControllerType ParsePort(string name, string setting)
		{
			return name.Trim().ToLowerInvariant() switch {
				"snescontroller" or "pad" or "controller" => ControllerType.SnesController,
				"none" or "" => ControllerType.None,
				_ => throw new McpToolException("invalid_argument", $"{setting} must be snesController or none (got '{name}').")
			};
		}

		private static string RamName(RamState state) => state switch { RamState.AllZeros => "allZeros", RamState.AllOnes => "allOnes", _ => "random" };

		private static RamState ParseRam(string name)
		{
			return name.Trim().ToLowerInvariant() switch {
				"allzeros" or "zeros" or "zero" => RamState.AllZeros,
				"allones" or "ones" => RamState.AllOnes,
				"random" => RamState.Random,
				_ => throw new McpToolException("invalid_argument", $"ramPowerOnState must be allZeros, allOnes or random (got '{name}').")
			};
		}

		private static string RegionName(ConsoleRegion region) => region.ToString().ToLowerInvariant();

		private static ConsoleRegion ParseRegion(string name)
		{
			foreach(ConsoleRegion value in Enum.GetValues<ConsoleRegion>()) {
				if(string.Equals(value.ToString(), name, StringComparison.OrdinalIgnoreCase)) {
					return value;
				}
			}
			throw new McpToolException("invalid_argument", $"region must be auto, ntsc or pal (got '{name}').");
		}

		/// <summary>The settings the core currently runs with.</summary>
		public static TasSyncSettings Capture()
		{
			SnesConfig c = ConfigManager.Config.Snes;
			return new TasSyncSettings() {
				RamPowerOnState = RamName(c.RamPowerOnState),
				EnableRandomPowerOnState = c.EnableRandomPowerOnState,
				Region = RegionName(c.Region),
				SpcClockSpeedAdjustment = c.SpcClockSpeedAdjustment,
				PpuExtraScanlinesBeforeNmi = c.PpuExtraScanlinesBeforeNmi,
				PpuExtraScanlinesAfterNmi = c.PpuExtraScanlinesAfterNmi,
				GsuClockSpeed = c.GsuClockSpeed,
				AllowInvalidInput = c.AllowInvalidInput,
				EnableStrictBoardMappings = c.EnableStrictBoardMappings,
				Port1 = PortName(c.Port1.Type),
				Port2 = PortName(c.Port2.Type)
			};
		}

		/// <summary>Current settings with the deterministic TAS defaults (RAM filled with zeros, no random power-on state).</summary>
		public static TasSyncSettings DeterministicDefaults()
		{
			TasSyncSettings s = Capture();
			s.RamPowerOnState = "allZeros";
			s.EnableRandomPowerOnState = false;
			s.Port1 = "snesController";
			s.Port2 = "snesController";
			return s;
		}

		/// <summary>Pushes the settings into the core. They take effect at the next power cycle.</summary>
		public void Apply()
		{
			SetConfigFields();
			ConfigManager.Config.Snes.ApplyConfig();
		}

		/// <summary>Writes the settings into the configuration object without sending them to the core.</summary>
		public void SetConfigFields()
		{
			SnesConfig c = ConfigManager.Config.Snes;
			c.RamPowerOnState = ParseRam(RamPowerOnState);
			c.EnableRandomPowerOnState = EnableRandomPowerOnState;
			c.Region = ParseRegion(Region);
			c.SpcClockSpeedAdjustment = SpcClockSpeedAdjustment;
			c.PpuExtraScanlinesBeforeNmi = PpuExtraScanlinesBeforeNmi;
			c.PpuExtraScanlinesAfterNmi = PpuExtraScanlinesAfterNmi;
			c.GsuClockSpeed = GsuClockSpeed;
			c.AllowInvalidInput = AllowInvalidInput;
			c.EnableStrictBoardMappings = EnableStrictBoardMappings;
			c.Port1.Type = ParsePort(Port1, "port1");
			c.Port2.Type = ParsePort(Port2, "port2");
		}

		public TasSyncSettings Clone() => (TasSyncSettings)MemberwiseClone();

		/// <summary>Merges the optional properties of a JSON object over these settings (validated).</summary>
		public void Merge(JsonElement element)
		{
			if(element.ValueKind != JsonValueKind.Object) {
				return;
			}
			foreach(JsonProperty p in element.EnumerateObject()) {
				switch(p.Name.ToLowerInvariant()) {
					case "rampoweronstate": RamPowerOnState = RamName(ParseRam(p.Value.GetString() ?? "")); break;
					case "enablerandompoweronstate": EnableRandomPowerOnState = p.Value.GetBoolean(); break;
					case "region": Region = RegionName(ParseRegion(p.Value.GetString() ?? "")); break;
					case "spcclockspeedadjustment": SpcClockSpeedAdjustment = Math.Clamp(p.Value.GetInt32(), -999, 999); break;
					case "ppuextrascanlinesbeforenmi": PpuExtraScanlinesBeforeNmi = (uint)Math.Clamp(p.Value.GetInt32(), 0, 1000); break;
					case "ppuextrascanlinesafternmi": PpuExtraScanlinesAfterNmi = (uint)Math.Clamp(p.Value.GetInt32(), 0, 1000); break;
					case "gsuclockspeed": GsuClockSpeed = (uint)Math.Clamp(p.Value.GetInt32(), 100, 1000); break;
					case "allowinvalidinput": AllowInvalidInput = p.Value.GetBoolean(); break;
					case "enablestrictboardmappings": EnableStrictBoardMappings = p.Value.GetBoolean(); break;
					case "port1": Port1 = PortName(ParsePort(p.Value.GetString() ?? "", "port1")); break;
					case "port2": Port2 = PortName(ParsePort(p.Value.GetString() ?? "", "port2")); break;
					default:
						throw new McpToolException("invalid_argument", $"Unknown sync setting '{p.Name}'.");
				}
			}
		}

		public JsonObject ToJson()
		{
			return new JsonObject() {
				["ramPowerOnState"] = RamPowerOnState,
				["enableRandomPowerOnState"] = EnableRandomPowerOnState,
				["region"] = Region,
				["spcClockSpeedAdjustment"] = SpcClockSpeedAdjustment,
				["ppuExtraScanlinesBeforeNmi"] = (int)PpuExtraScanlinesBeforeNmi,
				["ppuExtraScanlinesAfterNmi"] = (int)PpuExtraScanlinesAfterNmi,
				["gsuClockSpeed"] = (int)GsuClockSpeed,
				["allowInvalidInput"] = AllowInvalidInput,
				["enableStrictBoardMappings"] = EnableStrictBoardMappings,
				["port1"] = Port1,
				["port2"] = Port2
			};
		}

		public static TasSyncSettings FromJson(JsonElement element)
		{
			TasSyncSettings s = new TasSyncSettings();
			s.Merge(element);
			return s;
		}

		/// <summary>Names of the settings that differ from <paramref name="other"/> (empty when they are identical).</summary>
		public List<string> Diff(TasSyncSettings other)
		{
			List<string> diff = new List<string>();
			if(RamPowerOnState != other.RamPowerOnState) diff.Add("ramPowerOnState");
			if(EnableRandomPowerOnState != other.EnableRandomPowerOnState) diff.Add("enableRandomPowerOnState");
			if(Region != other.Region) diff.Add("region");
			if(SpcClockSpeedAdjustment != other.SpcClockSpeedAdjustment) diff.Add("spcClockSpeedAdjustment");
			if(PpuExtraScanlinesBeforeNmi != other.PpuExtraScanlinesBeforeNmi) diff.Add("ppuExtraScanlinesBeforeNmi");
			if(PpuExtraScanlinesAfterNmi != other.PpuExtraScanlinesAfterNmi) diff.Add("ppuExtraScanlinesAfterNmi");
			if(GsuClockSpeed != other.GsuClockSpeed) diff.Add("gsuClockSpeed");
			if(AllowInvalidInput != other.AllowInvalidInput) diff.Add("allowInvalidInput");
			if(EnableStrictBoardMappings != other.EnableStrictBoardMappings) diff.Add("enableStrictBoardMappings");
			if(Port1 != other.Port1) diff.Add("port1");
			if(Port2 != other.Port2) diff.Add("port2");
			return diff;
		}
	}

	internal sealed class TasSubtitle
	{
		public int Frame;
		public int Duration = 120;
		public string Text = "";
	}

	/// <summary>
	/// The input log of a TAS: one row per frame, TasButtons.PortCount 12-bit masks per row, plus the lag flag of every row
	/// (0 unknown, 1 input read, 2 lag) and the metadata that goes into a BK2 file.
	/// Row r is the input the game sees at the poll that ends frame r (see TasInputProvider).
	/// </summary>
	internal sealed class TasMovie
	{
		public const int P = TasButtons.PortCount;

		public string Name = "";
		public string Author = "";
		public string Comments = "";
		public string RomSha1 = "";
		public string RomName = "";
		public string RomPath = "";
		public string Platform = "SNES";
		public int PortsUsed = 2;
		/// <summary>power | reset | state</summary>
		public string StartType = "power";
		public string? StartStatePath;
		public string? StartStateSha1;
		public int RerecordCount;
		public TasSyncSettings Sync = new TasSyncSettings();
		public SortedDictionary<int, string> Markers = new SortedDictionary<int, string>();
		public List<TasSubtitle> Subtitles = new List<TasSubtitle>();
		/// <summary>Frame to state hash (see tas_verify).</summary>
		public SortedDictionary<int, string> Checkpoints = new SortedDictionary<int, string>();
		public List<string> Warnings = new List<string>();
		/// <summary>Counts every change of the input, so cached data can be invalidated.</summary>
		public int Version { get; private set; }

		private ushort[] _rows = new ushort[0];
		private byte[] _lag = new byte[0];
		private int _count;

		public int Count => _count;

		private void EnsureCapacity(int rows)
		{
			if(_rows.Length < rows * P) {
				int capacity = Math.Max(rows, Math.Max(256, _count * 2));
				Array.Resize(ref _rows, capacity * P);
				Array.Resize(ref _lag, capacity);
			}
		}

		public ushort Get(int frame, int port)
		{
			return frame >= 0 && frame < _count ? _rows[frame * P + port] : (ushort)0;
		}

		public ushort[] GetRow(int frame)
		{
			ushort[] row = new ushort[P];
			if(frame >= 0 && frame < _count) {
				Array.Copy(_rows, frame * P, row, 0, P);
			}
			return row;
		}

		/// <summary>Sets one port of a frame (the movie grows with empty rows when needed). Returns true when the value changed.</summary>
		public bool Set(int frame, int port, ushort mask)
		{
			if(frame < 0 || port < 0 || port >= P) {
				throw new McpToolException("invalid_argument", $"Invalid frame {frame} or port {port}.");
			}
			if(frame >= _count) {
				EnsureCapacity(frame + 1);
				_count = frame + 1;
			}
			ushort old = _rows[frame * P + port];
			if(old == mask) {
				return false;
			}
			_rows[frame * P + port] = mask;
			InvalidateLagFrom(frame);
			Version++;
			return true;
		}

		public void SetRow(int frame, ushort[] row)
		{
			for(int i = 0; i < P; i++) {
				Set(frame, i, row[i]);
			}
		}

		/// <summary>Grows the movie to at least <paramref name="rows"/> rows (empty rows).</summary>
		public void EnsureLength(int rows)
		{
			if(rows > _count) {
				EnsureCapacity(rows);
				_count = rows;
				Version++;
			}
		}

		public void Truncate(int rows)
		{
			if(rows < _count) {
				Array.Clear(_rows, rows * P, (_count - rows) * P);
				Array.Clear(_lag, rows, _count - rows);
				_count = Math.Max(0, rows);
				Version++;
			}
		}

		public void InsertRows(int frame, int count)
		{
			if(count <= 0) {
				return;
			}
			if(frame > _count) {
				EnsureLength(frame);
			}
			EnsureCapacity(_count + count);
			Array.Copy(_rows, frame * P, _rows, (frame + count) * P, (_count - frame) * P);
			Array.Clear(_rows, frame * P, count * P);
			_count += count;
			InvalidateLagFrom(frame);
			Version++;
		}

		public void DeleteRows(int frame, int count)
		{
			if(frame >= _count || count <= 0) {
				return;
			}
			count = Math.Min(count, _count - frame);
			Array.Copy(_rows, (frame + count) * P, _rows, frame * P, (_count - frame - count) * P);
			Array.Clear(_rows, (_count - count) * P, count * P);
			_count -= count;
			InvalidateLagFrom(frame);
			Version++;
		}

		/// <summary>Rows [start, start + count) as a flat array (rows * PortCount), missing rows are empty.</summary>
		public ushort[] Slice(int start, int count)
		{
			ushort[] data = new ushort[Math.Max(0, count) * P];
			int available = Math.Max(0, Math.Min(count, _count - start));
			if(available > 0) {
				Array.Copy(_rows, start * P, data, 0, available * P);
			}
			return data;
		}

		/// <summary>Overwrites rows starting at <paramref name="start"/> with a flat array.</summary>
		public void WriteSlice(int start, ushort[] data)
		{
			int rows = data.Length / P;
			if(rows == 0) {
				return;
			}
			EnsureLength(start + rows);
			Array.Copy(data, 0, _rows, start * P, rows * P);
			InvalidateLagFrom(start);
			Version++;
		}

		public byte GetLag(int frame) => frame >= 0 && frame < _count ? _lag[frame] : (byte)0;

		public void SetLag(int frame, byte value)
		{
			if(frame >= 0 && frame < _count) {
				_lag[frame] = value;
			}
		}

		/// <summary>The lag flag of a row depends on all earlier input, so a change at <paramref name="frame"/> makes it unknown from there on.</summary>
		public void InvalidateLagFrom(int frame)
		{
			if(frame < _count) {
				Array.Clear(_lag, Math.Max(0, frame), _count - Math.Max(0, frame));
			}
		}

		public int LagFrameCount(int start, int end)
		{
			int n = 0;
			for(int i = Math.Max(0, start); i < Math.Min(end, _count); i++) {
				if(_lag[i] == 2) n++;
			}
			return n;
		}

		/// <summary>First frame at which both movies differ (Count of the longer one when one is a prefix of the other), -1 when identical.</summary>
		public int FirstDifference(TasMovie other)
		{
			int common = Math.Min(_count, other._count);
			for(int i = 0; i < common * P; i++) {
				if(_rows[i] != other._rows[i]) {
					return i / P;
				}
			}
			return _count == other._count ? -1 : common;
		}

		/// <summary>SHA-1 of the input rows [0, frames).</summary>
		public string InputHash(int frames)
		{
			ushort[] data = Slice(0, frames);
			byte[] bytes = new byte[data.Length * 2];
			Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
			return Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant();
		}

		public TasMovie CloneInput()
		{
			TasMovie copy = new TasMovie() {
				Name = Name, Author = Author, Comments = Comments, RomSha1 = RomSha1, RomName = RomName, RomPath = RomPath,
				Platform = Platform, PortsUsed = PortsUsed, StartType = StartType, StartStatePath = StartStatePath,
				StartStateSha1 = StartStateSha1, RerecordCount = RerecordCount, Sync = Sync.Clone()
			};
			copy._rows = (ushort[])_rows.Clone();
			copy._lag = (byte[])_lag.Clone();
			copy._count = _count;
			foreach(KeyValuePair<int, string> m in Markers) copy.Markers[m.Key] = m.Value;
			foreach(TasSubtitle s in Subtitles) copy.Subtitles.Add(new TasSubtitle() { Frame = s.Frame, Duration = s.Duration, Text = s.Text });
			foreach(KeyValuePair<int, string> c in Checkpoints) copy.Checkpoints[c.Key] = c.Value;
			return copy;
		}

		/// <summary>Replaces the input (rows, lag, markers) of this movie with the one of <paramref name="source"/>.</summary>
		public void ReplaceInputFrom(TasMovie source)
		{
			_rows = (ushort[])source._rows.Clone();
			_lag = (byte[])source._lag.Clone();
			_count = source._count;
			Markers = new SortedDictionary<int, string>(source.Markers);
			Subtitles = source.Subtitles.Select(s => new TasSubtitle() { Frame = s.Frame, Duration = s.Duration, Text = s.Text }).ToList();
			Checkpoints = new SortedDictionary<int, string>(source.Checkpoints);
			Version++;
		}

		public string FormatRow(int frame)
		{
			StringBuilder sb = new StringBuilder();
			for(int port = 0; port < Math.Max(1, PortsUsed); port++) {
				if(port > 0) sb.Append('|');
				sb.Append(TasButtons.ToBk2(Get(frame, port)));
			}
			return sb.ToString();
		}

		public JsonObject MetadataJson()
		{
			JsonObject node = new JsonObject() {
				["name"] = Name,
				["author"] = Author,
				["comments"] = Comments,
				["romSha1"] = RomSha1,
				["romName"] = RomName,
				["platform"] = Platform,
				["portsUsed"] = PortsUsed,
				["startType"] = StartType,
				["startState"] = StartStatePath,
				["startStateSha1"] = StartStateSha1,
				["rerecordCount"] = RerecordCount,
				["frames"] = _count,
				["sync"] = Sync.ToJson()
			};
			if(Markers.Count > 0) {
				node["markers"] = new JsonArray(Markers.Select(m => (JsonNode?)new JsonObject() { ["frame"] = m.Key, ["text"] = m.Value }).ToArray());
			}
			if(Warnings.Count > 0) {
				node["warnings"] = new JsonArray(Warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray());
			}
			return node;
		}
	}
}
