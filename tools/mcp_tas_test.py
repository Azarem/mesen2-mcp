#!/usr/bin/env python3
"""Regression test for the 0.7.0 TAS tooling (tas_*, ram_search_*, watch_*) against a real MesenMcpHost.

    python tools/mcp_tas_test.py [--rom PATH] [--host DLL]

Covers: sync settings, frame model, stepping/seeking through the greenzone, input editing, lag log, branches,
tas_try / tas_scan_delay, RAM search and watches, tas_verify (determinism), BK2 / msm / legacy import and export,
and the Lua API (getLagCount, getPollCount, isLagFrame, getTasFrame, getTasInput, tas_kit, recipes).
"""
import argparse
import json
import os
import sys
import tempfile
import zipfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp_iog_e2e_test import Client, DEFAULT_HOST, DEFAULT_ROM  # noqa: E402


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--rom", default=DEFAULT_ROM)
    ap.add_argument("--host", default=DEFAULT_HOST)
    args = ap.parse_args()

    results = []

    def check(name, ok, detail=""):
        results.append((name, bool(ok)))
        print(f"[{'PASS' if ok else 'FAIL'}] {name}" + (f" - {detail}" if detail else ""))

    def call_json(c, tool, **kw):
        err, text, _ = c.call(tool, **kw)
        try:
            return err, json.loads(text)
        except json.JSONDecodeError:
            return err, {"raw": text}

    def error_code(res):
        return res.get("error", {}).get("code") if isinstance(res, dict) else None

    tmp = tempfile.mkdtemp(prefix="mcp_tas_")
    results_dir = os.path.join(tmp, "results")
    lib_dir = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "lua", "lib"))
    c = Client(os.path.abspath(args.host), [f"--mcp-results-dir={results_dir}"])
    try:
        c.request("initialize", {"protocolVersion": "2024-11-05", "capabilities": {},
                                 "clientInfo": {"name": "tas", "version": "1"}})
        c.proc.stdin.write(b'{"jsonrpc":"2.0","method":"notifications/initialized"}\n')
        c.proc.stdin.flush()

        # ---- no ROM ------------------------------------------------------------------------------------
        err, res = call_json(c, "tas_status")
        check("tas_status without a ROM is an error", err, str(res)[:200])

        err, res = call_json(c, "load_rom", path=args.rom, paused=True)
        check("load_rom", not err, str(res)[:200])

        err, cap = call_json(c, "get_capabilities")
        tools = {t["name"] for t in cap.get("tools", [])}
        wanted = {"tas_new", "tas_status", "tas_set_mode", "tas_get_input", "tas_edit", "tas_seek", "tas_play", "tas_step", "tas_lag_log",
                  "tas_branch_save", "tas_branch_load", "tas_branch_list", "tas_branch_diff", "tas_try", "tas_scan_delay",
                  "ram_search_start", "ram_search_filter", "ram_search_list", "watch_set", "watch_sample", "tas_greenzone",
                  "tas_verify", "tas_import_bk2", "tas_export_bk2", "tas_import_input", "tas_import_msm", "tas_export_msm", "tas_play_msm"}
        check("capabilities list the TAS tools", wanted <= tools, str(sorted(wanted - tools)))
        tas_cap = cap.get("tas", {})
        check("capabilities report TAS sync defaults", tas_cap.get("deterministicDefaults", {}).get("ramPowerOnState") == "allZeros"
              and tas_cap.get("deterministicDefaults", {}).get("enableRandomPowerOnState") is False, str(tas_cap)[:300])
        for fn in ("getLagCount", "getPollCount", "isLagFrame", "getTasFrame", "getTasInput"):
            check(f"capabilities list emu.{fn}", fn in cap.get("lua", {}).get("functions", []))

        # ---- session start ---------------------------------------------------------------------------
        err, st = call_json(c, "tas_new", start="power", name="test", author="mcp", greenzoneInterval=30)
        check("tas_new power", not err and st.get("frame") == 0 and st.get("mode") == "read-write", str(st)[:300])
        check("tas_new applies deterministic sync",
              st.get("movie", {}).get("sync", {}).get("ramPowerOnState") == "allZeros", str(st.get("movie", {}).get("sync")))
        check("tas_new takes the anchor state", st.get("greenzone", {}).get("count") == 1 and 0 in st["greenzone"]["frames"])
        rom_sha1 = st.get("movie", {}).get("romSha1")
        check("tas_new records the ROM SHA-1", bool(rom_sha1))

        err, res = call_json(c, "tas_play")
        check("tas_play on an empty movie stays at 0", not err and res.get("frame") == 0, str(res)[:200])

        # ---- frame model -------------------------------------------------------------------------------
        err, res = call_json(c, "tas_step", frames=1, buttons=["a"])
        check("tas_step advances one frame", not err and res.get("frame") == 1 and res.get("movieFrames") == 1, str(res)[:300])
        err, res = call_json(c, "tas_step", frames=1, buttons=["start", "right"])
        check("tas_step second frame", not err and res.get("frame") == 2, str(res)[:200])
        err, res = call_json(c, "tas_edit", op="set", frame=2, buttons=["b"], restore=False)
        lua = ("local seen = false\n"
               "emu.addEventCallback(function() local i = emu.getInput(0) if i.b then seen = true end end, emu.eventType.endFrame)\n"
               "emu.addEventCallback(function() emu.mcp.result({seenB = seen, tas = emu.getTasFrame()}) end, emu.eventType.endFrame)")
        err, res = call_json(c, "run_script", code=lua, frames=2)
        result = res.get("result", {}) if isinstance(res, dict) else {}
        check("the movie rows are applied to the pad (row 2 is visible to Lua after two steps)", result.get("seenB") is True and result.get("tas") == 3, str(result))
        err, res = call_json(c, "tas_seek", frame=2)

        # ---- editing and playing -----------------------------------------------------------------------
        err, res = call_json(c, "tas_edit", op="set", frame=2, sequence=[{"frames": 10, "buttons": ["start"]}, {"frames": 5, "buttons": []}, {"frames": 3, "buttons": ["a", "b"]}])
        check("tas_edit set sequence", not err and res.get("movieFrames") == 20, str(res)[:300])
        err, res = call_json(c, "tas_get_input", start=0, count=5)
        rows = res.get("rows", [])
        check("tas_get_input returns BK2 rows", len(rows) == 5 and len(rows[0]["input"].split("|")[0]) == 12, str(rows)[:300])
        check("tas_get_input row content", rows[0]["input"].startswith("........sS..") is False and "A" in rows[0]["input"].split("|")[0], rows[0]["input"])

        err, res = call_json(c, "tas_seek", frame=20)
        check("tas_seek forward", not err and res.get("frame") == 20, str(res)[:200])
        err, res = call_json(c, "tas_seek", frame=5)
        check("tas_seek backward loads a greenzone state", not err and res.get("frame") == 5 and res.get("loadedStateFrame") == 0, str(res)[:300])
        check("backward seek counts a rerecord", res.get("rerecordCount", 0) >= 1, str(res.get("rerecordCount")))

        err, res = call_json(c, "tas_edit", op="press", frame=3, count=2, buttons=["x"])
        check("edit before the position restores the emulator", not err and res.get("restored") is True and res.get("frame") == 3, str(res)[:300])
        err, res = call_json(c, "tas_get_input", start=3, count=2)
        check("press ORed the button", all("X" in r["input"].split("|")[0] for r in res.get("rows", [])), str(res.get("rows"))[:200])

        err, res = call_json(c, "tas_set_mode", mode="read-only")
        check("set read-only", not err and res.get("mode") == "read-only")
        err, res = call_json(c, "tas_edit", op="clear", frame=0, count=1)
        check("edit refused in read-only", err and error_code(res) == "read_only", str(res)[:200])
        err, res = call_json(c, "tas_set_mode", mode="read-write")

        err, res = call_json(c, "tas_play", frames=40, stopAtEnd=True)
        check("tas_play stops at the end of the movie", not err and res.get("frame") == 20 and res.get("atEnd") is True, str(res)[:300])

        # ---- lag -----------------------------------------------------------------------------------------
        err, res = call_json(c, "tas_lag_log", start=0, count=20)
        log = res.get("log", "")
        check("tas_lag_log returns one char per row", not err and len(log) == 20, str(res)[:300])
        check("tas_lag_log marks unfinished rows unknown", log.endswith("??") or log.endswith("?"), log)
        check("tas_lag_log reports a provisional row", res.get("provisional", {}).get("frame") == 19, str(res.get("provisional")))

        # ---- greenzone -----------------------------------------------------------------------------------
        err, res = call_json(c, "tas_greenzone", action="capture")
        check("tas_greenzone capture", not err and 20 in res.get("frames", []), str(res)[:200])

        # ---- branches ------------------------------------------------------------------------------------
        err, b1 = call_json(c, "tas_branch_save", name="before")
        check("tas_branch_save", not err and b1.get("frame") == 20 and b1.get("id") == 1, str(b1)[:200])
        err, res = call_json(c, "tas_edit", op="set", frame=15, buttons=["l"], count=3)
        check("edit after branch", not err, str(res)[:200])
        err, res = call_json(c, "tas_branch_diff", b="before")
        check("tas_branch_diff reports the first difference", not err and res.get("firstDifference") == 15 and res.get("differingFrames") == 3, str(res)[:300])
        err, res = call_json(c, "tas_branch_load", branch="before")
        check("tas_branch_load restores input and position", not err and res.get("frame") == 20 and res.get("firstChangedFrame") == 15, str(res)[:300])
        err, res = call_json(c, "tas_branch_diff", b="before")
        check("branch input identical after load", not err and res.get("identical") is True, str(res)[:200])
        err, res = call_json(c, "tas_branch_list")
        check("tas_branch_list", not err and res.get("count") == 1, str(res)[:200])

        # ---- RAM search / watches ------------------------------------------------------------------------
        err, res = call_json(c, "ram_search_start", memType="workRam", start=0, end=0x1FFF, size=1)
        check("ram_search_start", not err and res.get("candidates") == 0x2000, str(res)[:200])
        err, res = call_json(c, "tas_play", frames=30, stopAtEnd=False)
        err, res = call_json(c, "ram_search_filter", compare="changed")
        changed = res.get("candidates")
        check("ram_search_filter changed narrows the set", not err and 0 < changed < 0x2000, str(res)[:200])
        err, res = call_json(c, "ram_search_filter", compare="unchanged")
        check("ram_search_filter unchanged narrows further", not err and res.get("candidates") <= changed, str(res)[:200])
        err, res = call_json(c, "ram_search_list", limit=5)
        check("ram_search_list rows", not err and len(res.get("rows", [])) <= 5 and "hex" in (res.get("rows") or [{"hex": 1}])[0], str(res)[:200])
        err, res = call_json(c, "watch_set", watches=[{"name": "frameCounter", "memType": "workRam", "address": 0x10, "size": 2}])
        check("watch_set", not err and res.get("count") == 1, str(res)[:200])
        err, res = call_json(c, "watch_sample", frames=5, maxRows=10)
        check("watch_sample advances and samples", not err and res.get("tas") is True and res.get("rowCount") == 6, str(res)[:300])

        # ---- try / scan ----------------------------------------------------------------------------------
        err, res = call_json(c, "tas_seek", frame=20)
        err, before_try = call_json(c, "tas_status")
        err, res = call_json(c, "tas_try", candidates=[
            {"label": "none", "buttons": [], "frames": 1},
            {"label": "start", "sequence": [{"frames": 2, "buttons": ["start"]}]}],
            runFrames=10, watch=[{"name": "w10", "memType": "workRam", "address": 0x10, "size": 2}], trace=True)
        check("tas_try evaluates candidates", not err and len(res.get("results", [])) == 2 and res.get("frame") == 20, str(res)[:400])
        check("tas_try reports traces", all(len(r.get("trace", [])) == 10 for r in res.get("results", [])), str(res.get("results"))[:300])
        err, after = call_json(c, "tas_status")
        check("tas_try leaves the movie unchanged", after.get("inputHash") == before_try.get("inputHash") and after.get("movieFrames") == before_try.get("movieFrames"), str(after)[:200])

        err, res = call_json(c, "tas_scan_delay", buttons=["start"], hold=1, maxDelay=4, runFrames=12,
                             watch=[{"name": "w10", "memType": "workRam", "address": 0x10, "size": 2}])
        check("tas_scan_delay runs every delay", not err and len(res.get("results", [])) == 5, str(res)[:300])

        # ---- verify / determinism -----------------------------------------------------------------------
        err, res = call_json(c, "tas_verify", checkpointEvery=10, runs=2, record=True)
        check("tas_verify runs twice", not err and res.get("runs") == 2 and res.get("stopReason") == "done", str(res)[:400])
        check("replay from the power-on start is deterministic", res.get("deterministic") is True, str(res)[:400])
        err, res = call_json(c, "tas_verify", checkpointEvery=10, runs=1, compare=True)
        check("tas_verify compare matches the recorded checkpoints", not err and res.get("compare", {}).get("matches") is True, str(res.get("compare"))[:300])

        # ---- BK2 export / import -------------------------------------------------------------------------
        bk2 = os.path.join(tmp, "test.bk2")
        err, st = call_json(c, "tas_status")
        input_hash = st.get("inputHash")
        total_frames = st.get("movieFrames")
        err, res = call_json(c, "tas_export_bk2", path=bk2)
        check("tas_export_bk2", not err and os.path.isfile(bk2), str(res)[:300])
        with zipfile.ZipFile(bk2) as z:
            names = set(z.namelist())
            log = z.read("Input Log.txt").decode()
            header = z.read("Header.txt").decode()
        check("bk2 has the standard entries", {"Header.txt", "Input Log.txt", "Comments.txt", "Subtitles.txt", "SyncSettings.json", "Mesen.json"} <= names, str(names))
        check("bk2 header has platform and SHA1", "Platform SNES" in header and f"SHA1 {rom_sha1.upper()}" in header, header[:200])
        check("bk2 log key and rows", "LogKey:#Reset|Power|#P1 Up|P1 Down|P1 Left|P1 Right|P1 Select|P1 Start|P1 Y|P1 B|P1 X|P1 A|P1 L|P1 R|#P2 Up" in log
              and log.count("\n|") >= 20, log[:400])

        err, res = call_json(c, "tas_set_mode", mode="off")
        check("tas_set_mode off ends the session", not err and res.get("ended") is True, str(res)[:200])
        err, res = call_json(c, "tas_status")
        check("no session after off", err and error_code(res) in ("no_tas_session", "tas_inactive"), str(res)[:200])

        err, res = call_json(c, "tas_import_bk2", path=bk2)
        check("tas_import_bk2 starts a read-only session", not err and res.get("mode") == "read-only" and res.get("movieFrames") == total_frames, str(res)[:300])
        check("import keeps the input", res.get("inputHash") == input_hash, f"{res.get('inputHash')} vs {input_hash}")
        err, res = call_json(c, "tas_verify", checkpointEvery=10, runs=1, compare=True)
        check("imported movie replays to the stored checkpoints", not err and res.get("compare", {}).get("matches") is True, str(res.get("compare"))[:300])

        err, res = call_json(c, "tas_import_bk2", path=bk2, frameOffset=3)
        check("frameOffset shifts the input", not err and res.get("movieFrames") == total_frames + 3, str(res)[:200])

        err, res = call_json(c, "tas_import_bk2", path=bk2, sync={"ramPowerOnState": "allOnes"})
        err2, st = call_json(c, "tas_status")
        check("tas_import_bk2 sync overrides the movie's sync settings",
              not err and not err2 and st.get("movie", {}).get("sync", {}).get("ramPowerOnState") == "allOnes", str(st.get("movie", {}).get("sync"))[:200])
        err, res = call_json(c, "tas_import_bk2", path=bk2, sync={"ramPowerOnState": "bogus"})
        check("tas_import_bk2 rejects an invalid sync value", err and error_code(res) == "invalid_argument", str(res)[:200])

        bad = os.path.join(tmp, "bad.bk2")
        with zipfile.ZipFile(bk2) as zin, zipfile.ZipFile(bad, "w") as zout:
            for n in zin.namelist():
                data = zin.read(n)
                if n == "Header.txt":
                    data = data.decode().replace(rom_sha1.upper(), "0" * 40).encode()
                zout.writestr(n, data)
        err, res = call_json(c, "tas_import_bk2", path=bad)
        check("ROM mismatch is rejected", err and error_code(res) == "rom_mismatch", str(res)[:200])

        # ---- legacy recording ----------------------------------------------------------------------------
        legacy = os.path.join(tmp, "legacy.json")
        with open(legacy, "w") as f:
            json.dump({"format": "mesen-mcp-input/1", "romSha1": rom_sha1, "startState": {"path": None, "sha1": None},
                       "segments": [{"frames": 4, "ports": {"0": ["start"]}}, {"frames": 2, "ports": {"0": []}}]}, f)
        err, res = call_json(c, "tas_import_input", path=legacy)
        check("tas_import_input", not err and res.get("movieFrames") == 6, str(res)[:300])
        err, res = call_json(c, "tas_get_input", start=0, count=6)
        check("legacy rows are converted", "S" in res["rows"][0]["input"].split("|")[0] and res["rows"][5]["input"].split("|")[0] == "." * 12, str(res.get("rows"))[:300])

        # ---- msm bridge ------------------------------------------------------------------------------------
        err, res = call_json(c, "tas_set_mode", mode="read-write")
        msm = os.path.join(tmp, "test.msm")
        err, res = call_json(c, "tas_export_msm", path=msm)
        check("tas_export_msm", not err and os.path.isfile(msm), str(res)[:300])
        if os.path.isfile(msm):
            with zipfile.ZipFile(msm) as z:
                check("msm has the input rows", z.read("Input.txt").decode().count("\n|") + 1 >= 6, z.read("Input.txt").decode()[:200])
            err, res = call_json(c, "tas_import_msm", path=msm)
            check("tas_import_msm", not err and res.get("movieFrames", 0) >= 6, str(res)[:300])
            err, res = call_json(c, "tas_set_mode", mode="off")
            err, res = call_json(c, "tas_play_msm", path=msm, frames=5)
            check("tas_play_msm plays through the core player", not err and res.get("frame") is not None, str(res)[:300])

        # ---- Lua -------------------------------------------------------------------------------------------
        err, res = call_json(c, "tas_new", start="power")
        code = ("emu.addEventCallback(function() emu.mcp.result({lag = emu.getLagCount(), poll = emu.getPollCount(), isLag = emu.isLagFrame(), "
                "tasFrame = emu.getTasFrame(), tasInput = emu.getTasInput(0, 0)}) end, emu.eventType.endFrame)")
        err, res = call_json(c, "run_script", code=code, frames=3)
        result = res.get("result", {}) if isinstance(res, dict) else {}
        check("Lua TAS functions work", not err and isinstance(result.get("poll"), int) and result.get("tasFrame", -1) >= 0 and result.get("tasInput") == 0, str(res)[:400])
        err, res = call_json(c, "tas_set_mode", mode="off")
        err, res = call_json(c, "run_script", code="emu.mcp.result({tasFrame = emu.getTasFrame(), tasInput = emu.getTasInput(0)}) emu.mcp.done()", frames=1)
        result = res.get("result", {}) if isinstance(res, dict) else {}
        check("Lua getTasFrame is -1 without a session", result.get("tasFrame") == -1 and result.get("tasInput") == -1, str(res)[:300])

        err, res = call_json(c, "list_recipes")
        names = {r["name"] for r in res.get("recipes", [])}
        mods = {m["name"] for m in res.get("modules", [])}
        check("list_recipes lists the TAS recipes and kit", {"tas_title_skip", "tas_rng_scan"} <= names and "tas_kit" in mods, str(sorted(names)))
        err, res = call_json(c, "run_recipe", name="tas_rng_scan", args={"addr": 0x10, "size": 2, "target": 0}, frames=30)
        result = res.get("result", {}) if isinstance(res, dict) else {}
        check("tas_rng_scan recipe", not err and result.get("frames") == 30 and "history" in result, str(res)[:400])
        err, res = call_json(c, "run_recipe", name="tas_title_skip", args={"button": "start"}, frames=60)
        result = res.get("result", {}) if isinstance(res, dict) else {}
        check("tas_title_skip recipe", not err and "lagFrames" in result, str(res)[:400])

        err, res = call_json(c, "self_test")
        failed = [r for r in res.get("results", []) if not r.get("pass") and r.get("feature", "").startswith("tas_")]
        check("self_test TAS checks pass", not failed, str(failed)[:300])
    finally:
        c.close()

    failed = [name for name, ok in results if not ok]
    print(f"\n{len(results) - len(failed)}/{len(results)} checks passed")
    if failed:
        print("Failed: " + ", ".join(failed))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
