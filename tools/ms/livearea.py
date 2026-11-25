"""LiveArea and param.sfo assets for the Vita bubble (MS-109).

Everything here is package-time only: copy the operator's PNGs into the player's `sce_sys`, install
the authored `assets/livearea/template.xml` (UTF-8 BOM intact), and patch the SFO strings in place. The
seam between the in-game `PORT_VERSION` footer and the bubble metadata is documented in
build-process.md.
"""

from __future__ import annotations

import re
import struct
from pathlib import Path

from . import common as C

ART = Path(__file__).resolve().parents[2] / "assets" / "livearea"

TITLE = "Monster Sanctuary"
STITLE = "Monster Sanctuary"
TITLE_ID = "MSVT00001"
CONTENT_ID = f"IV0000-{TITLE_ID}_00-0123456789ABCDEF"

# ATTRIBUTE2 bit 0x0C requests the Vita's enlarged memory mode (+109 MiB). The PC game ships ~80 MB
# of textures plus HEVAG audio and a few thousand tk2d meshes; runs 68/69/72 crashed in IL2CPP's
# liveness re-mark loop at 72-73 MB allocated, consistent with a realloc returning null. The old
# downgrade plan called for +109 MB but Unity 2018.2 cannot set it from PlayerSettings, so patch the
# SFO at package time. 0x04 = +29 MiB, 0x08 = +77 MiB, 0x0C = +109 MiB.
ATTRIBUTE2_MEMORY = 0x0C

# ad0 is gate-less: a single liveitem is the launch button. Its frame covers card x 0..840,
# y 86..500. The operator asked for a 360x175 button with top at card y=250 and right edge at x=840,
# i.e. left=480. With the default origin (background centre = (420,250)) and +y down, that is:
#   x = 480 + 360/2 - 420 = 240
#   y = 293 - (250 + 175/2) = -44.5 -> -45  (origin='frame', +y up)
# Runs 64/65 bracketed the answer: y=+88 rendered too high, y=-88 too low, so the reference is the
# ad0 frame centre (card 420,293) rather than the card centre (420,250). This is also the form
# LiveAreaDesigner exports. With origin=frame and +y up, y=-45 puts the top edge at card y=250.
LIVEAREA_STYLE = "ad0"
BUTTON_X, BUTTON_Y, BUTTON_W, BUTTON_H = 240, -45, 360, 175

# (width, height, max bytes). Sony's installer (0x8010113D on a bad VPK) requires every LiveArea
# PNG to be **8-bit indexed** (color type 3, no interlace), and enforces a per-asset byte cap.
# RGBA/truecolor images fail VPK promotion for the SYSTEM images (icon0/pic0/bg0, 0x8010113D on
# run 60). Live-item art is different: the working PaperBoat/illusia VPKs ship RGBA or indexed art
# with partial alpha. Converting our button to indexed flattened the anti-aliased edges onto the
# reserved green transparent palette entry, which Vita drew as opaque green (run 64), so the button
# is kept as the artist's RGBA PNG.
RGBA_OK = {"button.png"}
EXPECTED = {
    "icon0.png": (128, 128, 128 * 1024),
    "pic0.png": (960, 544, 256 * 1024),
    "bg0.png": (840, 500, 128 * 1024),
    "button.png": (BUTTON_W, BUTTON_H, 420 * 1024),
}
DEST = {
    "icon0.png": ("icon0.png",),
    "pic0.png": ("pic0.png",),
    "bg0.png": ("livearea", "contents", "bg0.png"),
    "button.png": ("livearea", "contents", "button.png"),
}
# The artist named the bubble icon `icon.png`; `icon0.png` is the SFO-mandated name.
ICON_SOURCES = ("icon0.png", "icon.png")


def _log(msg: str) -> None:
    print(f"[livearea] {msg}")


def _png_info(path: Path) -> tuple[int, int, int, int, int, int]:
    """(width, height, bit depth, color type, interlace, file bytes)."""
    head = path.read_bytes()[:29]
    if head[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError(f"{path}: not a PNG")
    w, h, depth, color, _comp, _filter, interlace = struct.unpack_from(">IIBBBBB", head, 16)
    return w, h, depth, color, interlace, path.stat().st_size


def _check_art(name: str, path: Path) -> bool:
    ew, eh, cap = EXPECTED[name]
    w, h, depth, color, interlace, size = _png_info(path)
    colors = (3, 6) if name in RGBA_OK else (3,)
    if (w, h, depth, interlace) != (ew, eh, 8, 0) or color not in colors:
        _log(f"{name}: expected {ew}xeh 8-bit "
             + ("indexed/RGBA" if name in RGBA_OK else "indexed (color type 3)")
             + f", no interlace; got {w}x{h} depth={depth} color={color} interlace={interlace}")
        return False
    if size > cap:
        _log(f"{name}: {size:,} B exceeds the {cap:,} B LiveArea cap")
        return False
    return True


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



def _patch_sfo_int(path: Path, fields: dict[str, int]) -> None:
    """Patch 32-bit SFO integers in place (fmt 0x0404); fail if a key is absent."""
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
        if name not in fields or fmt != 0x0404:
            continue
        if length != 4 or max_len != 4:
            raise ValueError(f"{name}: expected a 4-byte integer field, got {length}/{max_len}")
        pos = data_table + data_off
        struct.pack_into("<I", data, pos, fields[name] & 0xFFFFFFFF)
        changed.append(f"{name}=0x{fields[name]:02X}")
    missing = set(fields) - {c.split("=")[0] for c in changed}
    if missing:
        raise ValueError(f"param.sfo has no integer fields {sorted(missing)}")
    path.write_bytes(data)
    _log("param.sfo: " + ", ".join(changed))


def _set_template_style(path: Path, style: str) -> None:
    """Patch only the livearea style attribute; keep the BOM, CRLF and everything else."""
    data = path.read_bytes()
    m = re.search(rb"(<livearea\s+style=['\"])([^'\"]+)(['\"])", data)
    if not m:
        raise ValueError(f"{path}: no livearea style attribute")
    if m.group(2).decode("ascii") == style:
        return
    path.write_bytes(data[:m.start(2)] + style.encode("ascii") + data[m.end(2):])
    _log(f"template.xml style -> {style}")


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
        "bg0.png": ART / "bg0.png",
        "button.png": ART / "button.png",
    }
    for name, src in sources.items():
        if src is None or not src.is_file():
            _log(f"missing art for {name}")
            return False
        if not _check_art(name, src):
            return False

    for name, src in sources.items():
        dest = "/".join(DEST[name])
        target = sce / dest
        if src.resolve() != target.resolve():
            target.write_bytes(src.read_bytes())
        _log(f"{dest} <- {src.name}")

    # The authored template is the single source for the gate-less liveitem layout; it already
    # carries the BOM and CRLF. Fall back to the shipped template + style patch only if missing.
    template = contents / "template.xml"
    authored = ART / "template.xml"
    if authored.is_file():
        template.write_bytes(authored.read_bytes())
        _log("template.xml <- authored ad0 liveitem layout")
    else:
        if not template.is_file():
            raise ValueError("no template.xml in the player and none authored in livearea/")
        _set_template_style(template, LIVEAREA_STYLE)
    # The native gate image is not used by ad0; drop any copy left by an earlier package.
    (contents / "default_gate.png").unlink(missing_ok=True)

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
    _patch_sfo_int(sfo, {"ATTRIBUTE2": ATTRIBUTE2_MEMORY})
    return True


def verify(player: Path) -> list[tuple[str, bool, str]]:
    """Two gates: the shipped assets and the bubble metadata."""
    sce = player / "sce_sys"
    problems = []
    for name, parts in DEST.items():
        path = sce.joinpath(*parts)
        if not path.is_file():
            problems.append(f"{name}=missing")
            continue
        try:
            if not _check_art(name, path):
                problems.append(f"{name}=bad format/size")
        except ValueError as exc:
            problems.append(str(exc))
    template = sce / "livearea" / "contents" / "template.xml"
    text = template.read_bytes() if template.is_file() else b""
    want_image = (f"<image x='{BUTTON_X}' y='{BUTTON_Y}' width='{BUTTON_W}' "
                  f"height='{BUTTON_H}' origin='frame'>button.png</image>").encode()
    if (not text.startswith(b"\xef\xbb\xbf") or b"bg0.png" not in text
            or want_image not in text or b"<target>psla:eboot</target>" not in text
            or b"<gate>" in text
            or (f"style='{LIVEAREA_STYLE}'".encode() not in text
                and f'style="{LIVEAREA_STYLE}"'.encode() not in text)):
        problems.append("template.xml missing/BOM/ad0 layout/button/target")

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
    if fields.get("ATTRIBUTE2") != ATTRIBUTE2_MEMORY:
        meta_problems.append(f"ATTRIBUTE2=0x{fields.get('ATTRIBUTE2')} (want 0x{ATTRIBUTE2_MEMORY:02X}, +109 MB)")

    return [
        ("LiveArea assets", not problems,
         "icon0/pic0/bg0/button + ad0 template correct" if not problems else ", ".join(problems)),
        ("param.sfo metadata", not meta_problems,
         f"{TITLE_ID}, {TITLE!r}, ATTRIBUTE2=0x{ATTRIBUTE2_MEMORY:02X} (+109 MB)"
         if not meta_problems else ", ".join(meta_problems)),
    ]
