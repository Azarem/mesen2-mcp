#!/usr/bin/env python3
"""Play a real Illusion of Gaia TAS (BizHawk .bk2) through the MCP TAS tools.

    python tools/mcp_iog_playthrough_test.py [--bk2 PATH] [--rom PATH] [--host EXE]
                                             [--frames N | --full] [--frame-offset N]
                                             [--results-dir DIR] [--screenshot-every N]

The default BK2 is gaia-iog-baserom/rebuilt/lehulk-illusionofgaia.bk2 (383,225 frames, BizHawk BSNES core).
It was not made with Mesen2, so the run is best effort; the test checks what is checkable:

  * the import (ROM SHA-1, length, foreign core warning),
  * the power-on boot (lag frames, intro scene loaded by frame 1500),
  * that two replays of the first --verify-frames frames hash identically (determinism of a foreign movie),
  * the movie keeps driving the game: scene, player position and HP are sampled every chunk, screenshots are taken,
    and the run is reported as "progressing" when the player position keeps changing.

Without --full only the first --frames frames (default 20000) are played. --full plays the whole movie and reports
the final state; it takes a while (roughly 30-40 minutes with turbo on a desktop CPU).
"""
import argparse
import json
import os
import sys
import tempfile
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp_iog_e2e_test import Client, DEFAULT_HOST, DEFAULT_ROM, wram16  # noqa: E402

DEFAULT_BK2 = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..",
                                           "gaia-iog-baserom", "rebuilt", "lehulk-illusionofgaia.bk2"))

# IOG work RAM probes (see gaia-iog-baserom docs/wram-memory-map.md)
SCENE = 0x0644
PLAYER_X = 0x09A2
PLAYER_Y = 0x09A4
PLAYER_HP = 0x0AB0


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--bk2", default=DEFAULT_BK2)
    ap.add_argument("--rom", default=DEFAULT_ROM)
    ap.add_argument("--host", default=DEFAULT_HOST)
    ap.add_argument("--frames", type=int, default=20000, help="frames to play when --full is not given")
    ap.add_argument("--full", action="store_true", help="play the whole movie")
    ap.add_argument("--frame-offset", type=int, default=0)
    ap.add_argument("--chunk", type=int, default=1500, help="frames per sample")
    ap.add_argument("--verify-frames", type=int, default=6000, help="frames hashed twice for the determinism check")
    ap.add_argument("--screenshot-every", type=int, default=15000)
    ap.add_argument("--results-dir", default=None)
    args = ap.parse_args()

    if not os.path.isfile(args.bk2):
        print(f"BK2 not found: {args.bk2}")
        return 2

    results = []

    def check(name, ok, detail=""):
        results.append((name, bool(ok)))
        print(f"[{'PASS' if ok else 'FAIL'}] {name}" + (f" - {detail}" if detail else ""), flush=True)

    def call_json(c, tool, **kw):
        err, text, _ = c.call(tool, **kw)
        try:
            return err, json.loads(text)
        except json.JSONDecodeError:
            return err, {"raw": text}

    results_dir = args.results_dir or os.path.join(tempfile.mkdtemp(prefix="mcp_iog_play_"), "results")
    c = Client(os.path.abspath(args.host), [f"--mcp-results-dir={results_dir}"])
    try:
        c.request("initialize", {"protocolVersion": "2024-11-05", "capabilities": {},
                                 "clientInfo": {"name": "iog-playthrough", "version": "1"}})
        c.proc.stdin.write(b'{"jsonrpc":"2.0","method":"notifications/initialized"}\n')
        c.proc.stdin.flush()

        err, res = call_json(c, "load_rom", path=args.rom, paused=True)
        check("load_rom", not err, str(res)[:160])

        err, res = call_json(c, "tas_import_bk2", path=args.bk2, frameOffset=args.frame_offset,
                             greenzoneInterval=7200, maxGreenzoneStates=60)
        check("tas_import_bk2", not err, str(res)[:200])
        if err:
            return 1
        total = res.get("movieFrames", 0)
        warnings = " ".join(res.get("warnings") or res.get("movie", {}).get("warnings", []))
        check("movie length is 383,225 frames plus the frame offset", total == 383225 + args.frame_offset,
              f"{total}")
        check("foreign core is reported", "core" in warnings.lower(), warnings[:160])

        # boot: the game spends its first ~85 frames in the (lagging) boot code
        err, res = call_json(c, "tas_play", frames=120, turbo=True)
        err, st = call_json(c, "tas_status")
        lag = st.get("lag", {}).get("lagFrames")
        check("boot lag frames are plausible (60-110 by frame 120)", lag is not None and 60 <= lag <= 110, f"lag {lag}")
        # the intro scene must be loaded long before the first Start press of the movie (row 1070)
        err, res = call_json(c, "tas_play", frames=1380, turbo=True)
        scene = wram16(c, SCENE)
        check("boot reaches the intro scene (scene 8) by frame 1500", scene == 8, f"scene {scene:04X}")

        # determinism of the foreign movie in Mesen2: two replays, identical checkpoint hashes
        err, res = call_json(c, "tas_verify", to=args.verify_frames, runs=2, checkpointEvery=600, turbo=True,
                             timeoutMs=300000)
        check("two replays hash identically", not err and res.get("deterministic", res.get("ok")) is True,
              str(res)[:200])

        # play on, sampling
        err, res = call_json(c, "tas_seek", frame=1500)
        limit = total if args.full else min(args.frames, total)
        f = res.get("frame", 1500)
        positions = []
        scenes = set()
        t0 = time.time()
        next_shot = args.screenshot_every
        ended = False
        while f < limit:
            step = min(args.chunk, limit - f)
            err, res = call_json(c, "tas_play", frames=step, turbo=True, stopAtEnd=True, timeoutMs=300000)
            if err:
                check("tas_play chunk", False, str(res)[:200])
                break
            f = res.get("frame", f + step)
            scene = wram16(c, SCENE)
            px, py, hp = wram16(c, PLAYER_X), wram16(c, PLAYER_Y), wram16(c, PLAYER_HP)
            positions.append((px, py))
            scenes.add(scene)
            print(f"frame {f} scene {scene:04X} x {px} y {py} hp {hp} ({int(time.time() - t0)}s)", flush=True)
            if f >= next_shot:
                call_json(c, "take_screenshot", label=f"f{f}")
                next_shot += args.screenshot_every
            if res.get("atEnd") or res.get("stopReason") not in (None, "done", "frames"):
                ended = res.get("atEnd", False)
                break
        call_json(c, "take_screenshot", label="final")
        err, st = call_json(c, "tas_status")
        print("final status:", json.dumps(st)[:700], flush=True)

        check("the movie keeps driving the game (player position changes)", len(set(positions)) >= min(4, len(positions)),
              f"{len(set(positions))} distinct positions, scenes {sorted(f'{s:04X}' for s in scenes)}")
        if args.full:
            check("reached the end of the movie", ended or f >= total, f"frame {f} of {total}")
        print(f"screenshots: {os.path.join(results_dir, 'screenshots')}")
    finally:
        c.close()

    failed = [n for n, ok in results if not ok]
    print(f"\n{len(results) - len(failed)}/{len(results)} checks passed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
