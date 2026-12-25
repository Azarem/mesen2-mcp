using Mesen.Config;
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
	/// <summary>
	/// TAS tooling: a movie (per-frame input log) that is fed to the controllers through the native TasInputProvider,
	/// frame-exact navigation backed by a greenzone of save states, input editing and branches.
	///
	/// Frame model. The position F is the number of frames stepped from the movie start; rows 0..F-1 have been applied to
	/// the controllers. Advancing F to F+1 applies row F at the vblank poll of that frame and the game reads it right
	/// after, so the state at position F+1 already shows the effect of row F (the same convention as BizHawk's frame
	/// counter). The lag flag of row r is final one frame later (see tas_lag_log).
	/// </summary>
	internal sealed partial class McpToolService
	{
		private const int TasDefaultGreenzoneInterval = 60;
		private const int TasDefaultMaxStates = 300;
		private const int TasMaxRowsPerCall = 5000;

		private sealed class TasBranch
		{
			public int Id;
			public string Name = "";
			public int Frame;
			public string StatePath = "";
			public TasMovie Input = null!;
			public DateTime CreatedUtc = DateTime.UtcNow;
			public string Note = "";
		}

		private sealed class TasSession
		{
			public string Id = "";
			public TasMovie Movie = null!;
			public bool ReadOnly;
			public string Dir = "";
			public int Interval = TasDefaultGreenzoneInterval;
			public int MaxStates = TasDefaultMaxStates;
			/// <summary>Greenzone: frame to savestate file. Frame f depends on the input rows 0..f-1 only.</summary>
			public SortedDictionary<int, string> Green = new SortedDictionary<int, string>();
			public List<TasBranch> Branches = new List<TasBranch>();
			public int NextBranchId = 1;
			public ushort[]? Clipboard;
		}

		private TasSession? _tas;

		// ---------------------------------------------------------------------------------------------
		// Registration
		// ---------------------------------------------------------------------------------------------

		private void AddTasTools(Dictionary<string, McpToolDefinition> tools)
		{
			JsonObject inputSpec = new JsonObject() { ["type"] = "object", ["description"] = "Input of one or more frames: {frames?, buttons|mask|bk2|input, port?, ports?:{\"0\":..,\"1\":..}}" };
			JsonObject bk2Hint = StringSchema("Buttons as a list of names, a 12 character BK2 string (UDLRsSYBXAlr, '.' = off) or an integer mask");

			AddTool(tools, "tas_new",
				"Start a TAS session: applies the deterministic sync settings, puts the console at the movie start (power cycle / reset / a state), hooks the movie input into the controllers, and takes the frame 0 anchor state of the greenzone. " +
				"Settings default to RamPowerOnState=allZeros and no random power-on state (override in sync). While a session is active the movie drives the controller ports (input overrides are cleared). " +
				"Position F = frames stepped from the start; the state at F shows the effect of rows 0..F-1. Note: Mesen loads the ROM's battery file on power-on; remove it for a clean start.",
				ObjectSchema(
					("start", StringSchema("power (default) | reset | state"), false),
					("statePath", StringSchema("State file the movie starts from (start=state)"), false),
					("name", StringSchema("Movie name"), false),
					("author", StringSchema("Author"), false),
					("comments", StringSchema("Comments"), false),
					("sync", AnyObjectSchema("Sync settings overrides: ramPowerOnState (allZeros|allOnes|random), enableRandomPowerOnState, region, spcClockSpeedAdjustment, ppuExtraScanlinesBeforeNmi, ppuExtraScanlinesAfterNmi, gsuClockSpeed, allowInvalidInput, enableStrictBoardMappings, port1 and port2 (snesController|none; default snesController, required for input and lag detection)"), false),
					("portsUsed", IntegerSchema("Number of controller ports recorded in exports (1-4, default 2)"), false),
					("greenzoneInterval", IntegerSchema("Frames between greenzone states (default 60)"), false),
					("maxGreenzoneStates", IntegerSchema("Greenzone size limit (default 300); the state with the smallest gap is evicted first"), false),
					("readOnly", BooleanSchema("Start in read-only mode (default false)"), false)
				),
				ToolTasNew);

			AddTool(tools, "tas_status",
				"Report the TAS session: position, movie length, mode, rerecord count, lag summary, greenzone, branches, sync settings and warnings.",
				EmptySchema(), args => Json(TasStatusNode(TasRequire(false))));

			AddTool(tools, "tas_set_mode",
				"Switch the session mode (read-only: playback, input is protected; read-write: recording/editing; off: end the session and release the controllers) and adjust session metadata or greenzone limits.",
				ObjectSchema(
					("mode", StringSchema("read-only | read-write | off"), false),
					("greenzoneInterval", IntegerSchema("Frames between greenzone states (5-3600)"), false),
					("maxGreenzoneStates", IntegerSchema("Greenzone size limit (8-2000)"), false),
					("name", StringSchema("Movie name"), false),
					("author", StringSchema("Author"), false),
					("comments", StringSchema("Comments"), false),
					("portsUsed", IntegerSchema("Number of controller ports recorded in exports (1-4)"), false)
				),
				ToolTasSetMode);

			AddTool(tools, "tas_get_input",
				"Read movie rows. Each row lists the buttons per port as BK2 strings (UDLRsSYBXAlr, '.' = off) with the lag flag (read | lag | unknown) and the marker text.",
				ObjectSchema(
					("start", IntegerSchema("First frame (default: current position)"), false),
					("count", IntegerSchema("Rows (default 50, max 5000)"), false),
					("format", StringSchema("bk2 (default) | names | mask"), false)
				),
				ToolTasGetInput);

			AddTool(tools, "tas_edit",
				"Edit the movie (read-write mode). op: set (rows or sequence), press | release | toggle (buttons over frame..frame+count-1), clear, insert (empty rows), delete, truncate, copy, paste (insert | overwrite), marker, subtitle. " +
				"An edit at frame e invalidates the greenzone after e and the lag flags from e. With restore=true (default) an edit before the current position moves the emulator back to the edit point (counts as a rerecord).",
				ObjectSchema(
					("op", StringSchema("set | press | release | toggle | clear | insert | delete | truncate | copy | paste | marker | subtitle"), true),
					("frame", IntegerSchema("First frame"), false),
					("count", IntegerSchema("Number of frames (default 1)"), false),
					("port", IntegerSchema("Port (default 0)"), false),
					("buttons", (JsonObject)bk2Hint.DeepClone(), false),
					("mask", IntegerSchema("Button mask"), false),
					("bk2", StringSchema("BK2 button string"), false),
					("rows", new JsonObject() { ["type"] = "array", ["description"] = "set: [{frame, port?, ports?, buttons|mask|bk2}]", ["items"] = inputSpec.DeepClone() }, false),
					("sequence", new JsonObject() { ["type"] = "array", ["description"] = "set: run-length segments written from frame: [{frames, buttons, port?, ports?}]", ["items"] = inputSpec.DeepClone() }, false),
					("mode", StringSchema("paste: insert | overwrite (default overwrite)"), false),
					("text", StringSchema("marker / subtitle text (empty removes a marker)"), false),
					("duration", IntegerSchema("subtitle duration in frames (default 120)"), false),
					("restore", BooleanSchema("Move back to the edit point when it is before the current position (default true)"), false),
					("timeoutMs", IntegerSchema("Timeout for the restore"), false)
				),
				ToolTasEdit);

			AddTool(tools, "tas_seek",
				"Go to an exact frame: loads the nearest greenzone state at or before it (or just runs forward when that is closer) and runs to the frame. Backward seeks in read-write mode count as rerecords.",
				ObjectSchema(
					("frame", IntegerSchema("Target frame"), true),
					("turbo", BooleanSchema("Run without the frame limiter"), false),
					("timeoutMs", IntegerSchema("Timeout"), false)
				),
				ToolTasSeek);

			AddTool(tools, "tas_play",
				"Play the movie forward from the current position. frames or to select the length; by default it stops at the end of the movie (stopAtEnd). until stops at the first frame a memory condition holds ({memType?, address, size?, op, value, mask?}) or when the finished frame lagged ({\"type\":\"lag\"}).",
				ObjectSchema(
					("frames", IntegerSchema("Frames to play"), false),
					("to", IntegerSchema("Play until this frame"), false),
					("stopAtEnd", BooleanSchema("Stop at the end of the movie (default true)"), false),
					("until", AnyObjectSchema("Stop condition (memory compare or lag)"), false),
					("turbo", BooleanSchema("Run without the frame limiter"), false),
					("timeoutMs", IntegerSchema("Timeout"), false)
				),
				ToolTasPlay);

			AddTool(tools, "tas_step",
				"Frame advance. Read-write mode: input (or buttons/mask/bk2/port/ports) is written to the row about to be applied; without input the existing row is kept. Negative frames step backwards. " +
				"skipLag repeats the input until the game read it (the frame was not a lag frame). Response includes lastFrameLag (provisional) for the row just applied.",
				ObjectSchema(
					("frames", IntegerSchema("Frames (default 1, negative = back)"), false),
					("input", (JsonObject)inputSpec.DeepClone(), false),
					("buttons", (JsonObject)bk2Hint.DeepClone(), false),
					("mask", IntegerSchema("Button mask"), false),
					("bk2", StringSchema("BK2 button string"), false),
					("port", IntegerSchema("Port for buttons/mask/bk2 (default 0)"), false),
					("ports", AnyObjectSchema("Per-port input {\"0\": buttons, \"1\": buttons}"), false),
					("skipLag", BooleanSchema("Repeat the input until a frame reads it (max 600 frames)"), false),
					("turbo", BooleanSchema("Run without the frame limiter"), false),
					("timeoutMs", IntegerSchema("Timeout"), false)
				),
				ToolTasStep);

			AddTool(tools, "tas_lag_log",
				"Lag flags of movie rows: log string ('.' read, 'L' lag, '?' unknown), lag frame ranges and counts. Row r is final at position r+2; the latest row is reported as provisional (inputReadSoFar).",
				ObjectSchema(
					("start", IntegerSchema("First frame (default 0)"), false),
					("count", IntegerSchema("Rows (default 600, max 5000)"), false)
				),
				ToolTasLagLog);

			AddTool(tools, "tas_greenzone",
				"Greenzone (save states along the movie): status, capture a state at the current position, clear, or set the interval and limit.",
				ObjectSchema(
					("action", StringSchema("status (default) | capture | clear | prune"), false),
					("pin", BooleanSchema("capture: keep the state when the limit forces evictions"), false)
				),
				ToolTasGreenzone);

			AddTasBranchTools(tools);
			AddTasSearchTools(tools);
			AddTasFormatTools(tools);
		}

		/// <summary>The TAS block of get_capabilities: frame model, sync settings (current and deterministic defaults), limits and the active session.</summary>
		private JsonObject BuildTasCapabilities()
		{
			bool romLoaded = EmuApi.IsRunning();
			JsonObject node = new JsonObject() {
				["available"] = true,
				["supportedConsole"] = "snes",
				["formats"] = new JsonArray((JsonNode?)"bk2", (JsonNode?)"msm", (JsonNode?)"mesen-mcp-input/1"),
				["frameModel"] = "Position F = frames stepped from the movie start; the state at F shows the effect of rows 0..F-1 (row F is applied at the vblank poll of the next frame). Lag flag of row r is final at position r+2.",
				["limits"] = new JsonObject() {
					["maxRowsPerCall"] = TasMaxRowsPerCall,
					["defaultGreenzoneInterval"] = TasDefaultGreenzoneInterval,
					["defaultMaxGreenzoneStates"] = TasDefaultMaxStates,
					["maxRamSearchCandidates"] = RamSearchMaxCandidates,
					["ports"] = TasButtons.PortCount
				},
				["unsupported"] = new JsonArray(
					(JsonNode?)"multitap controllers (the TAS provider drives plain SNES pads only)",
					(JsonNode?)"Reset/Power events inside a movie (reported as import warnings, not replayed)",
					(JsonNode?)"stop-at-poll limits: frame stepping is already exact"),
				["ramSearches"] = _ramSearches.Count,
				["watches"] = _tasWatches.Count
			};
			if(romLoaded) {
				node["currentSync"] = TasSyncSettings.Capture().ToJson();
				node["deterministicDefaults"] = TasSyncSettings.DeterministicDefaults().ToJson();
				node["pollCounter"] = (long)InputApi.GetPollCounter();
				node["lagCounter"] = (long)InputApi.GetLagCounter();
			}
			TasSession? s = _tas;
			node["session"] = s == null ? null : new JsonObject() {
				["sessionId"] = s.Id,
				["mode"] = s.ReadOnly ? "read-only" : "read-write",
				["movieFrames"] = s.Movie.Count,
				["greenzoneStates"] = s.Green.Count,
				["branches"] = s.Branches.Count
			};
			return node;
		}

		// ---------------------------------------------------------------------------------------------
		// Session helpers
		// ---------------------------------------------------------------------------------------------

		private TasSession TasRequire(bool needWritable)
		{
			TasSession? s = _tas;
			if(s == null) {
				throw new McpToolException("no_tas_session", "No TAS session is active. Start one with tas_new or tas_import_bk2.");
			}
			if(!EmuApi.IsRunning()) {
				throw new McpToolException("rom_not_loaded", "No ROM is loaded.");
			}
			McpRomIdentity? rom = GetCurrentRomIdentity();
			if(rom != null && s.Movie.RomSha1.Length > 0 && !string.Equals(rom.FileSha1, s.Movie.RomSha1, StringComparison.OrdinalIgnoreCase)) {
				throw new McpToolException("rom_changed", $"The loaded ROM ({rom.FileSha1}) is not the ROM of the TAS session ({s.Movie.RomSha1}). Start a new session with tas_new.");
			}
			TasProviderState st = default;
			InputApi.TasGetState(ref st);
			if(!st.Enabled) {
				throw new McpToolException("tas_inactive", "The TAS input provider is not active (the session was ended). Start a new session with tas_new.");
			}
			if(needWritable && s.ReadOnly) {
				throw new McpToolException("read_only", "The TAS session is in read-only mode. Switch with tas_set_mode mode=read-write.");
			}
			EnsurePaused(2000);
			return s;
		}

		private static TasProviderState TasState()
		{
			TasProviderState st = default;
			InputApi.TasGetState(ref st);
			return st;
		}

		private static int TasFrame() => TasState().Frame;

		private static string TasNewSessionId() => Guid.NewGuid().ToString("N").Substring(0, 8);

		private string TasRootDir()
		{
			string dir = Path.Combine(ResultsDir, "tas");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private unsafe void TasPushRows(TasSession s, int from)
		{
			int count = s.Movie.Count;
			from = Math.Max(0, Math.Min(from, count));
			InputApi.TasTruncate((uint)count);
			if(from < count) {
				ushort[] data = s.Movie.Slice(from, count - from);
				fixed(ushort* p = data) {
					InputApi.TasSetRows((uint)from, (uint)(count - from), p);
				}
			}
		}

		private void TasReleaseControllers()
		{
			for(int port = 0; port < TasButtons.PortCount; port++) {
				ClearInputPort(port);
			}
		}

		private void TasDispose(bool deleteFiles)
		{
			TasSession? s = _tas;
			_tas = null;
			try { InputApi.TasSetEnabled(false); } catch { }
			try { InputApi.TasTruncate(0); } catch { }
			if(s != null && deleteFiles) {
				try { if(Directory.Exists(s.Dir)) Directory.Delete(s.Dir, true); } catch { }
			}
		}

		private TasSession TasCreateSession(TasMovie movie, bool readOnly, int interval, int maxStates)
		{
			TasDispose(true);
			TasReleaseControllers();
			TasSession s = new TasSession() {
				Id = TasNewSessionId(),
				Movie = movie,
				ReadOnly = readOnly,
				Interval = Math.Clamp(interval, 5, 3600),
				MaxStates = Math.Clamp(maxStates, 8, 2000)
			};
			s.Dir = Path.Combine(TasRootDir(), "greenzone", s.Id);
			Directory.CreateDirectory(s.Dir);
			_tas = s;
			InputApi.TasSetEnabled(true);
			TasPushRows(s, 0);
			InputApi.TasSetPosition(0);
			return s;
		}

		// ---------------------------------------------------------------------------------------------
		// Greenzone
		// ---------------------------------------------------------------------------------------------

		private void GzSave(TasSession s, int frame)
		{
			string path = Path.Combine(s.Dir, $"f{frame:D8}.mss");
			EmuApi.SaveStateFile(path);
			if(!File.Exists(path)) {
				throw new McpToolException("state_save_failed", $"The greenzone state for frame {frame} was not created.");
			}
			s.Green[frame] = path;
			GzEvict(s);
		}

		private void GzEvict(TasSession s)
		{
			while(s.Green.Count > s.MaxStates) {
				List<int> keys = s.Green.Keys.ToList();
				int bestIndex = -1;
				int bestGap = int.MaxValue;
				for(int i = 1; i < keys.Count - 1; i++) {
					int gap = keys[i + 1] - keys[i - 1];
					if(gap < bestGap) {
						bestGap = gap;
						bestIndex = i;
					}
				}
				if(bestIndex < 0) {
					break;
				}
				int frame = keys[bestIndex];
				try { File.Delete(s.Green[frame]); } catch { }
				s.Green.Remove(frame);
			}
		}

		/// <summary>The state at frame f depends on rows 0..f-1, so an edit at row e invalidates every state after e.</summary>
		private void GzInvalidate(TasSession s, int editFrame)
		{
			foreach(int frame in s.Green.Keys.Where(f => f > editFrame && f > 0).ToList()) {
				try { File.Delete(s.Green[frame]); } catch { }
				s.Green.Remove(frame);
			}
		}

		private void GzClear(TasSession s)
		{
			foreach(int frame in s.Green.Keys.Where(f => f > 0).ToList()) {
				try { File.Delete(s.Green[frame]); } catch { }
				s.Green.Remove(frame);
			}
		}

		private int? GzNearest(TasSession s, int frame)
		{
			int? best = null;
			foreach(int key in s.Green.Keys) {
				if(key > frame) {
					break;
				}
				best = key;
			}
			return best;
		}

		private void GzLoad(TasSession s, int frame)
		{
			if(!s.Green.TryGetValue(frame, out string? path) || !File.Exists(path)) {
				throw new McpToolException("greenzone_missing", $"No greenzone state at frame {frame}.");
			}
			EmuApi.LoadStateFile(path);
			InputApi.TasSetPosition(frame);
		}

		// ---------------------------------------------------------------------------------------------
		// Stepping
		// ---------------------------------------------------------------------------------------------

		private unsafe void TasSyncLag(TasSession s, int prevPos, int newPos)
		{
			int first = Math.Max(0, prevPos - 1);
			int last = newPos - 2;
			if(last < first) {
				return;
			}
			int count = Math.Min(last - first + 1, 1 << 19);
			byte[] buffer = new byte[count];
			fixed(byte* p = buffer) {
				InputApi.TasGetLagLog((uint)first, (uint)count, p);
			}
			for(int i = 0; i < count; i++) {
				if(buffer[i] != 0) {
					s.Movie.SetLag(first + i, buffer[i]);
				}
			}
		}

		/// <summary>
		/// Advances frames. The movie is extended with empty rows in read-write mode, lag flags are synchronized and greenzone
		/// states are captured at the interval. afterFrame (checked after every frame) ends the run when it returns true.
		/// </summary>
		private StepOutcome TasRunFrames(TasSession s, int frames, int timeoutMs, Func<bool>? afterFrame = null)
		{
			CpuType cpu = GetPrimaryCpuType();
			StepOutcome total = new StepOutcome();
			Stopwatch watch = Stopwatch.StartNew();
			int start = TasFrame();
			int remaining = frames;

			while(remaining > 0) {
				int pos = TasFrame();
				int chunk = afterFrame != null ? 1 : Math.Min(remaining, s.Interval - (pos % s.Interval));
				if(!s.ReadOnly && s.Movie.Count < pos + chunk) {
					int oldCount = s.Movie.Count;
					s.Movie.EnsureLength(pos + chunk);
					TasPushRows(s, oldCount);
				}

				int budget = timeoutMs - (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);
				StepOutcome part = RunFrames(cpu, chunk, Math.Max(1, budget));
				int now = TasFrame();
				TasSyncLag(s, pos, now);

				total.StopReason = part.StopReason;
				total.HasBreak = part.HasBreak;
				total.Break = part.Break;
				if(part.StopReason != "done") {
					break;
				}
				if(now % s.Interval == 0 && !s.Green.ContainsKey(now)) {
					GzSave(s, now);
				}
				remaining -= chunk;
				if(afterFrame != null && afterFrame()) {
					total.StopReason = "condition";
					break;
				}
			}

			total.ElapsedMs = watch.ElapsedMilliseconds;
			total.FramesAdvanced = TasFrame() - start;
			return total;
		}

		/// <summary>Moves to <paramref name="target"/>: loads the nearest greenzone state when that is closer (or required), then runs forward.</summary>
		private StepOutcome TasSeekTo(TasSession s, int target, int timeoutMs, out int loadedFrom)
		{
			loadedFrom = -1;
			int cur = TasFrame();
			int? nearest = GzNearest(s, target);
			bool needLoad = cur > target || (nearest.HasValue && nearest.Value > cur);
			if(needLoad) {
				if(!nearest.HasValue) {
					throw new McpToolException("greenzone_missing", "No greenzone state at or before the target frame.");
				}
				if(!s.ReadOnly && cur > nearest.Value) {
					s.Movie.RerecordCount++;
				}
				GzLoad(s, nearest.Value);
				loadedFrom = nearest.Value;
			}
			int remaining = target - TasFrame();
			if(remaining > 0) {
				return TasRunFrames(s, remaining, timeoutMs);
			}
			return new StepOutcome() { FramesAdvanced = 0 };
		}

		private static int TasTimeout(JsonElement args, long frames, bool turbo)
		{
			return GetOptionalInt(args, "timeoutMs") ?? Math.Max(15000, DefaultTimeoutMs(frames, turbo));
		}

		// ---------------------------------------------------------------------------------------------
		// Status
		// ---------------------------------------------------------------------------------------------

		private JsonObject TasStatusNode(TasSession s)
		{
			TasProviderState st = TasState();
			CpuType cpu = GetPrimaryCpuType();
			int frame = st.Frame;
			TasMovie m = s.Movie;

			JsonArray green = new JsonArray();
			foreach(int f in s.Green.Keys.Take(400)) {
				green.Add((JsonNode)JsonValue.Create(f)!);
			}

			int knownThrough = -1;
			for(int i = 0; i < m.Count && i <= frame - 2; i++) {
				if(m.GetLag(i) == 0) {
					break;
				}
				knownThrough = i;
			}

			return new JsonObject() {
				["sessionId"] = s.Id,
				["mode"] = s.ReadOnly ? "read-only" : "read-write",
				["frame"] = frame,
				["movieFrames"] = m.Count,
				["atEnd"] = frame >= m.Count,
				["endReached"] = st.EndReached,
				["rerecordCount"] = m.RerecordCount,
				["lastRowInputReadSoFar"] = st.InputReadSoFar,
				["lag"] = new JsonObject() {
					["finalThrough"] = frame - 2,
					["knownThrough"] = knownThrough,
					["lagFrames"] = m.LagFrameCount(0, frame - 1),
					["nativeLagCounter"] = (long)InputApi.GetLagCounter()
				},
				["greenzone"] = new JsonObject() {
					["interval"] = s.Interval,
					["maxStates"] = s.MaxStates,
					["count"] = s.Green.Count,
					["frames"] = green,
					["dir"] = s.Dir
				},
				["branches"] = s.Branches.Count,
				["movie"] = m.MetadataJson(),
				["pollCounter"] = (long)st.PollCounter,
				["emulatorFrame"] = Num(GetFrameCount(cpu)),
				["cpu"] = BuildCpuSummary(cpu),
				["inputHash"] = m.InputHash(Math.Min(m.Count, 1 << 20))
			};
		}

		// ---------------------------------------------------------------------------------------------
		// tas_new / tas_set_mode
		// ---------------------------------------------------------------------------------------------

		private McpToolResult ToolTasNew(JsonElement args)
		{
			if(!EmuApi.IsRunning()) {
				throw new McpToolException("rom_not_loaded", "Load a ROM before starting a TAS session.");
			}
			string start = (GetOptionalString(args, "start") ?? "power").ToLowerInvariant();
			if(start != "power" && start != "reset" && start != "state") {
				throw new McpToolException("invalid_argument", "start must be power, reset or state.");
			}
			string? statePath = GetOptionalString(args, "statePath");
			if(start == "state" && string.IsNullOrWhiteSpace(statePath)) {
				throw new McpToolException("invalid_argument", "start=state needs statePath.");
			}

			TasSyncSettings sync = TasSyncSettings.DeterministicDefaults();
			if(TryGetProperty(args, "sync", out JsonElement syncElement)) {
				sync.Merge(syncElement);
			}
			TasMovie movie = new TasMovie() {
				Name = GetOptionalString(args, "name") ?? "",
				Author = GetOptionalString(args, "author") ?? "",
				Comments = GetOptionalString(args, "comments") ?? "",
				PortsUsed = Math.Clamp(GetOptionalInt(args, "portsUsed") ?? 2, 1, 4),
				Sync = sync
			};

			TasStartMovie(movie, start, statePath, GetOptionalBool(args, "requireRomMatch") ?? true);
			TasSession s = TasCreateSession(movie, GetOptionalBool(args, "readOnly") ?? false,
				GetOptionalInt(args, "greenzoneInterval") ?? TasDefaultGreenzoneInterval,
				GetOptionalInt(args, "maxGreenzoneStates") ?? TasDefaultMaxStates);
			GzSave(s, 0);
			return Json(TasStatusNode(s));
		}

		/// <summary>
		/// Applies the sync settings and puts the console at the movie start (power cycle, reset, or a loaded state), stamping the
		/// ROM identity and the start description into <paramref name="movie"/>.
		/// </summary>
		private void TasStartMovie(TasMovie movie, string start, string? statePath, bool requireRomMatch)
		{
			EnsurePaused(2000);
			TasReleaseControllers();

			McpRomIdentity? rom = GetCurrentRomIdentity();
			movie.RomSha1 = rom?.FileSha1 ?? "";
			movie.RomName = rom != null ? Path.GetFileName(rom.Path) : Path.GetFileName(EmuApi.GetRomInfo().RomPath ?? "");
			movie.RomPath = rom?.Path ?? EmuApi.GetRomInfo().RomPath ?? "";
			movie.StartType = start;
			if(rom == null) {
				movie.Warnings.Add("The ROM is not a plain file, so its SHA-1 could not be recorded; the movie cannot be tied to a ROM.");
			}

			movie.Sync.Apply();
			switch(start) {
				case "power":
					ResetConsole(true);
					movie.Warnings.Add("A power cycle loads the ROM's battery file (saves folder) if one exists; delete it for a clean start.");
					break;
				case "reset":
					ResetConsole(false);
					movie.Warnings.Add("start=reset keeps the current RAM, so the movie only reproduces from this exact RAM; prefer power or a state start.");
					break;
				default: {
					string path = Path.GetFullPath(statePath!);
					if(!File.Exists(path)) {
						throw new McpToolException("state_not_found", $"State file not found: {path}");
					}
					CheckStateAgainstLoadedRom(path, requireRomMatch, lenientWhenNoSidecar: true);
					EmuApi.LoadStateFile(path);
					movie.StartStatePath = path;
					movie.StartStateSha1 = McpRomIdentity.Sha1OfFile(path);
					break;
				}
			}
		}

		private McpToolResult ToolTasSetMode(JsonElement args)
		{
			TasSession s = TasRequire(false);
			string? mode = GetOptionalString(args, "mode")?.ToLowerInvariant();

			if(GetOptionalString(args, "name") is string name) s.Movie.Name = name;
			if(GetOptionalString(args, "author") is string author) s.Movie.Author = author;
			if(GetOptionalString(args, "comments") is string comments) s.Movie.Comments = comments;
			if(GetOptionalInt(args, "portsUsed") is int ports) s.Movie.PortsUsed = Math.Clamp(ports, 1, 4);
			if(GetOptionalInt(args, "greenzoneInterval") is int interval) s.Interval = Math.Clamp(interval, 5, 3600);
			if(GetOptionalInt(args, "maxGreenzoneStates") is int max) {
				s.MaxStates = Math.Clamp(max, 8, 2000);
				GzEvict(s);
			}

			switch(mode) {
				case null:
					break;
				case "read-only":
				case "readonly":
					s.ReadOnly = true;
					break;
				case "read-write":
				case "readwrite":
					s.ReadOnly = false;
					break;
				case "off": {
					JsonObject summary = new JsonObject() { ["ended"] = true, ["sessionId"] = s.Id, ["frames"] = s.Movie.Count, ["rerecordCount"] = s.Movie.RerecordCount };
					TasDispose(true);
					return Json(summary);
				}
				default:
					throw new McpToolException("invalid_argument", "mode must be read-only, read-write or off.");
			}
			return Json(TasStatusNode(s));
		}

		// ---------------------------------------------------------------------------------------------
		// Input rows
		// ---------------------------------------------------------------------------------------------

		/// <summary>Parses the input of one frame: ports?:{n: buttons} or buttons|mask|bk2|input with an optional port. Unspecified ports stay null.</summary>
		private static ushort?[] TasParseRowSpec(JsonElement spec, int defaultPort)
		{
			ushort?[] row = new ushort?[TasButtons.PortCount];
			if(TryGetProperty(spec, "ports", out JsonElement ports) && ports.ValueKind == JsonValueKind.Object) {
				foreach(JsonProperty p in ports.EnumerateObject()) {
					if(!int.TryParse(p.Name, out int port) || port < 0 || port >= TasButtons.PortCount) {
						throw new McpToolException("invalid_argument", $"Invalid port '{p.Name}'.");
					}
					row[port] = TasButtons.ParseMask(p.Value);
				}
				return row;
			}

			int target = GetOptionalInt(spec, "port") ?? defaultPort;
			if(target < 0 || target >= TasButtons.PortCount) {
				throw new McpToolException("invalid_argument", $"Invalid port {target}.");
			}
			foreach(string key in new[] { "buttons", "mask", "bk2", "input" }) {
				if(TryGetProperty(spec, key, out JsonElement value)) {
					row[target] = TasButtons.ParseMask(value);
					return row;
				}
			}
			row[target] = 0;
			return row;
		}

		/// <summary>Run-length segments [{frames, buttons, port?, ports?}] expanded to one row spec per frame.</summary>
		private static List<ushort?[]> TasParseSegments(JsonElement sequence, int defaultPort)
		{
			if(sequence.ValueKind != JsonValueKind.Array) {
				throw new McpToolException("invalid_argument", "sequence must be an array.");
			}
			List<ushort?[]> rows = new List<ushort?[]>();
			foreach(JsonElement segment in sequence.EnumerateArray()) {
				int frames = GetOptionalInt(segment, "frames") ?? 1;
				if(frames < 0 || frames > 100000) {
					throw new McpToolException("invalid_argument", "segment frames must be between 0 and 100000.");
				}
				ushort?[] row = TasParseRowSpec(segment, defaultPort);
				for(int i = 0; i < frames; i++) {
					rows.Add(row);
				}
			}
			return rows;
		}

		/// <summary>The row spec an argument object carries itself (tas_step / tas_edit): input object, buttons, mask, bk2 or ports.</summary>
		private static ushort?[]? TasParseInlineInput(JsonElement args)
		{
			if(TryGetProperty(args, "input", out JsonElement input) && input.ValueKind == JsonValueKind.Object) {
				return TasParseRowSpec(input, GetOptionalInt(args, "port") ?? 0);
			}
			if(TryGetProperty(args, "ports", out _) || TryGetProperty(args, "buttons", out _) || TryGetProperty(args, "mask", out _) || TryGetProperty(args, "bk2", out _)) {
				return TasParseRowSpec(args, GetOptionalInt(args, "port") ?? 0);
			}
			return null;
		}

		/// <summary>Writes a row spec into the movie; returns true when something changed.</summary>
		private static bool TasApplyRow(TasMovie movie, int frame, ushort?[] row)
		{
			bool changed = false;
			for(int port = 0; port < TasButtons.PortCount; port++) {
				if(row[port].HasValue) {
					changed |= movie.Set(frame, port, row[port]!.Value);
				}
			}
			if(frame >= movie.Count) {
				movie.EnsureLength(frame + 1);
			}
			return changed;
		}

		private McpToolResult ToolTasGetInput(JsonElement args)
		{
			TasSession s = TasRequire(false);
			int frame = TasFrame();
			int start = Math.Max(0, GetOptionalInt(args, "start") ?? frame);
			int count = Math.Clamp(GetOptionalInt(args, "count") ?? 50, 1, TasMaxRowsPerCall);
			string format = (GetOptionalString(args, "format") ?? "bk2").ToLowerInvariant();
			TasMovie m = s.Movie;
			int end = Math.Min(start + count, Math.Max(m.Count, start));

			JsonArray rows = new JsonArray();
			for(int f = start; f < end && f < m.Count; f++) {
				JsonObject row = new JsonObject() { ["frame"] = f };
				switch(format) {
					case "mask": {
						JsonArray masks = new JsonArray();
						for(int p = 0; p < Math.Max(1, m.PortsUsed); p++) masks.Add((JsonNode)JsonValue.Create((int)m.Get(f, p))!);
						row["masks"] = masks;
						break;
					}
					case "names": {
						JsonObject ports = new JsonObject();
						for(int p = 0; p < Math.Max(1, m.PortsUsed); p++) {
							ports[p.ToString()] = new JsonArray(TasButtons.ToNames(m.Get(f, p)).Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
						}
						row["ports"] = ports;
						break;
					}
					default:
						row["input"] = m.FormatRow(f);
						break;
				}
				row["lag"] = TasLagName(f < frame - 1 ? m.GetLag(f) : (byte)0);
				if(m.Markers.TryGetValue(f, out string? marker)) {
					row["marker"] = marker;
				}
				rows.Add(row);
			}

			return Json(new JsonObject() {
				["start"] = start,
				["count"] = rows.Count,
				["movieFrames"] = m.Count,
				["frame"] = frame,
				["format"] = format,
				["buttonOrder"] = format == "bk2" ? TasButtons.Bk2Chars : null,
				["rows"] = rows
			});
		}

		private static string TasLagName(byte value) => value switch { 1 => "read", 2 => "lag", _ => "unknown" };

		// ---------------------------------------------------------------------------------------------
		// tas_edit
		// ---------------------------------------------------------------------------------------------

		private McpToolResult ToolTasEdit(JsonElement args)
		{
			TasSession s = TasRequire(true);
			TasMovie m = s.Movie;
			string op = GetRequiredString(args, "op").ToLowerInvariant();
			int pos = TasFrame();
			int frame = Math.Max(0, GetOptionalInt(args, "frame") ?? pos);
			int count = Math.Clamp(GetOptionalInt(args, "count") ?? 1, 0, 10000000);
			int port = GetOptionalInt(args, "port") ?? 0;
			if(port < 0 || port >= TasButtons.PortCount) {
				throw new McpToolException("invalid_argument", $"Invalid port {port}.");
			}

			int minChanged = int.MaxValue;
			bool inputEdit = true;
			JsonObject details = new JsonObject();

			void Touch(int f) { if(f < minChanged) minChanged = f; }

			switch(op) {
				case "set": {
					int written = 0;
					if(TryGetProperty(args, "rows", out JsonElement rowsElement) && rowsElement.ValueKind == JsonValueKind.Array) {
						foreach(JsonElement item in rowsElement.EnumerateArray()) {
							int f = GetOptionalInt(item, "frame") ?? throw new McpToolException("invalid_argument", "Every row needs a frame.");
							if(TasApplyRow(m, f, TasParseRowSpec(item, port))) Touch(f);
							written++;
						}
					} else if(TryGetProperty(args, "sequence", out JsonElement seq)) {
						List<ushort?[]> rows = TasParseSegments(seq, port);
						for(int i = 0; i < rows.Count; i++) {
							if(TasApplyRow(m, frame + i, rows[i])) Touch(frame + i);
						}
						written = rows.Count;
					} else {
						ushort?[] row = TasParseInlineInput(args) ?? throw new McpToolException("invalid_argument", "op=set needs rows, sequence or buttons/mask/bk2/ports.");
						for(int i = 0; i < Math.Max(1, count); i++) {
							if(TasApplyRow(m, frame + i, row)) Touch(frame + i);
							written++;
						}
					}
					details["rowsWritten"] = written;
					break;
				}

				case "press":
				case "release":
				case "toggle": {
					if(!TryGetProperty(args, "buttons", out JsonElement buttons) && !TryGetProperty(args, "mask", out buttons) && !TryGetProperty(args, "bk2", out buttons)) {
						throw new McpToolException("invalid_argument", $"op={op} needs buttons.");
					}
					ushort mask = TasButtons.ParseMask(buttons);
					for(int i = 0; i < Math.Max(1, count); i++) {
						ushort old = m.Get(frame + i, port);
						ushort updated = op == "press" ? (ushort)(old | mask) : op == "release" ? (ushort)(old & ~mask) : (ushort)(old ^ mask);
						if(frame + i >= m.Count) m.EnsureLength(frame + i + 1);
						if(m.Set(frame + i, port, updated)) Touch(frame + i);
					}
					break;
				}

				case "clear": {
					bool allPorts = !TryGetProperty(args, "port", out _);
					for(int i = 0; i < Math.Max(1, count) && frame + i < m.Count; i++) {
						for(int p = 0; p < TasButtons.PortCount; p++) {
							if((allPorts || p == port) && m.Set(frame + i, p, 0)) Touch(frame + i);
						}
					}
					break;
				}

				case "insert":
					m.InsertRows(frame, Math.Max(1, count));
					Touch(frame);
					details["inserted"] = Math.Max(1, count);
					break;

				case "delete": {
					int before = m.Count;
					m.DeleteRows(frame, Math.Max(1, count));
					if(m.Count != before) Touch(frame);
					details["deleted"] = before - m.Count;
					ShiftAnnotations(m, frame, -(before - m.Count));
					break;
				}

				case "truncate":
					if(frame < m.Count) {
						m.Truncate(frame);
						Touch(frame);
					}
					break;

				case "copy": {
					int rows = Math.Max(1, count);
					s.Clipboard = m.Slice(frame, rows);
					inputEdit = false;
					details["copiedRows"] = rows;
					break;
				}

				case "paste": {
					if(s.Clipboard == null || s.Clipboard.Length == 0) {
						throw new McpToolException("clipboard_empty", "Nothing to paste: use op=copy first.");
					}
					string mode = (GetOptionalString(args, "mode") ?? "overwrite").ToLowerInvariant();
					int rows = s.Clipboard.Length / TasMovie.P;
					if(mode == "insert") {
						m.InsertRows(frame, rows);
					} else if(mode != "overwrite") {
						throw new McpToolException("invalid_argument", "paste mode must be insert or overwrite.");
					}
					m.WriteSlice(frame, s.Clipboard);
					Touch(frame);
					details["pastedRows"] = rows;
					break;
				}

				case "marker": {
					string text = GetOptionalString(args, "text") ?? "";
					if(text.Length == 0) {
						m.Markers.Remove(frame);
					} else {
						m.Markers[frame] = text;
					}
					inputEdit = false;
					break;
				}

				case "subtitle": {
					string text = GetOptionalString(args, "text") ?? "";
					m.Subtitles.RemoveAll(sub => sub.Frame == frame);
					if(text.Length > 0) {
						m.Subtitles.Add(new TasSubtitle() { Frame = frame, Text = text, Duration = Math.Max(1, GetOptionalInt(args, "duration") ?? 120) });
					}
					inputEdit = false;
					break;
				}

				default:
					throw new McpToolException("invalid_argument", "op must be set, press, release, toggle, clear, insert, delete, truncate, copy, paste, marker or subtitle.");
			}

			bool restore = GetOptionalBool(args, "restore") ?? true;
			bool restored = false;
			bool stale = false;
			if(inputEdit && minChanged != int.MaxValue) {
				TasPushRows(s, minChanged);
				GzInvalidate(s, minChanged);
				m.InvalidateLagFrom(minChanged);
				m.Checkpoints.Keys.Where(k => k > minChanged).ToList().ForEach(k => m.Checkpoints.Remove(k));
				if(pos > minChanged) {
					if(restore) {
						TasSeekTo(s, minChanged, TasTimeout(args, minChanged, false), out int loadedFrom);
						restored = true;
						details["restoredFrom"] = loadedFrom;
					} else {
						stale = true;
					}
				}
			}

			details["op"] = op;
			details["firstChangedFrame"] = minChanged == int.MaxValue ? null : minChanged;
			details["movieFrames"] = m.Count;
			details["frame"] = TasFrame();
			details["restored"] = restored;
			details["rerecordCount"] = m.RerecordCount;
			if(stale) {
				details["stale"] = true;
				details["warning"] = "The emulator state was not restored: it no longer matches the edited input. Use tas_seek to a frame <= the first changed frame.";
			}
			return Json(details);
		}

		private static void ShiftAnnotations(TasMovie m, int frame, int delta)
		{
			if(delta == 0) {
				return;
			}
			SortedDictionary<int, string> shifted = new SortedDictionary<int, string>();
			foreach(KeyValuePair<int, string> marker in m.Markers) {
				if(marker.Key < frame) {
					shifted[marker.Key] = marker.Value;
				} else if(marker.Key + delta >= frame) {
					shifted[marker.Key + delta] = marker.Value;
				}
			}
			m.Markers = shifted;
		}

		// ---------------------------------------------------------------------------------------------
		// Navigation
		// ---------------------------------------------------------------------------------------------

		private McpToolResult ToolTasSeek(JsonElement args)
		{
			TasSession s = TasRequire(false);
			int target = GetRequiredInt(args, "frame");
			if(target < 0) {
				throw new McpToolException("invalid_argument", "frame must be >= 0.");
			}
			bool turbo = ResolveTurbo(args);
			int from = TasFrame();
			StepOutcome outcome;
			int loadedFrom;
			using(BeginTurbo(turbo)) {
				outcome = TasSeekTo(s, target, TasTimeout(args, Math.Abs(target - from), turbo), out loadedFrom);
			}
			JsonObject node = TasProgressNode(s, outcome, from);
			node["target"] = target;
			node["loadedStateFrame"] = loadedFrom >= 0 ? loadedFrom : null;
			return Json(node, outcome.StopReason == "timeout");
		}

		private JsonObject TasProgressNode(TasSession s, StepOutcome outcome, int fromFrame)
		{
			TasProviderState st = TasState();
			CpuType cpu = GetPrimaryCpuType();
			JsonObject node = BuildStepResponse(cpu, outcome);
			node["fromFrame"] = fromFrame;
			node["frame"] = st.Frame;
			node["movieFrames"] = s.Movie.Count;
			node["atEnd"] = st.Frame >= s.Movie.Count;
			node["endReached"] = st.EndReached;
			node["lastFrameLag"] = st.Frame > 0 && !st.InputReadSoFar;
			node["rerecordCount"] = s.Movie.RerecordCount;
			node["mode"] = s.ReadOnly ? "read-only" : "read-write";
			return node;
		}

		private McpToolResult ToolTasPlay(JsonElement args)
		{
			TasSession s = TasRequire(false);
			int pos = TasFrame();
			bool stopAtEnd = GetOptionalBool(args, "stopAtEnd") ?? true;
			int? frames = GetOptionalInt(args, "frames");
			int? to = GetOptionalInt(args, "to");
			if(frames == null && to == null) {
				if(!stopAtEnd) {
					throw new McpToolException("invalid_argument", "Give frames or to (or leave stopAtEnd on to play to the end of the movie).");
				}
				to = s.Movie.Count;
			}
			int target = to ?? pos + frames!.Value;
			if(stopAtEnd) {
				target = Math.Min(target, Math.Max(pos, s.Movie.Count));
			}
			if(target < pos) {
				throw new McpToolException("invalid_argument", "The target frame is before the current position; use tas_seek.");
			}

			CpuType cpu = GetPrimaryCpuType();
			Func<bool>? condition = null;
			if(TryGetProperty(args, "until", out JsonElement untilElement) && untilElement.ValueKind == JsonValueKind.Object) {
				condition = TasBuildCondition(s, untilElement, cpu);
			}

			bool turbo = ResolveTurbo(args);
			int count = target - pos;
			StepOutcome outcome;
			using(BeginTurbo(turbo)) {
				outcome = count > 0 ? TasRunFrames(s, count, TasTimeout(args, count, turbo), condition) : new StepOutcome();
			}
			JsonObject node = TasProgressNode(s, outcome, pos);
			node["target"] = target;
			node["reachedTarget"] = TasFrame() >= target;
			return Json(node, outcome.StopReason == "timeout");
		}

		private McpToolResult ToolTasStep(JsonElement args)
		{
			TasSession s = TasRequire(false);
			int frames = GetOptionalInt(args, "frames") ?? 1;
			bool turbo = ResolveTurbo(args);
			int pos = TasFrame();

			if(frames < 0) {
				int back = Math.Max(0, pos + frames);
				StepOutcome seekOutcome;
				using(BeginTurbo(turbo)) {
					seekOutcome = TasSeekTo(s, back, TasTimeout(args, -frames, turbo), out int loadedFrom);
				}
				JsonObject seekNode = TasProgressNode(s, seekOutcome, pos);
				seekNode["direction"] = "back";
				return Json(seekNode);
			}
			if(frames > MaxFramesPerCall) {
				throw new McpToolException("invalid_argument", $"frames must be <= {MaxFramesPerCall}.");
			}

			ushort?[]? input = TasParseInlineInput(args);
			if(input != null) {
				s = TasRequire(true);
			}
			bool skipLag = GetOptionalBool(args, "skipLag") ?? false;
			if(skipLag && input == null) {
				throw new McpToolException("invalid_argument", "skipLag needs an input to repeat.");
			}
			int lagSkipped = 0;

			StepOutcome outcome = new StepOutcome();
			long startFrame = TasFrame();
			Stopwatch watch = Stopwatch.StartNew();
			using(BeginTurbo(turbo)) {
				for(int i = 0; i < frames; i++) {
					bool first = true;
					do {
						int at = TasFrame();
						if(input != null) {
							int oldCount = s.Movie.Count;
							bool changed = TasApplyRow(s.Movie, at, input);
							if(changed) {
								TasPushRows(s, at);
								GzInvalidate(s, at);
								s.Movie.InvalidateLagFrom(at);
							} else if(s.Movie.Count > oldCount) {
								TasPushRows(s, oldCount);
							}
						}
						StepOutcome part = TasRunFrames(s, 1, TasTimeout(args, 1, turbo));
						outcome.StopReason = part.StopReason;
						outcome.HasBreak = part.HasBreak;
						outcome.Break = part.Break;
						if(part.StopReason != "done") {
							break;
						}
						if(!first) {
							lagSkipped++;
						}
						first = false;
					} while(skipLag && !TasState().InputReadSoFar && lagSkipped < 600);
					if(outcome.StopReason != "done") {
						break;
					}
				}
			}
			outcome.ElapsedMs = watch.ElapsedMilliseconds;
			outcome.FramesAdvanced = TasFrame() - startFrame;

			JsonObject node = TasProgressNode(s, outcome, pos);
			if(skipLag) {
				node["lagFramesSkipped"] = lagSkipped;
			}
			return Json(node, outcome.StopReason == "timeout");
		}

		private McpToolResult ToolTasLagLog(JsonElement args)
		{
			TasSession s = TasRequire(false);
			TasProviderState st = TasState();
			TasMovie m = s.Movie;
			int start = Math.Max(0, GetOptionalInt(args, "start") ?? 0);
			int count = Math.Clamp(GetOptionalInt(args, "count") ?? 600, 1, TasMaxRowsPerCall);
			int finalThrough = st.Frame - 2;
			int end = Math.Min(start + count, Math.Max(m.Count, 0));

			System.Text.StringBuilder log = new System.Text.StringBuilder();
			JsonArray ranges = new JsonArray();
			int lagCount = 0, unknown = 0;
			int rangeStart = -1;
			for(int f = start; f < end; f++) {
				byte lag = f <= finalThrough ? m.GetLag(f) : (byte)0;
				log.Append(lag == 1 ? '.' : lag == 2 ? 'L' : '?');
				if(lag == 2) {
					lagCount++;
					if(rangeStart < 0) rangeStart = f;
				} else if(rangeStart >= 0) {
					ranges.Add((JsonNode)new JsonObject() { ["start"] = rangeStart, ["end"] = f - 1, ["frames"] = f - rangeStart });
					rangeStart = -1;
				}
				if(lag == 0) unknown++;
			}
			if(rangeStart >= 0) {
				ranges.Add((JsonNode)new JsonObject() { ["start"] = rangeStart, ["end"] = end - 1, ["frames"] = end - rangeStart });
			}

			JsonObject node = new JsonObject() {
				["start"] = start,
				["count"] = Math.Max(0, end - start),
				["log"] = log.ToString(),
				["legend"] = ". input read, L lag frame, ? unknown (not run yet, or edited)",
				["lagFrames"] = lagCount,
				["unknownFrames"] = unknown,
				["lagRanges"] = ranges,
				["finalThrough"] = finalThrough,
				["nativeLagCounter"] = (long)InputApi.GetLagCounter()
			};
			if(st.Frame >= 1) {
				node["provisional"] = new JsonObject() {
					["frame"] = st.Frame - 1,
					["inputReadSoFar"] = st.InputReadSoFar,
					["note"] = "The window of this row is still open; it is a lag frame when the game does not read the input before the next vblank."
				};
			}
			return Json(node);
		}

		private McpToolResult ToolTasGreenzone(JsonElement args)
		{
			TasSession s = TasRequire(false);
			string action = (GetOptionalString(args, "action") ?? "status").ToLowerInvariant();
			switch(action) {
				case "status":
					break;
				case "capture": {
					int frame = TasFrame();
					GzSave(s, frame);
					break;
				}
				case "clear":
					GzClear(s);
					break;
				case "prune":
					GzEvict(s);
					break;
				default:
					throw new McpToolException("invalid_argument", "action must be status, capture, clear or prune.");
			}
			long bytes = 0;
			foreach(string path in s.Green.Values) {
				try { bytes += new FileInfo(path).Length; } catch { }
			}
			return Json(new JsonObject() {
				["action"] = action,
				["frame"] = TasFrame(),
				["count"] = s.Green.Count,
				["interval"] = s.Interval,
				["maxStates"] = s.MaxStates,
				["frames"] = new JsonArray(s.Green.Keys.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
				["diskBytes"] = Num(bytes),
				["dir"] = s.Dir
			});
		}
	}
}
