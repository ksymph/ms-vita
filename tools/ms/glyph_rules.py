"""Inject operator-drawn Vita glyphs into the UI atlas (MS-106).

Reads PNGs from `assets/glyphs/playstation/` (one per tk2d sprite name), writes their pixels into
`Assets/Texture2D/atlas0_23.png`, and updates the matching `spriteDefinitions` entry in
`Assets/GameObject/UI.prefab`. Names, atlas dimensions, texture GUID and material references are
never changed, so no `ButtonView` IL patch and no new atlas is needed.

A sprite whose new art fits the authored untrimmed cell overwrites that cell in place. A sprite
that is a different size (Vita START/SELECT are 22x12 vs the original 12x12 cell) is placed in a
free atlas region and its UVs / bounds / vertex positions are rewritten to match. The stage fails
if the art is malformed, a name is unknown, or no free region exists.
"""

from __future__ import annotations

import json
import re
from pathlib import Path

from . import common as C
from . import glyphs as G

ART_DIR = Path(__file__).resolve().parents[2] / "assets" / "glyphs" / "playstation"
PREFAB = Path(G.COLLECTION_PREFAB)
MARGIN = 2  # transparent gutter around a newly placed sprite


def _log(msg: str) -> None:
    print(f"[glyphs] {msg}")


def _alpha_bbox(rows: list[bytearray], w: int, h: int) -> tuple[int, int, int, int] | None:
    pts = [(x, y) for y in range(h) for x in range(w) if rows[y][x * 4 + 3] > 8]
    if not pts:
        return None
    return (min(p[0] for p in pts), min(p[1] for p in pts),
            max(p[0] for p in pts), max(p[1] for p in pts))


def _fmt(v: float) -> str:
    return f"{v:g}"


def _vec(x: float, y: float) -> str:
    return f"{{x: {_fmt(x)}, y: {_fmt(y)}, z: 0}}"


def _replace_field(block: str, field: str, lines: list[str]) -> str:
    pattern = r"(?m)^    " + re.escape(field) + r":\n((?:    - \{[^\n]+\}\n)+)"
    if not re.search(pattern, block):
        raise ValueError(f"sprite definition has no {field} list")
    return re.sub(pattern, "    " + field + ":\n" + "\n".join(
        "    - " + line for line in lines) + "\n", block, count=1)


def _definition_span(text: str, name: str) -> tuple[int, int]:
    m = re.search(r"(?m)^    name: " + re.escape(name) + r"$", text)
    if not m:
        raise ValueError(f"UI.prefab has no sprite named {name}")
    start = text.rfind("\n  - DarkShiftLink:", 0, m.start())
    if start < 0:
        raise ValueError(f"cannot find the start of sprite {name}")
    start += 1                                  # skip the newline
    nxt = text.find("\n  - DarkShiftLink:", m.end())
    end = text.find("\n  premultipliedAlpha:", m.end())
    if nxt >= 0 and (end < 0 or nxt < end):
        end = nxt + 1
    elif end >= 0:
        end += 1
    else:
        raise ValueError(f"cannot find the end of sprite {name}")
    return start, end


def _update_definition(text: str, name: str, rect: tuple[int, int, int, int],
                       art_w: int, art_h: int, bbox: tuple[int, int, int, int],
                       atlas_w: int, atlas_h: int, new_uvs: bool) -> str:
    start, end = _definition_span(text, name)
    block = text[start:end]
    if not re.search(r"(?m)^    flipped: 0$", block):
        raise ValueError(f"{name}: only unrotated sprites can be injected")

    bx0, by0, bx1, by1 = bbox
    tw, th = bx1 - bx0 + 1, by1 - by0 + 1
    hx, hy = tw / 2.0, th / 2.0
    block = _replace_field(block, "boundsData",
                           [_vec(-hx, -hy), _vec(hx, hy)])
    block = _replace_field(block, "untrimmedBoundsData",
                           [_vec(0, 0), _vec(art_w, art_h)])

    x0, y0, x1, y1 = rect
    if new_uvs:
        u0, u1 = x0 / atlas_w, (x1 + 1) / atlas_w
        v0, v1 = 1 - (y1 + 1) / atlas_h, 1 - y0 / atlas_h
        block = _replace_field(block, "uvs", [
            _vec(u0, v0), _vec(u1, v0), _vec(u0, v1), _vec(u1, v1)])
    block = _replace_field(block, "positions", [
        _vec(-hx, -hy), _vec(hx, -hy), _vec(-hx, hy), _vec(hx, hy)])
    return text[:start] + block + text[end:]


def _find_space(occupied: list[bytearray], w: int, h: int,
                atlas_w: int, atlas_h: int) -> tuple[int, int, int, int] | None:
    def free(x: int, y: int) -> bool:
        return all(not occupied[yy][xx]
                   for yy in range(y, y + h) for xx in range(x, x + w))

    # Top-left scan, with a gutter, so placement is stable across rebuilds.
    for y in range(MARGIN, atlas_h - h - MARGIN + 1):
        for x in range(MARGIN, atlas_w - w - MARGIN + 1):
            if free(x, y):
                x1, y1 = x + w - 1, y + h - 1
                return x, y, x1, y1
    return None


def apply(project: Path) -> bool:
    pngs = sorted(ART_DIR.glob("*.png"))
    if not pngs:
        _log(f"no art in {ART_DIR}; nothing to inject")
        return True

    atlas = project / "Assets" / "Texture2D" / G.ATLAS_PNG
    prefab_path = project / PREFAB
    if not atlas.is_file() or not prefab_path.is_file():
        _log("missing UI atlas or prefab; cannot inject glyph art")
        return False

    atlas_w, atlas_h, rows = G.read_png(atlas)
    prefab = prefab_path.read_text(errors="replace")
    sprites = G.parse_sprite_definitions(prefab_path)

    # Occupancy: every authored sprite rect plus every non-transparent atlas pixel (bleed).
    occupied = [bytearray(atlas_w) for _ in range(atlas_h)]
    for info in sprites.values():
        x0, y0, x1, y1 = G.pixel_rect(info["uvs"], atlas_w, atlas_h)
        for y in range(y0, y1 + 1):
            for x in range(x0, x1 + 1):
                occupied[y][x] = 1
    for y in range(atlas_h):
        row = rows[y]
        for x in range(atlas_w):
            if row[x * 4 + 3] > 8:
                occupied[y][x] = 1

    placed: dict[str, dict] = {}
    for path in pngs:
        name = path.stem
        if name not in sprites:
            _log(f"{path.name}: no sprite named '{name}' in UI.prefab")
            return False
        w, h, new_rows = G.read_png(path)
        bbox = _alpha_bbox(new_rows, w, h)
        if bbox is None:
            _log(f"{path.name}: fully transparent")
            return False
        old = sprites[name]
        old_w, old_h = old["untrimmed_size"]
        if (w, h) == (old_w, old_h):
            x0, y0, x1, y1 = G.pixel_rect(old["uvs"], atlas_w, atlas_h)
            new_uvs = False
        else:
            rect = _find_space(occupied, w, h, atlas_w, atlas_h)
            if rect is None:
                _log(f"{path.name}: no free {w}x{h} region in the {atlas_w}x{atlas_h} atlas")
                return False
            x0, y0, x1, y1 = rect
            new_uvs = True
            for y in range(y0 - MARGIN, y1 + MARGIN + 1):
                for x in range(x0 - MARGIN, x1 + MARGIN + 1):
                    if 0 <= x < atlas_w and 0 <= y < atlas_h:
                        occupied[y][x] = 1

        for dy in range(h):
            src = new_rows[dy]
            dst = rows[y0 + dy]
            for dx in range(w):
                dst[(x0 + dx) * 4:(x0 + dx) * 4 + 4] = src[dx * 4:dx * 4 + 4]

        prefab = _update_definition(prefab, name, (x0, y0, x1, y1), w, h, bbox,
                                    atlas_w, atlas_h, new_uvs)
        placed[name] = {
            "source": str(path),
            "size": [w, h],
            "alpha_bbox": list(bbox),
            "atlas_rect": [x0, y0, x1, y1],
            "replaced_rect": list(G.pixel_rect(old["uvs"], atlas_w, atlas_h)),
            "new_uvs": new_uvs,
        }
        _log(f"{name}: {w}x{h} -> atlas rect {(x0, y0, x1, y1)}"
             + (" (new UVs)" if new_uvs else " (in place)"))

    G.write_png(atlas, atlas_w, atlas_h, rows)
    prefab_path.write_text(prefab)
    evidence = C.artifacts_dir() / "glyph-reference" / "injected.json"
    evidence.parent.mkdir(parents=True, exist_ok=True)
    evidence.write_text(
        json.dumps(placed, indent=2, sort_keys=True) + "\n")
    return True


def verify(project: Path) -> list[tuple[str, bool, str]]:
    """Package gate: every supplied PNG's dimensions must be in the built prefab."""
    results: list[tuple[str, bool, str]] = []
    pngs = sorted(ART_DIR.glob("*.png"))
    if not pngs:
        return [("glyph art injected", False, "no art supplied")]
    prefab_path = project / PREFAB
    if not prefab_path.is_file():
        return [("glyph art injected", False, "UI.prefab missing")]
    sprites = G.parse_sprite_definitions(prefab_path)
    for path in pngs:
        w, h, _ = G.read_png(path)
        info = sprites.get(path.stem)
        ok = bool(info) and list(info["untrimmed_size"]) == [float(w), float(h)]
        results.append((path.stem, ok, f"{w}x{h}"))
    ok = all(item[1] for item in results)
    detail = ", ".join(f"{n}:{d}" for n, _o, d in results)
    return [("glyph art injected", ok,
             ("all in UI.prefab - " if ok else "MISMATCH - ") + detail)]
