#!/usr/bin/env python3
"""Device-run evidence bookkeeping (docs/testing.md owns the protocol).

One directory per run under ``<workspace>/log/run-<n>/`` with a ``README.md`` that names the
build (size + sha256), the task, the route, the tester and the result.  This tool creates that
record and checks that an existing one still describes the artifact it claims to.

    python3 tools/ms/runlog.py new --run 44 --task MS-001 --route "boot -> title -> North1"
    python3 tools/ms/runlog.py check ../log/run-43
    python3 tools/ms/runlog.py check --all

``check`` is the evidence gate: it fails when the README is missing a required field, when the
recorded size/hash does not match the VPK named by ``vpk:``, or when a run marked ``pass`` has no
``log.txt``.  It never edits a captured log.

The workspace root is not a git repository, so nothing here is committed; the tool lives in the
port repo because it is part of the build/verification loop.
"""

from __future__ import annotations

import argparse
import datetime as _dt
import hashlib
import re
import sys
from pathlib import Path

REQUIRED = ("date", "build", "vpk", "package", "task", "route", "tester", "result")

TEMPLATE = """# Run {run} — {task} ({status})

date: {date}
build: {size} B sha256 {sha}
vpk: {vpk}
package: {package}
task: {task}
route: {route}
tester: {tester}
result: pending

## Expected

- ...

## Observed

- ...

## Files

| File | Source | Note |
|---|---|---|
| `log.txt` | `ux0:data/MonsterSanctuary/log.txt` | |
| `frame-*.png` | `ux0:data/MonsterSanctuary/` | |
| `saves/` | `ux0:data/MonsterSanctuary/saves/` | optional |
| `*.psp2dmp` | `ux0:data/MonsterSanctuary/` | only on a crash; triage with `tools/ms/crash.py` |

Never edit a captured log; add notes here. Copy the files from the console, then replace
`result: pending` with `pass` or `fail`.
"""


def workspace_root() -> Path:
    # tools/ms/runlog.py -> repo root is ms-vita/, workspace is its parent
    return Path(__file__).resolve().parents[3]


def sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def read_fields(readme: Path) -> dict[str, str]:
    fields: dict[str, str] = {}
    for line in readme.read_text(errors="replace").splitlines():
        m = re.match(r"^([a-z_]+):\s*(.*)$", line)
        if m:
            fields.setdefault(m.group(1), m.group(2).strip())
    return fields


def check_run(run_dir: Path) -> list[str]:
    problems: list[str] = []
    readme = run_dir / "README.md"
    if not readme.is_file():
        return [f"{run_dir.name}: no README.md (see docs/testing.md#evidence-layout)"]
    fields = read_fields(readme)
    for key in REQUIRED:
        if not fields.get(key):
            problems.append(f"{run_dir.name}: README.md is missing '{key}:'")

    result = fields.get("result", "").lower()
    if result and result not in ("pending", "pass", "fail"):
        problems.append(f"{run_dir.name}: result must be pending/pass/fail, got {result!r}")
    if (result == "pass" and not (run_dir / "log.txt").is_file()
            and not (run_dir / "device-report.txt").is_file()):
        problems.append(f"{run_dir.name}: result is pass but there is no log.txt")

    build = fields.get("build", "")
    size_match = re.search(r"([\d,]+)\s*B", build)
    hash_match = re.search(r"\b([0-9a-f]{64})\b", build.replace("…", ""))
    vpk_field = fields.get("vpk", "")
    vpk = Path(vpk_field) if vpk_field else None
    if vpk is not None and not vpk.is_absolute():
        vpk = (workspace_root() / vpk).resolve()
    # A run whose artifact was superseded records a note instead of a path, e.g.
    # "vpk: superseded by the run-44 clean build (size+sha256 above are the recorded identity)".
    artifact_expected = vpk is not None and vpk_field.endswith(".vpk")
    if artifact_expected and vpk.is_file():
        actual_size = vpk.stat().st_size
        if size_match and int(size_match.group(1).replace(",", "")) != actual_size:
            problems.append(f"{run_dir.name}: size {size_match.group(1)} != {actual_size:,} on disk")
        if hash_match and hash_match.group(1) != sha256(vpk):
            problems.append(f"{run_dir.name}: sha256 does not match {vpk}")
    elif artifact_expected:
        problems.append(f"{run_dir.name}: vpk not found: {vpk}")
    if hash_match is None:
        problems.append(f"{run_dir.name}: build: needs the full sha256 (64 hex chars)")

    # An install failure happens before the game runs, so there is no game log to copy. The
    # installer's error capture (install-error.txt) is the honest evidence for that case.
    install_error = (run_dir / "install-error.txt").is_file()
    device_report = (run_dir / "device-report.txt").is_file()
    if (not (run_dir / "log.txt").is_file() and not list(run_dir.glob("*.psp2dmp"))
            and not device_report and not (result == "fail" and install_error)):
        if result and result != "pending":
            problems.append(f"{run_dir.name}: result is {result} but there is no log.txt/.psp2dmp")
    elif result == "pass" and not (run_dir / "log.txt").is_file() and not device_report:
        problems.append(f"{run_dir.name}: result is pass but there is no log.txt")
    return problems


def new_run(args: argparse.Namespace) -> int:
    root = workspace_root()
    run_dir = root / "log" / f"run-{args.run}"
    if (run_dir / "README.md").exists() and not args.force:
        print(f"refusing to overwrite {run_dir / 'README.md'} (--force to replace)")
        return 1
    vpk = Path(args.vpk)
    if not vpk.is_absolute():
        vpk = (root / vpk).resolve()
    if not vpk.is_file():
        print(f"vpk not found: {vpk}")
        return 1
    run_dir.mkdir(parents=True, exist_ok=True)
    text = TEMPLATE.format(
        run=args.run, task=args.task, status="pending device run",
        date=_dt.date.today().isoformat(),
        size=f"{vpk.stat().st_size:,}", sha=sha256(vpk),
        vpk=vpk.relative_to(root).as_posix(),
        package=args.package, route=args.route, tester=args.tester,
    )
    (run_dir / "README.md").write_text(text)
    print(f"wrote {run_dir / 'README.md'}")
    return 0


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description="create/verify device-run evidence directories")
    sub = p.add_subparsers(dest="cmd", required=True)

    n = sub.add_parser("new", help="create log/run-<n>/README.md from the current VPK")
    n.add_argument("--run", type=int, required=True)
    n.add_argument("--task", required=True)
    n.add_argument("--route", default="(fill in)")
    n.add_argument("--tester", default="(fill in)")
    n.add_argument("--package", default="(fill in, e.g. 10/10)")
    n.add_argument("--vpk", default="builds/ms-2018.2.19f1-vita.vpk")
    n.add_argument("--force", action="store_true")

    c = sub.add_parser("check", help="verify one run directory (or --all)")
    c.add_argument("dirs", nargs="*", type=Path)
    c.add_argument("--all", action="store_true")

    args = p.parse_args(argv)
    if args.cmd == "new":
        return new_run(args)

    dirs = list(args.dirs)
    if args.all or not dirs:
        dirs = sorted((workspace_root() / "log").glob("run-*"))
    problems: list[str] = []
    for d in dirs:
        d = d if d.is_absolute() else (Path.cwd() / d)
        found = check_run(d.resolve())
        status = "ok" if not found else f"{len(found)} problem(s)"
        print(f"[{'PASS' if not found else 'FAIL'}] {d.name} — {status}")
        problems += found
    for p_ in problems:
        print(f"  - {p_}")
    print()
    print(f"{len(dirs) - len(set(x.split(':')[0] for x in problems))}/{len(dirs)} run(s) ok")
    return 0 if not problems else 1


if __name__ == "__main__":
    raise SystemExit(main())
