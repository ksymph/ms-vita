"""Social-link QR codes for the title menu (MS-110).

The PC build opens five fixed URLs straight from `MainMenu::OnItemSelected`. On Vita the item
now opens a popup with a QR code for the same link (and keeps "Open in browser" as the old
behaviour), so the link can also be scanned by a phone.

The URLs never change at runtime, so the codes are rendered **at build time** here — the player
carries no QR encoder and allocates nothing to draw one:

* the operator-supplied 1-pixel-per-module art lives in ``assets/qr/``;
* every module becomes a ``SCALE x SCALE`` block and a ``QUIET``-module white quiet zone is
  added. The UI is authored at 480x270 and displayed 2x at 960x544, so 3 texels per module is
  6 screen pixels; the 29-module codes come out 111x111 texture units (222 screen pixels) and the
  25-module code 99x99 (198). Nothing is resampled at runtime: the sprite is drawn 1 texture
  texel per UI unit with a Point filter;
* all five links use the same scale, so the 25-module code is smaller than the 29-module ones.

The output goes to ``Assets/Resources/Qr/`` with an explicit Point-filter TextureImporter meta
(``texture_rules`` then pins the PSP2 format to uncompressed RGBA32).

Encoded links (decoded from the art with a clean-matrix reader when the art was added):

    discord  https://discord.com/invite/9kjbKjT5WS
    reddit   https://www.reddit.com/r/MonsterSanctuary/
    twitter  https://x.com/moi_rai_
    tiktok   https://www.tiktok.com/@moi_rai_games_
    steam    https://store.steampowered.com/developer/moirai
"""

from __future__ import annotations

import re
import struct
import zlib
from pathlib import Path

from . import common as C

ART_DIR = Path(__file__).resolve().parents[2] / "assets" / "qr"
RESOURCE_DIR = "Assets/Resources/Qr"

# The popup behaviour is a loose script, so Unity compiles it into Assembly-CSharp; the game
# assembly stays untouched and there is no new MonoScript hash to guess. `Assets/MS/` is a
# port-only folder, created by this rule.
SCRIPT_SRC = Path("tools/unity/QrPopup.cs")
SCRIPT_DST = "Assets/MS/QrPopup.cs"
SCRIPT_GUID = "a1100000000000000000000000000f01"
LINK_XML = "Assets/link.xml"

# 2018.2 TextureImporter template (already Point-filtered) reused so the meta stays valid.
META_TEMPLATE = "Assets/Texture2D/Cursor.png.meta"

SCALE = 3           # texture texels per QR module (6 screen pixels at 960x544)
QUIET = 4           # standard quiet zone, in modules
MAX_TEXTURE = 256   # comfortably above the largest generated size (111 px)

# (link id, source file, URL encoded in the code)
LINKS = (
    ("discord", "ms_discord.png", "https://discord.com/invite/9kjbKjT5WS"),
    ("reddit", "ms_reddit.png", "https://www.reddit.com/r/MonsterSanctuary/"),
    ("twitter", "ms_twitter.png", "https://x.com/moi_rai_"),
    ("tiktok", "ms_tiktok.png", "https://www.tiktok.com/@moi_rai_games_"),
    ("steam", "ms_steam.png", "https://store.steampowered.com/developer/moirai"),
)

_SIG = b"\x89PNG\r\n\x1a\n"
# Stable GUID per generated texture: a110 + a 28-digit hex index, so a rebuild is byte-identical.
_GUID_FIRST = 0xA1100000000000000000000000000001


def _log(msg: str) -> None:
    print(f"[qr] {msg}")


def _guid(index: int) -> str:
    return f"{_GUID_FIRST + index:032x}"


# ---------------------------------------------------------------------------
# Minimal PNG reader (8-bit, non-interlaced) and writer (RGBA8)
# ---------------------------------------------------------------------------

def _read_png(path: Path) -> tuple[int, int, list[list[bool]]]:
    """Decode a 1-pixel-per-module QR PNG into a dark/light matrix."""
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
    if depth != 8 or interlace != 0 or color not in (0, 2, 4, 6):
        raise ValueError(f"{path.name}: expected 8-bit non-interlaced RGB/RGBA art, got "
                         f"depth={depth} color={color} interlace={interlace}")
    channels = {0: 1, 2: 3, 4: 2, 6: 4}[color]
    raw = zlib.decompress(bytes(idat))
    stride = width * channels
    if len(raw) < height * (stride + 1):
        raise ValueError(f"{path.name}: truncated PNG image data")
    out = bytearray(width * height * channels)
    prev = bytearray(stride)
    pos = 0
    for y in range(height):
        filt = raw[pos]
        pos += 1
        line = bytearray(raw[pos:pos + stride])
        pos += stride
        if filt == 1:  # Sub
            for x in range(channels, stride):
                line[x] = (line[x] + line[x - channels]) & 0xFF
        elif filt == 2:  # Up
            for x in range(stride):
                line[x] = (line[x] + prev[x]) & 0xFF
        elif filt == 3:  # Average
            for x in range(stride):
                left = line[x - channels] if x >= channels else 0
                line[x] = (line[x] + ((left + prev[x]) >> 1)) & 0xFF
        elif filt == 4:  # Paeth
            for x in range(stride):
                left = line[x - channels] if x >= channels else 0
                up = prev[x]
                corner = prev[x - channels] if x >= channels else 0
                p = left + up - corner
                pa, pb, pc = abs(p - left), abs(p - up), abs(p - corner)
                pred = left if pa <= pb and pa <= pc else (up if pb <= pc else corner)
                line[x] = (line[x] + pred) & 0xFF
        elif filt != 0:
            raise ValueError(f"{path.name}: unsupported PNG filter {filt}")
        out[y * stride:(y + 1) * stride] = line
        prev = line

    matrix: list[list[bool]] = []
    for y in range(height):
        row = []
        for x in range(width):
            base = (y * width + x) * channels
            value = sum(out[base:base + min(channels, 3)]) / min(channels, 3)
            if value < 96:
                row.append(True)
            elif value > 160:
                row.append(False)
            else:
                raise ValueError(f"{path.name}: pixel ({x},{y}) is grey ({value:.0f}); "
                                 "the art must be pure black/white modules")
        matrix.append(row)
    return width, height, matrix


def _write_png(path: Path, width: int, height: int, pixels: bytearray) -> None:
    def chunk(kind: bytes, payload: bytes) -> bytes:
        return (struct.pack(">I", len(payload)) + kind + payload
                + struct.pack(">I", zlib.crc32(kind + payload) & 0xFFFFFFFF))

    raw = bytearray()
    stride = width * 4
    for y in range(height):
        raw.append(0)
        raw += pixels[y * stride:(y + 1) * stride]
    header = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(_SIG + chunk(b"IHDR", header)
                     + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
                     + chunk(b"IEND", b""))


def _scale_qr(path: Path) -> tuple[int, int, bytearray]:
    """Nearest-neighbour scale by SCALE and add the white quiet zone."""
    width, height, matrix = _read_png(path)
    if width != height:
        raise ValueError(f"{path.name}: not square ({width}x{height})")
    if (width - 17) % 4 != 0 or width < 21:
        raise ValueError(f"{path.name}: {width}x{width} is not a QR module count")
    side = (width + 2 * QUIET) * SCALE
    quiet = QUIET * SCALE
    white = bytes((255, 255, 255, 255))
    black = bytes((0, 0, 0, 255))
    pixels = bytearray(white * (side * side))
    for y in range(width):
        for x in range(width):
            if not matrix[y][x]:
                continue
            x0 = quiet + x * SCALE
            y0 = quiet + y * SCALE
            for row in range(y0, y0 + SCALE):
                start = (row * side + x0) * 4
                pixels[start:start + SCALE * 4] = black * SCALE
    return side, side, pixels


# ---------------------------------------------------------------------------
# Stage rule
# ---------------------------------------------------------------------------

def _expected_size(link: str) -> int | None:
    """The generated texture side for a link, read from the supplied art."""
    for entry in LINKS:
        if entry[0] == link:
            width, _height, _matrix = _read_png(ART_DIR / entry[1])
            return (width + 2 * QUIET) * SCALE
    return None


def _write_meta(destination: Path, template: Path, guid: str) -> None:
    text = template.read_text(encoding="utf-8", errors="surrogateescape")
    text = re.sub(r"^guid: .*$", "guid: " + guid, text, count=1, flags=re.M)
    text = re.sub(r"^  maxTextureSize: \d+$", f"  maxTextureSize: {MAX_TEXTURE}", text,
                  count=1, flags=re.M)
    text = re.sub(r"^  spriteMode: \d+$", "  spriteMode: 0", text, count=1, flags=re.M)
    text = re.sub(r"^  textureType: \d+$", "  textureType: 0", text, count=1, flags=re.M)
    text = re.sub(r"^  isReadable: \d+$", "  isReadable: 0", text, count=1, flags=re.M)
    text = re.sub(r"^  alphaIsTransparency: \d+$", "  alphaIsTransparency: 0", text,
                  count=1, flags=re.M)
    if not re.search(r"^    filterMode: 0$", text, re.M):
        raise ValueError(f"{template.name}: the importer template is not Point-filtered")
    destination.write_text(text, encoding="utf-8", errors="surrogateescape")


def _write_folder_meta(path: Path, guid: str) -> None:
    path.write_text(
        "fileFormatVersion: 2\n"
        f"guid: {guid}\n"
        "folderAsset: yes\n"
        "DefaultImporter:\n"
        "  externalObjects: {}\n"
        "  userData: \n"
        "  assetBundleName: \n"
        "  assetBundleVariant: \n",
        encoding="utf-8",
    )


def _install_script(project: Path) -> bool:
    """Install the popup behaviour as a loose script (compiled into Assembly-CSharp)."""
    source = C.repo_root() / SCRIPT_SRC
    if not source.is_file():
        _log(f"missing {SCRIPT_SRC}")
        return False
    destination = project / SCRIPT_DST
    destination.parent.mkdir(parents=True, exist_ok=True)
    _write_folder_meta(project / "Assets" / "MS.meta",
                       "a1100000000000000000000000000f02")
    destination.write_bytes(source.read_bytes())
    destination.with_suffix(".cs.meta").write_text(
        "fileFormatVersion: 2\n"
        f"guid: {SCRIPT_GUID}\n"
        "MonoImporter:\n"
        "  externalObjects: {}\n"
        "  serializedVersion: 2\n"
        "  defaultReferences: []\n"
        "  executionOrder: 0\n"
        "  icon: {instanceID: 0}\n"
        "  userData: \n"
        "  assetBundleName: \n"
        "  assetBundleVariant: \n",
        encoding="utf-8",
    )

    # `[RuntimeInitializeOnLoadMethod]` is the only entry point, so the linker can drop the
    # class; preserve the (port-only) script assembly the same way MS.Vita.Boot is preserved.
    link = project / LINK_XML
    if link.is_file():
        text = link.read_text(encoding="utf-8", errors="surrogateescape")
        if 'fullname="Assembly-CSharp"' not in text:
            text = text.replace(
                "</linker>",
                '  <assembly fullname="Assembly-CSharp" preserve="all" />\n</linker>',
                1,
            )
            link.write_text(text, encoding="utf-8", errors="surrogateescape")
    _log(f"QrPopup.cs -> {SCRIPT_DST} (Assembly-CSharp, linker-preserved)")
    return True


def apply(project: Path) -> bool:
    template = project / META_TEMPLATE
    if not template.is_file():
        _log(f"missing importer template {META_TEMPLATE}")
        return False
    ok = _install_script(project)
    qr_dir = project / RESOURCE_DIR
    qr_dir.mkdir(parents=True, exist_ok=True)
    _write_folder_meta(project / "Assets" / "Resources" / "Qr.meta",
                       "a1100000000000000000000000000f03")
    for index, (link, filename, _url) in enumerate(LINKS):
        source = ART_DIR / filename
        if not source.is_file():
            _log(f"missing QR art {source}")
            ok = False
            continue
        try:
            side, _height, pixels = _scale_qr(source)
        except (ValueError, zlib.error) as exc:
            _log(f"{filename}: {exc}")
            ok = False
            continue
        destination = project / RESOURCE_DIR / f"qr_{link}.png"
        _write_png(destination, side, side, pixels)
        _write_meta(destination.with_suffix(".png.meta"), template, _guid(index))
        _log(f"{filename} -> {RESOURCE_DIR}/qr_{link}.png ({side}x{side}, "
             f"{SCALE}x modules + {QUIET}-module quiet zone)")
    return ok


def verify(project: Path | None = None) -> tuple[bool, str]:
    """Package gate: every link has its scaled texture and the popup script is compiled in."""
    root = Path(project or C.project_dir())
    missing = []
    script = root / SCRIPT_DST
    script_meta = script.with_suffix(".cs.meta")
    if not script.is_file() or f"guid: {SCRIPT_GUID}" not in (
            script_meta.read_text(encoding="utf-8", errors="replace")
            if script_meta.is_file() else ""):
        missing.append(f"{SCRIPT_DST} missing")
    link = root / LINK_XML
    if not link.is_file() or 'fullname="Assembly-CSharp"' not in link.read_text(
            encoding="utf-8", errors="replace"):
        missing.append("link.xml does not preserve Assembly-CSharp")
    for index, (link_id, _filename, _url) in enumerate(LINKS):
        path = root / RESOURCE_DIR / f"qr_{link_id}.png"
        meta = path.with_suffix(".png.meta")
        try:
            expected = _expected_size(link_id)
        except (OSError, ValueError) as exc:
            return False, f"{link_id}: cannot read source art ({exc})"
        size = _png_size(path)
        if size != (expected, expected):
            missing.append(f"qr_{link_id}={size}")
            continue
        if not meta.is_file():
            missing.append(f"qr_{link_id}: no .meta")
            continue
        text = meta.read_text(encoding="utf-8", errors="replace")
        if f"guid: {_guid(index)}" not in text or not re.search(r"^    filterMode: 0$", text, re.M):
            missing.append(f"qr_{link_id}: importer drifted")
    if missing:
        return False, "textures: " + ", ".join(missing)
    return True, (f"{len(LINKS)} scaled QR sheets in {RESOURCE_DIR} (Point filter, RGBA8), "
                  "popup script installed")


def _png_size(path: Path) -> tuple[int, int] | None:
    try:
        with path.open("rb") as handle:
            header = handle.read(24)
    except OSError:
        return None
    if len(header) < 24 or header[:8] != _SIG:
        return None
    return struct.unpack(">II", header[16:24])
