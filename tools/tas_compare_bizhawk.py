#!/usr/bin/env python3
"""Compare a Mesen2 replay of a BK2 with a per-frame BizHawk trace (tools/bizhawk/tas_trace.lua) and report where they diverge.

    python tools/tas_compare_bizhawk.py --trace bizhawk_trace.csv [--bk2 PATH] [--rom PATH] [--host EXE]
                                        [--frames N] [--frame-offset K] [--shift S] [--json OUT]

The trace has one line per BizHawk frame: n,lag,lagcount,scene,x,y,nmi (Illusion of Gaia WRAM $0644, $09A2, $09A4, $0036).
The tool imports the BK2 into a TAS session, samples the same RAM words and the lag log of every frame and prints

  * the boot: first frame the NMI counter ($0036) is non-zero in each emulator and the lag frames before it,
  * the lag flags: mismatches with the best alignment and the first divergence, with context,
  * the state: the first frame scene / player position differ, and a table every --table frames.

--shift S aligns the two state series (Mesen position F = BizHawk n + S); the default is derived from the NMI counter.
"""
import argparse
import csv
import json
import os
import re
import sys
import tempfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp_iog_e2e_test import Client, DEFAULT_HOST, DEFAULT_ROM  # noqa: E402

DEFAULT_BK2 = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..",
                                           "gaia-iog-baserom", "rebuilt", "lehulk-illusionofgaia.bk2"))
FIELDS = ("scene", "x", "y", "nmi")
WATCHES = [
    {"name": "scene", "memType": "snesWorkRam", "address": 0x0644, "size": 2},
    {"name": "x", "memType": "snesWorkRam", "address": 0x09A2, "size": 2},
    {"name": "y", "memType": "snesWorkRam", "address": 0x09A4, "size": 2},
    {"name": "nmi", "memType": "snesWorkRam", "address": 0x0036, "size": 2},
]


def read_trace(path, limit):
    rows = {}
    with open(path, newline="") as f:
        for r in csv.DictReader(f):
            n = int(r["n"])
            rows[n] = {"lag": int(r["lag"]), "lagcount": int(r["lagcount"]),
                       **{k: int(r[k]) for k in FIELDS}}
            if limit and len(rows) >= limit:
                break
    return rows


def call_json(c, tool, **kw):
    err, text, _ = c.call(tool, **kw)
    try:
        return err, json.loads(text)
    except json.JSONDecodeError:
        return err, {"raw": text}


def sample_mesen(c, frames, chunk):
    """Returns {position: {scene,x,y,nmi}} for positions 0..frames."""
    state = {}
    done = 0
    while done < frames:
        step = min(chunk, frames - done)
        err, res = call_json(c, "watch_sample", frames=step, maxRows=step + 1, timeoutMs=600000)
        if err or "rows" not in res:
            raise RuntimeError(f"watch_sample failed: {str(res)[:300]}")
        for row in res["rows"]:
            state[row["frame"]] = row["values"]
        done += step
        print(f"  sampled {done}/{frames}", flush=True)
    return state


def lag_mesen(c, frames):
    """Lag flag of Mesen rows 0..frames-3 (rows are final at position r+2): list of 0/1."""
    flags = []
    start = 0
    limit = max(frames - 2, 0)
    while start < limit:
        count = min(5000, limit - start)
        err, res = call_json(c, "tas_lag_log", start=start, count=count)
        log = res.get("log", "")
        flags.extend(1 if ch == "L" else 0 for ch in log)
        start += count
    return flags


def first_mismatch(a, b, key):
    for n in sorted(a):
        if n in b and a[n][key] != b[n][key]:
            return n
    return None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--trace", required=True)
    ap.add_argument("--bk2", default=DEFAULT_BK2)
    ap.add_argument("--rom", default=DEFAULT_ROM)
    ap.add_argument("--host", default=DEFAULT_HOST)
    ap.add_argument("--frames", type=int, default=0, help="frames to compare (default: the whole trace)")
    ap.add_argument("--frame-offset", type=int, default=0)
    ap.add_argument("--shift", type=int, default=None, help="Mesen position = BizHawk n + shift (default: from the NMI counter)")
    ap.add_argument("--table", type=int, default=2000, help="print a state row every N frames")
    ap.add_argument("--chunk", type=int, default=4000)
    ap.add_argument("--json", default=None)
    args = ap.parse_args()

    biz = read_trace(args.trace, args.frames)
    last = max(biz)
    frames = args.frames or last
    frames = min(frames, last)
    print(f"BizHawk trace: {len(biz)} frames (n {min(biz)}..{last}); comparing {frames}")

    results_dir = os.path.join(tempfile.mkdtemp(prefix="tas_cmp_"), "results")
    c = Client(os.path.abspath(args.host), [f"--mcp-results-dir={results_dir}"])
    try:
        c.request("initialize", {"protocolVersion": "2024-11-05", "capabilities": {},
                                 "clientInfo": {"name": "tas-compare", "version": "1"}})
        c.proc.stdin.write(b'{"jsonrpc":"2.0","method":"notifications/initialized"}\n')
        c.proc.stdin.flush()
        err, res = call_json(c, "load_rom", path=args.rom, paused=True)
        if err:
            print("load_rom failed:", res)
            return 1
        err, res = call_json(c, "tas_import_bk2", path=args.bk2, frameOffset=args.frame_offset,
                             greenzoneInterval=3600, maxGreenzoneStates=60)
        if err:
            print("tas_import_bk2 failed:", res)
            return 1
        call_json(c, "watch_set", watches=WATCHES)
        # frames + 1 so the last BizHawk frame has a Mesen sample at any shift up to +1
        mes = sample_mesen(c, frames + 4, args.chunk)
        mlag = lag_mesen(c, frames + 4)
    finally:
        c.close()

    report = {"frames": frames}

    # ---- boot -----------------------------------------------------------------------------------------------
    bn0 = next((n for n in sorted(biz) if biz[n]["nmi"] > 0), None)
    mf0 = next((f for f in sorted(mes) if mes[f]["nmi"] > 0), None)
    shift = args.shift if args.shift is not None else (mf0 - bn0 if bn0 is not None and mf0 is not None else 0)
    print("\n== boot ==")
    print(f"first NMI count > 0: BizHawk n={bn0} (lagcount {biz[bn0]['lagcount'] if bn0 else '?'}), "
          f"Mesen F={mf0}; shift (Mesen = n + shift) = {shift}")
    report["boot"] = {"bizhawkFirstNmi": bn0, "mesenFirstNmi": mf0, "shift": shift}

    # ---- lag flags ------------------------------------------------------------------------------------------
    print("\n== lag flags ==")
    best = None
    window = min(3000, frames - 10)
    for s in range(-4, 5):
        bad = 0
        for n in range(3, window):
            r = n - 1 + s
            if 0 <= r < len(mlag) and n in biz and biz[n]["lag"] != mlag[r]:
                bad += 1
        if best is None or bad < best[1]:
            best = (s, bad)
    ls = best[0]
    print(f"best lag alignment: BizHawk n <-> Mesen row n-1{ls:+d} ({best[1]} mismatches in the first {window} frames)")
    first_lag = None
    mism = 0
    for n in range(3, frames):
        r = n - 1 + ls
        if 0 <= r < len(mlag) and n in biz:
            if biz[n]["lag"] != mlag[r]:
                mism += 1
                if first_lag is None:
                    first_lag = n
    print(f"lag mismatches: {mism} of {frames}; first at n={first_lag}")
    if first_lag is not None:
        lo = max(first_lag - 20, 3)
        b_str = "".join("L" if biz[n]["lag"] else "." for n in range(lo, min(first_lag + 40, frames)) if n in biz)
        m_str = "".join("L" if (0 <= n - 1 + ls < len(mlag) and mlag[n - 1 + ls]) else "." for n in range(lo, min(first_lag + 40, frames)))
        print(f"  n from {lo}:  BizHawk {b_str}\n  {' ' * 15} Mesen   {m_str}")
    report["lag"] = {"alignment": ls, "mismatches": mism, "first": first_lag}

    # cumulative lag count drift
    def mesen_lag_total(n):
        r = n - 1 + ls
        return sum(mlag[:max(r + 1, 0)])
    print("\n== cumulative lag frames (BizHawk | Mesen) ==")
    prefix = [0]
    for v in mlag:
        prefix.append(prefix[-1] + v)
    lag_table = []
    for n in range(0, frames, args.table):
        if n in biz:
            r = n - 1 + ls
            mv = prefix[min(max(r + 1, 0), len(prefix) - 1)]
            lag_table.append((n, biz[n]["lagcount"], mv))
    for n, bv, mv in lag_table[:30]:
        print(f"  n={n:>7}  {bv:>6} | {mv:>6}   diff {mv - bv:+d}")
    report["lagTable"] = lag_table

    # ---- state ----------------------------------------------------------------------------------------------
    print("\n== state (scene x y nmi) ==")
    states = {n: mes.get(n + shift) for n in biz if n < frames}
    first = {}
    for key in ("scene", "x", "y", "nmi"):
        for n in sorted(states):
            if states[n] is not None and biz[n][key] != states[n][key]:
                first[key] = n
                break
    for key in ("scene", "x", "y", "nmi"):
        print(f"first {key} difference: n={first.get(key)}")
    report["firstStateDiff"] = first
    print(f"\n{'n':>8} | BizHawk scene x y nmi lag | Mesen scene x y nmi lag")
    table = []
    for n in range(0, frames, args.table):
        if n in biz and states.get(n):
            b, m = biz[n], states[n]
            r = n - 1 + ls
            print(f"{n:>8} | {b['scene']:>6} {b['x']:>4} {b['y']:>4} {b['nmi']:>5} {b['lagcount']:>5} | "
                  f"{m['scene']:>6} {m['x']:>4} {m['y']:>4} {m['nmi']:>5} {prefix[min(max(r + 1, 0), len(prefix) - 1)]:>5}")
            table.append({"n": n, "bizhawk": b, "mesen": m})
    report["table"] = table

    if args.json:
        with open(args.json, "w") as f:
            json.dump(report, f, indent=1)
        print(f"\nreport written to {args.json}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
