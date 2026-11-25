"""Scene/asset rules the `project` stage applies after the rip is copied.

These are not rendering or audio rules; they remove build-breaking leftovers of the
AssetRipper export:

1. **Dropped components.** `code` removes the vendored Rewired integration types, so any
   scene component whose script was one of those types is a missing script. The worst one is
   `Rewired.InputManager` on `MainScene`'s `InputManager` object: its serialized
   `ControllerDataFiles` graph makes Unity load every Rewired controller prefab during the
   build (187 "script is missing" warnings) and at boot. The game never reads
   `GameController.InputManager` (the field is null in the scene and the shim owns input), so
   the component is removed.

2. **Asset -> scene reference cycles.** Unity's build dependency walker follows a scene's
   asset references and an asset's scene references. AssetRipper exported
   `NameMonstersAction.gameObject` as a reference to the `MapSettings` object in
   `MountainPath_North1`; because that scene references the asset, the walker never
   terminates. Measured: the build sat in `BuildPlayerInternalNoCheck` for 40+ minutes,
   logging `Do not use ReadObjectThreaded on scene objects!` per object and growing past
   6.6 GB before it was killed. The field is only used as the GameObject that hosts the
   `Timer` between monster-name prompts, so the reference is nulled here and `code`
   (`redirect-field-get`) rewrites the field read to `ScriptOwner.gameObject` — a live object
   in the same scene. The build then completes in ~2 minutes.

3. **PC-only interactive prompts.** `MainScene`'s name-entry menu has a `TextInput` button that
   toggles a desktop keyboard field. Its `PlatformSpecificComponent` is supposed to remove it on
   non-Standalone platforms, but `IsValidForPlatform()` only compares the serialized value and
   never checks `Application.platform`, so it survives on Vita. The rule switches the prompt off
   by `InputType` (`MS-102`).

4. **PC-only menu items.** The title menu carries an Exit item. The Vita leaves a game through
   the PS button's LiveArea menu, and a native exit from this player faults in Unity's pthread
   shim, so the item is hidden: `code` (`drop-menu-item`) keeps it out of the runtime list and
   this rule switches its GameObject off, because an inactive item that is still in the list
   would be selectable and invisible, and a listed-but-dropped item would still draw.

5. **The title panel is one row shorter.** The panel is a `tk2dSlicedSprite` on the two
   `MenuList` objects, sized for the PC menu's five rows. With Exit hidden the bottom row is
   empty, so the panel loses one row height and the social row moves up into the freed slot.

6. **Port-version footer.** A copy of the PC `VersionInfo` text is authored bottom-left,
   reading `ms-vita <PORT_VERSION>`. The PC string stays untouched bottom-right. The copy is a
   *child* of `VersionInfo` so it inherits the exact same show/hide lifecycle (`MainMenu.Start`
   activates the parent, `SaveGameMenu` hides it) with no IL patch.

7. **Asset → scene reference cycles (MS-301).** AssetRipper exported cutscene `ScriptNode`
   ScriptableObjects as `.asset` files. A scene's `ScriptOwner.nodes` references those assets,
   and the assets reference GameObjects *back inside the same scene* (`DialogueAction.Narrator`,
   `MoveAction.Target`, …). Unity's dependency walker follows both edges and never terminates:
   a MountainPath build sat at 100% CPU, 3.8 GB and no output for 12 minutes before being killed.
   Nulling the fields would break every cutscene, so the rule **inlines** the cycle-forming asset
   documents into the owning scene as scene-local `MonoBehaviour` objects and rewrites the
   scene's external GUID references to local fileIDs. The asset still drives the same objects,
   but the scene no longer points at the external asset.

   Inlining alone is not enough: Unity imports *every* file under `Assets/`, including the
   original assets that are now unreferenced. Those still contain the scene references, so a
   cold import follows them into the scene and loops again (measured: 2.5M
   `Do not use ReadObjectThreaded on scene objects!` lines, RSS climbing past 18 GB). After inlining,
   the rule deletes assets that still reference a scene and are not reachable from any scene or
   prefab. The gate below fails if a reachable asset still has a scene reference (including ones
   revealed by the newly inlined docs).
"""

from __future__ import annotations

import re
from pathlib import Path

from . import common as C

# (scene, script fileID, why). The fileID is the MonoScript fileID AssetRipper wrote into
# the scene; the script GUID is the game assembly's, so the pair identifies the component.
DROPPED_COMPONENTS = (
    (
        "Assets/Scenes/MainScene.unity",
        "-1718233253",
        "Rewired.InputManager (vendored integration dropped by `code`; never read by the game)",
    ),
)

# Asset fields that point at a scene. Unity's build dependency walker follows a scene's asset
# references and an asset's scene references, so an asset that references the scene referencing
# it never finishes (measured: 40+ minutes, 6.6 GB, `Do not use ReadObjectThreaded on scene
# objects!` per object, killed). The reference cannot survive into the build; null it and let
# `code` (redirect-field-get) read a live object instead.
SCENE_REFERENCE_FIELDS = (
    {
        "asset": "Assets/MonoBehaviour/MonoBehaviour_4902.asset",
        "field": "gameObject",
        "why": "NameMonstersAction.gameObject is only the Timer host; `code` reads "
               "ScriptOwner.gameObject instead",
    },
)

# PC-only interactive prompts to switch off in the name-entry menu (MS-102).
#
# The prompt is a `ButtonView` whose serialized `InputType` is
# `EInputType.ToggleDirectKeyboardInput` (13), parented to the `TextInput` GameObject. It is not
# destroyed on Vita because `PlatformSpecificComponent.IsValidForPlatform()` compares the
# serialized value to `Standalone` and never checks `Application.platform`. The shim maps the
# action to no key, so the only way to reach direct input is clicking this button — with it off,
# the label and the click area are gone and the letter grid is the only path.
#
# Selected by `InputType`, not by name, so a rename in a later rip does not silently reintroduce
# the prompt; the rule fails if the ButtonView is no longer there.
DISABLE_INPUT_PROMPTS = (
    {
        "scene": "Assets/Scenes/MainScene.unity",
        "input_type": 13,
        "parent_name": "TextInput",
        "why": "PC 'Text Input' keyboard toggle; the Vita has no keyboard",
    },
)

# PC-only menu items to switch off (the port has no Exit item).
#
# Keyed on the serialized field the owning behaviour reads (`MainMenu.ButtonExit`), so a rename
# of the GameObject does not break it, and the IL op that drops the AddMenuItem call is keyed on
# the same field. Both must agree: an inactive item that is still added is selectable and
# invisible; an item that is dropped but still active draws at its authored position.
HIDE_MENU_ITEMS = (
    {
        "scene": "Assets/Scenes/MainMenu.unity",
        "field": "ButtonExit",
        "why": "Vita games are left with the PS button; a native exit faults in Unity's pthread shim",
    },
)

# Title-panel compaction after the Exit item is hidden (MS-105).
#
# The panel is a `tk2dSlicedSprite` on the `MenuList` GameObject itself, so its centre is the
# list's transform and resizing it also moves the items. The layout is fixed (FixedItemPositions)
# and the rows are 18 units apart, so the rule shrinks the panel by exactly one row and keeps the
# top edge, the header and the four items where they were:
#
#   panel height   140 -> 122        (one row shorter, borders intact)
#   list           y -4 -> +5        (centre +9, so the top stays and the bottom rises)
#   list Root      y -1 -> -10       (items stay put: parent +9, root -9)
#   bottom list    y -4 -> +5        (its panel stays coincident with the list panel)
#   bottom list Root y -1 -> +8      (icons +18: parent +9, root +9)
#
# Both list objects carry an identical, coincident panel today; keeping both coincident keeps the
# panel visible whichever list is showing. The rule asserts the authored values before changing
# them and is a no-op once applied, so a rip that moves the panel fails loudly instead of drifting.
COMPACT_MENU_PANEL = (
    {
        "scene": "Assets/Scenes/MainMenu.unity",
        "why": "the PC Exit item is hidden; one empty row of panel and the social row move up",
    },
)

# Port-version footer (MS-108). The child is mirrored around the camera centre so the two
# footers sit symmetrically: the parent's transform is (210, -136, -10), so the child's local
# position is (-420, 0, 0) and its anchor is LowerLeft (6) instead of LowerRight (8).
PORT_VERSION_LABEL = (
    {
        "scene": "Assets/Scenes/MainScene.unity",
        "owner_field": "VersionString",
        "source_name": "VersionInfo",
        "name": "PortVersionInfo",
        "why": "show the port version bottom-left without changing the PC version string",
    },
)

_DOC_RE = re.compile(r"(?ms)^--- !u!(\d+) &(\d+)\n(.*?)(?=^--- !u!|\Z)")


def _parse_docs(text: str) -> list[list[str]]:
    """Split a Unity YAML file into [class_id, file_id, body] documents."""
    return [[m.group(1), m.group(2), m.group(0)] for m in _DOC_RE.finditer(text)]


def _field(doc: str, name: str) -> str | None:
    m = re.search(r"^  " + re.escape(name) + r": ([^\n]*)$", doc, re.M)
    return m.group(1) if m else None


def _file_id(value: str | None) -> str | None:
    if not value:
        return None
    m = re.search(r"fileID: (\d+)", value)
    return m.group(1) if m else None


def _set_active(doc: str, active: bool) -> str:
    return re.sub(r"^  m_IsActive: [01]$", f"  m_IsActive: {1 if active else 0}", doc, count=1, flags=re.M)


def _children(doc: str) -> list[str]:
    m = re.search(r"(?ms)^  m_Children:\n((?:  - \{fileID: \d+\}\n)*)", doc)
    return re.findall(r"fileID: (\d+)", m.group(1)) if m else []


def _vec_y(doc: str, field: str) -> float | None:
    """The `y` of a two- or three-component vector field (`_dimensions`, `m_LocalPosition`)."""
    m = re.search(r"^  " + re.escape(field)
                  + r": \{x: [-\d.]+, y: ([-\d.]+)(?:, z: [-\d.]+)?\}$", doc, re.M)
    return float(m.group(1)) if m else None


def _set_vec_y(doc: str, field: str, y: float) -> str:
    return re.sub(r"^(  " + re.escape(field) + r": \{x: [-\d.]+, y: )[-\d.]+((?:, z: [-\d.]+)?\})$",
                  lambda m: m.group(1) + f"{y:g}" + m.group(2), doc, count=1, flags=re.M)


def _clone_doc(doc: list[str], new_id: int, gameobject_id: int | None = None) -> str:
    """Copy a YAML document with a fresh fileID, optionally rebinding its `m_GameObject`."""
    body = doc[2].replace(f"--- !u!{doc[0]} &{doc[1]}", f"--- !u!{doc[0]} &{new_id}", 1)
    if gameobject_id is not None:
        body = re.sub(r"^  m_GameObject: \{fileID: \d+\}$",
                      f"  m_GameObject: {{fileID: {gameobject_id}}}", body, count=1, flags=re.M)
    return body


def _parts_of_go(go_doc: str, by_id: dict[str, list[str]]) -> dict[str, str]:
    """The component fileIDs of a GameObject, keyed by Unity class id."""
    parts: dict[str, str] = {}
    for cid in re.findall(r"^  - component: \{fileID: (\d+)\}$", go_doc, re.M):
        doc = by_id.get(cid)
        if doc:
            parts.setdefault(doc[0], cid)
    return parts


def _log(msg: str) -> None:
    print(f"[scene] {msg}")


def _meta_guid(path: Path) -> str | None:
    meta = path.with_suffix(path.suffix + ".meta")
    if not meta.is_file():
        return None
    m = re.search(r"guid: ([0-9a-f]{32})", meta.read_text())
    return m.group(1) if m else None


def _enabled_scenes(project: Path) -> list[Path]:
    path = project / "ProjectSettings" / "EditorBuildSettings.asset"
    if not path.is_file():
        return []
    text = path.read_text()
    entries = re.findall(
        r"  - enabled: 1\n    path: ([^\n]+)\n    guid: [^\n]+\n", text
    )
    return [project / p for p in entries]


def _remove_dropped_components(project: Path) -> bool:
    ok = True
    for scene_rel, script_id, why in DROPPED_COMPONENTS:
        scene = project / scene_rel
        if not scene.is_file():
            _log(f"missing scene {scene_rel}; cannot remove {script_id}")
            ok = False
            continue
        text = scene.read_text(encoding="utf-8", errors="replace")
        removed = 0
        while True:
            m = re.search(
                r"--- !u!114 &(\d+)\nMonoBehaviour:\n(?:.*\n)*?(?=--- !u!|\Z)", text
            )
            if not m:
                break
            block = m.group(0)
            if f"m_Script: {{fileID: {script_id}," not in block:
                break
            component_id = m.group(1)
            go = re.search(r"m_GameObject: \{fileID: (\d+)\}", block)
            if not go:
                break
            # Remove the component document.
            text = text[: m.start()] + text[m.end():]
            # ...and its entry in the owning GameObject's m_Component list.
            needle = f"  - component: {{fileID: {component_id}}}\n"
            if needle not in text:
                _log(f"{scene_rel}: component {component_id} has no m_Component entry")
                ok = False
                break
            text = text.replace(needle, "", 1)
            removed += 1
        if removed == 0:
            _log(f"{scene_rel}: no component with script {script_id} found ({why})")
            ok = False
        else:
            scene.write_text(text)
            _log(f"{scene_rel}: removed {removed} component(s) with script {script_id} ({why})")
    return ok


def _break_cycles(project: Path) -> bool:
    ok = True
    for rule in SCENE_REFERENCE_FIELDS:
        asset = project / rule["asset"]
        field = rule["field"]
        why = rule["why"]
        if not asset.is_file():
            _log(f"missing asset for scene-reference rule: {rule['asset']}")
            ok = False
            continue
        text = asset.read_text(encoding="utf-8", errors="replace")
        m = re.search(
            r"^  " + re.escape(field) + r": \{fileID: \d+, guid: ([0-9a-f]{32}), type: 2\}$",
            text,
            re.M,
        )
        if not m:
            if re.search(r"^  " + re.escape(field) + r": \{fileID: 0\}$", text, re.M):
                continue   # already null; rule is idempotent
            _log(f"{rule['asset']}: no {field} reference to null")
            ok = False
            continue
        old_guid = m.group(1)
        replacement = f"  {field}: {{fileID: 0}}"
        text = text[: m.start()] + replacement + text[m.end():]
        asset.write_text(text)
        _log(f"{rule['asset']}: {field} scene reference {old_guid[:8]}… -> null ({why})")
    return ok


def _find_cycles(project: Path) -> list[str]:
    """Any remaining asset -> scene reference whose scene references the asset again.

    Kept as an exit criterion: a newly added scene that references an asset which points
    back at it would reintroduce the build hang, and the fix has to be explicit here.
    """
    problems = []
    scenes = _enabled_scenes(project)
    if not scenes:
        return problems

    # guid -> .asset path (one pass over Assets/**/*.asset.meta).
    assets: dict[str, Path] = {}
    for meta in (project / "Assets").rglob("*.asset.meta"):
        m = re.search(r"guid: ([0-9a-f]{32})", meta.read_text(errors="replace"))
        if m:
            assets[m.group(1)] = meta.with_suffix("")

    for scene in scenes:
        scene_guid = _meta_guid(scene)
        if not scene_guid:
            continue
        scene_text = scene.read_text(encoding="utf-8", errors="replace")
        for asset_guid in set(re.findall(r"guid: ([0-9a-f]{32}), type: 2\}", scene_text)):
            asset = assets.get(asset_guid)
            if asset is None or not asset.is_file():
                continue
            # Unity's own `LightingData.asset` is a scene sub-asset and legitimately lives
            # beside (and refers to) its scene; it does not trigger the walker loop (the
            # two-scene builds shipped it). Only gameplay assets matter here.
            if asset.name == "LightingData.asset":
                continue
            if scene_guid in asset.read_text(encoding="utf-8", errors="replace"):
                problems.append(
                    f"{asset.relative_to(project)} references {scene.relative_to(project)}"
                )
    return problems


def _disable_input_prompts(project: Path) -> bool:
    """Switch off PC-only interactive prompts (MS-102).

    Deactivating the object is safer than deleting YAML documents: every reference (the parent's
    `m_Children`, the ButtonView's `m_onMouseClick` target, the tk2d text component) stays valid,
    and Unity simply never enables the subtree.
    """
    ok = True
    for rule in DISABLE_INPUT_PROMPTS:
        scene = project / rule["scene"]
        if not scene.is_file():
            _log(f"missing scene {rule['scene']}; cannot disable the input prompt")
            ok = False
            continue

        text = scene.read_text(encoding="utf-8", errors="replace")
        docs = _parse_docs(text)

        buttons = [d for d in docs
                   if d[0] == "114" and _field(d[2], "InputType") == str(rule["input_type"])]
        if len(buttons) != 1:
            _log(f"{rule['scene']}: expected exactly one ButtonView with InputType "
                 f"{rule['input_type']}, found {len(buttons)} — the rip changed ({rule['why']})")
            ok = False
            continue

        button_go = _file_id(_field(buttons[0][2], "m_GameObject"))
        transforms = {d[1]: d for d in docs if d[0] == "4"}
        gameobjects = {d[1]: d for d in docs if d[0] == "1"}
        if button_go is None or button_go not in gameobjects:
            _log(f"{rule['scene']}: ButtonView has no GameObject")
            ok = False
            continue

        # The label sits on the parent (`TextInput`), the ButtonView is its child; switching the
        # parent off hides both. Fall back to the ButtonView itself if the hierarchy changed.
        targets = [button_go]
        transform = next((t for t in transforms.values()
                          if _file_id(_field(t[2], "m_GameObject")) == button_go), None)
        parent_transform = _file_id(_field(transform[2], "m_Father")) if transform else None
        parent_go = None
        if parent_transform and parent_transform in transforms:
            parent_go = _file_id(_field(transforms[parent_transform][2], "m_GameObject"))
        parent_name = None
        if parent_go and parent_go in gameobjects:
            parent_name = (_field(gameobjects[parent_go][2], "m_Name") or "").strip()
        if parent_go and parent_name == rule["parent_name"]:
            targets = [parent_go]
        else:
            _log(f"{rule['scene']}: parent of the input prompt is '{parent_name}', expected "
                 f"'{rule['parent_name']}'; disabling the ButtonView only")

        already = all(_field(gameobjects[t][2], "m_IsActive") == "0" for t in targets)
        if already:
            _log(f"{rule['scene']}: prompt already inactive ({rule['why']})")
            continue

        for target in targets:
            doc = gameobjects[target]
            new_doc = _set_active(doc[2], False)
            text = text.replace(doc[2], new_doc, 1)
            name = (_field(gameobjects[target][2], "m_Name") or "").strip()
            _log(f"{rule['scene']}: '{name}' set inactive ({rule['why']})")
        scene.write_text(text)
    return ok


def _hide_menu_items(project: Path) -> bool:
    """Switch off PC-only menu items by the serialized field that points at them."""
    ok = True
    for rule in HIDE_MENU_ITEMS:
        scene = project / rule["scene"]
        if not scene.is_file():
            _log(f"missing scene {rule['scene']}; cannot hide {rule['field']}")
            ok = False
            continue

        text = scene.read_text(encoding="utf-8", errors="replace")
        docs = _parse_docs(text)
        by_id = {d[1]: d for d in docs}
        components = {d[1]: d for d in docs if d[0] == "114"}
        gameobjects = {d[1]: d for d in docs if d[0] == "1"}

        # The owning behaviour serializes the item as a direct reference to its MenuListItem.
        owners = [d for d in docs
                  if d[0] == "114" and _file_id(_field(d[2], rule["field"]))]
        if len(owners) != 1:
            _log(f"{rule['scene']}: expected one behaviour with a {rule['field']} reference, "
                 f"found {len(owners)} — the rip changed ({rule['why']})")
            ok = False
            continue

        item = _file_id(_field(owners[0][2], rule["field"]))
        if item not in components:
            _log(f"{rule['scene']}: {rule['field']} points at {item}, which is not a component")
            ok = False
            continue

        target = _file_id(_field(components[item][2], "m_GameObject"))
        if target not in gameobjects:
            _log(f"{rule['scene']}: {rule['field']} component has no GameObject")
            ok = False
            continue

        name = (_field(gameobjects[target][2], "m_Name") or "").strip()
        if _field(gameobjects[target][2], "m_IsActive") == "0":
            _log(f"{rule['scene']}: '{name}' already inactive ({rule['why']})")
            continue

        doc = gameobjects[target]
        text = text.replace(doc[2], _set_active(doc[2], False), 1)
        scene.write_text(text)
        _log(f"{rule['scene']}: '{name}' set inactive ({rule['why']})")
    return ok


def _compact_menu_panel(project: Path) -> bool:
    """Drop one row from the title panel and move the social row into it (MS-105)."""
    ok = True
    for rule in COMPACT_MENU_PANEL:
        scene = project / rule["scene"]
        if not scene.is_file():
            _log(f"missing scene {rule['scene']}; cannot compact the menu panel")
            ok = False
            continue

        text = scene.read_text(encoding="utf-8", errors="replace")
        docs = _parse_docs(text)
        by_id = {d[1]: d for d in docs}
        components = {d[1]: d for d in docs if d[0] == "114"}
        gameobjects = {d[1]: d for d in docs if d[0] == "1"}

        owner = next((d for d in docs if d[0] == "114"
                      and _file_id(_field(d[2], "MenuList"))
                      and _file_id(_field(d[2], "MenuListBottom"))), None)
        if owner is None:
            _log(f"{rule['scene']}: no behaviour owning MenuList/MenuListBottom ({rule['why']})")
            ok = False
            continue

        def component(field_name: str) -> str | None:
            return _file_id(_field(owner[2], field_name))

        def gameobject_of(component_id: str | None) -> str | None:
            doc = components.get(component_id or "")
            return _file_id(_field(doc[2], "m_GameObject")) if doc else None

        def transform_of(go: str | None) -> str | None:
            return next((d[1] for d in docs
                         if d[0] == "4" and _file_id(_field(d[2], "m_GameObject")) == go), None)

        def root_of(transform_id: str) -> str | None:
            for child in _children(by_id[transform_id][2]):
                doc = next((d for d in docs if d[0] == "4" and d[1] == child), None)
                go = _file_id(_field(doc[2], "m_GameObject")) if doc else None
                name = (_field(gameobjects[go][2], "m_Name") or "").strip() if go in gameobjects else ""
                if name == "Root":
                    return child
            return None

        def slice_sprite(go: str | None) -> str | None:
            if not go:
                return None
            for component_id in re.findall(r"  - component: \{fileID: (\d+)\}",
                                           gameobjects[go][2]):
                doc = components.get(component_id)
                if doc and _field(doc[2], "_dimensions"):
                    return component_id
            return None

        list_tr = transform_of(gameobject_of(component("MenuList")))
        bottom_tr = transform_of(gameobject_of(component("MenuListBottom")))
        credits_tr = transform_of(gameobject_of(component("ButtonCredits")))
        exit_tr = transform_of(gameobject_of(component("ButtonExit")))
        list_sprite = slice_sprite(gameobject_of(component("MenuList")))
        bottom_sprite = slice_sprite(gameobject_of(component("MenuListBottom")))

        if not all((list_tr, bottom_tr, credits_tr, exit_tr, list_sprite, bottom_sprite)):
            _log(f"{rule['scene']}: menu panel or item is missing — the rip changed ({rule['why']})")
            ok = False
            continue

        list_root = root_of(list_tr)
        bottom_root = root_of(bottom_tr)
        if not (list_root and bottom_root):
            _log(f"{rule['scene']}: a menu list has no Root child — the rip changed")
            ok = False
            continue

        credit_y = _vec_y(by_id[credits_tr][2], "m_LocalPosition")
        exit_y = _vec_y(by_id[exit_tr][2], "m_LocalPosition")
        height = _vec_y(by_id[list_sprite][2], "_dimensions")
        if credit_y is None or exit_y is None or height is None:
            _log(f"{rule['scene']}: cannot read the item positions or the panel height")
            ok = False
            continue
        row = credit_y - exit_y
        if row <= 0 or height <= 2 * row:
            _log(f"{rule['scene']}: unexpected panel geometry (row={row}, height={height})")
            ok = False
            continue

        already = abs(height - (140 - row)) < 0.001 and abs(_vec_y(
            by_id[list_tr][2], "m_LocalPosition") - 5) < 0.001
        if already:
            _log(f"{rule['scene']}: panel already one row shorter ({rule['why']})")
            continue

        if abs(height - 140) > 0.001 or abs(_vec_y(by_id[list_tr][2],
                                                   "m_LocalPosition") + 4) > 0.001:
            _log(f"{rule['scene']}: authored panel is not the fifth-row layout "
                 f"(height={height}, list y={_vec_y(by_id[list_tr][2], 'm_LocalPosition')})"
                 f" — the rip changed")
            ok = False
            continue

        half = row / 2.0
        for transform_id, delta in ((list_tr, half), (bottom_tr, half),
                                    (list_root, -half), (bottom_root, half)):
            doc = by_id[transform_id]
            text = text.replace(doc[2], _set_vec_y(doc[2], "m_LocalPosition",
                                                   _vec_y(doc[2], "m_LocalPosition") + delta), 1)
        for sprite_id in (list_sprite, bottom_sprite):
            doc = by_id[sprite_id]
            text = text.replace(doc[2], _set_vec_y(doc[2], "_dimensions",
                                                   _vec_y(doc[2], "_dimensions") - row), 1)
        scene.write_text(text)
        _log(f"{rule['scene']}: panel height {height:g} -> {height - row:g} and the social row "
             f"moved up one row of {row:g} ({rule['why']})")
    return ok


def _add_port_version_label(project: Path) -> bool:
    """Author the `ms-vita <version>` footer as a child of the PC VersionInfo text (MS-108)."""
    expected = f"ms-vita {C.PORT_VERSION}"
    ok = True
    for rule in PORT_VERSION_LABEL:
        scene = project / rule["scene"]
        if not scene.is_file():
            _log(f"missing scene {rule['scene']}; cannot add the port version footer")
            ok = False
            continue

        text = scene.read_text(encoding="utf-8", errors="replace")
        docs = _parse_docs(text)
        by_id = {d[1]: d for d in docs}
        gameobjects = {d[1]: d for d in docs if d[0] == "1"}

        owners = [d for d in docs
                  if d[0] == "114" and _file_id(_field(d[2], rule["owner_field"]))]
        if len(owners) != 1:
            _log(f"{rule['scene']}: expected one behaviour with a {rule['owner_field']} field, "
                 f"found {len(owners)} — the rip changed ({rule['why']})")
            ok = False
            continue

        source_id = _file_id(_field(owners[0][2], rule["owner_field"]))
        source = by_id.get(source_id or "")
        source_go_id = _file_id(_field(source[2], "m_GameObject")) if source else None
        source_go = gameobjects.get(source_go_id or "")
        if source is None or source_go is None or "    text: " not in source[2]:
            _log(f"{rule['scene']}: {rule['owner_field']} is not a tk2dTextMesh ({rule['why']})")
            ok = False
            continue
        if (_field(source_go[2], "m_Name") or "").strip() != rule["source_name"]:
            _log(f"{rule['scene']}: the version text is no longer '{rule['source_name']}' "
                 f"({rule['why']})")
            ok = False
            continue

        parts = _parts_of_go(source_go[2], by_id)
        if not {"4", "23", "33", "114"} <= set(parts):
            _log(f"{rule['scene']}: '{rule['source_name']}' lost a transform/renderer/text component")
            ok = False
            continue
        source_tr_id = parts["4"]
        source_tr = by_id[source_tr_id]

        existing = [d for d in docs if d[0] == "1"
                    and (_field(d[2], "m_Name") or "").strip() == rule["name"]]
        if existing:
            if len(existing) != 1:
                _log(f"{rule['scene']}: found {len(existing)} '{rule['name']}' objects")
                ok = False
                continue
            existing_parts = _parts_of_go(existing[0][2], by_id)
            existing_tr = by_id.get(existing_parts.get("4", ""))
            existing_tm = by_id.get(existing_parts.get("114", ""))
            if (existing_tr is None or existing_tm is None
                    or _file_id(_field(existing_tr[2], "m_Father")) != source_tr_id
                    or f"    text: {expected}" not in existing_tm[2]
                    or not re.search(r"^    anchor: 6$", existing_tm[2], re.M)):
                _log(f"{rule['scene']}: '{rule['name']}' exists but its parent/text/anchor drifted "
                     f"(expected '{expected}')")
                ok = False
                continue
            _log(f"{rule['scene']}: '{rule['name']}' already reads '{expected}' ({rule['why']})")
            continue

        # The mirror offset (-420 on x) is derived from the authored position (210 on x).
        if (_field(source_tr[2], "m_LocalPosition") != "{x: 210, y: -136, z: -10}"
                or source_tr[2].count("  m_Children: []") != 1
                or "    text: build 0.12.2" not in source[2]
                or not re.search(r"^    anchor: 8$", source[2], re.M)):
            _log(f"{rule['scene']}: the PC version footer is not the authored layout "
                 f"(the mirror position/anchor would be wrong)")
            ok = False
            continue

        # Fresh scene-local fileIDs, allocated above everything already in the file.
        next_id = max(int(d[1]) for d in docs if d[1].isdigit()) + 1
        new_ids: dict[str, int] = {}
        for cid in parts.values():
            new_ids[cid] = next_id
            next_id += 1
        new_go_id = next_id

        new_go = _clone_doc(source_go, new_go_id)
        for old, new in new_ids.items():
            new_go = new_go.replace(f"{{fileID: {old}}}", f"{{fileID: {new}}}")
        new_go = new_go.replace(f"m_Name: {rule['source_name']}", f"m_Name: {rule['name']}", 1)
        new_go = _set_active(new_go, True)  # follows the parent's active state at runtime

        new_docs = [new_go]
        for old, new in new_ids.items():
            body = _clone_doc(by_id[old], new, new_go_id)
            if old == source_tr_id:
                # Parent at (+210, -136, -10): -420 puts the child at the mirrored (-210, -136)
                # in the camera-following UI root, and z=0 keeps it on the same render plane.
                body = re.sub(r"^  m_LocalPosition: .*$",
                              "  m_LocalPosition: {x: -420, y: 0, z: 0}", body, count=1, flags=re.M)
                body = re.sub(r"^  m_Father: \{fileID: \d+\}$",
                              f"  m_Father: {{fileID: {source_tr_id}}}", body, count=1, flags=re.M)
                body = re.sub(r"^  m_RootOrder: \d+$",
                              "  m_RootOrder: 0", body, count=1, flags=re.M)
            if old == source_id:
                body = re.sub(r"^    text: .*$", f"    text: {expected}", body, count=1, flags=re.M)
                body = re.sub(r"^    anchor: 8$", "    anchor: 6", body, count=1, flags=re.M)
            new_docs.append(body)

        child_of_parent = source_tr[2].replace(
            "  m_Children: []", f"  m_Children:\n  - {{fileID: {new_ids[source_tr_id]}}}", 1)
        text = text.replace(source_tr[2], child_of_parent, 1)
        text = text.rstrip("\n") + "\n" + "\n".join(new_docs) + "\n"
        scene.write_text(text)
        _log(f"{rule['scene']}: '{rule['name']}' authored bottom-left with '{expected}' "
             f"({rule['why']})")
    return ok


_EXTERNAL_REF_RE = re.compile(r"\{fileID: (-?\d+), guid: ([0-9a-f]{32}), type: (\d+)\}")


def _asset_index(project: Path) -> dict[str, Path]:
    """GUID -> .asset path, for every ScriptableObject/mono-behaviour asset in the project."""
    index: dict[str, Path] = {}
    for meta in (project / "Assets").rglob("*.asset.meta"):
        m = re.search(r"guid: ([0-9a-f]{32})", meta.read_text(errors="replace"))
        if m:
            index[m.group(1)] = meta.with_suffix("")
    return index


def _inline_scene_referencing_assets(project: Path, scene: Path, index: dict[str, Path]) -> bool:
    """Move assets that reference this scene back into the scene itself (MS-301).

    The asset's YAML documents are appended with fresh scene-local fileIDs; both the
    scene's references to the asset and the asset's references back into the scene
    are rewritten to local `{fileID: …}` references. An asset is only inlined when it
    actually references this scene — normal shared assets (map data, items) stay external.
    """
    text = scene.read_text(errors="replace")
    scene_guid = _meta_guid(scene)
    if not scene_guid:
        return False
    cache: dict[str, str] = {}

    def asset_text(guid: str) -> str:
        if guid not in cache:
            cache[guid] = index[guid].read_text(errors="replace")
        return cache[guid]

    # Follow the whole asset -> asset closure before deciding what is cyclic.
    # ScriptNodes chain through each other's Connections; inlining one link but
    # leaving the next external keeps the old asset in the build graph and the
    # build still loops (measured on a 35-scene MountainPath build).
    queue = [guid for _, guid, kind in _EXTERNAL_REF_RE.findall(text)
             if kind == "2" and guid in index]
    closure: set[str] = set()
    while queue:
        guid = queue.pop()
        if guid in closure:
            continue
        closure.add(guid)
        for _, other, kind in _EXTERNAL_REF_RE.findall(asset_text(guid)):
            if kind == "2" and other in index and other not in closure:
                queue.append(other)

    # Direct scene references are only the *end* of a cycle. Walk backwards over
    # asset -> asset edges too: scene -> A -> B -> C -> scene must inline A, B and
    # C, otherwise C stays external, still points at the scene, and the walker
    # still loops. (Measured: Center3 -> _6125 -> _6119 -> _6120 -> Center3.)
    refs: dict[str, set[str]] = {g: set() for g in closure}
    for g in closure:
        refs[g] = {other for _, other, kind in _EXTERNAL_REF_RE.findall(asset_text(g))
                   if kind == "2" and other in closure}
    reverse: dict[str, set[str]] = {g: set() for g in closure}
    for g, targets in refs.items():
        for target in targets:
            reverse[target].add(g)
    cyclic = {g for g in closure if scene_guid in asset_text(g)}
    queue = list(cyclic)
    while queue:
        for parent in reverse[queue.pop()]:
            if parent not in cyclic:
                cyclic.add(parent)
                queue.append(parent)
    if not cyclic:
        return False

    docs = list(_DOC_RE.finditer(text))
    next_id = max((int(m.group(2)) for m in docs if m.group(2).isdigit()), default=100000) + 1
    id_map: dict[tuple[str, str], int] = {}
    docs_to_inline: list[tuple[str, re.Match]] = []
    for guid in sorted(cyclic):
        for doc in _DOC_RE.finditer(asset_text(guid)):
            new_id = next_id
            next_id += 1
            id_map[(guid, doc.group(2))] = new_id
            docs_to_inline.append((guid, doc))

    def rewrite(m: re.Match) -> str:
        fid, target_guid, kind = m.group(1), m.group(2), m.group(3)
        if kind == "2" and target_guid == scene_guid:
            return f"{{fileID: {fid}}}"                 # now a scene-local reference
        if kind == "2" and (target_guid, fid) in id_map:
            return f"{{fileID: {id_map[(target_guid, fid)]}}}"
        return m.group(0)

    inlined: list[str] = []
    for guid, doc in docs_to_inline:
        old_id = doc.group(2)
        new_id = id_map[(guid, old_id)]
        body = doc.group(0).replace(
            f"--- !u!{doc.group(1)} &{old_id}",
            f"--- !u!{doc.group(1)} &{new_id}", 1)
        inlined.append(_EXTERNAL_REF_RE.sub(rewrite, body))

    def scene_rewrite(m: re.Match) -> str:
        fid, target_guid, kind = m.group(1), m.group(2), m.group(3)
        if kind == "2" and (target_guid, fid) in id_map:
            return f"{{fileID: {id_map[(target_guid, fid)]}}}"
        return m.group(0)

    text = _EXTERNAL_REF_RE.sub(scene_rewrite, text)
    scene.write_text(text.rstrip("\n") + "\n" + "\n".join(inlined) + "\n")
    _log(f"{scene.relative_to(project)}: inlined {len(cyclic)} scene-referencing asset(s) "
         f"({sum(1 for k in id_map if k[0] in cyclic)} document(s))")
    return True


def _inline_all(project: Path) -> bool:
    """Repeat until stable: an inlined asset can reveal another cycle-forming asset.

    Every scene in the project is processed, not just the enabled build set: Unity imports
    every scene file under ``Assets/``, so a cycle in a disabled scene still hangs a cold
    import (``MS_SCENE_MODE=poc`` keeps the other scene files on disk).
    """
    index = _asset_index(project)
    ok = True
    scenes = sorted((project / "Assets").rglob("*.unity"))
    for _ in range(8):
        changed = False
        for scene in scenes:
            try:
                changed |= _inline_scene_referencing_assets(project, scene, index)
            except (OSError, ValueError) as exc:
                _log(f"{scene}: asset inlining failed: {exc}")
                ok = False
        if not changed:
            break
    return ok


def _remove_orphan_scene_referencing_assets(project: Path) -> bool:
    """Delete inlined originals that still point at a scene and nothing uses.

    Unity imports every file under ``Assets/``, not just the ones a build scene references.
    After ``_inline_all`` the scene has local copies, but the original asset still contains the
    scene -> asset -> scene edge; importing it loops forever. The originals are unreachable from
    every scene/prefab by definition once inlining has rewritten the references, so they can go.
    A reachable scene-referencing asset is a real failure, not something to delete.
    """
    assets = project / "Assets"
    guid_to_path: dict[str, Path] = {}
    for meta in assets.rglob("*.meta"):
        m = re.search(r"^guid: ([0-9a-f]{32})$", meta.read_text(errors="replace")[:400], re.M)
        if m:
            guid_to_path[m.group(1)] = meta.with_suffix("")

    scene_guids = {g for g, p in guid_to_path.items() if p.suffix == ".unity"}
    texts: dict[str, str] = {}
    refs: dict[str, set[str]] = {}
    for guid, path in guid_to_path.items():
        if path.suffix != ".asset" or path.name == "LightingData.asset":
            # Unity owns LightingData.asset and legitimately keeps it beside its scene; the
            # normal scene cycle check excludes it too.
            continue
        text = path.read_text(errors="replace")
        texts[guid] = text
        refs[guid] = {
            target for _fid, target, kind in _EXTERNAL_REF_RE.findall(text)
            if kind == "2" and target in guid_to_path
            and guid_to_path[target].suffix == ".asset"
        }

    # Roots are the external assets every scene/prefab points at; follow asset -> asset edges.
    roots: list[str] = []
    for path in list(assets.rglob("*.unity")) + list(assets.rglob("*.prefab")):
        for _fid, target, kind in _EXTERNAL_REF_RE.findall(path.read_text(errors="replace")):
            if kind == "2" and target in refs:
                roots.append(target)
    reachable: set[str] = set()
    queue = roots
    while queue:
        guid = queue.pop()
        if guid in reachable:
            continue
        reachable.add(guid)
        queue.extend(refs[guid] - reachable)

    def scene_refs(text: str) -> set[str]:
        return {target for _fid, target, kind in _EXTERNAL_REF_RE.findall(text)
                if kind == "2"} & scene_guids

    survivors = [g for g in reachable if scene_refs(texts[g])]
    for guid in survivors:
        _log(f"{guid_to_path[guid].relative_to(project)} still references a scene; "
             f"the inlining pass did not cover it")
    removed = 0
    for guid, text in texts.items():
        if guid in reachable or not scene_refs(text):
            continue
        path = guid_to_path[guid]
        path.unlink()
        path.with_suffix(path.suffix + ".meta").unlink(missing_ok=True)
        removed += 1
    if removed:
        _log(f"deleted {removed} orphaned asset(s) that still referenced a scene")
    return not survivors


def apply(project: Path) -> bool:
    ok = _remove_dropped_components(project)
    ok = _break_cycles(project) and ok
    ok = _disable_input_prompts(project) and ok
    ok = _hide_menu_items(project) and ok
    ok = _compact_menu_panel(project) and ok
    ok = _add_port_version_label(project) and ok
    ok = _inline_all(project) and ok
    ok = _remove_orphan_scene_referencing_assets(project) and ok
    cycles = _find_cycles(project)
    if cycles:
        for problem in cycles:
            _log(f"asset -> scene reference still present: {problem}")
        ok = False
    return ok
