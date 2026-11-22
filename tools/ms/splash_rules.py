"""Full-screen boot splash (MS-101).

Why the engine splash is bypassed
---------------------------------
The native splash renderer does not draw a logo at the size of its texture. It lays the Sprite
out using the sprite's baked mesh/bounds and scales it into a *safe area* (Unity's own algorithm
uses a centred rect of ``(w + minSide) / 2`` by ``(h + minSide) / 2``), then trims/offsets by the
sprite's UV transform. Editing the texture, the ``m_Rect``, or both cannot make it fill the
panel: run 80 produced a white box in the middle with the art still small in a corner.

So the engine splash is switched off and ``MS.Vita.Boot`` draws the splash itself from
``Assets/Resources/Splash/``.

Desktop parity
--------------
The source art is **black/coloured artwork with a baked white outline** on a transparent field
(the Moi Rai scanline alternates white and black runs; transparent pixels are white with zero
alpha). On a black background it reads exactly as on PC; on a white field the outline disappears.

The composition therefore leaves the background **transparent** and the overlay draws its own
black quad underneath. That lets the managed splash do the operator's two-stage exit:
hold both logos through the load, fade the logos to black, hold, then fade the black to the title.

Layout (run 83): Moi Rai on the left at 3/4 of its run-82 size, Team 17 on the right at 1/2.
Sizes are fractions of the run-82 safe-area scale so they stay proportional if the panel changes.
"""

from __future__ import annotations

import math
import re
import struct
import zlib
from pathlib import Path

from . import common as C

WIDTH = 960
HEIGHT = 544

# Unity's console splash safe area at 960x544: (w + minSide)/2 by (h + minSide)/2.
SAFE_WIDTH = (WIDTH + HEIGHT) // 2
SAFE_HEIGHT = (HEIGHT + HEIGHT) // 2

# PSP2 cap for the composed sheet. Must be >= WIDTH so Unity cannot shrink it.
CAP = 1024

MOIRAI_FILE = "MoiRaiLogo.png"
TEAM17_FILE = "T17 Logo New.png"

# Fractions of the run-82 safe-area scale, and the gap between the visible artwork.
MOIRAI_SCALE = 0.75
TEAM17_SCALE = 0.50
LOGO_GAP = 120

RESOURCE = "Splash"
RESOURCE_DIR = "Assets/Resources/Splash"
TEXTURE_DIR = "Assets/Texture2D"
SETTINGS = "ProjectSettings/ProjectSettings.asset"

# Stable GUID so a rebuild produces the same VPK hash.
_GUID = "a1010000000000000000000000000001"

_SIG = b"\x89PNG\r\n\x1a\n"


# ---------------------------------------------------------------------------
# Minimal PNG reader/writer (RGBA8, non-interlaced — what the rip produces)
# ---------------------------------------------------------------------------

def _read_png(path: Path) -> tuple[int, int, bytearray]:
    data = path.read_bytes()
    if not data.startswith(_SIG):
        raise ValueError(f"{path.name}: not a PNG")
    pos = 8
    idat = bytearray()
    width = height = depth = color = interlace = None
    while pos + 12 <= len(data):
        size = struct.unpack_from(">I", data, pos)[0]
        kind = data[pos + 4:pos + 8]
        chunk = data[pos + 8:pos + 8 + size]
        pos += 12 + size
        if kind == b"IHDR":
            width, height, depth, color, _comp, _filt, interlace = struct.unpack(">IIBBBBB", chunk[:13])
        elif kind == b"IDAT":
            idat += chunk
        elif kind == b"IEND":
            break
    if width is None or depth != 8 or color != 6 or interlace != 0:
        raise ValueError(f"{path.name}: expected non-interlaced RGBA8, got "
                         f"{width}x{height} depth={depth} color={color} interlace={interlace}")

    raw = zlib.decompress(bytes(idat))
    stride = width * 4
    if len(raw) < height * (stride + 1):
        raise ValueError(f"{path.name}: truncated PNG image data")
    out = bytearray(width * height * 4)
    prev = bytearray(stride)
    pos = 0
    for y in range(height):
        filt = raw[pos]
        pos += 1
        line = bytearray(raw[pos:pos + stride])
        pos += stride
        if filt == 1:  # Sub
            for x in range(4, stride):
                line[x] = (line[x] + line[x - 4]) & 0xFF
        elif filt == 2:  # Up
            for x in range(stride):
                line[x] = (line[x] + prev[x]) & 0xFF
        elif filt == 3:  # Average
            for x in range(stride):
                left = line[x - 4] if x >= 4 else 0
                line[x] = (line[x] + ((left + prev[x]) >> 1)) & 0xFF
        elif filt == 4:  # Paeth
            for x in range(stride):
                left = line[x - 4] if x >= 4 else 0
                up = prev[x]
                corner = prev[x - 4] if x >= 4 else 0
                p = left + up - corner
                pa, pb, pc = abs(p - left), abs(p - up), abs(p - corner)
                pred = left if pa <= pb and pa <= pc else (up if pb <= pc else corner)
                line[x] = (line[x] + pred) & 0xFF
        elif filt != 0:
            raise ValueError(f"{path.name}: unsupported PNG filter {filt}")
        out[y * stride:(y + 1) * stride] = line
        prev = line
    return width, height, out


def _chunk(kind: bytes, payload: bytes) -> bytes:
    return (struct.pack(">I", len(payload)) + kind + payload
            + struct.pack(">I", zlib.crc32(kind + payload) & 0xFFFFFFFF))


def _write_png(path: Path, width: int, height: int, px: bytearray) -> None:
    raw = bytearray()
    stride = width * 4
    for y in range(height):
        raw.append(0)
        raw += px[y * stride:(y + 1) * stride]
    header = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    path.write_bytes(_SIG + _chunk(b"IHDR", header)
                     + _chunk(b"IDAT", zlib.compress(bytes(raw), 9))
                     + _chunk(b"IEND", b""))


def _resize(width: int, height: int, px: bytearray, new_w: int, new_h: int) -> bytearray:
    out = bytearray(new_w * new_h * 4)
    for y in range(new_h):
        fy = (y + 0.5) * height / new_h - 0.5
        y0 = min(max(math.floor(fy), 0), height - 1)
        y1 = min(y0 + 1, height - 1)
        wy = fy - math.floor(fy)
        for x in range(new_w):
            fx = (x + 0.5) * width / new_w - 0.5
            x0 = min(max(math.floor(fx), 0), width - 1)
            x1 = min(x0 + 1, width - 1)
            wx = fx - math.floor(fx)
            a, b = (y0 * width + x0) * 4, (y0 * width + x1) * 4
            c, d = (y1 * width + x0) * 4, (y1 * width + x1) * 4
            o = (y * new_w + x) * 4
            for channel in range(4):
                top = px[a + channel] * (1 - wx) + px[b + channel] * wx
                bot = px[c + channel] * (1 - wx) + px[d + channel] * wx
                out[o + channel] = int(top * (1 - wy) + bot * wy + 0.5)
    return out


def _scaled(path: Path, factor: float) -> tuple[int, int, bytearray]:
    """Scale the whole sprite by ``factor`` of the run-82 safe-area fit."""
    width, height, px = _read_png(path)
    base = min(SAFE_WIDTH / width, SAFE_HEIGHT / height)
    scale = base * factor
    new_w = max(1, round(width * scale))
    new_h = max(1, round(height * scale))
    return new_w, new_h, _resize(width, height, px, new_w, new_h)


def _blit(canvas: bytearray, art_w: int, art_h: int, art: bytearray,
          x0: int, y0: int) -> None:
    """Copy straight-alpha RGBA onto the transparent canvas at a top-left offset."""
    for row in range(art_h):
        dy = y0 + row
        if dy < 0 or dy >= HEIGHT:
            continue
        for col in range(art_w):
            dx = x0 + col
            if dx < 0 or dx >= WIDTH:
                continue
            s = (row * art_w + col) * 4
            if art[s + 3] == 0:
                continue
            d = (dy * WIDTH + dx) * 4
            canvas[d:d + 4] = art[s:s + 4]


def _visible_bbox(width: int, height: int, px: bytearray) -> tuple[int, int, int, int]:
    min_x, min_y, max_x, max_y = width, height, -1, -1
    for y in range(height):
        for x in range(width):
            if px[(y * width + x) * 4 + 3] > 8:
                min_x, max_x = min(min_x, x), max(max_x, x)
                min_y, max_y = min(min_y, y), max(max_y, y)
    if max_x < 0:
        raise ValueError("splash art has no visible pixels")
    return min_x, min_y, max_x + 1, max_y + 1


def _place(canvas: bytearray, art_w: int, art_h: int, art: bytearray,
           left: int) -> tuple[int, int]:
    """Centre the visible art vertically and align its visible left edge to ``left``."""
    x0v, y0v, x1v, y1v = _visible_bbox(art_w, art_h, art)
    y0 = HEIGHT // 2 - (y0v + y1v) // 2
    _blit(canvas, art_w, art_h, art, left - x0v, y0)
    return x1v - x0v, y1v - y0v


def _compose_pair(moirai: Path, team17: Path) -> bytearray:
    # Transparent background: the overlay draws its own black quad so it can fade the logos and
    # the black separately.
    canvas = bytearray(WIDTH * HEIGHT * 4)
    mw, mh, ma = _scaled(moirai, MOIRAI_SCALE)
    tw, th, ta = _scaled(team17, TEAM17_SCALE)
    mb, tb = _visible_bbox(mw, mh, ma), _visible_bbox(tw, th, ta)
    moirai_w, team17_w = mb[2] - mb[0], tb[2] - tb[0]
    left = (WIDTH - (moirai_w + LOGO_GAP + team17_w)) // 2
    _place(canvas, mw, mh, ma, left)
    _place(canvas, tw, th, ta, left + moirai_w + LOGO_GAP)
    return canvas


def _png_size(path: Path) -> tuple[int, int] | None:
    try:
        with path.open("rb") as handle:
            header = handle.read(24)
    except OSError:
        return None
    return struct.unpack(">II", header[16:24]) if len(header) >= 24 and header.startswith(_SIG) else None


# ---------------------------------------------------------------------------
# Stage rule
# ---------------------------------------------------------------------------

def _write_meta(destination: Path, source: Path) -> None:
    """Reuse a source texture's importer meta with a stable GUID and plain-texture settings."""
    text = source.with_suffix(source.suffix + ".meta").read_text(encoding="utf-8", errors="surrogateescape")
    text = re.sub(r"^guid: .*$", "guid: " + _GUID, text, count=1, flags=re.M)
    text = re.sub(r"^  textureType: .*$", "  textureType: 0", text, count=1, flags=re.M)
    text = re.sub(r"^  spriteMode: .*$", "  spriteMode: 0", text, count=1, flags=re.M)
    text = re.sub(r"^  maxTextureSize: .*$", f"  maxTextureSize: {CAP}", text, count=1, flags=re.M)
    destination.write_text(text, encoding="utf-8", errors="surrogateescape")


def _disable_engine_splash(project: Path) -> bool:
    path = project / SETTINGS
    if not path.is_file():
        print("[splash] ProjectSettings.asset missing")
        return False
    text = path.read_text(errors="surrogateescape")
    if re.search(r"^  m_ShowUnitySplashScreen: 0$", text, re.M):
        return True
    patched, count = re.subn(r"^  m_ShowUnitySplashScreen: 1$",
                             "  m_ShowUnitySplashScreen: 0", text, count=1, flags=re.M)
    if count != 1:
        print("[splash] could not find m_ShowUnitySplashScreen: 1 in ProjectSettings")
        return False
    path.write_text(patched, encoding="utf-8", errors="surrogateescape")
    print("[splash] engine splash disabled (m_ShowUnitySplashScreen: 0)")
    return True


def apply(project: Path) -> bool:
    """Compose the side-by-side splash sheet and switch off the engine splash."""
    destination = project / RESOURCE_DIR / (RESOURCE + ".png")
    source = project / TEXTURE_DIR
    moirai, team17 = source / MOIRAI_FILE, source / TEAM17_FILE
    if not moirai.is_file() or not team17.is_file():
        print(f"[splash] missing source texture ({MOIRAI_FILE} / {TEAM17_FILE}); refusing partial rule")
        return False
    destination.parent.mkdir(parents=True, exist_ok=True)
    if _png_size(destination) == (WIDTH, HEIGHT) and destination.with_suffix(".png.meta").is_file():
        print(f"[splash] {RESOURCE}: already composed, skipped")
    else:
        try:
            canvas = _compose_pair(moirai, team17)
        except (ValueError, zlib.error) as exc:
            print(f"[splash] composition failed: {exc}")
            return False
        _write_png(destination, WIDTH, HEIGHT, canvas)
        _write_meta(destination.with_suffix(".png.meta"), moirai)
        print(f"[splash] Moi Rai + Team 17 -> Resources/Splash/{RESOURCE}.png "
              f"at {WIDTH}x{HEIGHT} (transparent field)")
    return _disable_engine_splash(project)


def verify(project: Path | None = None) -> tuple[bool, str]:
    """Package gate: engine splash off and the side-by-side sheet present."""
    root = Path(project or C.project_dir())
    settings = (root / SETTINGS).read_text(errors="replace")
    if not re.search(r"^  m_ShowUnitySplashScreen: 0$", settings, re.M):
        return False, "engine splash still enabled"
    path = root / RESOURCE_DIR / (RESOURCE + ".png")
    if _png_size(path) != (WIDTH, HEIGHT):
        return False, f"{RESOURCE}={_png_size(path)}"
    if not path.with_suffix(".png.meta").is_file():
        return False, f"{RESOURCE}: no .meta"
    return True, f"engine splash off, side-by-side sheet at {WIDTH}x{HEIGHT} in Resources"
