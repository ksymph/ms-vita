#!/usr/bin/env python3
"""Device-run evidence bookkeeping.

One dated directory per device session under ``<workspace>/archive/runs/<date>-<label>/``:

    run.json     machine record: build identity (VPK name/size/sha256, profile, git commit),
                 route, tester, result, and the evidence files that were captured
    notes.md     the operator's observations (expected / observed)

    python3 tools/ms/runlog.py new --label soak --route "boot -> title -> North1" --tester KS
    python3 tools/ms/runlog.py close ../../archive/runs/2026-11-25-soak --result pass
    python3 tools/ms/runlog.py check --all

``new`` records the VPK that will go to the device (identity comes from out/builds/manifest.json
and the VPK itself). ``close`` is the evidence gate: a run cannot be closed ``pass`` without a
captured log, a crash dump, or an explicit device report. ``check`` re-validates recorded runs.

Only directories that contain ``run.json`` are validated; legacy ``run-<n>/README.md`` evidence
that predates this protocol is immutable and skipped. Never edit a captured log — add notes.
"""

from __future__ import annotations

import argparse
import datetime as _dt
import json
import re
import sys
from pathlib import Path

if __package__ in (None, ""):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    from ms import common as C
else:
    from . import common as C

REQUIRED = ("label", "date", "profile", "vpk", "route", "tester", "result")


def _slug(text: str) -> str:
    return re.sub(r"[^a-z0-9]+", "-", text.lower()).strip("-") or "run"


def _read_build_manifest() -> dict:
    path = C.manifest_path()
    if not path.is_file():
        return {}
    try:
        return json.loads(path.read_text())
    except (OSError, json.JSONDecodeError):
        return {}


def _evidence(directory: Path) -> list[str]:
    if not directory.is_dir():
        return []
    return sorted(p.name for p in directory.iterdir() if p.is_file())


def cmd_new(args: argparse.Namespace) -> int:
    label = _slug(args.label)
    date = _dt.date.today().isoformat()
    run_dir = C.runs_dir() / f"{date}-{label}"
    if (run_dir / "run.json").exists() and not args.force:
        print(f"refusing to overwrite {run_dir / 'run.json'} (--force to replace)")
        return 1

    vpk = Path(args.vpk).expanduser()
    if not vpk.is_absolute():
        # Accept a path relative to the current directory (e.g. an archived build), falling back
        # to out/builds for a bare file name.
        vpk = vpk.resolve() if vpk.is_file() else (C.builds_dir() / vpk)
    if not vpk.is_file():
        print(f"vpk not found: {vpk}")
        print("build it first: python3 build.py package   (or pass --vpk)")
        return 1

    build = _read_build_manifest()
    record = {
        "label": label,
        "date": date,
        "profile": build.get("profile", C.profile()),
        "vpk": {
            "name": vpk.name,
            "size": vpk.stat().st_size,
            "sha256": C.sha256(vpk),
        },
        "build": build,
        "route": args.route,
        "tester": args.tester,
        "expected": args.expected,
        "result": "pending",
        "files": [],
    }
    run_dir.mkdir(parents=True, exist_ok=True)
    (run_dir / "run.json").write_text(json.dumps(record, indent=2) + "\n")
    (run_dir / "notes.md").write_text(
        f"# {date} {label}\n\n"
        f"route: {args.route}\n"
        f"build: {vpk.name} {record['vpk']['size']:,} B sha256 {record['vpk']['sha256']}\n"
        f"profile: {record['profile']}\n\n"
        "## Expected\n\n- ...\n\n"
        "## Observed\n\n- ...\n\n"
        "Copy the device files into this folder, then:\n"
        f"    python3 tools/ms/runlog.py close {run_dir} --result pass\n")
    print(f"created {run_dir}")
    print(f"device build: {vpk.name} sha256 {record['vpk']['sha256'][:16]}…")
    return 0


def cmd_close(args: argparse.Namespace) -> int:
    run_dir = Path(args.dir)
    record_path = run_dir / "run.json"
    if not record_path.is_file():
        print(f"no run.json in {run_dir}; start a session with `runlog.py new`")
        return 1
    record = json.loads(record_path.read_text())
    files = _evidence(run_dir)
    record["files"] = files
    record["result"] = args.result
    if args.notes:
        record["notes"] = args.notes

    problems: list[str] = []
    if args.result == "pass":
        if not (run_dir / "log.txt").is_file() and "device-report.txt" not in files:
            problems.append("result is pass but there is no log.txt / device-report.txt")
    if not files:
        problems.append("no evidence files in the directory")

    record_path.write_text(json.dumps(record, indent=2) + "\n")
    for p in problems:
        print(f"FAIL {p}")
    print(f"{run_dir}: {args.result} ({len(files)} file(s))")
    return 0 if not problems else 1


def _check_one(directory: Path) -> list[str]:
    record_path = directory / "run.json"
    if not record_path.is_file():
        return []  # legacy evidence: immutable, not validated
    try:
        record = json.loads(record_path.read_text())
    except json.JSONDecodeError as exc:
        return [f"{directory.name}: run.json is not valid JSON ({exc})"]
    problems = [f"{directory.name}: missing '{k}'" for k in REQUIRED if not record.get(k)]
    result = str(record.get("result", "")).lower()
    if result not in ("pending", "pass", "fail"):
        problems.append(f"{directory.name}: result must be pending/pass/fail, got {result!r}")
    vpk = record.get("vpk") or {}
    vpk_path = C.builds_dir() / str(vpk.get("name", ""))
    if vpk_path.is_file():
        if vpk_path.stat().st_size != vpk.get("size"):
            problems.append(f"{directory.name}: size {vpk.get('size')} != {vpk_path.stat().st_size:,}")
        if C.sha256(vpk_path) != vpk.get("sha256"):
            problems.append(f"{directory.name}: sha256 does not match {vpk_path}")
    if result == "pass" and not (directory / "log.txt").is_file() \
            and not (directory / "device-report.txt").is_file():
        problems.append(f"{directory.name}: result is pass but there is no log.txt")
    return problems


def cmd_check(args: argparse.Namespace) -> int:
    dirs = [Path(d) for d in args.dirs]
    if args.all or not dirs:
        dirs = sorted(C.runs_dir().glob("*")) if C.runs_dir().is_dir() else []
    dirs = [d for d in dirs if d.is_dir()]
    problems: list[str] = []
    checked = 0
    for d in dirs:
        found = _check_one(d)
        if (d / "run.json").is_file():
            checked += 1
        problems += found
        mark = "PASS" if not found else "FAIL"
        print(f"[{mark}] {d.name}")
    for p in problems:
        print(f"  - {p}")
    print(f"\n{checked} recorded run(s) checked; {len(problems)} problem(s)")
    return 0 if not problems else 1


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description="create/verify device-run evidence directories")
    sub = p.add_subparsers(dest="cmd", required=True)

    n = sub.add_parser("new", help="start a dated run directory for a device session")
    n.add_argument("--label", required=True, help="short name, e.g. soak, regression, install")
    n.add_argument("--vpk", default="ms-2018.2.19f1-vita.vpk")
    n.add_argument("--route", default="(fill in)")
    n.add_argument("--tester", default="(fill in)")
    n.add_argument("--expected", default="(fill in)")
    n.add_argument("--force", action="store_true")

    c = sub.add_parser("close", help="record the result of a run")
    c.add_argument("dir", type=Path)
    c.add_argument("--result", required=True, choices=["pass", "fail"])
    c.add_argument("--notes", default="")

    k = sub.add_parser("check", help="re-validate recorded runs")
    k.add_argument("dirs", nargs="*", type=Path)
    k.add_argument("--all", action="store_true")

    args = p.parse_args(argv)
    if args.cmd == "new":
        return cmd_new(args)
    if args.cmd == "close":
        return cmd_close(args)
    return cmd_check(args)


if __name__ == "__main__":
    raise SystemExit(main())
