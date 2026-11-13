#!/usr/bin/env python3
"""Monster Sanctuary -> PS Vita POC pipeline.

    uv run build.py doctor
    uv run build.py setup
    uv run build.py rip
    uv run build.py project
    uv run build.py build
    uv run build.py package
    uv run build.py all

Environment overrides (all optional):
    MS_GAME         game folder           (default: <workspace>/Monster Sanctuary)
    MS_WORKSPACE    staging root          (default: the repo's parent directory)
    MS_WINE_PREFIX  Wine prefix           (default: ~/.wine-unity2018)
    MS_TARGET       Unity target version  (default: 2018.2.19f1)
"""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "tools"))

from ms import pipeline  # noqa: E402


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description="Monster Sanctuary PS Vita POC pipeline")
    p.add_argument("stage", choices=list(pipeline.DISPATCH) + ["all"],
                   help="pipeline stage to run")
    p.add_argument("--force", action="store_true", help="re-export even if the output exists")
    p.add_argument("--dry-run", action="store_true", help="print what would run, change nothing")
    p.add_argument("--backend", choices=["Mono2x", "IL2CPP"], default=None,
                   help="PSP2 scripting backend for the build stage (default: Mono2x)")
    args = p.parse_args(argv)

    if args.dry_run:
        from ms import common as C
        print("workspace :", C.workspace_root())
        print("game      :", C.game_dir())
        print("wineprefix:", C.wine_prefix())
        print("target    :", C.target_version())
        print("rip       :", C.rip_dir())
        print("project   :", C.project_dir())
        print("player    :", C.player_dir())
        print("vpk       :", C.vpk_path())
        print("stage     :", args.stage)
        return 0

    if args.backend:
        import os
        os.environ["MS_SCRIPTING_BACKEND"] = args.backend

    if args.stage == "all":
        for stage in ("setup", "rip", "project", "build", "package"):
            print(f"\n=== {stage} ===")
            if not pipeline.run(stage, force=args.force):
                print(f"\nstage {stage} failed")
                return 1
        return 0

    ok = pipeline.run(args.stage, force=args.force)
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
