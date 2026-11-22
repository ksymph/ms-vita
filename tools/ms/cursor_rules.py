"""Hide the game's on-screen cursor (MS-107).

The game ships a 32x32 white arrow as ``PlayerSettings.defaultCursor`` (``Cursor.png``) and toggles
``UnityEngine.Cursor.visible`` as an **input-mode flag**. On the Vita there is no system cursor, so
Unity draws that default texture as a software cursor at the pointer position — which is directly
under the player's finger when using the touchscreen.

Do not change ``Cursor.visible``: the game uses it as a mode flag. ``MapMenu`` and
``BuffInfoOverlay`` enable mouse edge-scrolling only while it is true, and ``InputEntry`` clears it
on pad input. Forcing it false would silently disable touch edge-scrolling.

The targeted fix is to replace the default-cursor **texture** with a fully transparent 32x32 image.
The engine still draws a cursor, but it has nothing visible to sample, while ``Cursor.visible``,
hover, clicks and edge-scrolling are untouched.

The cursor asset is referenced only by ``PlayerSettings.defaultCursor`` (checked against the rip),
so replacing its pixels cannot affect any sprite or UI.
"""

from __future__ import annotations

import struct
import zlib
from pathlib import Path

from . import common as C
from .splash_rules import _read_png

CURSOR_PNG = "Assets/Texture2D/Cursor.png"
SIZE = 32

_SIG = b"\x89PNG\r\n\x1a\n"


def _chunk(kind: bytes, payload: bytes) -> bytes:
    return (struct.pack(">I", len(payload)) + kind + payload
            + struct.pack(">I", zlib.crc32(kind + payload) & 0xFFFFFFFF))


def _transparent_png() -> bytes:
    raw = bytearray()
    for _ in range(SIZE):
        raw.append(0)                 # filter None
        raw += b"\x00" * (SIZE * 4)   # RGBA, all zero = transparent
    header = struct.pack(">IIBBBBB", SIZE, SIZE, 8, 6, 0, 0, 0)
    return (_SIG + _chunk(b"IHDR", header)
            + _chunk(b"IDAT", zlib.compress(bytes(raw), 9))
            + _chunk(b"IEND", b""))


def _is_transparent(path: Path) -> bool:
    try:
        width, height, px = _read_png(path)
    except (OSError, ValueError, zlib.error):
        return False
    if (width, height) != (SIZE, SIZE):
        return False
    return all(px[i] == 0 for i in range(3, len(px), 4))


def apply(project: Path) -> bool:
    path = project / CURSOR_PNG
    if not path.is_file():
        print(f"[cursor] {CURSOR_PNG} missing; cannot hide the default cursor")
        return False
    if _is_transparent(path):
        print("[cursor] default cursor already transparent, skipped")
        return True
    old = path.stat().st_size
    path.write_bytes(_transparent_png())
    print(f"[cursor] default cursor -> transparent {SIZE}x{SIZE} "
          f"({old:,} B -> {path.stat().st_size:,} B; Cursor.visible untouched)")
    return True


def verify(project: Path | None = None) -> tuple[bool, str]:
    """Package gate: the shipped default cursor must be fully transparent."""
    path = Path(project or C.project_dir()) / CURSOR_PNG
    if not path.is_file():
        return False, f"missing {CURSOR_PNG}"
    if not _is_transparent(path):
        return False, "default cursor still has visible pixels"
    return True, f"transparent {SIZE}x{SIZE} default cursor"
