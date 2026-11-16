"""Sprite-colour repair for the `project` stage.

The PC runtime dump (2026-11-16) shows the serialized tk2d tints are not an AssetRipper
default: menu sprites really are 0.5, and the recovered PC shader applies the missing
transfer (normal menu text/background 0.5 renders as #FE/#FF). The old rule rewrote those
0.5 values to white, which doubled the brightness once the shader transfer was corrected.

Keep the authored serialized colours. The transfer lives in the authored shaders; it is
not a plain 2x but the PC fragment's `min(tint, 0.5) * 2` base plus the `max(tint - 0.5, 0)`
highlight blend toward white.
"""

from __future__ import annotations

from pathlib import Path


def _log(message: str) -> None:
    print(f"[sprite-colors] {message}")


def apply(project: Path) -> bool:
    _log("authored tk2d tints kept; shader applies the PC base/highlight transfer")
    return True
