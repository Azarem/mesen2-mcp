using Mesen.Interop;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mesen.Mcp
{
#pragma warning disable IL2026
#pragma warning disable IL3050
#pragma warning disable IL2070
#pragma warning disable IL2067
#pragma warning disable IL2090
	/// <summary>TAS branches (a state plus a copy of the input) and the search helpers tas_try / tas_scan_delay.</summary>
	internal sealed partial class McpToolService
	{
		// ---------------------------------------------------------------------------------------------
		// Memory values and conditions (shared by the TAS tools)
		// ---------------------------------------------------------------------------------------------

		private sealed class TasWatch
		{
			public string Name = "";
			public MemoryType Type;
			public int Address;
			public int Size = 1;
			public bool Signed;
			public bool BigEndian;
		}

		private List<TasWatch> TasParseWatches(JsonElement element, CpuType cpu)
		{
			if(element.ValueKind != JsonValueKind.Array) {
				throw new McpToolException("invalid_argument", "watch must be an array of {name?, memType?, address, size?, signed?, bigEndian?}.");
			}
			List<TasWatch> list = new List<TasWatch>();
			foreach(JsonElement item in element.EnumerateArray()) {
				TasWatch w = new TasWatch() {
					Type = ResolveMemoryType(GetFirstString(item, "memType", "type") ?? "workRam", cpu),
					Address = GetAddressArg(item, "address") ?? throw new McpToolException("invalid_argument", "Every watch needs an address."),
					Size = GetOptionalInt(item, "size") ?? 1,
					Signed = GetOptionalBool(item, "signed") ?? false,
					BigEndian = GetOptionalBool(item, "bigEndian") ?? false
				};
				if(w.Size < 1 || w.Size > 4) {
					throw new McpToolException("invalid_argument", "A watch size must be 1 to 4 bytes.");
				}
				w.Name = GetOptionalString(item, "name") ?? $"{w.Type}:{w.Address:X}";
				list.Add(w);
			}
			return list;
		}

		private static long TasDecode(byte[] data, int offset, int size, bool signed, bool bigEndian)
		{
			long value = 0;
			for(int i = 0; i < size; i++) {
				int index = bigEndian ? offset + i : offset + size - 1 - i;
				value = (value << 8) | data[index];
			}
			if(signed) {
				int bits = size * 8;
				if(bits < 64 && (value & (1L << (bits - 1))) != 0) {
					value -= 1L << bits;
				}
			}
			return value;
		}

		private static long TasReadWatch(TasWatch w)
		{
			byte[] data = DebugApi.GetMemoryValues(w.Type, (uint)w.Address, (uint)(w.Address + w.Size - 1));
			return TasDecode(data, 0, w.Size, w.Signed, w.BigEndian);
		}

		private static JsonObject TasReadWatches(List<TasWatch> watches)
		{
			JsonObject values = new JsonObject();
			foreach(TasWatch w in watches) {
				values[w.Name] = Num(TasReadWatch(w));
			}
			return values;
		}

		private static bool TasCompare(string op, long a, long b)
		{
			switch(op.Trim().ToLowerInvariant()) {
				case "==": case "=": case "eq": case "equal": return a == b;
				case "!=": case "<>": case "ne": case "notequal": return a != b;
				case ">": case "gt": case "greater": return a > b;
				case "<": case "lt": case "less": return a < b;
				case ">=": case "ge": case "greaterequal": return a >= b;
				case "<=": case "le": case "lessequal": return a <= b;
				default: throw new McpToolException("invalid_argument", $"Unknown comparison '{op}'. Use ==, !=, >, <, >=, <=.");
			}
		}

		/// <summary>
		/// Stop/target condition: {memType?, address, size?, signed?, op (default ==), value, mask?} compares a memory value;
		/// {"type":"lag"} is true when the last finished frame (row position-2) was a lag frame.
		/// </summary>
		private Func<bool> TasBuildCondition(TasSession? s, JsonElement element, CpuType cpu)
		{
			string? type = GetOptionalString(element, "type");
			if(string.Equals(type, "lag", StringComparison.OrdinalIgnoreCase)) {
				if(s == null) {
					throw new McpToolException("invalid_argument", "The lag condition needs a TAS session.");
				}
				return () => s.Movie.GetLag(TasFrame() - 2) == 2;
			}

			TasWatch w = TasParseWatches(JsonDocument.Parse("[" + element.GetRawText() + "]").RootElement, cpu)[0];
			string op = GetOptionalString(element, "op") ?? "==";
			long value = GetOptionalLong(element, "value") ?? throw new McpToolException("invalid_argument", "A condition needs a value.");
			long mask = GetOptionalLong(element, "mask") ?? -1;
			TasCompare(op, 0, 0);
			return () => TasCompare(op, TasReadWatch(w) & mask, value & mask);
		}

		// ---------------------------------------------------------------------------------------------
		// Branches
		// ---------------------------------------------------------------------------------------------

		private void AddTasBranchTools(Dictionary<string, McpToolDefinition> tools)
		{
			AddTool(tools, "tas_branch_save",
				"Save a branch: a state at the current position plus a copy of the whole movie input (with lag flags and markers). Branches are not evicted from the greenzone.",
				ObjectSchema(
					("name", StringSchema("Branch name (default: branch <id>)"), false),
					("note", StringSchema("Free note"), false)
				),
				ToolTasBranchSave);

			AddTool(tools, "tas_branch_load",
				"Load a branch (read-write mode): replaces the movie input with the branch's, restores its state and position. Counts as a rerecord.",
				ObjectSchema(("branch", StringSchema("Branch id or name"), true)),
				ToolTasBranchLoad);

			AddTool(tools, "tas_branch_list", "List the branches of the session.", EmptySchema(), ToolTasBranchList);

			AddTool(tools, "tas_branch_diff",
				"Compare the input of two branches (or a branch and the current movie): first differing frame, number of differing frames and their ranges.",
				ObjectSchema(
					("a", StringSchema("Branch id or name (default: the current movie)"), false),
					("b", StringSchema("Branch id or name"), true)
				),
				ToolTasBranchDiff);

			AddTool(tools, "tas_try",
				"Try several input candidates from one position and compare the outcome. Every candidate is {label?, sequence:[{frames, buttons, port?, ports?}]} or {label?, buttons, frames?}. " +
				"Each runs runFrames frames from the start state (rows after the candidate come from the movie unless continueMovie=false); the movie is not changed unless commit selects a candidate. " +
				"Reports the watched values, lag frames and whether target (a condition like {address, op, value}) was reached. score {watch, goal: max|min} or target pick the best candidate. Each candidate counts as a rerecord.",
				ObjectSchema(
					("frame", IntegerSchema("Start frame (default: current position)"), false),
					("candidates", new JsonObject() { ["type"] = "array", ["description"] = "Candidates", ["items"] = new JsonObject() { ["type"] = "object" } }, true),
					("runFrames", IntegerSchema("Frames to run per candidate (default: longest candidate + 20)"), false),
					("continueMovie", BooleanSchema("Rows after a candidate come from the movie (default true)"), false),
					("watch", new JsonObject() { ["type"] = "array", ["description"] = "Values read at the end: [{name?, memType?, address, size?, signed?, bigEndian?}]", ["items"] = new JsonObject() { ["type"] = "object" } }, false),
					("until", AnyObjectSchema("Stop a candidate early at the first frame this condition holds"), false),
					("target", AnyObjectSchema("Condition that makes a candidate a hit; the frame it first holds is reported"), false),
					("score", AnyObjectSchema("{watch: name, goal: max|min}"), false),
					("trace", BooleanSchema("Report the watched values after every frame"), false),
					("commit", StringSchema("none (default) | best | <candidate index>"), false),
					("timeoutMs", IntegerSchema("Timeout per candidate"), false)
				),
				args => ToolTasSearch(args, false));

			AddTool(tools, "tas_scan_delay",
				"Scan input delays: for every delay d in minDelay..maxDelay the idle input is held for d frames, then the action input for hold frames, then runFrames frames run. " +
				"Reports the watched values, lag frames and the first delay that reaches target. Same options as tas_try. Use it to find the earliest frame an input works (menu, text box, jump buffer).",
				ObjectSchema(
					("frame", IntegerSchema("Start frame (default: current position)"), false),
					("buttons", StringSchema("Action buttons (names, BK2 string)"), false),
					("mask", IntegerSchema("Action button mask"), false),
					("bk2", StringSchema("Action BK2 string"), false),
					("ports", AnyObjectSchema("Action input per port"), false),
					("port", IntegerSchema("Port (default 0)"), false),
					("idle", StringSchema("Buttons held during the delay frames (default none)"), false),
					("hold", IntegerSchema("Frames the action is held (default 1)"), false),
					("minDelay", IntegerSchema("First delay (default 0)"), false),
					("maxDelay", IntegerSchema("Last delay (default 30, max 600)"), false),
					("step", IntegerSchema("Delay step (default 1)"), false),
					("runFrames", IntegerSchema("Frames to run per delay (default maxDelay + hold + 30)"), false),
					("continueMovie", BooleanSchema("Rows after the action come from the movie (default false: empty input)"), false),
					("watch", new JsonObject() { ["type"] = "array", ["description"] = "Values read at the end", ["items"] = new JsonObject() { ["type"] = "object" } }, false),
					("until", AnyObjectSchema("Stop a run early at the first frame this condition holds"), false),
					("target", AnyObjectSchema("Condition that makes a delay a hit"), false),
					("score", AnyObjectSchema("{watch: name, goal: max|min}"), false),
					("trace", BooleanSchema("Report the watched values after every frame"), false),
					("commit", StringSchema("none (default) | best | <candidate index>"), false),
					("timeoutMs", IntegerSchema("Timeout per delay"), false)
				),
				args => ToolTasSearch(args, true));
		}

		private TasBranch TasFindBranch(TasSession s, JsonElement args, string property)
		{
			if(!TryGetProperty(args, property, out JsonElement value)) {
				throw new McpToolException("invalid_argument", $"Missing {property}.");
			}
			string text = value.ValueKind == JsonValueKind.Number ? value.GetInt32().ToString() : (value.GetString() ?? "");
			TasBranch? branch = s.Branches.FirstOrDefault(b => b.Id.ToString() == text) ?? s.Branches.FirstOrDefault(b => string.Equals(b.Name, text, StringComparison.OrdinalIgnoreCase));
			return branch ?? throw new McpToolException("unknown_branch", $"No branch '{text}'. See tas_branch_list.");
		}

		private JsonObject TasBranchNode(TasBranch b)
		{
			return new JsonObject() {
				["id"] = b.Id,
				["name"] = b.Name,
				["note"] = b.Note,
				["frame"] = b.Frame,
				["movieFrames"] = b.Input.Count,
				["rerecordCount"] = b.Input.RerecordCount,
				["createdUtc"] = b.CreatedUtc.ToString("o"),
				["stateExists"] = File.Exists(b.StatePath),
				["inputHash"] = b.Input.InputHash(b.Input.Count)
			};
		}

		private McpToolResult ToolTasBranchSave(JsonElement args)
		{
			TasSession s = TasRequire(false);
			int id = s.NextBranchId++;
			TasBranch branch = new TasBranch() {
				Id = id,
				Name = GetOptionalString(args, "name") ?? $"branch {id}",
				Note = GetOptionalString(args, "note") ?? "",
				Frame = TasFrame(),
				StatePath = Path.Combine(s.Dir, $"branch_{id}.mss"),
				Input = s.Movie.CloneInput()
			};
			EmuApi.SaveStateFile(branch.StatePath);
			if(!File.Exists(branch.StatePath)) {
				throw new McpToolException("state_save_failed", "The branch state was not created.");
			}
			s.Branches.Add(branch);
			return Json(TasBranchNode(branch));
		}

		private McpToolResult ToolTasBranchLoad(JsonElement args)
		{
			TasSession s = TasRequire(true);
			TasBranch branch = TasFindBranch(s, args, "branch");
			if(!File.Exists(branch.StatePath)) {
				throw new McpToolException("state_missing", $"The state file of branch {branch.Id} is gone.");
			}

			int difference = s.Movie.FirstDifference(branch.Input);
			s.Movie.ReplaceInputFrom(branch.Input);
			if(difference >= 0) {
				GzInvalidate(s, difference);
			}
			TasPushRows(s, 0);

			EmuApi.LoadStateFile(branch.StatePath);
			InputApi.TasSetPosition(branch.Frame);
			string copy = Path.Combine(s.Dir, $"f{branch.Frame:D8}.mss");
			File.Copy(branch.StatePath, copy, true);
			s.Green[branch.Frame] = copy;
			GzEvict(s);
			s.Movie.RerecordCount++;

			JsonObject node = TasBranchNode(branch);
			node["loaded"] = true;
			node["firstChangedFrame"] = difference >= 0 ? difference : null;
			node["frame"] = TasFrame();
			node["rerecordCount"] = s.Movie.RerecordCount;
			return Json(node);
		}

		private McpToolResult ToolTasBranchList(JsonElement args)
		{
			TasSession s = TasRequire(false);
			return Json(new JsonObject() {
				["frame"] = TasFrame(),
				["count"] = s.Branches.Count,
				["branches"] = new JsonArray(s.Branches.Select(b => (JsonNode?)TasBranchNode(b)).ToArray())
			});
		}

		private McpToolResult ToolTasBranchDiff(JsonElement args)
		{
			TasSession s = TasRequire(false);
			TasBranch b = TasFindBranch(s, args, "b");
			TasMovie a;
			string aName;
			if(TryGetProperty(args, "a", out _)) {
				TasBranch ab = TasFindBranch(s, args, "a");
				a = ab.Input;
				aName = ab.Name;
			} else {
				a = s.Movie;
				aName = "current movie";
			}

			int common = Math.Min(a.Count, b.Input.Count);
			int differing = 0;
			JsonArray ranges = new JsonArray();
			int rangeStart = -1;
			for(int f = 0; f <= common; f++) {
				bool diff = false;
				if(f < common) {
					for(int p = 0; p < TasMovie.P && !diff; p++) {
						diff = a.Get(f, p) != b.Input.Get(f, p);
					}
				}
				if(diff) {
					differing++;
					if(rangeStart < 0) rangeStart = f;
				} else if(rangeStart >= 0) {
					if(ranges.Count < 50) {
						ranges.Add((JsonNode)new JsonObject() { ["start"] = rangeStart, ["end"] = f - 1, ["frames"] = f - rangeStart });
					}
					rangeStart = -1;
				}
			}

			return Json(new JsonObject() {
				["a"] = aName,
				["b"] = b.Name,
				["firstDifference"] = a.FirstDifference(b.Input) is int d && d >= 0 ? d : null,
				["identical"] = a.FirstDifference(b.Input) < 0,
				["differingFrames"] = differing,
				["ranges"] = ranges,
				["lengthA"] = a.Count,
				["lengthB"] = b.Input.Count,
				["rerecordsA"] = a.RerecordCount,
				["rerecordsB"] = b.Input.RerecordCount
			});
		}

		// ---------------------------------------------------------------------------------------------
		// tas_try / tas_scan_delay
		// ---------------------------------------------------------------------------------------------

		private sealed class TasCandidate
		{
			public string Label = "";
			public List<ushort?[]> Rows = new List<ushort?[]>();
		}

		private sealed class TasCandidateResult
		{
			public int Index;
			public string Label = "";
			public int FramesRun;
			public string StopReason = "done";
			public int LagFrames;
			public JsonObject? Values;
			public JsonArray? Trace;
			public bool? Hit;
			public int? HitFrame;
			public long? Score;
		}

		private static TasCandidate TasParseCandidate(JsonElement item, int index, int defaultPort)
		{
			TasCandidate c = new TasCandidate() { Label = GetOptionalString(item, "label") ?? $"candidate {index}" };
			int port = GetOptionalInt(item, "port") ?? defaultPort;
			if(TryGetProperty(item, "sequence", out JsonElement seq)) {
				c.Rows = TasParseSegments(seq, port);
			} else {
				int frames = GetOptionalInt(item, "frames") ?? 1;
				ushort?[] row = TasParseRowSpec(item, port);
				for(int i = 0; i < frames; i++) {
					c.Rows.Add(row);
				}
			}
			return c;
		}

		private McpToolResult ToolTasSearch(JsonElement args, bool scanDelay)
		{
			TasSession s = TasRequire(false);
			CpuType cpu = GetPrimaryCpuType();
			int start = Math.Max(0, GetOptionalInt(args, "frame") ?? TasFrame());
			int defaultPort = GetOptionalInt(args, "port") ?? 0;

			List<TasCandidate> candidates = new List<TasCandidate>();
			bool continueMovie;
			int runFrames;
			if(scanDelay) {
				continueMovie = GetOptionalBool(args, "continueMovie") ?? false;
				ushort?[] action = TasParseInlineInput(args) ?? throw new McpToolException("invalid_argument", "tas_scan_delay needs the action input (buttons, mask, bk2 or ports).");
				ushort?[] idle = new ushort?[TasButtons.PortCount];
				for(int p = 0; p < TasButtons.PortCount; p++) {
					if(action[p].HasValue) {
						idle[p] = 0;
					}
				}
				if(GetOptionalString(args, "idle") is string idleText) {
					idle[defaultPort] = TasButtons.FromNames(idleText.Split(new[] { ',', ' ', '+' }, StringSplitOptions.RemoveEmptyEntries));
				}
				int hold = Math.Clamp(GetOptionalInt(args, "hold") ?? 1, 1, 600);
				int minDelay = Math.Clamp(GetOptionalInt(args, "minDelay") ?? 0, 0, 600);
				int maxDelay = Math.Clamp(GetOptionalInt(args, "maxDelay") ?? 30, minDelay, 600);
				int step = Math.Clamp(GetOptionalInt(args, "step") ?? 1, 1, 600);
				for(int d = minDelay; d <= maxDelay; d += step) {
					TasCandidate c = new TasCandidate() { Label = $"delay={d}" };
					for(int i = 0; i < d; i++) c.Rows.Add(idle);
					for(int i = 0; i < hold; i++) c.Rows.Add(action);
					candidates.Add(c);
				}
				runFrames = GetOptionalInt(args, "runFrames") ?? (maxDelay + hold + 30);
			} else {
				continueMovie = GetOptionalBool(args, "continueMovie") ?? true;
				if(!TryGetProperty(args, "candidates", out JsonElement list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0) {
					throw new McpToolException("invalid_argument", "candidates must be a non-empty array.");
				}
				int index = 0;
				foreach(JsonElement item in list.EnumerateArray()) {
					candidates.Add(TasParseCandidate(item, index++, defaultPort));
				}
				runFrames = GetOptionalInt(args, "runFrames") ?? (candidates.Max(c => c.Rows.Count) + 20);
			}
			if(candidates.Count > 1000) {
				throw new McpToolException("invalid_argument", "At most 1000 candidates per call.");
			}
			runFrames = Math.Clamp(runFrames, 1, 20000);

			List<TasWatch> watches = TryGetProperty(args, "watch", out JsonElement watchElement) ? TasParseWatches(watchElement, cpu) : new List<TasWatch>();
			Func<bool>? until = TryGetProperty(args, "until", out JsonElement untilElement) && untilElement.ValueKind == JsonValueKind.Object ? TasBuildCondition(s, untilElement, cpu) : null;
			Func<bool>? target = TryGetProperty(args, "target", out JsonElement targetElement) && targetElement.ValueKind == JsonValueKind.Object ? TasBuildCondition(s, targetElement, cpu) : null;
			bool trace = GetOptionalBool(args, "trace") ?? false;
			string? scoreWatch = null;
			bool maximize = true;
			if(TryGetProperty(args, "score", out JsonElement scoreElement) && scoreElement.ValueKind == JsonValueKind.Object) {
				scoreWatch = GetOptionalString(scoreElement, "watch");
				maximize = !string.Equals(GetOptionalString(scoreElement, "goal"), "min", StringComparison.OrdinalIgnoreCase);
				if(scoreWatch == null || !watches.Any(w => w.Name == scoreWatch)) {
					throw new McpToolException("invalid_argument", "score.watch must name one of the watched values.");
				}
			}
			string commit = (GetOptionalString(args, "commit") ?? "none").ToLowerInvariant();
			if(commit != "none") {
				s = TasRequire(true);
			}
			int timeoutMs = GetOptionalInt(args, "timeoutMs") ?? 60000;

			// Move to the start frame, then keep a private base state.
			int fromFrame = TasFrame();
			if(fromFrame != start) {
				TasSeekTo(s, start, timeoutMs, out _);
			}
			if(TasFrame() != start) {
				throw new McpToolException("seek_failed", $"Could not reach frame {start} (at {TasFrame()}).");
			}
			string baseState = Path.Combine(s.Dir, "try_base.mss");
			EmuApi.SaveStateFile(baseState);

			List<TasCandidateResult> results = new List<TasCandidateResult>();
			Stopwatch watch = Stopwatch.StartNew();
			try {
				for(int i = 0; i < candidates.Count; i++) {
					results.Add(TasRunCandidate(s, cpu, baseState, start, i, candidates[i], runFrames, continueMovie, watches, until, target, trace, scoreWatch, timeoutMs));
				}
			} finally {
				EmuApi.LoadStateFile(baseState);
				InputApi.TasSetPosition(start);
				TasPushRows(s, start);
				try { File.Delete(baseState); } catch { }
			}
			if(!s.ReadOnly) {
				s.Movie.RerecordCount += candidates.Count;
			}

			int best = -1;
			if(target != null) {
				TasCandidateResult? hit = results.Where(r => r.Hit == true).OrderBy(r => r.HitFrame ?? int.MaxValue).FirstOrDefault();
				best = hit?.Index ?? -1;
			} else if(scoreWatch != null) {
				IEnumerable<TasCandidateResult> scored = results.Where(r => r.Score.HasValue);
				TasCandidateResult? top = (maximize ? scored.OrderByDescending(r => r.Score) : scored.OrderBy(r => r.Score)).FirstOrDefault();
				best = top?.Index ?? -1;
			}

			JsonObject node = new JsonObject() {
				["startFrame"] = start,
				["runFrames"] = runFrames,
				["candidates"] = candidates.Count,
				["elapsedMs"] = Num(watch.ElapsedMilliseconds),
				["frame"] = TasFrame(),
				["best"] = best >= 0 ? best : null,
				["bestLabel"] = best >= 0 ? candidates[best].Label : null,
				["results"] = new JsonArray(results.Select(r => (JsonNode?)TasCandidateNode(r)).ToArray())
			};
			if(scanDelay && target != null) {
				node["firstHitDelay"] = best >= 0 ? TryParseDelay(candidates[best].Label) : null;
			}

			if(commit != "none") {
				int chosen = commit == "best" ? best : (int.TryParse(commit, out int idx) ? idx : -2);
				if(chosen == -2 || chosen >= candidates.Count) {
					throw new McpToolException("invalid_argument", "commit must be none, best or a candidate index.");
				}
				if(chosen >= 0) {
					TasMovie m = s.Movie;
					TasCandidate pick = candidates[chosen];
					int firstChange = int.MaxValue;
					for(int r = 0; r < pick.Rows.Count; r++) {
						if(TasApplyRow(m, start + r, pick.Rows[r])) firstChange = Math.Min(firstChange, start + r);
					}
					if(firstChange != int.MaxValue) {
						TasPushRows(s, firstChange);
						GzInvalidate(s, firstChange);
						m.InvalidateLagFrom(firstChange);
					}
					node["committed"] = chosen;
					node["committedRows"] = pick.Rows.Count;
				} else {
					node["committed"] = null;
				}
			}
			return Json(node);
		}

		private static int? TryParseDelay(string label)
		{
			int eq = label.IndexOf('=');
			return eq >= 0 && int.TryParse(label.Substring(eq + 1), out int d) ? d : null;
		}

		private static JsonObject TasCandidateNode(TasCandidateResult r)
		{
			JsonObject node = new JsonObject() {
				["index"] = r.Index,
				["label"] = r.Label,
				["framesRun"] = r.FramesRun,
				["stopReason"] = r.StopReason,
				["lagFrames"] = r.LagFrames
			};
			if(r.Values != null) node["values"] = r.Values;
			if(r.Hit.HasValue) {
				node["hit"] = r.Hit.Value;
				node["hitFrame"] = r.HitFrame;
			}
			if(r.Score.HasValue) node["score"] = Num(r.Score.Value);
			if(r.Trace != null) node["trace"] = r.Trace;
			return node;
		}

		private unsafe TasCandidateResult TasRunCandidate(TasSession s, CpuType cpu, string baseState, int start, int index, TasCandidate candidate,
			int runFrames, bool continueMovie, List<TasWatch> watches, Func<bool>? until, Func<bool>? target, bool trace, string? scoreWatch, int timeoutMs)
		{
			EmuApi.LoadStateFile(baseState);
			InputApi.TasSetPosition(start);

			// Overlay the candidate input on the native buffer (the movie itself is untouched).
			ushort[] flat = new ushort[runFrames * TasMovie.P];
			for(int r = 0; r < runFrames; r++) {
				ushort[] baseRow = continueMovie ? s.Movie.GetRow(start + r) : new ushort[TasMovie.P];
				ushort?[]? row = r < candidate.Rows.Count ? candidate.Rows[r] : null;
				for(int p = 0; p < TasMovie.P; p++) {
					flat[r * TasMovie.P + p] = row != null && row[p].HasValue ? row[p]!.Value : baseRow[p];
				}
			}
			fixed(ushort* ptr = flat) {
				InputApi.TasSetRows((uint)start, (uint)runFrames, ptr);
			}

			TasCandidateResult result = new TasCandidateResult() { Index = index, Label = candidate.Label };
			bool perFrame = until != null || target != null || trace;
			if(trace) result.Trace = new JsonArray();
			if(target != null) result.Hit = false;

			Stopwatch watch = Stopwatch.StartNew();
			int frames = 0;
			if(perFrame) {
				for(int f = 0; f < runFrames; f++) {
					int budget = timeoutMs - (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);
					StepOutcome part = RunFrames(cpu, 1, Math.Max(1, budget));
					if(part.StopReason != "done") {
						result.StopReason = part.StopReason;
						break;
					}
					frames++;
					if(trace) {
						result.Trace!.Add((JsonNode)new JsonObject() { ["frame"] = start + frames, ["values"] = TasReadWatches(watches) });
					}
					if(target != null && result.Hit != true && target()) {
						result.Hit = true;
						result.HitFrame = start + frames;
					}
					if(until != null && until()) {
						result.StopReason = "condition";
						break;
					}
				}
			} else {
				StepOutcome part = RunFrames(cpu, runFrames, timeoutMs);
				result.StopReason = part.StopReason;
				frames = TasFrame() - start;
			}
			result.FramesRun = frames;

			int end = start + frames;
			int lagFirst = Math.Max(0, start - 1);
			int lagLast = end - 2;
			if(lagLast >= lagFirst) {
				byte[] lag = new byte[lagLast - lagFirst + 1];
				fixed(byte* p = lag) {
					InputApi.TasGetLagLog((uint)lagFirst, (uint)lag.Length, p);
				}
				result.LagFrames = lag.Count(v => v == 2);
			}
			if(watches.Count > 0) {
				result.Values = TasReadWatches(watches);
				if(scoreWatch != null) {
					result.Score = TasReadWatch(watches.First(w => w.Name == scoreWatch));
				}
			}
			return result;
		}
	}
}
