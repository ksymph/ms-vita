"""LiveArea and param.sfo assets for the Vita bubble (MS-109).

Everything here is package-time only: copy the operator's PNGs into the player's `sce_sys`, keep
the shipped `template.xml` (UTF-8 BOM intact), and patch the SFO strings in place. The seam between
the in-game `PORT_VERSION` footer and the bubble metadata is documented in build-process.md.
"""

from __future__ import annotations

import re
import struct
from pathlib import Path

from . import common as C

ART = Path(__file__).resolve().parents[2] / "livearea"

TITLE = "Monster Sanctuary"
STITLE = "Monster Sanctuary"
TITLE_ID = "MSVT00001"
CONTENT_ID = f"IV0000-{TITLE_ID}_00-0123456789ABCDEF"

EXPECTED_SIZES = {
    ("icon0.png",): (128, 128),
    ("pic0.png",): (960, 544),
    ("livearea", "contents", "bg0.png"): (840, 500),
    ("livearea", "contents", "default_gate.png"): (280, 158),
}
# The artist named the bubble icon `icon.png`; `icon0.png` is the SFO-mandated name.
ICON_SOURCES = ("icon0.png", "icon.png")


def _log(msg: str) -> None:
    print(f"[livearea] {msg}")


def _png_size(path: Path) -> tuple[int, int]:
    head = path.read_bytes()[:29]
    if head[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError(f"{path}: not a PNG")
    return struct.unpack_from(">II", head, 16)


def _patch_sfo(path: Path, fields: dict[str, str]) -> None:
    """Patch fixed-width SFO strings in place; fail rather than overflow a field."""
    data = bytearray(path.read_bytes())
    if data[:4] != b"\x00PSF":
        raise ValueError(f"{path}: not a param.sfo")
    key_table, data_table, count = struct.unpack_from("<III", data, 8)
    changed = []
    for i in range(count):
        off = 20 + i * 16
        key_off, fmt = struct.unpack_from("<HH", data, off)
        length, max_len, data_off = struct.unpack_from("<III", data, off + 4)
        name = data[key_table + key_off:data.index(b"\0", key_table + key_off)].decode("ascii", "replace")
        if name not in fields or fmt != 0x0204:
            continue
        value = fields[name].encode("utf-8") + b"\0"
        if len(value) > max_len:
            raise ValueError(f"{name}: '{fields[name]}' needs {len(value)} B, field holds {max_len}")
        pos = data_table + data_off
        data[pos:pos + len(value)] = value
        struct.pack_into("<I", data, off + 4, len(value))
        changed.append(f"{name}={fields[name]}")
    missing = set(fields) - {c.split("=")[0] for c in changed}
    if missing:
        raise ValueError(f"param.sfo has no string fields {sorted(missing)}")
    path.write_bytes(data)
    _log("param.sfo: " + ", ".join(changed))


def apply(player: Path) -> bool:
    if not ART.is_dir():
        _log(f"no {ART}; leaving sce_sys at Unity defaults")
        return True

    sce = player / "sce_sys"
    contents = sce / "livearea" / "contents"
    if not sce.is_dir() or not contents.is_dir():
        _log(f"{player} has no sce_sys/livearea/contents")
        return False

    sources = {
        "icon0.png": next((ART / n for n in ICON_SOURCES if (ART / n).is_file()), None),
        "pic0.png": ART / "pic0.png",
        "livearea/contents/bg0.png": ART / "bg0.png",
        "livearea/contents/default_gate.png": ART / "default_gate.png",
    }
    for dest, src in sources.items():
        if src is None or not src.is_file():
            _log(f"missing art for {dest}")
            return False
        expected = next(v for k, v in EXPECTED_SIZES.items() if "/".join(k) == dest)
        if _png_size(src) != expected:
            _log(f"{src.name}: expected {expected[0]}x{expected[1]}, got {_png_size(src)}")
            return False

    for dest, src in sources.items():
        target = sce / dest
        if src.resolve() != target.resolve():
            target.write_bytes(src.read_bytes())
        _log(f"{dest} <- {src.name}")

    # The shipped template already references bg0.png and default_gate.png and carries the
    # required UTF-8 BOM; keep it verbatim. If a future rip drops it, restore the minimal form.
    template = contents / "template.xml"
    if not template.is_file():
        template.write_bytes(
            b"\xef\xbb\xbf<?xml version='1.0' encoding='utf-8'?>\n"
            b"<livearea style='a1' format-ver='01.03' content-rev='1'>\n"
            b"\t<livearea-background><image>bg0.png</image></livearea-background>\n"
            b"\t<gate><startup-image>default_gate.png</startup-image></gate>\n"
            b"</livearea>\n")

    sfo = sce / "param.sfo"
    if not sfo.is_file():
        _log(f"missing {sfo}")
        return False
    _patch_sfo(sfo, {
        "TITLE": TITLE,
        "STITLE": STITLE,
        "TITLE_ID": TITLE_ID,
        "CONTENT_ID": CONTENT_ID,
    })
    return True


def verify(player: Path) -> list[tuple[str, bool, str]]:
    """Two gates: the shipped assets and the bubble metadata."""
    sce = player / "sce_sys"
    problems = []
    for parts, expected in EXPECTED_SIZES.items():
        path = sce.joinpath(*parts)
        if not path.is_file() or _png_size(path) != expected:
            problems.append(f"{'/'.join(parts)}={'missing' if not path.is_file() else _png_size(path)}")
    template = sce / "livearea" / "contents" / "template.xml"
    text = template.read_bytes() if template.is_file() else b""
    if not text.startswith(b"\xef\xbb\xbf") or b"bg0.png" not in text or b"default_gate.png" not in text:
        problems.append("template.xml missing/BOM/references")

    sfo = sce / "param.sfo"
    if not sfo.is_file():
        fields: dict[str, object] = {}
    else:
        # Reuse package.read_sfo lazily to avoid a circular import at module load.
        from . import package
        fields = package.read_sfo(sfo)
    meta_problems = []
    for key, want in (("TITLE", TITLE), ("STITLE", STITLE),
                      ("TITLE_ID", TITLE_ID), ("CONTENT_ID", CONTENT_ID)):
        if fields.get(key) != want:
            meta_problems.append(f"{key}={fields.get(key)!r}")

    return [
        ("LiveArea assets", not problems,
         "icon0/pic0/bg0/gate + template.xml correct" if not problems else ", ".join(problems)),
        ("param.sfo metadata", not meta_problems,
         f"{TITLE_ID}, {TITLE!r}" if not meta_problems else ", ".join(meta_problems)),
    ]
