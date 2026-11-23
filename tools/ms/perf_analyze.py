"""Offline analysis of a device log's performance drift.

No device needed: run against ``log/run-<n>/log.txt`` to see whether frame time is drifting,
whether it tracks resident mesh count, and where the trend plateaus. This is the tool used to
attribute the run-73 slowdown; keep it generic so the next soak can be compared with it.

    python3 tools/ms/perf_analyze.py ../log/run-73/log.txt
"""

from __future__ import annotations

import argparse
import math
import re
import statistics as st
from pathlib import Path

# A perf window with fewer than this many samples is a transition hitch (scene load, battle
# enter/exit, dev dump) rather than steady state, and its p50 is dominated by the one stall.
MIN_WINDOW = 100
BUCKET = 150


def _corr(a: list[float], b: list[float]) -> float:
    if len(a) < 3 or len(a) != len(b):
        return 0.0
    ma, mb = st.mean(a), st.mean(b)
    cov = sum((x - ma) * (y - mb) for x, y in zip(a, b))
    sa = sum((x - ma) ** 2 for x in a) ** 0.5
    sb = sum((y - mb) ** 2 for y in b) ** 0.5
    return cov / (sa * sb) if sa * sb else 0.0


def _partial(x: list[float], y: list[float], z: list[float]) -> float:
    rxy, rxz, ryz = _corr(x, y), _corr(x, z), _corr(y, z)
    den = math.sqrt(max(0.0, 1 - rxz ** 2) * max(0.0, 1 - ryz ** 2))
    return (rxy - rxz * ryz) / den if den else 0.0


def analyze(path: Path) -> dict:
    text = path.read_text(errors="replace")
    t = 0.0
    dumps: list[dict] = []
    cur: dict | None = None
    perf: list[dict] = []
    hb: list[dict] = []

    for line in text.splitlines():
        m = re.search(r"alive frame=\d+ updates=\d+ t=([\d.]+)s", line)
        if m:
            t = float(m.group(1))
            # `ts=` (MS-117) is optional so the older logs still parse; it is the game's
            # Time.timeScale, which is what tells a slow-motion leak apart from a slow frame.
            m2 = re.search(r"dt=([\d.]+)(?: ts=([\d.]+))? scene='([^']*)' heap=(\d+)MB "
                           r"alloc=(\d+)MB reserved=(\d+)MB", line)
            if m2:
                hb.append({"t": t, "dt": float(m2.group(1)) * 1000,
                           "ts": float(m2.group(2)) if m2.group(2) else 1.0,
                           "heap": int(m2.group(4)),
                           "alloc": int(m2.group(5)), "reserved": int(m2.group(6))})
        m = re.search(r"\[dev\] assets why='([^']*)' total tex=\d+/[\d.]+MB mat=\d+ mesh=(\d+) audio", line)
        if m:
            cur = {"t": t, "why": m.group(1), "mesh": int(m.group(2))}
            dumps.append(cur)
        m = re.search(r"perf: n=(\d+) p50=([\d.]+) p95=([\d.]+) p99=([\d.]+) max=([\d.]+) "
                      r"slow=(\d+)(?: supp=(\d+))? state=(\S+)", line)
        if m:
            perf.append({"t": t, "n": int(m.group(1)), "p50": float(m.group(2)),
                         "p95": float(m.group(3)), "slow": int(m.group(6)), "state": m.group(8)})

    def mesh_at(tt: float) -> int:
        best = dumps[0]["mesh"] if dumps else 0
        for d in dumps:
            if d["t"] <= tt:
                best = d["mesh"]
        return best

    steady = [p for p in perf if p["n"] >= MIN_WINDOW]
    buckets: dict[int, list[dict]] = {}
    for p in steady:
        buckets.setdefault(int(p["t"] // BUCKET) * BUCKET, []).append(p)

    mesh = [mesh_at(p["t"]) for p in steady]
    tt = [p["t"] for p in steady]
    p50 = [p["p50"] for p in steady]

    return {
        "path": path, "duration": t, "dumps": dumps, "perf": perf, "steady": steady,
        "hb": hb, "buckets": buckets, "mesh_at": mesh_at,
        "corr_mesh": _corr(p50, mesh), "corr_time": _corr(p50, tt),
        "corr_mesh_time": _corr(mesh, tt),
        "partial_mesh_time": _partial(p50, mesh, tt),
        "partial_time_mesh": _partial(p50, tt, mesh),
    }


def report(a: dict) -> str:
    lines = [
        f"log: {a['path']}   duration={a['duration']:.0f}s   "
        f"dumps={len(a['dumps'])}   perf windows={len(a['perf'])} "
        f"(steady n>={MIN_WINDOW}: {len(a['steady'])})",
        "",
        f"{'bucket':>14} {'n':>4} {'p50med':>7} {'p50max':>7} {'slowmed':>8} "
        f"{'meshes':>7} {'allocMB':>8}",
    ]
    # last heartbeat at or before the start of each bucket
    for b in sorted(a["buckets"]):
        ps = a["buckets"][b]
        v = [p["p50"] for p in ps]
        slow = [p["slow"] for p in ps]
        near = [h for h in a["hb"] if h["t"] <= b + BUCKET]
        alloc = near[-1]["alloc"] if near else 0
        lines.append(f"{b:5}-{b + BUCKET:<8} {len(ps):4} {st.median(v):7.1f} {max(v):7.1f} "
                     f"{st.median(slow):8.0f} {a['mesh_at'](b):7} {alloc:8}")
    lines += [
        "",
        f"r(p50, meshes)        = {a['corr_mesh']:+.3f}",
        f"r(p50, time)          = {a['corr_time']:+.3f}",
        f"r(meshes, time)       = {a['corr_mesh_time']:+.3f}",
        f"partial r(p50,meshes|time) = {a['partial_mesh_time']:+.3f}",
        f"partial r(p50,time|meshes) = {a['partial_time_mesh']:+.3f}",
        "",
        "Mesh counts at each dev dump (why: mesh):",
    ]
    for d in a["dumps"]:
        lines.append(f"  t={d['t']:6.0f}  {d['why'][:34]:34} {d['mesh']}")
    return "\n".join(lines)


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("log", type=Path, help="device log.txt")
    args = ap.parse_args()
    print(report(analyze(args.log)))


if __name__ == "__main__":
    main()
