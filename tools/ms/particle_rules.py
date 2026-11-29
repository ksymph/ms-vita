"""Particle-effect asset rules for the `project` stage.

The player's water entry/exit splash is two prefabs: the parent burst emits 25 (big) or 18
(small) particles, and each parent particle **births** a sub-emitter child burst of 30 or 20
particles. That is ~775 particles for a big entry and ~378 for a small exit, which shows up as a
visible 5-10 fps dip each time the player crosses a water surface.

Halving the child burst keeps the primary splash unchanged and removes about half of the total
particle work (25 + 25*15 = 400 instead of 25 + 25*30 = 775). The same rule applies to the sewer
and tar variants, which have the same parent/child structure.

The port's first cut used 30% for the child burst (30 -> 9, 20 -> 6), leaving the parent burst
unchanged. Device testing then selected the splash75 level from the runtime tester: every burst in
the prefab hierarchy is 75% of that first-cut state. The parent burst is therefore 25 -> 19 (big)
or 18 -> 14 (small), and the child is 9 -> 7 / 6 -> 5. A big crossing is ~152 particles and a
small one ~84, about one fifth of the original work.

The prefabs are identified by name because they are stable game assets, but the child is found
through the parent's serialized `SubModule` emitter reference rather than by document order.
"""

from __future__ import annotations

import re
from pathlib import Path

from . import common as C

# First-cut child burst scale, then the selected runtime splash75 test level applied to the whole
# hierarchy. The child therefore ends at 0.3 * 0.75 = 0.225 of its original burst; the parent at
# 0.75. This is exactly the `splash75` mode the operator validated on device.
SPLASH_CHILD_FIRST_CUT = 0.3
SPLASH_ALL_SCALE = 0.75
SPLASH_CHILD_SCALE = SPLASH_CHILD_FIRST_CUT * SPLASH_ALL_SCALE

SPLASH_PREFABS = (
    "Assets/GameObject/P SplashBig.prefab",
    "Assets/GameObject/P SplashSmall.prefab",
    "Assets/GameObject/P SewerSplashBig.prefab",
    "Assets/GameObject/P SewerSplashSmall.prefab",
    "Assets/GameObject/P TarSplashBig.prefab",
    "Assets/GameObject/P TarSplashSmall.prefab",
)

_PS_RE = re.compile(r"--- !u!198 &(\d+)\nParticleSystem:\n(.*?)(?=\n--- !u!|\Z)", re.S)
_SUB_RE = re.compile(
    r"\n  SubModule:\n(.*?)(?=\n  [A-Z][A-Za-z]+Module:)", re.S
)
_EMITTER_RE = re.compile(r"emitter: \{fileID: (\d+)\}")
_BURST_RE = re.compile(
    r"(countCurve:\n)((?:(?!\n      cycleCount:).)*)(\n      cycleCount:)", re.S
)
_COUNT_RE = re.compile(r"(scalar|minScalar): ([0-9.]+)")


def _log(msg: str) -> None:
    print(f"[particles] {msg}")


def _scale_count(value: str, scale: float) -> str:
    number = float(value)
    scaled = int(number * scale + 0.5)
    if number > 0 and scaled < 1:
        scaled = 1
    return str(scaled)


def _scale_bursts(body: str, scale: float) -> tuple[str, int]:
    changed = 0

    def burst(match: re.Match) -> str:
        nonlocal changed
        inner = _COUNT_RE.sub(
            lambda m: f"{m.group(1)}: {_scale_count(m.group(2), scale)}", match.group(2)
        )
        changed += 1
        return match.group(1) + inner + match.group(3)

    return _BURST_RE.sub(burst, body), changed


def _child_id(systems: list[tuple[str, str]]) -> str | None:
    for fid, body in systems:
        sub = _SUB_RE.search(body)
        if not sub or "enabled: 1" not in sub.group(1):
            continue
        emitter = _EMITTER_RE.search(sub.group(1))
        if emitter:
            return emitter.group(1)
    return None


def apply(project: Path) -> bool:
    ok = True
    for rel in SPLASH_PREFABS:
        path = project / rel
        if not path.is_file():
            _log(f"missing {rel}; splash sub-emitter rule cannot run")
            ok = False
            continue

        text = path.read_text()
        systems = [(m.group(1), m.group(2)) for m in _PS_RE.finditer(text)]
        child = _child_id(systems)
        if child is None:
            _log(f"{rel}: no enabled sub-emitter parent; structure changed")
            ok = False
            continue

        total = [0]

        def replace(m: re.Match) -> str:
            scale = SPLASH_CHILD_SCALE if m.group(1) == child else SPLASH_ALL_SCALE
            body, count = _scale_bursts(m.group(2), scale)
            total[0] += count
            return f"--- !u!198 &{m.group(1)}\nParticleSystem:\n{body}"

        updated = _PS_RE.sub(replace, text)
        if total[0] == 0:
            _log(f"{rel}: systems {[fid for fid, _ in systems]} have no burst count to scale")
            ok = False
            continue
        if updated == text:
            _log(f"{rel}: burst scale produced no change")
            ok = False
            continue

        path.write_text(updated)
        _log(f"{rel}: parent bursts {SPLASH_ALL_SCALE:.0%}, child {child} "
             f"{SPLASH_CHILD_SCALE:.1%} ({total[0]} burst curve(s))")

    return ok
