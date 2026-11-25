"""Extract tk2d glyph sprites from the UI atlas for the Vita glyph art pass (MS-106).

Reads the `spriteDefinitions` in the rip's `Assets/GameObject/UI.prefab` and crops each
sprite from its atlas texture using the serialized UVs. Output is generated reference
material under `out/host/glyph-reference/` (never committed):

    index.html                 per-family tables with labelled, enlarged glyphs
    manifest.json              sprite name -> UV rect / pixel rect / sizes
    contact-<family>.png       unlabelled grid, handy for quick visual comparison
    glyphs/<name>.png          one nearest-neighbour enlarged PNG per sprite
    atlas0_23.png              copy of the source atlas

No Pillow: PNG decode/encode is stdlib-only so the tool runs in the sandbox and on the
host identically. Run with:

    cd ms-vita && python3 tools/ms/glyphs.py
"""

from __future__ import annotations

import argparse
import json
import math
import re
import struct
import zlib
from pathlib import Path

if __package__ in (None, ""):  # allow `python3 tools/ms/glyphs.py`
    import sys
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    from ms import common as C
else:
    from . import common as C

COLLECTION_PREFAB = "Assets/GameObject/UI.prefab"
ATLAS_PNG = "atlas0_23.png"

PLAYSTATION = (
    "ButtonCross", "ButtonCircle", "ButtonSquare", "ButtonTriangle",
    "ButtonL1", "ButtonL2", "ButtonR1", "ButtonR2", "ButtonOptions", "ButtonShare",
)
XBOX = (
    "ButtonA", "ButtonB", "ButtonX", "ButtonY", "ButtonLB", "ButtonRB", "ButtonLT", "ButtonRT",
    "ButtonMenu", "ButtonView", "ButtonMenuXboxOne", "ButtonViewXboxOne",
    "ButtonAXboxOne", "ButtonBXboxOne", "ButtonXXboxOne", "ButtonYXboxOne",
)
SWITCH = (
    "ButtonASwitch", "ButtonBSwitch", "ButtonXSwitch", "ButtonYSwitch",
    "ButtonL", "ButtonR", "ButtonZL", "ButtonZR", "ButtonPlus", "ButtonMinus",
)
OTHER_BUTTONS = ("ButtonKeyboard", "ButtonNeutral", "ButtonBack", "ButtonStart", "ButtonTouchpad")

FAMILIES = (
    ("playstation", PLAYSTATION),
    ("xbox", XBOX),
    ("switch", SWITCH),
    ("other-buttons", OTHER_BUTTONS),
)

_NUM = r"[-+\d.eE]+"
_VEC = re.compile(r"\{x: (" + _NUM + r"), y: (" + _NUM + r")(?:, z: " + _NUM + r")?\}")


# --------------------------------------------------------------------------------------
# Minimal PNG reader/writer (8-bit RGB/RGBA, non-interlaced — what AssetRipper writes)
# --------------------------------------------------------------------------------------

def read_png(path: Path) -> tuple[int, int, list[bytearray]]:
    data = path.read_bytes()
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError(f"{path}: not a PNG")
    pos, idat = 8, []
    width = height = color = depth = interlace = None
    while pos < len(data):
        length = struct.unpack_from(">I", data, pos)[0]
        kind = data[pos + 4:pos + 8]
        chunk = data[pos + 8:pos + 8 + length]
        if kind == b"IHDR":
            width, height, depth, color, _, _, interlace = struct.unpack(">IIBBBBB", chunk)
        elif kind == b"IDAT":
            idat.append(chunk)
        elif kind == b"IEND":
            break
        pos += 12 + length
    if depth != 8 or color not in (2, 6) or interlace:
        raise ValueError(f"{path}: unsupported PNG depth={depth} color={color} interlace={interlace}")
    channels = 3 if color == 2 else 4
    raw = zlib.decompress(b"".join(idat))
    stride = width * channels
    rows: list[bytearray] = []
    prev = bytearray(stride)
    p = 0
    for _ in range(height):
        filt = raw[p]
        p += 1
        line = bytearray(raw[p:p + stride])
        p += stride
        if filt == 1:
            for i in range(channels, stride):
                line[i] = (line[i] + line[i - channels]) & 255
        elif filt == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 255
        elif filt == 3:
            for i in range(stride):
                a = line[i - channels] if i >= channels else 0
                line[i] = (line[i] + ((a + prev[i]) >> 1)) & 255
        elif filt == 4:
            for i in range(stride):
                a = line[i - channels] if i >= channels else 0
                b = prev[i]
                c = prev[i - channels] if i >= channels else 0
                pp = a + b - c
                pa, pb, pc = abs(pp - a), abs(pp - b), abs(pp - c)
                pr = a if pa <= pb and pa <= pc else (b if pb <= pc else c)
                line[i] = (line[i] + pr) & 255
        elif filt != 0:
            raise ValueError(f"{path}: unknown PNG filter {filt}")
        if channels == 3:
            rgba = bytearray()
            for i in range(0, stride, 3):
                rgba += line[i:i + 3] + b"\xff"
            line = rgba
        rows.append(line)
        prev = line if channels == 4 else line  # prev is RGBA after the conversion above
    return width, height, rows


def write_png(path: Path, width: int, height: int, rows: list[bytearray]) -> None:
    def chunk(kind: bytes, payload: bytes) -> bytes:
        return (struct.pack(">I", len(payload)) + kind + payload
                + struct.pack(">I", zlib.crc32(kind + payload) & 0xFFFFFFFF))

    raw = bytearray()
    for row in rows:
        raw.append(0)          # filter: none
        raw += row
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))
        + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
        + chunk(b"IEND", b""))


def blank(width: int, height: int) -> list[bytearray]:
    return [bytearray(width * 4) for _ in range(height)]


# --------------------------------------------------------------------------------------
# Sprite collection parsing
# --------------------------------------------------------------------------------------

def _vecs(block: str, field: str, count: int) -> list[tuple[float, float]]:
    m = re.search(r"^    " + field + r":\n((?:    - \{[^\n]+\}\n)+)", block, re.M)
    if not m:
        return []
    found = _VEC.findall(m.group(1))[:count]
    return [(float(x), float(y)) for x, y in found]


def parse_sprite_definitions(prefab: Path) -> dict[str, dict]:
    text = prefab.read_text(errors="replace")
    marker = re.search(r"^  spriteDefinitions:\n", text, re.M)
    if not marker:
        raise ValueError(f"{prefab}: no spriteDefinitions list")
    body = text[marker.end():]
    body = body.split("\n  premultipliedAlpha:")[0]
    entries = re.split(r"(?m)^  - DarkShiftLink:", body)[1:]
    out: dict[str, dict] = {}
    for entry in entries:
        name_m = re.search(r"^    name: (.+)$", entry, re.M)
        uvs = _vecs(entry, "uvs", 4)
        bounds = _vecs(entry, "boundsData", 2)
        untrimmed = _vecs(entry, "untrimmedBoundsData", 2)
        if not name_m or len(uvs) != 4 or len(bounds) != 2 or len(untrimmed) != 2:
            continue
        name = name_m.group(1).strip()
        out[name] = {
            "uvs": uvs,
            "bounds": bounds,
            "untrimmed": untrimmed,
            "trimmed_size": [round(bounds[1][0] - bounds[0][0], 4),
                             round(bounds[1][1] - bounds[0][1], 4)],
            "untrimmed_size": [round(untrimmed[1][0] - untrimmed[0][0], 4),
                               round(untrimmed[1][1] - untrimmed[0][1], 4)],
            "sourceTextureGUID": (re.search(r"^    sourceTextureGUID: (\w+)$", entry, re.M) or [None, ""])[1],
            "flipped": (re.search(r"^    flipped: (\d+)$", entry, re.M) or [None, "0"])[1] == "1",
        }
    if not out:
        raise ValueError(f"{prefab}: parsed no sprite definitions")
    return out


def collection_texture_guid(rip_project: Path) -> str:
    """Read the atlas GUID from the collection's `textures:` list.

    AssetRipper assigns fresh GUIDs to exported assets on every run, so the value cannot be
    a module constant.
    """
    prefab = rip_project / COLLECTION_PREFAB
    m = re.search(
        r"(?m)^  textures:\n  - \{fileID: 2800000, guid: ([0-9a-f]{32}), type: 3\}",
        prefab.read_text(errors="replace"))
    if not m:
        raise ValueError(f"{prefab}: no tk2d collection texture reference")
    return m.group(1)


def atlas_path(rip_project: Path) -> Path:
    meta = rip_project / "Assets" / "Texture2D" / (ATLAS_PNG + ".meta")
    guid = collection_texture_guid(rip_project)
    if not meta.is_file() or guid not in meta.read_text():
        raise ValueError(f"{meta}: expected the UI atlas GUID {guid}")
    path = meta.with_suffix("")
    if not path.is_file():
        raise ValueError(f"{path}: missing atlas")
    return path


def pixel_rect(uvs: list[tuple[float, float]], width: int, height: int) -> tuple[int, int, int, int]:
    """UV (origin bottom-left) to an inclusive pixel rect in PNG space (origin top-left)."""
    us = [u for u, _ in uvs]
    vs = [v for _, v in uvs]
    x0 = max(0, round(min(us) * width))
    x1 = min(width - 1, round(max(us) * width) - 1)
    y0 = max(0, round((1 - max(vs)) * height))
    y1 = min(height - 1, round((1 - min(vs)) * height) - 1)
    return x0, y0, x1, y1


# --------------------------------------------------------------------------------------
# Output
# --------------------------------------------------------------------------------------

def unrotate(crop: tuple[int, int, list[bytearray]]) -> tuple[int, int, list[bytearray]]:
    """Undo tk2d's 90-degree atlas packing (`flipped: 1`) so the glyph reads upright.

    Verified against `ButtonL1`: the UV mapping puts quad-x along V and quad-y along U, so the
    upright image is the crop rotated clockwise then flipped vertically.
    """
    cw, ch, rows = crop
    out = blank(ch, cw)
    for ox in range(ch):
        for oy in range(cw):
            sx, sy = cw - 1 - oy, ch - 1 - ox
            out[oy][ox * 4:ox * 4 + 4] = rows[sy][sx * 4:sx * 4 + 4]
    return ch, cw, out


def crop_scaled(rows: list[bytearray], rect: tuple[int, int, int, int], scale: int) -> tuple[int, int, list[bytearray]]:
    x0, y0, x1, y1 = rect
    sw, sh = x1 - x0 + 1, y1 - y0 + 1
    out = blank(sw * scale, sh * scale)
    for oy in range(sh * scale):
        src = rows[y0 + oy // scale]
        dst = out[oy]
        for ox in range(sw * scale):
            s = (x0 + ox // scale) * 4
            dst[ox * 4:ox * 4 + 4] = src[s:s + 4]
    return sw * scale, sh * scale, out


def paste(canvas: list[bytearray], image: tuple[int, int, list[bytearray]], x: int, y: int,
          cw: int) -> None:
    iw, ih, rows = image
    for dy in range(ih):
        if 0 <= y + dy < len(canvas):
            row = canvas[y + dy]
            src = rows[dy]
            for dx in range(iw):
                px = x + dx
                if 0 <= px < cw:
                    row[px * 4:px * 4 + 4] = src[dx * 4:dx * 4 + 4]


def checker(canvas: list[bytearray]) -> None:
    """Faint checkerboard behind transparent glyphs so shapes are visible."""
    for y, row in enumerate(canvas):
        for x in range(len(row) // 4):
            if row[x * 4 + 3] == 0 and ((x // 8) + (y // 8)) % 2:
                row[x * 4:x * 4 + 4] = b"\x30\x30\x30\xff"


def contact_sheet(images: list[tuple[str, tuple[int, int, list[bytearray]]]], scale: int) -> tuple[int, int, list[bytearray]]:
    cell = 22 * scale
    cols = 8
    rows_n = max(1, math.ceil(len(images) / cols))
    canvas = blank(cols * cell, rows_n * cell)
    for i, (_name, img) in enumerate(images):
        cx, cy = (i % cols) * cell, (i // cols) * cell
        iw, ih, _ = img
        paste(canvas, img, cx + (cell - iw) // 2, cy + (cell - ih) // 2, cols * cell)
    checker(canvas)
    return cols * cell, rows_n * cell, canvas


def dump(out: Path, scale: int) -> int:
    project = C.rip_project_dir()
    atlas = atlas_path(project)
    collection_guid = collection_texture_guid(project)
    sprites = parse_sprite_definitions(project / COLLECTION_PREFAB)
    aw, ah, arows = read_png(atlas)

    glyph_dir = out / "glyphs"
    glyph_dir.mkdir(parents=True, exist_ok=True)
    (out / atlas.name).write_bytes(atlas.read_bytes())

    manifest: dict[str, dict] = {
        "source": {
            "prefab": str(project / COLLECTION_PREFAB),
            "atlas": str(atlas),
            "atlas_size": [aw, ah],
            "collection_guid": collection_guid,
            "uv_origin": "bottom-left; crop converts to PNG top-left",
            "scale": scale,
        },
        "sprites": {},
    }
    images: dict[str, tuple[str, tuple[int, int, list[bytearray]]]] = {}
    for name, info in sorted(sprites.items()):
        rect = pixel_rect(info["uvs"], aw, ah)
        info["pixel_rect_xyxy"] = list(rect)
        info["pixel_size"] = [rect[2] - rect[0] + 1, rect[3] - rect[1] + 1]
        manifest["sprites"][name] = info
        img = crop_scaled(arows, rect, scale)
        if info["flipped"]:
            info["atlas_pixel_size"] = info["pixel_size"]
            img = unrotate(crop_scaled(arows, rect, 1))
            if scale != 1:
                img = crop_scaled(img[2], (0, 0, img[0] - 1, img[1] - 1), scale)
            info["pixel_size"] = [img[0] // scale, img[1] // scale]
            info["unrotated_from"] = "flipped:1 (90 degrees in the atlas)"
        images[name] = img
        write_png(glyph_dir / f"{name}.png", *img)

    (out / "manifest.json").write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n")

    # Per-family grids and a labelled HTML index; the HTML is the handoff for the artist.
    for family, names in FAMILIES:
        chosen = [(n, images[n]) for n in names if n in images]
        if chosen:
            write_png(out / f"contact-{family}.png", *contact_sheet(chosen, scale))
    all_buttons = [(n, im) for n, im in sorted(images.items()) if n.startswith("Button")]
    write_png(out / "contact-buttons.png", *contact_sheet(all_buttons, scale))

    def table(names: list[str]) -> str:
        rows = []
        for n in names:
            if n not in images:
                continue
            info = manifest["sprites"][n]
            rows.append(
                "<tr><td><code>" + n + "</code></td>"
                + "<td><img src='glyphs/" + n + ".png'></td>"
                + "<td>" + "×".join(str(v) for v in info["untrimmed_size"]) + "</td>"
                + "<td>" + str(info["pixel_rect_xyxy"]) + "</td></tr>")
        return ("<table><tr><th>Sprite name</th><th>Glyph</th><th>Untrimmed px</th>"
                "<th>Atlas rect x0,y0,x1,y1</th></tr>" + "".join(rows) + "</table>")

    html = ["<!doctype html><meta charset='utf-8'><title>Vita glyph reference (MS-106)</title>",
            "<style>body{background:#161616;color:#eee;font:13px sans-serif;margin:20px}"
            "table{border-collapse:collapse;margin-bottom:28px}td,th{border:1px solid #444;"
            "padding:4px 8px;vertical-align:middle}img{image-rendering:pixelated;"
            "background:repeating-conic-gradient(#333 0% 25%,#222 0% 50%) 50%/16px 16px}"
            "code{color:#9cf}</style>",
            "<h1>Vita glyph reference — MS-106</h1>",
            "<p>Source: <code>" + str(project / COLLECTION_PREFAB) + "</code> sprite collection "
            "<code>" + collection_guid + "</code>, atlas <code>" + atlas.name + "</code> "
            "(" + str(aw) + "×" + str(ah) + "). PNGs are enlarged " + str(scale) + "× with "
            "nearest-neighbour, and upright: sprites marked <code>flipped:1</code> in the "
            "collection are rotated 90 degrees in the atlas and are unrotated here. Atlas rects "
            "are in source pixels, top-left origin, inclusive; for flipped sprites the rect is "
            "the raw atlas box, so its width/height are swapped relative to the glyph shown.</p>"]
    for family, names in FAMILIES:
        html.append("<h2>" + family + "</h2>" + table(list(names)))
    html.append("<h2>All Button* sprites</h2>" + table([n for n in sorted(sprites) if n.startswith("Button")]))
    html.append("<h2>Every sprite in the collection</h2>" + table(sorted(sprites)))
    (out / "index.html").write_text("\n".join(html) + "\n")

    print(f"[glyphs] {len(sprites)} sprites from {atlas.name} ({aw}x{ah}) -> {out}")
    print(f"[glyphs] {len(all_buttons)} Button* glyphs; open {out / 'index.html'}")
    return len(sprites)


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--out", type=Path, default=C.artifacts_dir() / "glyph-reference")
    ap.add_argument("--scale", type=int, default=8, help="nearest-neighbour enlargement (default 8)")
    args = ap.parse_args()
    dump(args.out, args.scale)


if __name__ == "__main__":
    main()
