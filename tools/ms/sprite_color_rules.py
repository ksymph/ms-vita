"""Sprite-colour repair for the `project` stage.

The PC runtime dump (2026-11-16) shows the serialized tk2d tints are not an AssetRipper
default: menu sprites really are 0.5, and the shipped shader applies the missing 2x
transfer (normal menu text/background 0.5 renders as #FE/#FF). The old rule rewrote those
0.5 values to white, which doubled the brightness once the shader transfer was corrected.

Keep the authored serialized colours. The 2x transfer lives in the authored shaders.
"""

from __future__ import annotations

from pathlib import Path


def _log(message: str) -> None:
    print(f"[sprite-colors] {message}")


def apply(project: Path) -> bool:
    _log("authored tk2d tints kept; shader applies the PC 2x vertex transfer")
    return True
