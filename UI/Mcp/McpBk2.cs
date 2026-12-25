using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mesen.Mcp
{
	/// <summary>
	/// Movie file formats of the TAS tooling: BizHawk .bk2 (primary), Mesen .msm and the legacy mesen-mcp-input/1 recordings.
	/// A .bk2 is a zip: Header.txt, Input Log.txt, Comments.txt, Subtitles.txt, SyncSettings.json. The Mesen specific data
	/// (sync settings, markers, checkpoints, lag flags, start type) goes into an extra Mesen.json entry that BizHawk ignores.
	/// BizHawk and lsnes are the emulators TASVideos accepts for SNES, so a Mesen .bk2 is best-effort for other emulators:
	/// the input log is the standard BK2 SNES layout, but the emulation core differs and sync is not guaranteed.
	/// </summary>
	internal static class McpBk2
	{
		public const string MesenEntry = "Mesen.json";
		public const string StartStateEntry = "Mesen.StartState.mss";

		private static readonly string[] PadKeys = { "Up", "Down", "Left", "Right", "Select", "Start", "Y", "B", "X", "A", "L", "R" };

		private static string LogKey(int ports)
		{
			StringBuilder sb = new StringBuilder("LogKey:#Reset|Power|");
			for(int p = 1; p <= ports; p++) {
				sb.Append('#');
				foreach(string key in PadKeys) {
					sb.Append($"P{p} {key}|");
				}
			}
			sb.Length--;
			return sb.ToString();
		}

		private static void AddText(ZipArchive zip, string name, string text)
		{
			ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
			using StreamWriter writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
			writer.Write(text);
		}

		private static string? ReadText(ZipArchive zip, string name)
		{
			ZipArchiveEntry? entry = zip.GetEntry(name) ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase));
			if(entry == null) {
				return null;
			}
			using StreamReader reader = new StreamReader(entry.Open(), Encoding.UTF8);
			return reader.ReadToEnd();
		}

		// ---------------------------------------------------------------------------------------------
		// BK2 export
		// ---------------------------------------------------------------------------------------------

		public static void Write(TasMovie movie, string path, bool includeLag, string? startStateFile)
		{
			string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
			if(!string.IsNullOrEmpty(folder)) {
				Directory.CreateDirectory(folder);
			}
			if(File.Exists(path)) {
				File.Delete(path);
			}

			int ports = Math.Clamp(movie.PortsUsed, 1, 4);
			using FileStream stream = File.Create(path);
			using ZipArchive zip = new ZipArchive(stream, ZipArchiveMode.Create);

			StringBuilder header = new StringBuilder();
			header.Append("MovieVersion BizHawk v2.0.0\n");
			header.Append($"Author {movie.Author}\n");
			header.Append("Core Mesen2-MCP\n");
			header.Append($"Platform {movie.Platform}\n");
			header.Append($"GameName {(movie.RomName.Length > 0 ? Path.GetFileNameWithoutExtension(movie.RomName) : movie.Name)}\n");
			header.Append($"SHA1 {movie.RomSha1.ToUpperInvariant()}\n");
			header.Append($"rerecordCount {movie.RerecordCount}\n");
			AddText(zip, "Header.txt", header.ToString());

			StringBuilder log = new StringBuilder();
			log.Append("[Input]\n");
			log.Append(LogKey(ports)).Append('\n');
			for(int f = 0; f < movie.Count; f++) {
				log.Append("|..|");
				for(int p = 0; p < ports; p++) {
					log.Append(TasButtons.ToBk2(movie.Get(f, p))).Append('|');
				}
				log.Append('\n');
			}
			log.Append("[/Input]\n");
			AddText(zip, "Input Log.txt", log.ToString());

			AddText(zip, "Comments.txt", movie.Comments.Length > 0 ? movie.Comments.Replace("\r", "") + "\n" : "");

			StringBuilder subtitles = new StringBuilder();
			foreach(TasSubtitle sub in movie.Subtitles.OrderBy(s => s.Frame)) {
				subtitles.Append($"subtitle {sub.Frame} 0 0 {sub.Duration} FFFFFFFF {sub.Text}\n");
			}
			AddText(zip, "Subtitles.txt", subtitles.ToString());
			AddText(zip, "SyncSettings.json", "{}");

			JsonObject mesen = new JsonObject() {
				["schema"] = 1,
				["name"] = movie.Name,
				["startType"] = movie.StartType,
				["sync"] = movie.Sync.ToJson(),
				["portsUsed"] = movie.PortsUsed,
				["comments"] = movie.Comments,
				["markers"] = new JsonArray(movie.Markers.Select(m => (JsonNode?)new JsonObject() { ["frame"] = m.Key, ["text"] = m.Value }).ToArray()),
				["checkpoints"] = new JsonArray(movie.Checkpoints.Select(c => (JsonNode?)new JsonObject() { ["frame"] = c.Key, ["hash"] = c.Value }).ToArray()),
				["startStateEntry"] = startStateFile != null && File.Exists(startStateFile) ? StartStateEntry : null,
				["startStateSha1"] = movie.StartStateSha1
			};
			if(includeLag && movie.Count > 0) {
				StringBuilder lag = new StringBuilder(movie.Count);
				bool any = false;
				for(int f = 0; f < movie.Count; f++) {
					byte v = movie.GetLag(f);
					any |= v != 0;
					lag.Append((char)('0' + v));
				}
				if(any) {
					mesen["lag"] = lag.ToString();
				}
			}
			AddText(zip, MesenEntry, mesen.ToJsonString(new JsonSerializerOptions() { WriteIndented = true }));

			if(startStateFile != null && File.Exists(startStateFile)) {
				ZipArchiveEntry entry = zip.CreateEntry(StartStateEntry, CompressionLevel.Optimal);
				using Stream target = entry.Open();
				using FileStream source = File.OpenRead(startStateFile);
				source.CopyTo(target);
			}
		}

		// ---------------------------------------------------------------------------------------------
		// BK2 import
		// ---------------------------------------------------------------------------------------------

		public sealed class Imported
		{
			public TasMovie Movie = new TasMovie();
			public byte[]? StartState;
			public int ResetEvents;
		}

		private static Dictionary<string, string> ParseHeader(string text)
		{
			Dictionary<string, string> header = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach(string raw in text.Split('\n')) {
				string line = raw.TrimEnd('\r');
				int space = line.IndexOf(' ');
				if(space > 0) {
					header[line.Substring(0, space)] = line.Substring(space + 1);
				}
			}
			return header;
		}

		public static Imported Read(string path)
		{
			using FileStream stream = File.OpenRead(path);
			using ZipArchive zip = new ZipArchive(stream, ZipArchiveMode.Read);

			string headerText = ReadText(zip, "Header.txt") ?? throw new McpToolException("invalid_movie", "Header.txt is missing: this is not a BK2 file.");
			string logText = ReadText(zip, "Input Log.txt") ?? throw new McpToolException("invalid_movie", "Input Log.txt is missing: this is not a BK2 file.");
			Dictionary<string, string> header = ParseHeader(headerText);

			string platform = header.TryGetValue("Platform", out string? platformText) ? platformText.Trim() : "";
			if(platform.Length > 0 && !platform.Equals("SNES", StringComparison.OrdinalIgnoreCase)) {
				throw new McpToolException("unsupported_platform", $"The movie is for platform '{platform}', only SNES movies are supported.");
			}

			Imported result = new Imported();
			TasMovie movie = result.Movie;
			movie.Platform = "SNES";
			movie.Author = header.GetValueOrDefault("Author", "");
			movie.RomName = header.GetValueOrDefault("GameName", "");
			movie.Name = movie.RomName;
			movie.RomSha1 = header.GetValueOrDefault("SHA1", "").Trim().ToLowerInvariant();
			if(int.TryParse(header.GetValueOrDefault("rerecordCount", "0"), out int rerecords)) {
				movie.RerecordCount = Math.Max(0, rerecords);
			}
			if(header.ContainsKey("StartsFromSavestate") || header.ContainsKey("StartsFromSaveram")) {
				movie.Warnings.Add("The movie starts from a savestate/save RAM of another emulator; that data cannot be loaded here, so the movie is replayed from power-on and will probably not sync.");
			}
			string core = header.GetValueOrDefault("Core", "");
			if(core.Length > 0 && !core.StartsWith("Mesen", StringComparison.OrdinalIgnoreCase)) {
				movie.Warnings.Add($"The movie was made with the core '{core}'. Mesen2 is not cycle-identical to it, so the input may desync; if it does, try a different frame offset.");
			}

			// Input log: LogKey groups tell which character is which button.
			List<List<int>?> groups = new List<List<int>?>(); // per group: bit per character, null = console group
			List<int> groupPads = new List<int>();
			string[] lines = logText.Split('\n');
			int firstRow = -1;
			for(int i = 0; i < lines.Length; i++) {
				string line = lines[i].TrimEnd('\r');
				if(line.StartsWith("LogKey:")) {
					foreach(string group in line.Substring("LogKey:".Length).Split('#', StringSplitOptions.RemoveEmptyEntries)) {
						string[] keys = group.Split('|', StringSplitOptions.RemoveEmptyEntries);
						if(keys.Any(k => k == "Reset" || k == "Power")) {
							groups.Add(null);
							groupPads.Add(-1);
							continue;
						}
						Match m = Regex.Match(keys.FirstOrDefault() ?? "", @"^P(\d+) ");
						List<int> bits = new List<int>();
						foreach(string key in keys) {
							int space = key.IndexOf(' ');
							string button = space >= 0 ? key.Substring(space + 1) : key;
							bits.Add(TasButtons.IndexOf(button));
						}
						groups.Add(bits);
						groupPads.Add(m.Success ? int.Parse(m.Groups[1].Value) - 1 : groups.Count - 1);
					}
				} else if(line.StartsWith("|")) {
					firstRow = i;
					break;
				}
			}
			if(groups.Count == 0) {
				throw new McpToolException("invalid_movie", "The input log has no LogKey line.");
			}

			int frame = 0;
			int maxPort = 0;
			List<int> resetFrames = new List<int>();
			for(int i = Math.Max(0, firstRow); i < lines.Length; i++) {
				string line = lines[i].TrimEnd('\r');
				if(line.StartsWith("[/Input]")) {
					break;
				}
				if(!line.StartsWith("|")) {
					continue;
				}
				string[] parts = line.Substring(1).Split('|');
				for(int g = 0; g < groups.Count && g < parts.Length; g++) {
					string chars = parts[g];
					List<int>? bits = groups[g];
					if(bits == null) {
						if(chars.Length > 0 && chars[0] != '.' && chars[0] != ' ' && frame > 0) {
							resetFrames.Add(frame);
						}
						continue;
					}
					int port = groupPads[g];
					if(port < 0 || port >= TasButtons.PortCount) {
						continue;
					}
					int mask = 0;
					for(int c = 0; c < chars.Length && c < bits.Count; c++) {
						if(chars[c] != '.' && chars[c] != ' ' && bits[c] >= 0) {
							mask |= 1 << bits[c];
						}
					}
					if(mask != 0) {
						maxPort = Math.Max(maxPort, port);
					}
					movie.Set(frame, port, (ushort)mask);
				}
				movie.EnsureLength(frame + 1);
				frame++;
			}
			movie.PortsUsed = Math.Clamp(Math.Max(groupPads.Count(p => p >= 0), maxPort + 1), 1, 4);
			result.ResetEvents = resetFrames.Count;
			if(resetFrames.Count > 0) {
				movie.Warnings.Add($"The movie presses Reset/Power console buttons at frames {string.Join(", ", resetFrames.Take(8))}{(resetFrames.Count > 8 ? ", ..." : "")}. These events are not replayed; the movie will desync after the first one.");
			}

			string? comments = ReadText(zip, "Comments.txt");
			if(!string.IsNullOrWhiteSpace(comments)) {
				movie.Comments = comments.TrimEnd('\r', '\n').Replace("\r", "");
			}
			string? subtitles = ReadText(zip, "Subtitles.txt");
			if(subtitles != null) {
				foreach(string raw in subtitles.Split('\n')) {
					Match m = Regex.Match(raw.TrimEnd('\r'), @"^subtitle\s+(\d+)\s+\S+\s+\S+\s+(\d+)\s+\S+\s?(.*)$");
					if(m.Success) {
						movie.Subtitles.Add(new TasSubtitle() { Frame = int.Parse(m.Groups[1].Value), Duration = int.Parse(m.Groups[2].Value), Text = m.Groups[3].Value });
					}
				}
			}

			string? mesenText = ReadText(zip, MesenEntry);
			if(mesenText != null) {
				ApplyMesenEntry(movie, JsonNode.Parse(mesenText) as JsonObject, result);
			} else {
				movie.Sync = TasSyncSettings.DeterministicDefaults();
				movie.Warnings.Add("No Mesen.json entry: the movie was not made by Mesen, so the deterministic default sync settings (RAM filled with zeros) are used.");
			}

			ZipArchiveEntry? stateEntry = zip.GetEntry(StartStateEntry);
			if(stateEntry != null) {
				using Stream s = stateEntry.Open();
				using MemoryStream ms = new MemoryStream();
				s.CopyTo(ms);
				result.StartState = ms.ToArray();
				movie.StartType = "state";
			}
			return result;
		}

		private static void ApplyMesenEntry(TasMovie movie, JsonObject? node, Imported result)
		{
			if(node == null) {
				return;
			}
			if(node["name"]?.GetValue<string>() is string name && name.Length > 0) movie.Name = name;
			if(node["startType"]?.GetValue<string>() is string startType && (startType == "power" || startType == "reset" || startType == "state")) movie.StartType = startType;
			if(node["sync"] != null) {
				movie.Sync = TasSyncSettings.FromJson(JsonDocument.Parse(node["sync"]!.ToJsonString()).RootElement);
			}
			if(node["portsUsed"]?.GetValue<int>() is int ports) movie.PortsUsed = Math.Clamp(ports, 1, 4);
			if(node["comments"]?.GetValue<string>() is string comments && comments.Length > 0) movie.Comments = comments;
			movie.StartStateSha1 = node["startStateSha1"]?.GetValue<string>();
			if(node["markers"] is JsonArray markers) {
				foreach(JsonNode? m in markers) {
					if(m?["frame"] != null && m["text"] != null) movie.Markers[m["frame"]!.GetValue<int>()] = m["text"]!.GetValue<string>();
				}
			}
			if(node["checkpoints"] is JsonArray checkpoints) {
				foreach(JsonNode? c in checkpoints) {
					if(c?["frame"] != null && c["hash"] != null) movie.Checkpoints[c["frame"]!.GetValue<int>()] = c["hash"]!.GetValue<string>();
				}
			}
			if(node["lag"]?.GetValue<string>() is string lag) {
				for(int f = 0; f < lag.Length && f < movie.Count; f++) {
					int v = lag[f] - '0';
					if(v >= 0 && v <= 2) movie.SetLag(f, (byte)v);
				}
			}
		}

		// ---------------------------------------------------------------------------------------------
		// Mesen .msm import
		// ---------------------------------------------------------------------------------------------

		public static Imported ReadMsm(string path)
		{
			using FileStream stream = File.OpenRead(path);
			using ZipArchive zip = new ZipArchive(stream, ZipArchiveMode.Read);
			string input = ReadText(zip, "Input.txt") ?? throw new McpToolException("invalid_movie", "Input.txt is missing: this is not a Mesen movie.");
			string settings = ReadText(zip, "GameSettings.txt") ?? throw new McpToolException("invalid_movie", "GameSettings.txt is missing: this is not a Mesen movie.");

			Imported result = new Imported();
			TasMovie movie = result.Movie;
			movie.Sync = TasSyncSettings.DeterministicDefaults();

			Dictionary<string, string> keys = ParseHeader(settings);
			movie.RomSha1 = keys.GetValueOrDefault("SHA1", "").Trim().ToLowerInvariant();
			movie.RomName = keys.GetValueOrDefault("GameFile", "");
			movie.Name = Path.GetFileNameWithoutExtension(movie.RomName);

			// Sync settings are written by the core's text serializer; only the power-on RAM state is read back here.
			foreach(KeyValuePair<string, string> kv in keys) {
				if(kv.Key.StartsWith("snes.", StringComparison.OrdinalIgnoreCase) && kv.Key.EndsWith("ramPowerOnState", StringComparison.OrdinalIgnoreCase)) {
					string v = kv.Value.Trim();
					movie.Sync.RamPowerOnState = v switch {
						"0" or "Random" => "random",
						"1" or "AllZeros" => "allZeros",
						"2" or "AllOnes" => "allOnes",
						_ => movie.Sync.RamPowerOnState
					};
				}
			}
			movie.Warnings.Add("Only the ROM identity, the input and the power-on RAM state are imported from a .msm; the other emulation settings of the file are not applied (see sync).");

			string? info = ReadText(zip, "MovieInfo.txt");
			if(info != null) {
				foreach(string raw in info.Split('\n')) {
					string line = raw.TrimEnd('\r');
					if(line.StartsWith("Author ")) movie.Author = line.Substring(7);
				}
				int desc = info.IndexOf("Description\n", StringComparison.Ordinal);
				if(desc >= 0) movie.Comments = info.Substring(desc + 12).TrimEnd('\r', '\n');
			}

			int frame = 0;
			int unsupported = 0;
			foreach(string raw in input.Split('\n')) {
				string line = raw.TrimEnd('\r');
				if(!line.StartsWith("|")) {
					continue;
				}
				string[] tokens = line.Substring(1).Split('|');
				int port = 0;
				foreach(string token in tokens) {
					if(token.Length == TasButtons.MsmChars.Length && !token.Contains(':')) {
						if(port < TasButtons.PortCount) {
							movie.Set(frame, port, TasButtons.FromMsm(token));
						}
						port++;
					} else if(token.Contains(':')) {
						unsupported++;
					}
				}
				movie.EnsureLength(frame + 1);
				frame++;
			}
			int highestPort = Enumerable.Range(0, TasButtons.PortCount).Where(p => Enumerable.Range(0, movie.Count).Any(f => movie.Get(f, p) != 0)).DefaultIfEmpty(1).Max();
			movie.PortsUsed = Math.Clamp(Math.Max(2, highestPort + 1), 1, 4);
			if(unsupported > 0) {
				movie.Warnings.Add("The movie uses multitap ports (not supported by the TAS input provider); those devices were skipped.");
			}

			ZipArchiveEntry? state = zip.GetEntry("SaveState.mss");
			if(state != null) {
				using Stream s = state.Open();
				using MemoryStream ms = new MemoryStream();
				s.CopyTo(ms);
				result.StartState = ms.ToArray();
				movie.StartType = "state";
				movie.Warnings.Add("The .msm starts from a save state stored in the file.");
			}
			return result;
		}

		// ---------------------------------------------------------------------------------------------
		// Legacy mesen-mcp-input/1 recordings
		// ---------------------------------------------------------------------------------------------

		/// <summary>Reads a recording made by record_input: run-length segments of per-port button lists.</summary>
		public static Imported ReadLegacyInput(string path)
		{
			JsonObject root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new McpToolException("invalid_movie", "Not a JSON object.");
			string format = root["format"]?.GetValue<string>() ?? root["schema"]?.ToString() ?? "";
			if(!format.StartsWith("mesen-mcp-input", StringComparison.OrdinalIgnoreCase)) {
				throw new McpToolException("invalid_movie", $"'{path}' is not a mesen-mcp-input recording (format '{format}').");
			}

			Imported result = new Imported();
			TasMovie movie = result.Movie;
			movie.Sync = TasSyncSettings.DeterministicDefaults();
			movie.RomSha1 = (root["romSha1"]?.GetValue<string>() ?? "").ToLowerInvariant();
			movie.RomName = Path.GetFileName(root["romPath"]?.GetValue<string>() ?? "");
			movie.Name = Path.GetFileNameWithoutExtension(path);
			string? startState = root["startState"]?["path"]?.GetValue<string>();
			if(startState != null) {
				movie.StartStatePath = startState;
				movie.StartStateSha1 = root["startState"]?["sha1"]?.GetValue<string>();
				movie.StartType = "state";
			}

			int frame = 0;
			if(root["segments"] is JsonArray segments) {
				foreach(JsonNode? segment in segments) {
					if(segment == null) {
						continue;
					}
					int frames = segment["frames"]?.GetValue<int>() ?? 1;
					ushort[] row = new ushort[TasButtons.PortCount];
					if(segment["ports"] is JsonObject ports) {
						foreach(KeyValuePair<string, JsonNode?> p in ports) {
							if(int.TryParse(p.Key, out int port) && port >= 0 && port < TasButtons.PortCount && p.Value is JsonArray names) {
								row[port] = TasButtons.FromNames(names.Select(n => n!.GetValue<string>()));
							}
						}
					}
					for(int i = 0; i < frames; i++) {
						movie.SetRow(frame++, row);
					}
					movie.EnsureLength(frame);
				}
			}
			movie.PortsUsed = Math.Clamp(Enumerable.Range(0, TasButtons.PortCount).Where(p => Enumerable.Range(0, movie.Count).Any(f => movie.Get(f, p) != 0)).DefaultIfEmpty(0).Max() + 1, 1, 4);
			movie.Warnings.Add("Imported from a mesen-mcp-input recording: the start (power cycle or the named state) must match how it was recorded.");
			return result;
		}
	}
}
