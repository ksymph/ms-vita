"""Host-only world-map analysis for MS-301: derive the build scene list from the rip.

The PC build has 524 scenes but the port packs seven by hand. This tool reads the
authored world data and produces a *justified* list instead of a guess:

* ``Assets/GameObject/WorldData.prefab`` holds 499 ``MapData`` entries. Each has a
  map-local ``Position``/``Size``, an ``IsIndoor`` flag, and ``Doors`` (map-local
  position + ``EDirection``). ``MapData.GetFullPosition()`` adds the owning
  ``MapArea.MinimapOffset`` from ``Assets/Resources/mapareas/*.prefab``, so the
  graph uses *global* grid coordinates, not raw ``Position`` values.
* The game's ``Transition.PlayerContact`` finds the target map one grid cell past
  a door in its direction with the same ``IsIndoor``; ``DoorTransition.Interact``
  does the same lookup with the opposite ``IsIndoor``. Both are modelled here.
* A BFS from ``MountainPath_North1`` (the first playable scene after New Game)
  visits every map reachable without cheats. Anything left over must be in
  ``MapData.unchartedScenes`` or the analysis fails loudly.
* The 25 scenes with no ``MapData`` entry (bootstrap, intro/outro cutscenes, the
  monster gallery, one picture scene) are explicit seeds with recorded reasons.

Outputs in ``artifacts/scene-coverage/`` (generated, never committed):

* ``report.json`` — sources, counts, regions, graph edges, exceptions and reasons;
* ``scene-list.txt`` — the ordered full scene list, one ``Assets/Scenes/…`` path per
  line, consumed by ``project`` with ``MS_SCENE_MODE=list``;
* ``regions.json`` — region name → scene paths, for region-by-region rollout.

No timestamps go into the outputs: packaging the same rip must give the same report.
Run standalone with ``python3 tools/ms/scene_coverage.py [--check]``.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
from collections import deque
from pathlib import Path

if __package__ in (None, ""):  # allow `python3 tools/ms/scene_coverage.py`
    import sys
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    from ms import common as C
else:
    from . import common as C

START_MAP = "MountainPath_North1"

# The bootstrap pair must stay at build indices 0/1 and the New Game chain must
# be present for the title -> gameplay path to work (see pipeline._POC_SCENES).
BOOTSTRAP_SCENES = ("MainMenu", "MainScene")
NEW_GAME_SCENES = ("MountainPath_Intro", "KeepersStronghold_Intro")

# MapData.unchartedScenes (work/decomp/game/MapData.cs:38). These maps are entered
# by script/secret rather than the door graph. Keep in sync with the game source;
# the report lists which ones the graph actually failed to reach.
UNCHARTED_SCENES = (
    "MountainPath_OldBuranHouse",
    "SnowyPeaks_ClothesmakerHouse",
    "Underworld_Entrance",
    "MysticalWorkshop_Vertraag",
    "KeeperStronghold_EndOfTime",
    "MountainPath_HiddenChampion",
)

# Scene-name prefixes that differ from their MapArea display/prefix spelling.
REGION_ALIASES = {
    "KeeperStronghold": "KeepersStronghold",
    "BlueCave": "BlueCaves",
}

# EDirection (Top, Right, Bottom, Left). Transition/DoorTransition add one of
# these grid cells to the door position before searching for the target map.
_DIRECTIONS = {0: (0, 1), 1: (1, 0), 2: (0, -1), 3: (-1, 0)}
_DIRECTION_NAMES = {0: "Top", 1: "Right", 2: "Bottom", 3: "Left"}

_VEC_RE = re.compile(r"\{x: (-?[\d.]+), y: (-?[\d.]+)\}")
_GUID_RE = re.compile(r"guid: ([0-9a-f]{32})")


class CoverageError(RuntimeError):
    """The rip's world data does not support a complete scene list."""


def _log(msg: str) -> None:
    print(f"[coverage] {msg}")


def _vec(value: str | None, what: str) -> tuple[float, float]:
    m = _VEC_RE.search(value or "")
    if not m:
        raise CoverageError(f"cannot parse {what}: {value!r}")
    return float(m.group(1)), float(m.group(2))


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _area_offsets(project: Path) -> dict[str, dict]:
    """MapArea prefab GUID -> {offset, name, prefab}."""
    areas: dict[str, dict] = {}
    folder = project / "Assets" / "Resources" / "mapareas"
    for meta in sorted(folder.glob("*.prefab.meta")):
        guid = _GUID_RE.search(meta.read_text(errors="replace"))
        if not guid:
            raise CoverageError(f"no GUID in {meta}")
        text = meta.with_suffix("").read_text(errors="replace")
        offset = re.search(r"^  MinimapOffset: (\{[^\n]+\})$", text, re.M)
        name = re.search(r"^  Name: (.+)$", text, re.M)
        areas[guid.group(1)] = {
            "offset": _vec(offset.group(1) if offset else None, f"{meta.stem} MinimapOffset"),
            "name": name.group(1).strip() if name else meta.stem,
            "prefab": meta.with_suffix("").relative_to(project).as_posix(),
        }
    if not areas:
        raise CoverageError(f"no MapArea prefabs in {folder}")
    return areas


def _parse_maps(prefab: Path) -> list[dict]:
    """Parse the ``Maps:`` list of WorldData.prefab (a regular Unity YAML list)."""
    lines = prefab.read_text(errors="replace").splitlines()
    start = next((i for i, line in enumerate(lines) if line == "  Maps:"), None)
    if start is None:
        raise CoverageError(f"{prefab} has no Maps list")

    maps: list[dict] = []
    current: dict | None = None
    for line in lines[start + 1:]:
        if line.startswith("---") or re.match(r"^  [A-Za-z_]", line):
            break                              # end of the Maps list
        if line.startswith("  - Position:"):   # new MapData entry
            if current:
                maps.append(current)
            current = {"doors": []}
            current["pos"] = _vec(line.split(": ", 1)[1], "MapData.Position")
            continue
        if current is None:
            continue
        body = line.strip()
        if body.startswith("MapArea:"):
            guid = _GUID_RE.search(body)
            if not guid:
                raise CoverageError(f"MapData has no MapArea guid: {body}")
            current["area"] = guid.group(1)
        elif body.startswith("Size:"):
            current["size"] = _vec(body.split(": ", 1)[1], "MapData.Size")
        elif body.startswith("SceneName:"):
            current["name"] = body.split(": ", 1)[1].strip()
        elif body.startswith("IsIndoor:"):
            current["indoor"] = body.endswith("1")
        elif body.startswith("HasTeleporter:"):
            current["teleporter"] = body.endswith("1")
        elif line.startswith("    - Position:"):  # DoorEntry item
            current["doors"].append({"pos": _vec(body, "Door.Position")})
        elif body.startswith("Direction:") and current["doors"]:
            current["doors"][-1]["direction"] = int(body.split(": ", 1)[1])
    if current:
        maps.append(current)

    for index, m in enumerate(maps):
        for field in ("name", "area", "pos", "size", "indoor"):
            if field not in m:
                raise CoverageError(f"MapData #{index} has no {field}")
        for door in m["doors"]:
            if "direction" not in door or door["direction"] not in _DIRECTIONS:
                raise CoverageError(f"{m['name']}: door has invalid direction {door}")
    return maps


def _build_scenes(project: Path) -> list[dict]:
    """The rip's canonical scene list: path, name and GUID from EditorBuildSettings."""
    path = project / "ProjectSettings" / "EditorBuildSettings.asset"
    if not path.is_file():
        raise CoverageError(f"missing {path}")
    text = path.read_text(errors="replace")
    scenes = [
        {"path": m.group(2), "name": Path(m.group(2)).stem, "guid": m.group(3)}
        for m in re.finditer(
            r"  - enabled: (\d+)\n    path: ([^\n]+)\n    guid: ([^\n]+)\n", text)
        if m.group(1) == "1"
    ]
    if not scenes:
        raise CoverageError(f"no enabled scenes in {path}")
    return scenes


def _contains(m: dict, point: tuple[float, float]) -> bool:
    x, y = point
    return m["gx"] <= x < m["gx"] + m["size"][0] and m["gy"] <= y < m["gy"] + m["size"][1]


def _touches(a: dict, b: dict) -> bool:
    """Adjacent rectangles with an overlapping edge span (diagnostic edges only)."""
    x_overlap = max(a["gx"], b["gx"]) < min(a["gx"] + a["size"][0], b["gx"] + b["size"][0])
    y_overlap = max(a["gy"], b["gy"]) < min(a["gy"] + a["size"][1], b["gy"] + b["size"][1])
    edge_x = x_overlap and (abs(a["gx"] + a["size"][0] - b["gx"]) < 1e-6
                            or abs(b["gx"] + b["size"][0] - a["gx"]) < 1e-6)
    edge_y = y_overlap and (abs(a["gy"] + a["size"][1] - b["gy"]) < 1e-6
                            or abs(b["gy"] + b["size"][1] - a["gy"]) < 1e-6)
    return edge_x or edge_y


def region_of(scene_name: str) -> str:
    """Group scenes by their name prefix, normalising the two spelling variants."""
    prefix = scene_name.split("_", 1)[0]
    return REGION_ALIASES.get(prefix, prefix)


def _graph(maps: list[dict]) -> tuple[dict[str, list[dict]], dict[str, list[dict]], list[dict]]:
    """Return (door edges by scene, adjacent edges by scene, dangling doors)."""
    edges: dict[str, list[dict]] = {m["name"]: [] for m in maps}
    adjacent: dict[str, list[dict]] = {m["name"]: [] for m in maps}
    dangling: list[dict] = []
    for m in maps:
        for door in m["doors"]:
            dx, dy = _DIRECTIONS[door["direction"]]
            # Local door position + area offset makes the point global, like
            # MinimapEntry.Position in the game; door positions are map-local.
            point = (m["gx"] + door["pos"][0] + dx, m["gy"] + door["pos"][1] + dy)
            targets = [n for n in maps if n is not m and _contains(n, point)]
            if not targets:
                dangling.append({"scene": m["name"], "point": point,
                                 "direction": _DIRECTION_NAMES[door["direction"]]})
            for n in targets:
                edges[m["name"]].append({
                    "target": n["name"],
                    "kind": "door" if n["indoor"] == m["indoor"] else "door-indoor",
                    "point": point,
                })
        for n in maps:
            if n is not m and n["indoor"] == m["indoor"] and _touches(m, n):
                adjacent[m["name"]].append({"target": n["name"]})
    for group in (edges, adjacent):
        for name in group:
            group[name].sort(key=lambda e: e["target"])
    dangling.sort(key=lambda d: (d["scene"], d["point"]))
    return edges, adjacent, dangling


def _bfs(edges: dict[str, list[dict]], start: str) -> list[str]:
    if start not in edges:
        raise CoverageError(f"start scene {start} is not in the world map")
    seen = [start]
    visited = {start}
    queue = deque([start])
    while queue:
        for edge in edges[queue.popleft()]:
            if edge["target"] not in visited:
                visited.add(edge["target"])
                seen.append(edge["target"])
                queue.append(edge["target"])
    return seen


def analyze(project: Path | None = None) -> dict:
    """Build the coverage report from the rip. Raises CoverageError on ambiguity."""
    project = Path(project or C.rip_project_dir())
    world = project / "Assets" / "GameObject" / "WorldData.prefab"
    if not world.is_file():
        raise CoverageError(f"missing {world}")
    areas = _area_offsets(project)
    maps = _parse_maps(world)
    scenes = _build_scenes(project)
    scene_by_name = {s["name"]: s for s in scenes}
    if len(scene_by_name) != len(scenes):
        raise CoverageError("duplicate scene names in EditorBuildSettings")

    names = [m["name"] for m in maps]
    if len(set(names)) != len(names):
        raise CoverageError("duplicate SceneName in WorldData.prefab")
    unknown = sorted(set(names) - set(scene_by_name))
    if unknown:
        raise CoverageError(f"map scenes missing from EditorBuildSettings: {unknown}")

    for m in maps:
        if m["area"] not in areas:
            raise CoverageError(f"{m['name']}: unknown MapArea guid {m['area']}")
        area = areas[m["area"]]
        m["gx"] = m["pos"][0] + area["offset"][0]
        m["gy"] = m["pos"][1] + area["offset"][1]
        m["region"] = region_of(m["name"])
        m["area_name"] = area["name"]

    edges, adjacent, dangling = _graph(maps)
    reachable = _bfs(edges, START_MAP)
    map_by_name = {m["name"]: m for m in maps}
    unreachable = sorted(set(names) - set(reachable))
    bad_unreachable = [n for n in unreachable if n not in UNCHARTED_SCENES]
    if bad_unreachable:
        raise CoverageError(
            f"unreachable maps outside MapData.unchartedScenes (graph or rip changed): "
            f"{bad_unreachable}")

    # Non-map scenes are cutscenes/bootstrap/specials. They cannot be derived from
    # door geometry, so include every one with an explicit reason.
    non_map = sorted(set(scene_by_name) - set(names))
    seeds: list[dict] = []
    for name in BOOTSTRAP_SCENES:
        if name not in scene_by_name:
            raise CoverageError(f"bootstrap scene {name} missing from the rip")
        seeds.append({"scene": name, "reason": "bootstrap", "region": "Bootstrap"})
    for name in NEW_GAME_SCENES:
        if name not in scene_by_name:
            raise CoverageError(f"New Game scene {name} missing from the rip")
        seeds.append({"scene": name, "reason": "new-game-chain", "region": region_of(name)})
    for name in non_map:
        if name in BOOTSTRAP_SCENES or name in NEW_GAME_SCENES:
            continue
        if name.endswith("Outro") or name.endswith("Outro2") or name.endswith("Outro3"):
            reason = "region-outro-cutscene"
        elif name == "AllMonsters":
            reason = "menu-gallery"
        else:
            reason = "special-scene (no MapData entry)"
        seeds.append({"scene": name, "reason": reason, "region": region_of(name)})

    ordered_names: list[str] = []
    seen_names: set[str] = set()

    def add(name: str) -> None:
        if name not in seen_names:
            seen_names.add(name)
            ordered_names.append(name)

    for seed in seeds:
        if seed["reason"] in ("bootstrap", "new-game-chain"):
            add(seed["scene"])
    for name in reachable:
        add(name)
    for name in unreachable:
        add(name)
    for seed in seeds:
        if seed["reason"] not in ("bootstrap", "new-game-chain"):
            add(seed["scene"])
    if set(ordered_names) != set(scene_by_name):
        raise CoverageError("derived scene list does not cover EditorBuildSettings")

    # Group by region in first-discovery order (which follows the New Game route).
    region_order: list[str] = []
    regions: dict[str, dict] = {}
    for name in ordered_names:
        region = ("Bootstrap" if name in BOOTSTRAP_SCENES
                  else region_of(name))
        if region not in regions:
            region_order.append(region)
            regions[region] = {"name": region, "scenes": [], "maps": 0}
        regions[region]["scenes"].append(scene_by_name[name]["path"])
        if name in map_by_name:
            regions[region]["maps"] += 1
    for region in regions.values():
        displays = sorted({m["area_name"] for m in maps if region_of(m["name"]) == region["name"]})
        region["display"] = ", ".join(displays)

    edge_count = sum(len(v) for v in edges.values())
    return {
        "schema": 1,
        "sources": {
            "world_data": world.relative_to(project).as_posix(),
            "world_data_sha256": _sha256(world),
            "build_settings": "ProjectSettings/EditorBuildSettings.asset",
            "build_settings_sha256": _sha256(project / "ProjectSettings" / "EditorBuildSettings.asset"),
            "map_areas": len(areas),
        },
        "counts": {
            "scenes": len(scenes),
            "maps": len(maps),
            "reachable_maps": len(reachable),
            "unreachable_maps": len(unreachable),
            "non_map_scenes": len(non_map),
            "door_edges": edge_count,
            "adjacent_edges": sum(len(v) for v in adjacent.values()),
            "dangling_doors": len(dangling),
            "regions": len(regions),
        },
        "start": START_MAP,
        "region_order": region_order,
        "regions": regions,
        "scene_list": [scene_by_name[n]["path"] for n in ordered_names],
        "seeds": seeds,
        "exceptions": [
            {"scene": n, "reason": "MapData.unchartedScenes; entered by script/secret",
             "reachable_by_doors": n in reachable}
            for n in sorted(set(UNCHARTED_SCENES) & set(names))
        ],
        "dangling_doors": dangling,
        "reachable_maps": reachable,
        "unreachable_maps": unreachable,
        "edges": edges,
        "adjacent": adjacent,
    }


def output_paths(root: Path | None = None) -> dict[str, Path]:
    folder = Path(root or C.artifacts_dir()) / "scene-coverage"
    return {"folder": folder, "report": folder / "report.json",
            "list": folder / "scene-list.txt", "regions": folder / "regions.json"}


def write(report: dict, root: Path | None = None) -> list[Path]:
    """Write the generated report/list; returns the paths written."""
    paths = output_paths(root)
    paths["folder"].mkdir(parents=True, exist_ok=True)
    payload = json.dumps(report, indent=2, sort_keys=True) + "\n"
    paths["report"].write_text(payload)
    paths["list"].write_text("\n".join(report["scene_list"]) + "\n")
    paths["regions"].write_text(json.dumps(report["regions"], indent=2, sort_keys=True) + "\n")
    return [paths["report"], paths["list"], paths["regions"]]


def select_scenes(
    project: Path | None,
    *,
    mode: str,
    regions: tuple[str, ...] = (),
    required: tuple[str, ...] = (),
) -> tuple[list[str], dict]:
    """Resolve MS_SCENE_MODE to scene paths (subset of the rip's ordered list).

    The caller reorders nothing: the returned paths are a set membership filter
    applied to the rip's EditorBuildSettings order, so build indices stay stable.
    ``poc`` is the hand-picked seven-scene bisect build; ``all`` is all enabled
    scenes; ``list`` is the generated coverage list, optionally filtered to the
    named regions (bootstrap and New Game scenes always stay in).
    """
    report = analyze(project)
    all_paths = report["scene_list"]
    if mode == "poc":
        chosen = list(required)
    elif mode == "all":
        chosen = all_paths
    elif mode == "list":
        if not regions:
            chosen = all_paths
        else:
            wanted = {REGION_ALIASES.get(r, r) for r in regions}
            known = {r for r in report["region_order"] if r not in ("Bootstrap",)}
            unknown = sorted(wanted - known)
            if unknown:
                raise CoverageError(
                    f"unknown scene region(s): {', '.join(unknown)}; "
                    f"available: {', '.join(sorted(known))}")
            by_path = {s["path"]: s for s in _build_scenes(Path(project or C.rip_project_dir()))}
            required_names = {Path(p).stem for p in required}
            def in_region(path: str) -> bool:
                name = by_path[path]["name"]
                return (region_of(name) in wanted
                        or name in BOOTSTRAP_SCENES
                        or name in NEW_GAME_SCENES
                        or name in required_names)
            chosen = [p for p in all_paths if in_region(p)]
    else:
        raise CoverageError(f"unknown MS_SCENE_MODE {mode!r} (expected poc, all or list)")
    missing = [p for p in required if p not in chosen]
    if missing:
        raise CoverageError(f"scene mode {mode!r} would omit required scenes: {missing}")
    detail = {
        "mode": mode,
        "regions": list(regions),
        "available_regions": report["region_order"],
        "counts": report["counts"],
        "selected": len(chosen),
    }
    return chosen, detail


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description="Derive the scene list from the rip's world map")
    p.add_argument("--check", action="store_true", help="validate only; do not write artifacts")
    p.add_argument("--project", type=Path, default=None, help="rip ExportProject (default: configured)")
    args = p.parse_args(argv)

    try:
        report = analyze(args.project)
        if not args.check:
            for path in write(report):
                _log(f"wrote {path}")
        c = report["counts"]
        _log(f"scenes={c['scenes']} maps={c['maps']} reachable={c['reachable_maps']} "
             f"unreachable={c['unreachable_maps']} regions={c['regions']} "
             f"dangling_doors={c['dangling_doors']}")
        _log("region order: " + ", ".join(report["region_order"]))
        for exc in report["exceptions"]:
            _log(f"exception: {exc['scene']} — {exc['reason']}")
        return 0
    except CoverageError as e:
        print(f"[coverage] FAIL {e}")
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
