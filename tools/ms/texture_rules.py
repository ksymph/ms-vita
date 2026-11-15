"""Texture import rules for the `project` stage.

The rip's ``.meta`` files leave ``platformSettings`` at ``Automatic``, and Unity 2018.2 resolves
"automatic" for the PSP2 target to **BC7** — a desktop format the Vita's PowerVR SGX543 cannot
sample. Every sprite and text atlas then samples as black/transparent while the game runs
perfectly: the menu is invisible, and only the handful of textures that stayed ``RGBA32`` (particle
sheets, the generated ``Font Texture``, ``GlowyStar``) still draw, which is exactly the small
"burning" patch that appeared on device.

Measured in the built player (UnityPy, 2026-11-14): ``sharedassets0.assets`` 62 × BC7 + 8 × RGBA32,
``sharedassets1.assets`` 3 × BC7 + 4 × RGBA32, ``globalgamemanagers.assets`` 3 × BC7.

The conclusion is *uncompressed only* for this backend: an explicit ``PVRTC_RGBA4`` override is
accepted by the importer (the editor reads it back as ``format=PVRTC_RGBA4 (33)``) but the PSP2
player build converts it to **DXT5**, i.e. straight back to an unsamplable format. Verified by
building once with PVRTC: the packed player then contained 51 × DXT5 + 19 × RGBA32, while
``GetAutomaticFormat("PSP2")`` reports ``DXT5`` for this backend. Only uncompressed formats survive
that path, so memory has to come from size instead of compression:

* every texture → ``RGBA32``, uncompressed
* ``maxTextureSize`` capped (``MS_TEXTURE_MAX``, default **512**) because all 103 PNGs at full size
  are 221.9 MB, at 1024 they are 94.0 MB and at 512 they are **33.4 MB** — and the Vita gives an
  app roughly 223 MB in total, with ~56 MB already used by the scene.""

The override is written as an explicit ``buildTarget: PSP2`` entry so the choice does not depend on
the editor's "automatic" table again; the existing ``DefaultTexturePlatform`` entry is kept for
every other platform.
"""

from __future__ import annotations

import re
import struct
from pathlib import Path

# TextureImporterFormat.RGBA32 / TextureImporterCompression.Uncompressed, as written into a
# .meta. PVRTC is deliberately not used: the PSP2 player build converts it to DXT5 (see above).
RGBA32 = 4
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
        return int(os.environ.get("MS_TEXTURE_MAX_DETAIL", "1024") or 1024)
    except ValueError:
        return 1024


# Full-screen background sheets stay at the base cap for the first graphics pass: they are
# tiled and their detail is less visible than the characters, and those three 2048x2048 sheets
# would add ~9 MB on their own. Raise them after device memory is measured.
_BACKGROUND_TEXTURES = {"atlas0_2.png", "atlas0_8.png", "atlas0_20.png"}
# Splash-only art. The engine draws these before the first scene; the POC does not need them
# at detail resolution, and the Unity splash bug is tracked separately.
_SPLASH_TEXTURES = {"MoiRaiLogo.png", "T17 Logo New.png", "LegalLines.png"}


def _cap_for(png_name: str) -> int:
    base = _max_size()
    if png_name in _BACKGROUND_TEXTURES or png_name in _SPLASH_TEXTURES:
        return base
    if png_name.startswith("atlas0"):
        return max(base, _detail_size())
    return base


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
            f"    textureFormat: {RGBA32}\n"
            f"    textureCompression: {UNCOMPRESSED}\n"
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
    return True
