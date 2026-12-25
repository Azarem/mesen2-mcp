using Mesen.Interop;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mesen.Mcp
{
#pragma warning disable IL2026
#pragma warning disable IL3050
#pragma warning disable IL2070
#pragma warning disable IL2067
#pragma warning disable IL2090
	/// <summary>RAM search, the watch list and tas_verify (determinism / checkpoint hashes).</summary>
	internal sealed partial class McpToolService
	{
		private const int RamSearchMaxCandidates = 4 * 1024 * 1024;

		private sealed class RamSearch
		{
			public string Id = "";
			public MemoryType Type;
			public string TypeName = "";
			public int Start;
			public int End;
			public int Size = 1;
			public bool Signed;
			public bool BigEndian;
			public int[] Addresses = new int[0];
			public long[] Previous = new long[0];
			public long[] Initial = new long[0];
			public int Filters;
		}

		private readonly Dictionary<string, RamSearch> _ramSearches = new Dictionary<string, RamSearch>();
		private readonly List<TasWatch> _tasWatches = new List<TasWatch>();

		private void AddTasSearchTools(Dictionary<string, McpToolDefinition> tools)
		{
			AddTool(tools, "ram_search_start",
				"Start a RAM search (like BizHawk's RAM Search): snapshots the values of a memory range as the candidate set. Filter it with ram_search_filter while the game runs, list the survivors with ram_search_list.",
				ObjectSchema(
					("id", StringSchema("Search id (default \"default\"); an existing search with this id is replaced"), false),
					("memType", StringSchema("Memory type (default workRam)"), false),
					("start", IntegerSchema("First address (default 0)"), false),
					("end", IntegerSchema("Last address, inclusive (default: end of the memory)"), false),
					("size", IntegerSchema("Value size in bytes: 1, 2 or 4 (default 1)"), false),
					("alignment", IntegerSchema("Address step (default: size)"), false),
					("signed", BooleanSchema("Signed values"), false),
					("bigEndian", BooleanSchema("Big endian values"), false)
				),
				ToolRamSearchStart);

			AddTool(tools, "ram_search_filter",
				"Keep the candidates whose current value satisfies compare. compare: equal | notEqual | greater | less | greaterEqual | lessEqual | between (value..value2) | changed | unchanged | increased | decreased | delta (current - previous == value). " +
				"to: value (compare against value; default when value is given) | previous (value at the last start/filter; default otherwise) | initial. The previous values are refreshed afterwards.",
				ObjectSchema(
					("id", StringSchema("Search id (default \"default\")"), false),
					("compare", StringSchema("Comparison"), true),
					("to", StringSchema("value | previous | initial"), false),
					("value", IntegerSchema("Value to compare against"), false),
					("value2", IntegerSchema("Upper bound for between"), false)
				),
				ToolRamSearchFilter);

			AddTool(tools, "ram_search_list",
				"List the surviving candidates of a RAM search with their current, previous and initial values.",
				ObjectSchema(
					("id", StringSchema("Search id (default \"default\")"), false),
					("limit", IntegerSchema("Rows (default 100, max 5000)"), false),
					("offset", IntegerSchema("Skip rows"), false)
				),
				ToolRamSearchList);

			AddTool(tools, "watch_set",
				"Define the watch list: watches [{name?, memType?, address, size?, signed?, bigEndian?}] replaces it, add appends, remove deletes by name, clear empties it.",
				ObjectSchema(
					("watches", new JsonObject() { ["type"] = "array", ["description"] = "Replaces the list", ["items"] = new JsonObject() { ["type"] = "object" } }, false),
					("add", new JsonObject() { ["type"] = "array", ["description"] = "Entries to append", ["items"] = new JsonObject() { ["type"] = "object" } }, false),
					("remove", StringArraySchema("Names to remove"), false),
					("clear", BooleanSchema("Empty the list first"), false)
				),
				ToolWatchSet);

			AddTool(tools, "watch_sample",
				"Read the watch list now, or advance frames and sample it every frame (during a TAS session the movie input is applied and the TAS frame number is reported). Returns at most maxRows rows.",
				ObjectSchema(
					("frames", IntegerSchema("Frames to advance (default 0 = sample once)"), false),
					("every", IntegerSchema("Sample every N frames (default 1)"), false),
					("maxRows", IntegerSchema("Row limit (default 1000, max 20000)"), false),
					("onlyChanges", BooleanSchema("Only report frames where a value changed"), false),
					("timeoutMs", IntegerSchema("Timeout"), false)
				),
				ToolWatchSample);

			AddTool(tools, "tas_verify",
				"Verify a movie: replays it from the start (by default re-doing the power cycle / reset / start state) and hashes the machine state (work RAM, VRAM, CGRAM, OAM, SPC RAM, save RAM, CPU registers) every checkpointEvery frames. " +
				"runs=2 proves determinism (both runs must produce identical hashes); compare=true checks against the checkpoints stored in the movie; record=true stores them (they are written to BK2 exports).",
				ObjectSchema(
					("to", IntegerSchema("Last frame (default: end of the movie)"), false),
					("checkpointEvery", IntegerSchema("Frames between hashes (default 600)"), false),
					("runs", IntegerSchema("Replays (1-5, default 2)"), false),
					("fromStart", BooleanSchema("Re-do the movie start before each run (default true); false starts from the frame 0 anchor state"), false),
					("compare", BooleanSchema("Compare run 1 with the checkpoints stored in the movie"), false),
					("record", BooleanSchema("Store the hashes of run 1 in the movie"), false),
					("turbo", BooleanSchema("Run without the frame limiter"), false),
					("timeoutMs", IntegerSchema("Timeout per run"), false)
				),
				ToolTasVerify);
		}

		// ---------------------------------------------------------------------------------------------
		// RAM search
		// ---------------------------------------------------------------------------------------------

		private McpToolResult ToolRamSearchStart(JsonElement args)
		{
			if(!EmuApi.IsRunning()) {
				throw new McpToolException("rom_not_loaded", "No ROM is loaded.");
			}
			EnsurePaused(2000);
			CpuType cpu = GetPrimaryCpuType();
			string id = GetOptionalString(args, "id") ?? "default";
			string typeName = GetOptionalString(args, "memType") ?? "workRam";
			MemoryType type = ResolveMemoryType(typeName, cpu);
			int memSize = DebugApi.GetMemorySize(type);
			int size = GetOptionalInt(args, "size") ?? 1;
			if(size != 1 && size != 2 && size != 4) {
				throw new McpToolException("invalid_argument", "size must be 1, 2 or 4.");
			}
			int start = GetAddressArg(args, "start") ?? 0;
			int end = GetAddressArg(args, "end") ?? (memSize - 1);
			int alignment = Math.Max(1, GetOptionalInt(args, "alignment") ?? size);
			if(start < 0 || end >= memSize || end < start) {
				throw new McpToolException("invalid_argument", $"The range must be inside 0..{memSize - 1}.");
			}

			byte[] data = DebugApi.GetMemoryValues(type, (uint)start, (uint)end);
			RamSearch search = new RamSearch() {
				Id = id, Type = type, TypeName = typeName, Start = start, End = end, Size = size,
				Signed = GetOptionalBool(args, "signed") ?? false,
				BigEndian = GetOptionalBool(args, "bigEndian") ?? false
			};
			List<int> addresses = new List<int>();
			for(int a = start; a + size - 1 <= end; a += alignment) {
				addresses.Add(a);
				if(addresses.Count > RamSearchMaxCandidates) {
					throw new McpToolException("invalid_argument", $"The range has more than {RamSearchMaxCandidates} candidates; narrow it.");
				}
			}
			search.Addresses = addresses.ToArray();
			search.Previous = new long[search.Addresses.Length];
			for(int i = 0; i < search.Addresses.Length; i++) {
				search.Previous[i] = TasDecode(data, search.Addresses[i] - start, size, search.Signed, search.BigEndian);
			}
			search.Initial = (long[])search.Previous.Clone();
			_ramSearches[id] = search;
			return Json(RamSearchSummary(search));
		}

		private JsonObject RamSearchSummary(RamSearch s)
		{
			return new JsonObject() {
				["id"] = s.Id,
				["memType"] = s.TypeName,
				["start"] = s.Start,
				["end"] = s.End,
				["size"] = s.Size,
				["signed"] = s.Signed,
				["bigEndian"] = s.BigEndian,
				["candidates"] = s.Addresses.Length,
				["filters"] = s.Filters
			};
		}

		private RamSearch RamSearchGet(JsonElement args)
		{
			string id = GetOptionalString(args, "id") ?? "default";
			if(!_ramSearches.TryGetValue(id, out RamSearch? search)) {
				throw new McpToolException("unknown_search", $"No RAM search '{id}'. Start one with ram_search_start.");
			}
			return search;
		}

		private byte[] RamSearchRead(RamSearch s)
		{
			return DebugApi.GetMemoryValues(s.Type, (uint)s.Start, (uint)s.End);
		}

		private McpToolResult ToolRamSearchFilter(JsonElement args)
		{
			RamSearch s = RamSearchGet(args);
			EnsurePaused(2000);
			string compare = GetRequiredString(args, "compare").ToLowerInvariant();
			long? value = GetOptionalLong(args, "value");
			long? value2 = GetOptionalLong(args, "value2");
			string to = (GetOptionalString(args, "to") ?? (value.HasValue ? "value" : "previous")).ToLowerInvariant();
			if(to != "value" && to != "previous" && to != "initial") {
				throw new McpToolException("invalid_argument", "to must be value, previous or initial.");
			}

			string[] known = { "equal", "notequal", "greater", "less", "greaterequal", "lessequal", "between", "changed", "unchanged", "increased", "decreased", "delta" };
			if(!known.Contains(compare)) {
				throw new McpToolException("invalid_argument", "compare must be equal, notEqual, greater, less, greaterEqual, lessEqual, between, changed, unchanged, increased, decreased or delta.");
			}
			bool needsValue = compare == "between" || compare == "delta" || (to == "value" && compare != "changed" && compare != "unchanged" && compare != "increased" && compare != "decreased");
			if(needsValue && !value.HasValue) {
				throw new McpToolException("invalid_argument", $"compare={compare} needs value.");
			}
			if(compare == "between" && !value2.HasValue) {
				throw new McpToolException("invalid_argument", "compare=between needs value2.");
			}

			byte[] data = RamSearchRead(s);
			List<int> keepIndex = new List<int>();
			long[] current = new long[s.Addresses.Length];
			for(int i = 0; i < s.Addresses.Length; i++) {
				long cur = TasDecode(data, s.Addresses[i] - s.Start, s.Size, s.Signed, s.BigEndian);
				current[i] = cur;
				long prev = to == "initial" ? s.Initial[i] : s.Previous[i];
				bool keep = compare switch {
					"changed" => cur != prev,
					"unchanged" => cur == prev,
					"increased" => cur > prev,
					"decreased" => cur < prev,
					"delta" => cur - s.Previous[i] == value!.Value,
					"between" => cur >= Math.Min(value!.Value, value2!.Value) && cur <= Math.Max(value!.Value, value2!.Value),
					_ => TasCompare(compare, cur, to == "value" ? value!.Value : prev)
				};
				if(keep) {
					keepIndex.Add(i);
				}
			}

			int before = s.Addresses.Length;
			s.Addresses = keepIndex.Select(i => s.Addresses[i]).ToArray();
			s.Previous = keepIndex.Select(i => current[i]).ToArray();
			s.Initial = keepIndex.Select(i => s.Initial[i]).ToArray();
			s.Filters++;

			JsonObject node = RamSearchSummary(s);
			node["before"] = before;
			node["removed"] = before - s.Addresses.Length;
			node["sample"] = RamSearchRows(s, data, 0, 10);
			return Json(node);
		}

		private JsonArray RamSearchRows(RamSearch s, byte[] currentData, int offset, int limit)
		{
			JsonArray rows = new JsonArray();
			for(int i = offset; i < s.Addresses.Length && rows.Count < limit; i++) {
				int a = s.Addresses[i];
				rows.Add((JsonNode)new JsonObject() {
					["address"] = a,
					["hex"] = "0x" + a.ToString("X"),
					["value"] = Num(TasDecode(currentData, a - s.Start, s.Size, s.Signed, s.BigEndian)),
					["previous"] = Num(s.Previous[i]),
					["initial"] = Num(s.Initial[i])
				});
			}
			return rows;
		}

		private McpToolResult ToolRamSearchList(JsonElement args)
		{
			RamSearch s = RamSearchGet(args);
			EnsurePaused(2000);
			int limit = Math.Clamp(GetOptionalInt(args, "limit") ?? 100, 1, 5000);
			int offset = Math.Max(0, GetOptionalInt(args, "offset") ?? 0);
			byte[] data = RamSearchRead(s);
			JsonObject node = RamSearchSummary(s);
			node["offset"] = offset;
			node["rows"] = RamSearchRows(s, data, offset, limit);
			node["truncated"] = offset + limit < s.Addresses.Length;
			return Json(node);
		}

		// ---------------------------------------------------------------------------------------------
		// Watch list
		// ---------------------------------------------------------------------------------------------

		private McpToolResult ToolWatchSet(JsonElement args)
		{
			if(!EmuApi.IsRunning()) {
				throw new McpToolException("rom_not_loaded", "No ROM is loaded.");
			}
			CpuType cpu = GetPrimaryCpuType();
			if((GetOptionalBool(args, "clear") ?? false) || TryGetProperty(args, "watches", out _)) {
				_tasWatches.Clear();
			}
			if(TryGetProperty(args, "watches", out JsonElement all)) {
				_tasWatches.AddRange(TasParseWatches(all, cpu));
			}
			if(TryGetProperty(args, "add", out JsonElement add)) {
				foreach(TasWatch w in TasParseWatches(add, cpu)) {
					_tasWatches.RemoveAll(x => x.Name == w.Name);
					_tasWatches.Add(w);
				}
			}
			List<string>? remove = GetStringList(args, "remove");
			if(remove != null) {
				_tasWatches.RemoveAll(w => remove.Contains(w.Name));
			}
			return Json(WatchListNode());
		}

		private JsonObject WatchListNode()
		{
			return new JsonObject() {
				["count"] = _tasWatches.Count,
				["watches"] = new JsonArray(_tasWatches.Select(w => (JsonNode?)new JsonObject() {
					["name"] = w.Name,
					["memType"] = w.Type.ToString(),
					["address"] = w.Address,
					["size"] = w.Size,
					["signed"] = w.Signed,
					["bigEndian"] = w.BigEndian
				}).ToArray())
			};
		}

		private McpToolResult ToolWatchSample(JsonElement args)
		{
			if(_tasWatches.Count == 0) {
				throw new McpToolException("no_watches", "The watch list is empty. Define it with watch_set.");
			}
			EnsurePaused(2000);
			CpuType cpu = GetPrimaryCpuType();
			int frames = Math.Clamp(GetOptionalInt(args, "frames") ?? 0, 0, MaxFramesPerCall);
			int every = Math.Max(1, GetOptionalInt(args, "every") ?? 1);
			int maxRows = Math.Clamp(GetOptionalInt(args, "maxRows") ?? 1000, 1, 20000);
			bool onlyChanges = GetOptionalBool(args, "onlyChanges") ?? false;
			int timeoutMs = GetOptionalInt(args, "timeoutMs") ?? Math.Max(15000, DefaultTimeoutMs(frames, false));
			TasSession? tas = _tas != null && TasState().Enabled ? TasRequire(false) : null;

			JsonArray rows = new JsonArray();
			string? lastJson = null;
			long FrameNumber() => tas != null ? TasFrame() : GetFrameCount(cpu);

			void Sample()
			{
				JsonObject values = TasReadWatches(_tasWatches);
				string json = values.ToJsonString();
				if(onlyChanges && json == lastJson) {
					return;
				}
				lastJson = json;
				if(rows.Count < maxRows) {
					rows.Add((JsonNode)new JsonObject() { ["frame"] = Num(FrameNumber()), ["values"] = values });
				}
			}

			Sample();
			string stopReason = "done";
			Stopwatch watch = Stopwatch.StartNew();
			for(int f = 1; f <= frames; f++) {
				int budget = timeoutMs - (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);
				StepOutcome part = tas != null ? TasRunFrames(tas, 1, Math.Max(1, budget)) : RunFrames(cpu, 1, Math.Max(1, budget));
				if(part.StopReason != "done") {
					stopReason = part.StopReason;
					break;
				}
				if(f % every == 0) {
					Sample();
				}
			}
			return Json(new JsonObject() {
				["frame"] = Num(FrameNumber()),
				["tas"] = tas != null,
				["stopReason"] = stopReason,
				["rowCount"] = rows.Count,
				["truncated"] = rows.Count >= maxRows && frames > 0,
				["rows"] = rows
			});
		}

		// ---------------------------------------------------------------------------------------------
		// tas_verify
		// ---------------------------------------------------------------------------------------------

		/// <summary>SHA-1 of the deterministic machine state.</summary>
		private string TasStateHash(CpuType cpu)
		{
			//Saving a state catches the SPC up to the CPU (Spc::Serialize). Greenzone saves do that at arbitrary frames, so without doing
			//the same here a hash would depend on whether a state happened to be saved at the checkpoint.
			string syncPath = Path.Combine(ResultsDir, "tas", ".hash_sync.mss");
			Directory.CreateDirectory(Path.GetDirectoryName(syncPath)!);
			EmuApi.SaveStateFile(syncPath);
			using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
			void Add(MemoryType type)
			{
				if(DebugApi.GetMemorySize(type) > 0) {
					hash.AppendData(DebugApi.GetMemoryState(type));
				}
			}

			Add(cpu.GetSystemRamType());
			Add(cpu.GetVramMemoryType());
			if(cpu == CpuType.Snes) {
				Add(MemoryType.SnesCgRam);
				Add(MemoryType.SnesSpriteRam);
				Add(MemoryType.SpcRam);
				Add(MemoryType.SnesSaveRam);
				SnesCpuState c = DebugApi.GetCpuState<SnesCpuState>(cpu);
				string regs = $"{c.A:X4}{c.X:X4}{c.Y:X4}{c.SP:X4}{c.D:X4}{c.PC:X4}{c.K:X2}{c.DBR:X2}{Convert.ToInt32(c.PS):X2}{(c.EmulationMode ? 1 : 0)}";
				hash.AppendData(System.Text.Encoding.ASCII.GetBytes(regs));
			}
			return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
		}

		/// <summary>Re-does the movie start (sync settings, power cycle / reset / start state) and re-captures the frame 0 anchor.</summary>
		private void TasRestart(TasSession s)
		{
			TasMovie m = s.Movie;
			m.Sync.Apply();
			switch(m.StartType) {
				case "power":
					ResetConsole(true);
					break;
				case "reset":
					ResetConsole(false);
					break;
				default:
					if(m.StartStatePath == null || !File.Exists(m.StartStatePath)) {
						throw new McpToolException("state_missing", "The start state of the movie is gone; cannot restart from it.");
					}
					EmuApi.LoadStateFile(m.StartStatePath);
					break;
			}
			TasReleaseControllers();
			InputApi.TasSetPosition(0);
			GzClear(s);
			GzSave(s, 0);
		}

		private McpToolResult ToolTasVerify(JsonElement args)
		{
			TasSession s = TasRequire(false);
			TasMovie m = s.Movie;
			CpuType cpu = GetPrimaryCpuType();
			int end = Math.Min(GetOptionalInt(args, "to") ?? m.Count, Math.Max(m.Count, 0));
			if(end <= 0) {
				throw new McpToolException("invalid_argument", "The movie is empty.");
			}
			int every = Math.Clamp(GetOptionalInt(args, "checkpointEvery") ?? 600, 1, 1000000);
			int runs = Math.Clamp(GetOptionalInt(args, "runs") ?? 2, 1, 5);
			bool fromStart = GetOptionalBool(args, "fromStart") ?? true;
			bool compare = GetOptionalBool(args, "compare") ?? false;
			bool record = GetOptionalBool(args, "record") ?? false;
			bool turbo = ResolveTurbo(args);
			int timeoutMs = GetOptionalInt(args, "timeoutMs") ?? Math.Max(60000, DefaultTimeoutMs(end, turbo));
			if(record) {
				s = TasRequire(true);
			}

			List<SortedDictionary<int, string>> runHashes = new List<SortedDictionary<int, string>>();
			List<string> warnings = new List<string>();
			if(fromStart && m.StartType == "reset") {
				warnings.Add("The movie starts from a soft reset, which keeps the current RAM: the run is only reproducible if the RAM was identical.");
			}
			Stopwatch watch = Stopwatch.StartNew();
			string stopReason = "done";
			using(BeginTurbo(turbo)) {
				for(int run = 0; run < runs && stopReason == "done"; run++) {
					if(fromStart) {
						TasRestart(s);
					} else {
						TasSeekTo(s, 0, timeoutMs, out _);
					}
					SortedDictionary<int, string> hashes = new SortedDictionary<int, string>();
					while(TasFrame() < end) {
						int pos = TasFrame();
						int next = Math.Min(end, ((pos / every) + 1) * every);
						int budget = timeoutMs - (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);
						StepOutcome part = TasRunFrames(s, next - pos, Math.Max(1, budget));
						if(part.StopReason != "done") {
							stopReason = part.StopReason;
							break;
						}
						int now = TasFrame();
						if(now % every == 0 || now == end) {
							hashes[now] = TasStateHash(cpu);
						}
					}
					runHashes.Add(hashes);
				}
			}

			JsonObject node = new JsonObject() {
				["frames"] = end,
				["checkpointEvery"] = every,
				["runs"] = runHashes.Count,
				["fromStart"] = fromStart,
				["stopReason"] = stopReason,
				["elapsedMs"] = Num(watch.ElapsedMilliseconds),
				["inputHash"] = m.InputHash(end),
				["frame"] = TasFrame()
			};
			if(runHashes.Count > 0 && stopReason == "done") {
				SortedDictionary<int, string> first = runHashes[0];
				node["finalHash"] = first.Count > 0 ? first.Last().Value : null;
				node["checkpoints"] = first.Count;

				int? divergence = null;
				for(int r = 1; r < runHashes.Count && divergence == null; r++) {
					foreach(KeyValuePair<int, string> kv in first) {
						if(!runHashes[r].TryGetValue(kv.Key, out string? other) || other != kv.Value) {
							divergence = kv.Key;
							break;
						}
					}
				}
				if(runHashes.Count > 1) {
					node["deterministic"] = divergence == null;
					node["firstDivergentCheckpoint"] = divergence;
				}

				if(compare) {
					JsonArray mismatches = new JsonArray();
					int checkedCount = 0;
					foreach(KeyValuePair<int, string> stored in m.Checkpoints) {
						if(first.TryGetValue(stored.Key, out string? actual)) {
							checkedCount++;
							if(actual != stored.Value) {
								mismatches.Add((JsonNode)new JsonObject() { ["frame"] = stored.Key, ["expected"] = stored.Value, ["actual"] = actual });
							}
						}
					}
					node["compare"] = new JsonObject() {
						["storedCheckpoints"] = m.Checkpoints.Count,
						["checked"] = checkedCount,
						["matches"] = checkedCount > 0 && mismatches.Count == 0,
						["mismatches"] = mismatches
					};
				}

				if(record) {
					m.Checkpoints.Clear();
					foreach(KeyValuePair<int, string> kv in first) {
						m.Checkpoints[kv.Key] = kv.Value;
					}
					node["recorded"] = first.Count;
				}
			}
			if(warnings.Count > 0) {
				node["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray());
			}
			return Json(node, stopReason == "timeout");
		}
	}
}
