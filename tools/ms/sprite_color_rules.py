"""Sprite-colour repair for the `project` stage.

The AssetRipper export stores ``_color: {r: 0.5, g: 0.5, b: 0.5, a: 1}`` on the vast
majority of tk2d sprite components (12,970 entries across 838 prefabs/scenes), while only a
quarter are explicit white. Unity's tk2d sprite default is white; 0.5 gray is AssetRipper's
serialized default, not the game's art. The runtime sets gray/white explicitly for disabled
buttons, dead monsters and light-affected objects, so the prefab default should be white.

Device symptom before this rule: opaque tilemap ground/rocks used runtime-generated white vertex
colours and looked correct, while every serialized sprite (trees, UI, logo, monsters) was
multiplied by 0.5 and looked dim.
"""

from __future__ import annotations

from pathlib import Path

# Only the exact serialized default; intentional greys (0.376, 0.502, alpha/gradient variants)
# and the runtime GameDefines.Gray states are left alone.
_REPLACEMENTS = (
    # serialized sprite/text defaults (AssetRipper's tk2d default)
    ("_color: {r: 0.5, g: 0.5, b: 0.5, a: 1}",
     "_color: {r: 1, g: 1, b: 1, a: 1}"),
    ("_color: {r: 0.5019608, g: 0.5019608, b: 0.5019608, a: 1}",
     "_color: {r: 1, g: 1, b: 1, a: 1}"),
    ("_color2: {r: 0.5, g: 0.5, b: 0.5, a: 1}",
     "_color2: {r: 1, g: 1, b: 1, a: 1}"),
    ("_color2: {r: 0.5019608, g: 0.5019608, b: 0.5019608, a: 1}",
     "_color2: {r: 1, g: 1, b: 1, a: 1}"),
    ("color: {r: 0.5, g: 0.5, b: 0.5, a: 1}",
     "color: {r: 1, g: 1, b: 1, a: 1}"),
    ("color: {r: 0.5019608, g: 0.5019608, b: 0.5019608, a: 1}",
     "color: {r: 1, g: 1, b: 1, a: 1}"),
    # MenuListItem multiplies its text colour by this and then by 2. 0.75 puts normal text
    # just under the selection pulse's 0.8 minimum, so hovering visibly brightens and returning
    # does not leave a dark item.
    ("TextColorOverride: {r: 0.5, g: 0.5, b: 0.5, a: 1}",
     "TextColorOverride: {r: 0.75, g: 0.75, b: 0.75, a: 1}"),
    # SelectionView's bright pulse starts here.
    ("GlowingColor: {r: 0.75, g: 0.75, b: 0.75, a: 1}",
     "GlowingColor: {r: 1, g: 1, b: 1, a: 1}"),
)


def _log(message: str) -> None:
    print(f"[sprite-colors] {message}")


def apply(project: Path) -> bool:
    changed = 0
    files = 0
    for path in project.rglob("*"):
        if path.suffix not in (".prefab", ".unity", ".asset"):
            continue
        try:
            text = path.read_text(encoding="utf-8", errors="surrogateescape")
        except OSError:
            continue
        count = 0
        for old, new in _REPLACEMENTS:
            hits = text.count(old)
            if hits:
                text = text.replace(old, new)
                count += hits
        if not count:
            continue
        path.write_text(text, encoding="utf-8", errors="surrogateescape")
        changed += count
        files += 1

    _log(f"default grey _color -> white on {changed} sprite(s) in {files} file(s)")
    return changed > 0
