"""Texture import rules for the `project` stage.

The rip's ``.meta`` files leave ``platformSettings`` at ``Automatic``, and this PSP2 backend
resolves "automatic" to **DXT5** — a desktop format the Vita's PowerVR SGX543 cannot sample.
Older exports also shipped **BC7**. Every sprite and text atlas then samples as
black/transparent while the game runs perfectly: the menu is invisible, and only the handful of
textures that stayed ``RGBA32`` (particle sheets, the generated ``Font Texture``, ``GlowyStar``)
still draw, which is exactly the small "burning" patch that appeared on device.

Measured in the built player (UnityPy): the first export packed 62 × BC7 + 8 × RGBA32, and a
PVRTC test packed 51 × DXT5 + 19 × RGBA32, while ``GetAutomaticFormat("PSP2")`` reports ``DXT5``.
An explicit ``PVRTC_RGBA4`` override is accepted by the importer but converted to DXT5 by the
player build, so **only uncompressed formats survive**. RGBA4444 (format 13) also survives and
halves the bytes; it is used for the large sprite/monster atlases, which the device pass showed
render correctly. Backgrounds are RGBA32 at native 2048: the 1024 downscale produced visible
panel seams, and native 2048 RGBA4444 backgrounds rendered black and intermittently hung the
additive MainMenu load. Device-verified in run 93 (`MS-203`).

The override is written as an explicit ``buildTarget: PSP2`` entry so the choice does not depend
on the editor's "automatic" table again; the existing ``DefaultTexturePlatform`` entry is kept for
every other platform.
"""

from __future__ import annotations

import re
import struct
from pathlib import Path

from .splash_rules import CAP as SPLASH_CAP, RESOURCE as SPLASH_RESOURCE

# TextureImporterFormat.RGBA32 / RGBA4444 and TextureImporterCompression.Uncompressed, as
# written into a .meta. PVRTC/ETC2 are deliberately not used: the PSP2 player build converts
# both to DXT5 (see above and the format-matrix build).
RGBA32 = 4
RGBA4444 = 13
UNCOMPRESSED = 0

_PLATFORM_BLOCK_RE = re.compile(
    r"^  platformSettings:\n(?P<entries>(?:  - .*\n(?:    .*\n)*)+)", re.MULTILINE
)
_MAX_SIZE_RE = re.compile(r"maxTextureSize: (\d+)")


def _log(msg: str) -> None:
    print(f"[textures] {msg}")


def _png_size(path: Path) -> tuple[int, int] | None:
    try:
        with path.open("rb") as handle:
            header = handle.read(24)
    except OSError:
        return None
    if len(header) < 24 or header[:8] != b"\x89PNG\r\n\x1a\n":
        return None
    width, height = struct.unpack(">II", header[16:24])
    return width, height


def _is_power_of_two(value: int) -> bool:
    return value > 0 and (value & (value - 1)) == 0


def _max_size() -> int:
    import os
    try:
        return int(os.environ.get("MS_TEXTURE_MAX", "512") or 512)
    except ValueError:
        return 512


def _detail_size() -> int:
    """Cap for the sprite/monster/UI atlases that carry the game's visible detail."""
    import os
    try:
        return int(os.environ.get("MS_TEXTURE_MAX_DETAIL", "2048") or 2048)
    except ValueError:
        return 2048


# Background sheets: RGBA32 at native 2048. The 1024 downscale left visible seams between
# panels (the sprite UVs are authored at 2048 with 0-2 px gutters, so a 2x resample puts wrong
# edge texels at every panel boundary). Native 2048 RGBA4444 rendered black and intermittently
# hung the additive MainMenu, so the fix is full size in the proven 32-bit format (run 93).
_BACKGROUND_TEXTURES = {"atlas0_2.png", "atlas0_8.png", "atlas0_20.png"}
# Splash-only art. `splash_rules.py` composes the 960x544 side-by-side sheet for MS-101; the cap
# must be >= the panel width so Unity cannot shrink it back to the generic 512 floor.
_SPLASH_TEXTURES = {SPLASH_RESOURCE + ".png"}
# Text/UI and the protagonist keep 32-bit color: 4-bit alpha/color is visible on font edges and
# the always-on-screen character, and these sheets are small (2 MB or less at native size).
_RGBA32_KEEP = {"atlas0_12.png", "atlas0_23.png"}


def _format_map() -> dict[str, tuple[int, int, int | None]]:
    """Optional per-texture override: ``name=format[:compression][@maxSize],...``.

    Used by the format-matrix experiment (RGBA4444 / ETC2 / PVRTC); the normal build leaves
    it unset and every texture uses the RGBA32 detail/default rule.
    """
    import os
    raw = os.environ.get("MS_TEXTURE_FORMAT_MAP", "").strip()
    result: dict[str, tuple[int, int, int | None]] = {}
    for part in raw.split(","):
        part = part.strip()
        if not part:
            continue
        name, spec = part.split("=", 1)
        max_size: int | None = None
        if "@" in spec:
            spec, max_text = spec.rsplit("@", 1)
            max_size = int(max_text)
        compression = 0
        if ":" in spec:
            fmt_text, compression_text = spec.split(":", 1)
            fmt = int(fmt_text)
            compression = int(compression_text)
        else:
            fmt = int(spec)
        result[name.strip()] = (fmt, compression, max_size)
    return result


def _background_size() -> int:
    """Background sheets are RGBA32 at their native 2048.

    The 1024 RGBA32 downscale showed visible seams between background panels: the tk2d sprite
    rectangles are authored in 2048-texel UVs with 0-2 px gutters, so downscaling leaves wrong
    edge texels that the Point-filtered pixel camera draws as hard lines. Native 2048 RGBA32 is
    the proven fix (run 93, two cold boots, no black backgrounds or hang). Do not switch these
    sheets to RGBA4444: native 2048 RGBA4444 rendered black and intermittently hung the additive
    MainMenu (runs 31/33).
    """
    import os
    try:
        return int(os.environ.get("MS_TEXTURE_MAX_BACKGROUND", "2048") or 2048)
    except ValueError:
        return 2048


def _detail_min() -> int:
    """Only atlases at least this large take the detail format (small sheets stay RGBA32)."""
    import os
    try:
        return int(os.environ.get("MS_TEXTURE_DETAIL_MIN", "1024") or 1024)
    except ValueError:
        return 1024


def _format_for(png_name: str) -> tuple[int, int, int | None]:
    override = _format_map().get(png_name)
    if override is not None:
        return override
    base = _max_size()
    if png_name in _SPLASH_TEXTURES:
        return RGBA32, UNCOMPRESSED, SPLASH_CAP
    if png_name in _BACKGROUND_TEXTURES:
        return RGBA32, UNCOMPRESSED, max(base, _background_size())
    if png_name.startswith("atlas0"):
        import os
        try:
            fmt = int(os.environ.get("MS_TEXTURE_FORMAT_DETAIL", str(RGBA4444)) or RGBA4444)
            compression = int(os.environ.get("MS_TEXTURE_COMPRESSION_DETAIL", "0") or 0)
        except ValueError:
            fmt, compression = RGBA4444, UNCOMPRESSED
        return fmt, compression, max(base, _detail_size())
    return RGBA32, UNCOMPRESSED, base


def _cap_for(png_name: str) -> int:
    _fmt, _comp, cap = _format_for(png_name)
    return cap if cap is not None else _max_size()


def _apply_render_textures(project: Path) -> None:
    """Point-filter the pixel-camera render texture.

    ``MaxResolution.renderTexture`` shipped with bilinear filtering. The game renders the pixel
    camera into a 400x240 (at 480x272) or 800x480 (at 960x544) texture and the final quad scales
    it to the panel; bilinear sampling at that 1.2x step is the softness/seam source. The
    MinResolution texture is already Point.
    """
    changed = 0
    for rt in sorted((project / "Assets").rglob("*.renderTexture")):
        text = rt.read_text(encoding="utf-8", errors="surrogateescape")
        if "m_Name: MaxResolution" not in text:
            continue
        if "m_FilterMode: 1" not in text:
            _log(f"{rt.name}: MaxResolution filter is already {text.count('m_FilterMode: 0')} point")
            continue
        rt.write_text(text.replace("m_FilterMode: 1", "m_FilterMode: 0"),
                      encoding="utf-8", errors="surrogateescape")
        changed += 1
    _log(f"pixel-camera render texture: {changed} MaxResolution filter(s) -> Point")


def apply(project: Path) -> bool:
    """Force an uncompressed, size-capped texture format on every exported TextureImporter."""
    textures = 0
    skipped = 0
    detailed = 0
    estimated = 0

    for meta in sorted((project / "Assets").rglob("*.png.meta")):
        try:
            text = meta.read_text(encoding="utf-8", errors="surrogateescape")
        except OSError as exc:  # pragma: no cover
            _log(f"could not read {meta}: {exc}")
            return False
        if "TextureImporter:" not in text:
            skipped += 1
            continue

        size = _png_size(Path(str(meta)[: -len(".meta")]))
        if size is None:
            skipped += 1
            continue
        width, height = size
        png_name = meta.name[: -len(".meta")]
        fmt, compression, _ = _format_for(png_name)
        if fmt != RGBA32 and (png_name in _RGBA32_KEEP or max(width, height) < _detail_min()):
            fmt, compression = RGBA32, UNCOMPRESSED
        cap = _cap_for(png_name)
        if cap > _max_size():
            detailed += 1
        bytes_after = min(width, cap) * min(height, cap) * 4
        estimated += bytes_after

        match = _PLATFORM_BLOCK_RE.search(text)
        if match is None:
            skipped += 1
            continue

        previous = match.group("entries")
        max_size = str(cap)

        entry = (
            "  - serializedVersion: 2\n"
            "    buildTarget: PSP2\n"
            f"    maxTextureSize: {max_size}\n"
            "    resizeAlgorithm: 0\n"
            f"    textureFormat: {fmt}\n"
            f"    textureCompression: {compression}\n"
            "    compressionQuality: 50\n"
            "    crunchedCompression: 0\n"
            "    allowsAlphaSplitting: 0\n"
            "    overridden: 1\n"
            "    androidETC2FallbackOverride: 0\n"
        )

        if "buildTarget: PSP2" in previous:
            # Already overridden: drop the old PSP2 entry and write the current one.
            previous = re.sub(
                r"  - serializedVersion: 2\n(?:    .*\n)*?    buildTarget: PSP2\n(?:    .*\n)*",
                "",
                previous,
            )
        text = text[: match.start("entries")] + entry + previous + text[match.end("entries"):]
        meta.write_text(text, encoding="utf-8", errors="surrogateescape")

        textures += 1

    _log(f"PSP2 overrides written for {textures} texture(s): RGBA32, base max {_max_size()}px, "
         f"detail max {_detail_size()}px on {detailed} atlas(es), ~{estimated / 1e6:.1f} MB "
         "uncompressed"
         + (f", {skipped} skipped" if skipped else ""))
    if textures == 0:
        _log("no TextureImporter .meta files found; the player would ship desktop formats")
        return False
    _apply_render_textures(project)
    return True
