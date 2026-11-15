#!/usr/bin/env python3
"""Filter Unity's editor log stream so a gameplay build's phases stay visible.

Unity 2018.2 emits one warning *with a stack trace* per object while packing scenes; on this
project that produced multi-gigabyte editor logs and dominated wall time (see
`docs/build-process.md` §3). The normal build therefore sends the log to `NUL`. When
something needs diagnosing, `MS_BUILD_LOG_FILTER=1` streams the log here instead: matching
lines are written through, the noise is counted and dropped, so the file stays small.

Special handling:
* the first `MS_BUILD_LOG_RAW` lines after `Building Player` are echoed raw;
* the first few `tk2dRuntime` stack traces echo the preceding raw lines (the message is the
  part that usually gets filtered);
* repetitive "is missing" messages are counted and sampled instead of flooded.
"""

from __future__ import annotations

import os
import re
import sys
from collections import deque

KEEP = re.compile(
    r"error|exception|fatal|failed|failure|warning CS|Shader error|"
    r"il2cpp|UnityLinker|linking|strip|stripping|"
    r"building|build (?:completed|target|player|report)|BuildPlayer|"
    r"compil|compress|archive|"
    r"psp2|playstation|vita|edata|self|suprx|"
    r"scene|level[0-9]|asset bundle|total|exiting|finished|"
    r"destroy|missing|permitted|OnDestroy",
    re.IGNORECASE,
)

# Noise that matches KEEP but is per-asset spam, including the tail of the per-object warning
# stack traces (they contain `buildslave\unity\build\...`).
DROP = re.compile(
    r"ReadObjectThreaded|deprecated|obsolete|m_ObjectHideFlags|"
    r"buildslave|Filename:|^\s*\(at |^\s*at [A-Za-z]:\\|Line: \d+",
    re.IGNORECASE,
)

MISSING = re.compile(r"is missing|The referenced script", re.IGNORECASE)
CONTEXT = os.environ.get("MS_BUILD_LOG_CONTEXT", "tk2dRuntime")
CONTEXT_BLOCKS = 5
RAW_LINES = int(os.environ.get("MS_BUILD_LOG_RAW", "300"))
OUTPUT_CAP = int(os.environ.get("MS_BUILD_LOG_CAP", "60000"))


def main() -> int:
    total = 0
    printed = 0
    kept = 0
    context_dumps = 0
    missing_count = 0
    recent: deque[str] = deque(maxlen=25)
    raw_budget = 0

    def emit(text: str) -> None:
        nonlocal printed
        if printed < OUTPUT_CAP:
            print(text, flush=True)
            printed += 1

    for raw in sys.stdin:
        total += 1
        line = raw.rstrip("\n")

        if "Building Player" in line:
            raw_budget = RAW_LINES
        if raw_budget > 0:
            emit("[raw] " + line[:500])
            raw_budget -= 1

        if CONTEXT and CONTEXT in line and context_dumps < CONTEXT_BLOCKS:
            context_dumps += 1
            emit(f"[context] --- raw lines before {CONTEXT!r} occurrence {context_dumps} ---")
            for previous in recent:
                emit("[context] " + previous[:500])
            emit("[context] --- end ---")

        if MISSING.search(line):
            missing_count += 1
            if missing_count <= 40 or missing_count % 20000 == 0:
                emit(f"[missing #{missing_count}] " + line[:300])
        elif not DROP.search(line) and KEEP.search(line):
            kept += 1
            emit(line[:500])

        recent.append(line)

    emit(f"[filter] kept={kept} missing={missing_count} total={total} "
         f"context={context_dumps} printed={printed}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
