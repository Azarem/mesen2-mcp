using Mesen.Interop;
using System;
using System.Collections.Generic;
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
	/// <summary>Movie file import and export: BizHawk .bk2 (primary), Mesen .msm and the legacy mesen-mcp-input/1 recordings.</summary>
	internal sealed partial class McpToolService
	{
		private void AddTasFormatTools(Dictionary<string, McpToolDefinition> tools)
		{
			AddTool(tools, "tas_export_bk2",
				"Write the movie as a BizHawk .bk2 (zip with Header.txt, Input Log.txt, Comments.txt, Subtitles.txt, SyncSettings.json plus a Mesen.json entry with the sync settings, markers, checkpoints and lag flags). " +
				"The input log uses the standard BK2 SNES layout; TASVideos accepts BizHawk/lsnes for SNES, so a Mesen2 movie is best-effort for other emulators and must be re-synced there.",
				ObjectSchema(
					("path", StringSchema("Output file (results folder or absolute)"), true),
					("includeLag", BooleanSchema("Store the lag flags (default true)"), false),
					("includeStartState", BooleanSchema("For state-start movies, embed the start state (default true)"), false)
				),
				ToolTasExportBk2);

			AddTool(tools, "tas_import_bk2",
				"Import a BizHawk .bk2 (or a Mesen .bk2) as a new TAS session: checks the ROM SHA-1, applies the stored sync settings, restarts the console and hooks the input in (read-only by default). " +
				"Reset/Power console events inside the movie and foreign start states are not replayed (reported as warnings). frameOffset shifts the input (positive inserts empty frames at the start, negative drops frames) to fine tune the sync with another emulator.",
				ObjectSchema(
					("path", StringSchema("BK2 file"), true),
					("requireRomMatch", BooleanSchema("Reject a movie made for another ROM (default true)"), false),
					("frameOffset", IntegerSchema("Shift the input by this many frames"), false),
					("sync", AnyObjectSchema("Sync settings overrides applied over the movie's own (same keys as tas_new sync). A foreign BK2 has none, so this is how to try ramPowerOnState=allOnes|random."), false),
					("readOnly", BooleanSchema("Start in read-only mode (default true)"), false),
					("greenzoneInterval", IntegerSchema("Frames between greenzone states (default 60)"), false),
					("maxGreenzoneStates", IntegerSchema("Greenzone size limit (default 300)"), false)
				),
				args => ToolTasImport(args, "bk2"));

			AddTool(tools, "tas_import_input",
				"Import a recording made by record_input (mesen-mcp-input/1) as a new TAS session. A recording that started from a state needs that state file.",
				ObjectSchema(
					("path", StringSchema("Recording file"), true),
					("requireRomMatch", BooleanSchema("Reject a recording made on another ROM (default true)"), false),
					("readOnly", BooleanSchema("Start in read-only mode (default true)"), false),
					("greenzoneInterval", IntegerSchema("Frames between greenzone states (default 60)"), false),
					("maxGreenzoneStates", IntegerSchema("Greenzone size limit (default 300)"), false)
				),
				args => ToolTasImport(args, "input"));

			AddTool(tools, "tas_import_msm",
				"Import a native Mesen movie (.msm) as a new TAS session (input, ROM identity, power-on RAM state and an embedded start state when present).",
				ObjectSchema(
					("path", StringSchema("Movie file"), true),
					("requireRomMatch", BooleanSchema("Reject a movie made for another ROM (default true)"), false),
					("readOnly", BooleanSchema("Start in read-only mode (default true)"), false),
					("greenzoneInterval", IntegerSchema("Frames between greenzone states (default 60)"), false),
					("maxGreenzoneStates", IntegerSchema("Greenzone size limit (default 300)"), false)
				),
				args => ToolTasImport(args, "msm"));

			AddTool(tools, "tas_export_msm",
				"Write the movie as a native Mesen movie (.msm): restarts the console at the movie start, records with the core's movie recorder while the movie plays, and stops at the end. Leaves the session at the end of the movie (the recorded movie contains a start state).",
				ObjectSchema(("path", StringSchema("Output file (results folder or absolute)"), true)),
				ToolTasExportMsm);

			AddTool(tools, "tas_play_msm",
				"Play a native Mesen movie (.msm) with the core's own movie player for the given number of frames (no TAS session may be active: it would also feed the controllers).",
				ObjectSchema(
					("path", StringSchema("Movie file"), true),
					("frames", IntegerSchema("Frames to run (default 60)"), false),
					("stop", BooleanSchema("Stop the movie afterwards (default true)"), false),
					("timeoutMs", IntegerSchema("Timeout"), false)
				),
				ToolTasPlayMsm);
		}

		private McpToolResult ToolTasExportBk2(JsonElement args)
		{
			TasSession s = TasRequire(false);
			string path = ResolveOutputPath(GetRequiredString(args, "path"));
			bool includeLag = GetOptionalBool(args, "includeLag") ?? true;
			bool includeState = (GetOptionalBool(args, "includeStartState") ?? true) && s.Movie.StartType == "state";
			string? stateFile = null;
			if(includeState) {
				stateFile = s.Green.TryGetValue(0, out string? anchor) ? anchor : s.Movie.StartStatePath;
			}

			McpBk2.Write(s.Movie, path, includeLag, stateFile);

			List<string> notes = new List<string>(s.Movie.Warnings);
			notes.Add("Core is written as Mesen2-MCP: BizHawk does not know this core and will not load the movie as is; for TASVideos the input must be re-synced and re-submitted from BizHawk or lsnes.");
			if(s.Movie.Checkpoints.Count == 0) {
				notes.Add("No checkpoints are stored; run tas_verify with record=true to embed state hashes.");
			}
			return Json(new JsonObject() {
				["path"] = path,
				["sizeBytes"] = Num(new FileInfo(path).Length),
				["sha1"] = McpRomIdentity.Sha1OfFile(path),
				["frames"] = s.Movie.Count,
				["rerecordCount"] = s.Movie.RerecordCount,
				["romSha1"] = s.Movie.RomSha1,
				["startType"] = s.Movie.StartType,
				["startStateEmbedded"] = stateFile != null,
				["notes"] = new JsonArray(notes.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray())
			});
		}

		private McpToolResult ToolTasImport(JsonElement args, string kind)
		{
			if(!EmuApi.IsRunning()) {
				throw new McpToolException("rom_not_loaded", "Load the ROM before importing a movie.");
			}
			string path = Path.GetFullPath(GetRequiredString(args, "path"));
			if(!File.Exists(path)) {
				throw new McpToolException("file_not_found", $"File not found: {path}");
			}
			McpBk2.Imported imported = kind switch {
				"bk2" => McpBk2.Read(path),
				"msm" => McpBk2.ReadMsm(path),
				_ => McpBk2.ReadLegacyInput(path)
			};
			TasMovie movie = imported.Movie;

			bool requireRomMatch = GetOptionalBool(args, "requireRomMatch") ?? true;
			McpRomIdentity? rom = GetCurrentRomIdentity();
			if(requireRomMatch && rom != null && movie.RomSha1.Length > 0 && !string.Equals(rom.FileSha1, movie.RomSha1, StringComparison.OrdinalIgnoreCase)) {
				throw new McpToolException("rom_mismatch", $"The movie was made for ROM SHA-1 {movie.RomSha1} but the loaded ROM is {rom.FileSha1}. Nothing was imported.",
					new JsonObject() { ["movieRomSha1"] = movie.RomSha1, ["loadedRomSha1"] = rom.FileSha1 });
			}

			if(TryGetProperty(args, "sync", out JsonElement syncElement)) {
				movie.Sync.Merge(syncElement);
			}

			int offset = GetOptionalInt(args, "frameOffset") ?? 0;
			if(offset > 0) {
				movie.InsertRows(0, offset);
				movie.Warnings.Add($"The input was shifted by {offset} frames (empty frames inserted at the start).");
			} else if(offset < 0) {
				movie.DeleteRows(0, -offset);
				movie.Warnings.Add($"The input was shifted by {offset} frames (first frames dropped).");
			}

			string? statePath = null;
			if(imported.StartState != null) {
				statePath = Path.Combine(TasRootDir(), $"import_{TasNewSessionId()}.mss");
				File.WriteAllBytes(statePath, imported.StartState);
				movie.StartType = "state";
			} else if(movie.StartType == "state") {
				statePath = movie.StartStatePath;
				if(statePath == null || !File.Exists(statePath)) {
					throw new McpToolException("state_missing", "The movie starts from a state that is not available.", new JsonObject() { ["startState"] = movie.StartStatePath });
				}
			}

			TasStartMovie(movie, movie.StartType, statePath, false);
			TasSession s = TasCreateSession(movie, GetOptionalBool(args, "readOnly") ?? true,
				GetOptionalInt(args, "greenzoneInterval") ?? TasDefaultGreenzoneInterval,
				GetOptionalInt(args, "maxGreenzoneStates") ?? TasDefaultMaxStates);
			GzSave(s, 0);

			JsonObject node = TasStatusNode(s);
			node["imported"] = new JsonObject() { ["path"] = path, ["format"] = kind, ["frames"] = movie.Count };
			if(movie.Checkpoints.Count > 0) {
				node["checkpointsStored"] = movie.Checkpoints.Count;
				node["hint"] = "Run tas_verify with compare=true to check the replay against the stored checkpoints.";
			}
			return Json(node);
		}

		private McpToolResult ToolTasExportMsm(JsonElement args)
		{
			TasSession s = TasRequire(false);
			string path = ResolveOutputPath(GetRequiredString(args, "path"));
			string? folder = Path.GetDirectoryName(path);
			if(!string.IsNullOrEmpty(folder)) {
				Directory.CreateDirectory(folder);
			}
			if(s.Movie.Count == 0) {
				throw new McpToolException("invalid_argument", "The movie is empty.");
			}
			if(File.Exists(path)) {
				File.Delete(path);
			}

			CpuType cpu = GetPrimaryCpuType();
			TasRestart(s);
			RecordApi.MovieRecord(new RecordMovieOptions(path, s.Movie.Author, s.Movie.Comments, RecordMovieFrom.CurrentState));
			StepOutcome outcome;
			try {
				outcome = TasRunFrames(s, s.Movie.Count, Math.Max(60000, DefaultTimeoutMs(s.Movie.Count, false)));
			} finally {
				RecordApi.MovieStop();
			}
			if(!File.Exists(path)) {
				throw new McpToolException("export_failed", "The core did not write the movie file.");
			}
			return Json(new JsonObject() {
				["path"] = path,
				["sizeBytes"] = Num(new FileInfo(path).Length),
				["sha1"] = McpRomIdentity.Sha1OfFile(path),
				["frames"] = s.Movie.Count,
				["stopReason"] = outcome.StopReason,
				["frame"] = TasFrame(),
				["note"] = "The movie starts from a save state taken at the movie start (Mesen's recorder does this when the start is not a plain power-on with a fixed RAM state)."
			}, outcome.StopReason != "done");
		}

		private McpToolResult ToolTasPlayMsm(JsonElement args)
		{
			if(_tas != null && TasState().Enabled) {
				throw new McpToolException("tas_active", "A TAS session is active and would also feed the controllers. End it first with tas_set_mode mode=off.");
			}
			if(!EmuApi.IsRunning()) {
				throw new McpToolException("rom_not_loaded", "No ROM is loaded.");
			}
			string path = Path.GetFullPath(GetRequiredString(args, "path"));
			if(!File.Exists(path)) {
				throw new McpToolException("file_not_found", $"File not found: {path}");
			}
			int frames = Math.Clamp(GetOptionalInt(args, "frames") ?? 60, 0, MaxFramesPerCall);
			bool stop = GetOptionalBool(args, "stop") ?? true;
			int timeoutMs = GetOptionalInt(args, "timeoutMs") ?? Math.Max(30000, DefaultTimeoutMs(frames, false));
			CpuType cpu = GetPrimaryCpuType();

			EnsurePaused(2000);
			RecordApi.MoviePlay(path);
			StepOutcome outcome = frames > 0 ? RunFrames(cpu, frames, timeoutMs) : new StepOutcome();
			bool stillPlaying = RecordApi.MoviePlaying();
			if(stop) {
				RecordApi.MovieStop();
			}
			JsonObject node = BuildStepResponse(cpu, outcome);
			node["moviePlayingAtEnd"] = stillPlaying;
			node["stopped"] = stop;
			return Json(node, outcome.StopReason == "timeout");
		}
	}
}
