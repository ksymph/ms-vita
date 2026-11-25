"""The `code` stage: retarget/rename the managed assemblies.

Unity 2018 binds plugin MonoScripts by the assembly *file* name, so the game's
``Assembly-CSharp.dll`` cannot stay as it is: it collides with the assembly Unity generates
from loose scripts, and every MonoBehaviour in every scene then reads as "missing script"
(``MonoScript.GetClass() == null``). Renaming the assembly and the file fixes it, and
keeping the exported ``.meta`` keeps every GUID reference valid.

This stage produces ``work/assemblies-<target>/`` with renamed assemblies and a manifest of
input/output hashes. Later this is also where the Steamworks/Team17/Rewired shims and the
2018.4 -> 2018.2 API retargeting will live.
"""

from __future__ import annotations

import json
import shutil
from pathlib import Path

from . import common as C

REWRITER_PROJECT = "tools/rewriter/Rewriter.csproj"

# MS-401: menus that close with `OpeningAnim.Close()` (default `disableGameObject: false`) only
# tween themselves off-screen; the panel GameObject stays active, and because every panel hangs
# off the `DontDestroyOnLoad` UIController the first open costs frame time for the rest of the
# process. Measured on device (run 75, 2026-11-19): Skills, Equipment and Status all lose frame
# time on first open; MapMenu — the one panel that already passes `true` — does not, and is the
# control that proves the mechanism. `skillMenu`'s monster-skill screen is the biggest step.
MENU_CLOSE_PANELS = [
    ("SkillMenu", "Close"),
    ("EquipmentMenu", "Close"),
    ("StatusMenu", "Close"),
    ("MonsterJournal", "Close"),
    ("ExpScreen", "Close"),      # post-battle exp screen: the battle step
    ("OptionsMenu", "Close"),
    ("DialogueView", "Close"),
    ("Leaderboard", "Close"),
    ("OnlineResultScreen", "Close"),
]


def _managed_search_paths() -> list[str]:
    """Host-side folders holding the Unity/PSP2 assemblies the rewriter must resolve.

    Without them Cecil cannot resolve `UnityEngine.ISerializationCallbackReceiver`, and an
    explicit interface implementation whose declaring type does not resolve is silently
    skipped - which is how a "not implemented on non-abstract class" error slips through.
    """
    tools = C.wine_prefix() / "drive_c" / C.PSP2_MODULE_REL.replace("/", "/") / "Tools"
    mono = tools / "MonoPSP2"
    return [str(p) for p in (tools, mono) if p.is_dir()]


def _rewriter_dll() -> Path:
    return C.work_dir() / "rewriter" / "msrewriter.dll"


def build_rewriter() -> bool:
    project = C.repo_root() / REWRITER_PROJECT
    if not project.is_file():
        print(f"[code] missing rewriter project: {project}")
        return False
    out = _rewriter_dll().parent
    out.mkdir(parents=True, exist_ok=True)
    print(f"[code] building rewriter -> {out}")
    cp = C.run_host(["dotnet", "publish", str(project), "-c", "Release", "-o", str(out),
                     "--nologo", "-v", "quiet"], check=False, timeout=600)
    ok = cp.returncode == 0 and _rewriter_dll().is_file()
    if not ok:
        print((cp.stdout or "")[-2000:])
        print((cp.stderr or "")[-2000:])
    return ok


def _patch_game_assembly(game_assembly: Path, out: Path) -> bool:
    """Apply the game-assembly edits the Vita port needs, then verify each step.

    * ``PCSteamPlatform::Awake`` runs ``SteamAPI.RestartAppIfNecessary``, catches
      ``DllNotFoundException`` and calls ``Application.Quit()``. On Vita there is no
      ``steam_api64``, so the game would exit before the title screen. The body becomes
      ``base.Awake(); InitialisePlatform();`` — the platform then sits in the state its own
      guards expect (``initialized == false``, so ``Update``/``OnEnable``/``OnDestroy`` do
      nothing, and every ``PCSteamPlatformAchievements`` method returns early).
    * ``GameController::InputManager`` is publicly typed ``Rewired.InputManager``; retype it to
      ``UnityEngine.MonoBehaviour``.
    * the vendored Rewired integration types are removed (see ``C.VENDORED_REWIRED_TYPES``).
      Nothing outside that folder references them (checked with ``msrewriter refs-to``), and the
      game never activates a vendored ``Rewired.InputManager`` component: the shim owns input.
    """
    if not game_assembly.is_file():
        print(f"[code] missing {game_assembly}")
        return False

    steps = [
        ("steam-off", [
            "method-calls", "--method", "PCSteamPlatform::Awake",
            "--call", "base::Awake", "--call", "self::InitialisePlatform",
        ]),
        # Opt-in: name the method whose init threw (with a stack trace in a development build)
        # and keep booting instead of letting Unity skip that behaviour's Start().
        ("init-guard", [
            "guard",
            "--method", "WorldData::BuildReferenceablesCache",
            "--method", "OptionsManager::InitOptions",
        ]),
        ("input-manager-field", [
            "field-type", "--field", "GameController::InputManager",
            "--type", "UnityEngine.MonoBehaviour",
        ]),
        # `NameMonstersAction.gameObject` is an asset -> scene reference (AssetRipper exported
        # it pointing at MountainPath_North1's MapSettings). Unity's build dependency walker
        # follows scene -> asset -> scene and never terminates. `project` (scene_rules) nulls
        # the reference; this makes the method use the node's live ScriptOwner instead. The
        # field is only the host for the Timer between the two monster-name prompts.
        ("name-monsters-timer-host", [
            "redirect-field-get", "--method", "NameMonstersAction::ConfirmNames",
            "--field", "gameObject",
            "--then", "ScriptNode::get_ScriptOwner",
            "--then", "UnityEngine.Component::get_gameObject",
        ]),
        # The PC save layout is `Environment.GetFolderPath(Personal)/My Games/...` (on PSP2 that
        # resolves under the read-only /app0 image) with a relative fallback (the read-only CWD).
        # Both fail on device: `InitSavegames exception: FileNotFoundException` then
        # `Fallback Savegame exception: UnauthorizedAccessException`. Route every save path
        # builder to the writable data partition instead. `DetectAndMoveLegacySaves` only exists
        # to migrate PC saves and would mis-parse Vita "/" paths, so turn it off.
        ("save-paths", [
            "ret-concat", "--prefix", "ux0:data/MonsterSanctuary/saves/",
            "--method", "SaveGameManager::GetSavegamePath",
            "--method", "SaveGameManager::GetRelativeSavegamePath",
            "--method", "SaveGameManager::GetFalllbackPath",
            "--method", "SaveGameManager::GetBaseSavegamePath",
            # Also bypass the timestamp selection: all three candidates are now the same path,
            # and File.GetLastWriteTime is an unnecessary PSP2 risk on every save.
            "--method", "SaveGameManager::GetSavegameReadPath",
        ]),
        ("legacy-save-migration-off", [
            "method-return", "--method", "SaveGameManager::DetectAndMoveLegacySaves",
        ]),
        # `new XmlSerializer(typeof(...))` builds its serializer with System.Reflection.Emit,
        # which IL2CPP does not implement. The options data classes are plain [Serializable]
        # field bags, so replace the four XmlSerializer methods with BinaryFormatter calls
        # through MS.Vita.OptionsCompat (the same serializer that already round-trips saves).
        ("options-persist", [
            "options-persist",
        ]),
        # MS-103: the options menu is built at runtime, so the PC-only rows are skipped inside the
        # builders instead of removing call sites (the builders branch; a backward stack walk would
        # be fragile). Skipping before optionCounter++/optionNames.Add keeps every later row's
        # index, so the Captions.Lists[0][optionCounter-1] lookups still match.
        ("options-rows", [
            "skip-option-rows",
            "--method", "OptionsMenu::AddOption",
            "--row", "Controller Icons",
            "--row", "Screen Mode",
            "--method", "OptionsMenu::AddInputLine",
            "--row", "Keyboard",
        ]),
        # SetVSync disables the FPS Cap row at Captions.Lists[0][4]. Removing the Screen Mode row
        # leaves four video rows, so the FPS Cap row is index 3 now; shift the two constants rather
        # than dropping the behaviour (VSync on => cap row disabled).
        ("options-vsync-index", [
            "replace-int-const",
            "--method", "OptionsMenu::SetVSync",
            "--from", "4",
            "--to", "3",
        ]),
        # MS-114: "Advanced Game Modes" is the only value row without a Confirm handler.
        # `OptionsMenu.Update` changes a value row with Left/Right, but on this port the
        # horizontal edge is consumed by the options `MenuList` before OptionsMenu sees it, so
        # that row could not be enabled at all (operator report 2026-11-23: Cross changes every
        # other row, D-pad Left/Right changes none). Prepend the same toggle
        # `ChangeCurrentValue`'s "NGOptions" case performs, so Confirm works like it does on
        # Screen Shake, Preview Dodge Chance and Timer. Nothing else moves: the NG+ branch still
        # disables the row, and the row keeps its Left/Right path.
        ("options-advanced-modes-confirm", [
            "options-row-confirm",
            "--method", "OptionsMenu::OnOptionsSelected",
            "--row", "NGOptions",
            "--field", "AlternateGameModes",
        ]),
        # MS-116: `MenuList.Update` reads the D-pad Left/Right edge unconditionally, and the
        # `InputEntry` edge is single-consumer (`InputConsumed`), so a screen that reads the same
        # edge in its own `Update` loses the press whenever the list's `Update` runs first. That
        # is why *no* option value could be changed with the pad: `BaseOptions` has no
        # `ConnectedMenuLeft`/`Right`, `SpecialBehaviorOnHorizontalBounds` is false and it is a
        # single-list menu, so `ChangeSelectionHorizontaly` provably does nothing — but it still
        # ate the edge before `OptionsMenu.Update`. Skip the block when the list has nothing to
        # switch to. Nothing else changes: StatusMenu sets the neighbours, PagedMenuList and the
        # ingame summary set the special behaviour, and multi-list screens have `ActiveListCount`
        # > 1, so all of them still navigate. `code` re-reads the IL to keep the contract.
        ("horizontal-nav-guard", [
            "guard-horizontal-nav",
            "--method", "MenuList::Update",
        ]),
        # MS-117: `ActionSlowDown` is the only sub-1 `Time.timeScale` writer in the game. Its
        # restore lives in its own `Update`, so when the effect object is deactivated or destroyed
        # first nothing puts the scale back and the whole game runs at 0.1x with the frame rate
        # untouched (run 106: the wall-break impact in MountainPath). Add the lifecycle restore —
        # `OnDisable` writes back the stored scale — which is where Destroy, SetActive(false) and
        # scene unload all land. `FastenUp` writes the same value before disabling, and the
        # restore is skipped when the scale is already normal, so a finished effect (or a
        # combat speed captured at ≥ 1) can never write a stale value back.
        ("slowdown-restore", [
            "slowdown-restore-on-disable",
            "--type", "ActionSlowDown",
        ]),
        # The PC title menu ends with an Exit item. A Vita game is left through the PS button's
        # LiveArea menu, and every native exit tried here tore the process down inside Unity's
        # pthread.suprx (runs 50-52), so the item is gone rather than wired to the kernel:
        # `drop-menu-item` leaves it out of the list `MainMenu::Start` builds, and `project`
        # (scene_rules, HIDE_MENU_ITEMS) switches its authored GameObject off. Without the IL
        # change an inactive item would still be added, selectable and invisible; without the
        # scene change it would still draw at its authored position.
        ("menu-exit-item", [
            "drop-menu-item",
            "--method", "MainMenu::Start",
            "--field", "ButtonExit",
        ]),
        # PC runtime dump (BepInEx, 2026-11-16): the authored menu tints are 0.5/0.75/
        # 0.3/0.15/0.35 and the shipped shader applies the missing 2x vertex transfer.
        # Leave the game colours alone; the shaders now carry the transfer, so the old
        # player/title/menu brightness compensations are gone.
        # The PC dump shows MenuListItem.UpdateColor writes data.color, but the mesh
        # colours are still the previous value in the same call; tk2d queues the mesh
        # update. On Vita that queue can outlive the menu transition and leave the old
        # (dark) colour on screen. Flush the tk2d queue whenever a text colour is set;
        # this is a renderer refresh, not a colour change.
        ("text-commit", [
            "append-call",
            "--method", "tk2dTextMesh::set_color",
            "--call", "tk2dTextMesh::Commit",
        ]),
        # MS-402: ButtonView::GetSpriteIDMapForGUID logged a freshly allocated string on every
        # glyph resolve (400-600 calls/s while a prompt is visible). Strip the log prefix and
        # cache the selected map per controller GUID; the wrapper keeps the original method name,
        # so the game's single call site in GetSpriteIDMap is untouched.
        ("glyph-log-off", [
            "glyph-log-off",
            "--method", "ButtonView::GetSpriteIDMapForGUID",
        ]),
        # MS-401: MapMenu.InitMapTiles() instantiates one MinimapTileView per explored map tile
        # and caches it in persistent MinimapEntry.MinimapTileViews. Each tile has three tk2d
        # sprites, each with a Mesh flagged DontSave|DontUnloadUnusedAsset (52), so the cache is a
        # one-way growth of ~750 meshes per large map open and drives the session-long FPS slide.
        # MapMenu.Clear() destroys the tiles but is never called; append it to Close() so the
        # cache is released on exit. InitMapTiles checks each entry with UnityEngine.Object's
        # overloaded == null, so destroyed views are transparently recreated on the next open.
        ("map-cache-clear", [
            "append-call",
            "--method", "MapMenu::Close",
            "--call", "MapMenu::Clear",
        ]),
        # MS-401: a closed panel must actually deactivate. `UIOpeningAnim.Close(false)` — the
        # default every menu passes — squashes the panel to zero height and tucks it off screen
        # but leaves the GameObject active under the DontDestroyOnLoad UIController, so the first
        # open of Skills (134 objects / 124 renderers), Equipment (192/173), Status (171/158),
        # the post-battle ExpScreen (76/69) and Options keeps them updating until the app closes.
        # Pass the `true` MapMenu already uses; `Open()` re-activates the same panel, so reopening
        # is unchanged. Device evidence: run 75 — Skills/Equipment/Status drop the baseline, the
        # map (already `true`) does not.
        ("menu-close-deactivate",
         ["set-call-bool", "--call", "UIOpeningAnim::Close", "--value", "true"]
         + [arg for type_name, method_name in MENU_CLOSE_PANELS
            for arg in ("--method", f"{type_name}::{method_name}")]),
        # The same lifecycle bug, one level up: a `MenuList` that closes is the screen it lives
        # on. `MenuList.Awake` guarantees the opening anim's root is the list's own GameObject
        # (it defaults `RootElement` to `this.gameObject`), so forcing `Close(true)` here
        # deactivates the panel for every list-driven screen at once — the pause menu, inventory,
        # equipment, journal, map, team, trade, evolve, name entry and the rest. This is the same
        # call `MapMenu` and `InventoryMenu` already make explicitly. `Close()` is delayed by
        # `UIOpeningAnim`'s 0.1 s timer, and `Open()` re-activates the panel and cancels that
        # timer, so reopening is unchanged. Callers that pass `animate: false` skip the anim
        # entirely and are not covered (they are listed in the task card for the next pass).
        ("menu-list-close-deactivate", [
            "set-call-bool",
            "--method", "MenuList::Close",
            "--call", "UIOpeningAnim::Close",
            "--value", "true",
        ]),
        # MS-111: the deactivation above is scheduled by `UIOpeningAnim.Close(true)` with a
        # 0.1 s Timer on the closing panel's own GameObject. Several screens start a second
        # Timer on that same GameObject in the same frame they close: ChooseCharacterMenu
        # waits 0.5 s before its callback opens the name-entry keyboard, and CostumeMenu
        # waits 1 s / 2 s to apply a new look. Update() never runs on an inactive GameObject,
        # so deactivating at 0.1 s killed those callbacks and the keyboard window stopped
        # appearing (reported after run 74, before run 83). Push only the deactivation Timer
        # past the longest such callback; the 0.1 s close tweens are untouched. `Open()`
        # destroys the pending Timer, so reopening a screen inside the window is unchanged.
        ("close-deactivate-delay", [
            "set-call-float",
            "--method", "UIOpeningAnim::Close",
            "--call", "Timer::StartTimer",
            "--value", "2.6",
        ]),
        # MS-202: a menu that closes leaves its monster-preview particle systems playing.
        # They are Local-space children of the preview sprite, so the close tween (scale y->0,
        # slide 100 units left) flattens them into a bright streak at mid-screen that keeps
        # emitting until the panel is deactivated at 2.6 s (or forever on overlays that are
        # never deactivated — the familiar-selection case). Device dump: run 90 lines 128-152
        # show 24 SaveGameSlot preview systems `sim=Local playing=True active=True` after the
        # save menu closed. Stop+clear them at the start of every UIOpeningAnim.Close, before the
        # tween, and Play them again at the end of UIOpeningAnim.Open (a stopped ParticleSystem
        # does not restart by itself when its GameObject is re-enabled — run 91 shipped the close
        # half alone and the previews went permanently silent). Neither half deactivates anything;
        # MonsterVisuals.Init still owns which previews exist. Follower/world effects are never
        # under a menu panel and are untouched.
        ("particle-clear", [
            "append-helper-call",
            "--method", "UIOpeningAnim::Close",
            "--field", "RootElement",
            "--helper", str(out / "MS.Vita.Boot.dll"),
            "--helper-type", "MS.Vita.VfxCleanup",
            "--helper-method", "ClearMenuParticles",
        ]),
        ("particle-resume", [
            "append-helper-call",
            "--method", "UIOpeningAnim::Open",
            "--field", "RootElement",
            "--helper", str(out / "MS.Vita.Boot.dll"),
            "--helper-type", "MS.Vita.VfxCleanup",
            "--helper-method", "ResumeMenuParticles",
            "--position", "end",
        ]),
        # MS-401, the battle step: `StartCombatMenu` is the pre-combat screen (12 monster
        # summaries, 429 objects / 353 mesh renderers in the scene). `Open()` activates it and
        # `Close()` only tweens the VS sprite and each summary off-screen — it never deactivates,
        # so the first battle leaves ~150-250 renderers active for the rest of the session. (The
        # post-battle exp/result screens already deactivate themselves.)
        #
        # MS-123: deactivate it *after* the close tweens settle, not in the same frame. The root is
        # also the host of the in-battle switch/backup menu (`MonsterMenu` is its `Monsters`
        # child), and that menu assumes the root is active (the PC build never deactivated it).
        # Deactivating in `Close()` left the switch menu inactive but "open": no UI, no input,
        # softlock (`log/log.txt`: Switch selected at ~110 s, every later press ignored). The
        # helper waits 0.35 s so the VS/start-menu tweens finish; a later reactivation then shows
        # only what `OpenBackupSelect` sets up. The renderer win after each battle is unchanged.
        ("combat-overlay-deactivate", [
            "append-helper-call",
            "--method", "StartCombatMenu::Close",
            "--self",
            "--helper", str(out / "MS.Vita.Boot.dll"),
            "--helper-type", "MS.Vita.CombatOverlay",
            "--helper-method", "DeactivateAfterClose",
            "--position", "end",
        ]),
        # MS-123: the in-battle switch ("Switch" action) and forced backup selection call
        # `OpenBackupSelect`, which never activates the root. `CombatOverlay.Show` cancels a
        # pending deactivation and activates it, so a fast close/reopen cannot be switched off
        # under the player. `CloseBackupSelect` schedules the same delayed deactivation as `Close`
        # so its authored VS shutter tween finishes (immediate deactivation would leave the VS
        # sprite at full scale for the next reactivation). Both select paths call it before the
        # battle continues, including cancel and forced selection after a faint.
        ("combat-overlay-switch-open", [
            "append-helper-call",
            "--method", "StartCombatMenu::OpenBackupSelect",
            "--self",
            "--helper", str(out / "MS.Vita.Boot.dll"),
            "--helper-type", "MS.Vita.CombatOverlay",
            "--helper-method", "Show",
            "--position", "start",
        ]),
        ("combat-overlay-switch-close", [
            "append-helper-call",
            "--method", "StartCombatMenu::CloseBackupSelect",
            "--self",
            "--helper", str(out / "MS.Vita.Boot.dll"),
            "--helper-type", "MS.Vita.CombatOverlay",
            "--helper-method", "DeactivateAfterClose",
            "--position", "end",
        ]),
        # MS-112 was dropped 2026-11-22: the authored 960x540 composite on the 960x544 panel is
        # accepted (a fractional rescale would resample every pixel). No composite-fit patch.
        # MS-107: Application.isFocused reads false on PSP2. InputController.Update returns
        # immediately on it, so mouse/touch hover and clicks never run inside menus, while
        # PlayerController (world movement) and MapMenu (edge-scroll) do not check it and keep
        # working. Force it true at the two menu-input sites.
        ("menu-focus", [
            "replace-call-bool",
            "--call", "UnityEngine.Application::get_isFocused",
            "--value", "true",
            "--method", "InputController::Update",
            "--method", "MouseEventHandler::Update",
        ]),
        ("rewired-drop", None),  # built below (variable argument list)
    ]

    # Diagnostics are opt-in so a normal build is not padded with exception handlers: a guarded
    # component records the failure (with the method name) in log.txt and keeps booting instead
    # of Unity silently skipping its Start().
    import os

    if os.environ.get("MS_GUARD_INIT") != "1":
        steps = [step for step in steps if step[0] != "init-guard"]
    if os.environ.get("MS_GUARD_COMPONENTS"):
        steps.append(("component-guard", ["guard", "--monobehaviours"]))

    current = game_assembly
    for name, args in steps:
        staged = out / f"MS.Vita.Game.{name}.dll"
        if args is None:
            args = ["drop-types"]
            for prefix in C.VENDORED_REWIRED_PREFIXES:
                args += ["--prefix", prefix]
            for dropped in C.VENDORED_REWIRED_TYPES:
                args += ["--name", dropped]
        cp = C.run_host(["dotnet", str(_rewriter_dll()), args[0], str(current), str(staged)]
                        + args[1:], check=False, timeout=300)
        lines = [l for l in (cp.stdout or "").strip().splitlines() if l.strip()]
        for line in lines[:10]:
            print(f"[code] {line}")
        if not lines:
            print("[code] (no output)")
        if cp.returncode != 0 or not staged.is_file():
            print((cp.stderr or "").strip())
            return False
        if current != game_assembly:
            current.unlink(missing_ok=True)
        current = staged

    current.replace(game_assembly)
    return True


def _verify_rewired_surface(out: Path) -> bool:
    """Fail the stage if any Rewired reference in the game assemblies stops resolving.

    This is the contract with the shim: the surface is derived from the assemblies, so a game
    update that calls a new Rewired member must break the build here rather than on hardware.
    """
    check = C.work_dir() / "rewired-check"
    if check.exists():
        shutil.rmtree(check)
    check.mkdir(parents=True, exist_ok=True)

    # The resolver is name-based: give it the names the assemblies actually reference.
    for old, new in C.ASSEMBLY_RENAMES.items():
        src = out / f"{old}.dll"
        if src.is_file():
            shutil.copy2(src, check / f"{new}.dll")
    if (out / "Rewired_Core.dll").is_file():
        shutil.copy2(out / "Rewired_Core.dll", check / "Rewired_Core.dll")
    if (out / "MS.Vita.Boot.dll").is_file():
        shutil.copy2(out / "MS.Vita.Boot.dll", check / "MS.Vita.Boot.dll")
    if (out / f"{C.REWIRED_WINDOWS}.dll").is_file():
        shutil.copy2(out / f"{C.REWIRED_WINDOWS}.dll", check / f"{C.REWIRED_WINDOWS}.dll")

    args = ["dotnet", str(_rewriter_dll()), "resolve", str(check / "MS.Vita.Game.dll"),
            "--path", str(check), "--members"]
    for p in _managed_search_paths():
        args += ["--path", p]
    cp = C.run_host(args, check=False, timeout=600)
    output = (cp.stdout or "") + (cp.stderr or "")
    unresolved = [line for line in output.splitlines()
                  if "UNRESOLVED" in line and "Rewired" in line]
    for line in unresolved:
        print(f"[code] {line}")
    if unresolved:
        print(f"[code] {len(unresolved)} unresolved Rewired reference(s); the shim is incomplete")
        return False
    print("[code] Rewired reference surface: 0 unresolved")
    return True


def _verify_menu_close_deactivate(out: Path) -> bool:
    """Fail the stage if any menu-close patch is missing or no longer passes `true`.

    `set-call-bool` already errors when the call site drifts, but a future edit could drop the
    step itself; read the IL back so the contract is explicit in the build log.
    """
    dll = out / "Assembly-CSharp.dll"
    sites = MENU_CLOSE_PANELS + [("MenuList", "Close")]
    for type_name, method_name in sites:
        args = ["dotnet", str(_rewriter_dll()), "il", str(dll), type_name, method_name]
        cp = C.run_host(args, check=False, timeout=300)
        text = (cp.stdout or "") + (cp.stderr or "")
        lines = text.splitlines()
        ok = False
        for i, line in enumerate(lines):
            if i and "UIOpeningAnim::Close" in line and "ldc.i4.1" in lines[i - 1]:
                ok = True
                break
        if not ok:
            print(f"[code] menu-close-deactivate missing on {type_name}::{method_name}")
            print(text[-400:])
            return False
    print(f"[code] menu-close-deactivate verified: {len(sites)} close paths pass true")
    return True


def _verify_close_deactivate_delay(out: Path) -> bool:
    """`UIOpeningAnim::Close` must schedule deactivation after 2.6 s, not 0.1 s.

    `set-call-float` errors if the call/constant drifts, but a future edit could drop the step;
    read the IL back so the MS-111 contract (screens with their own close Timer live long
    enough to fire it) is explicit in the build log. The two 0.1 s close tweens are untouched.
    """
    dll = out / "Assembly-CSharp.dll"
    args = ["dotnet", str(_rewriter_dll()), "il", str(dll), "UIOpeningAnim", "Close"]
    cp = C.run_host(args, check=False, timeout=300)
    lines = ((cp.stdout or "") + (cp.stderr or "")).splitlines()
    for i, line in enumerate(lines):
        if "Timer::StartTimer" not in line:
            continue
        for prev in reversed(lines[:i]):
            if "ldc.r4" in prev:
                if "2.6" in prev:
                    print("[code] close-deactivate-delay verified: deactivation at 2.6 s")
                    return True
                print(f"[code] close-deactivate-delay wrong value: {prev.strip()}")
                print("\n".join(lines[max(0, i - 8):i + 2]))
                return False
    print("[code] close-deactivate-delay missing: UIOpeningAnim::Close has no Timer::StartTimer")
    print("\n".join(lines[-10:]))
    return False


def _verify_options_advanced_modes(out: Path) -> bool:
    """`OptionsMenu::OnOptionsSelected` must toggle Advanced Game Modes on Confirm.

    `options-row-confirm` errors when the row/flag members drift, but a future edit could drop
    the step; read the IL back so the MS-114 contract is explicit in the build log. The row is
    the only value row whose Left/Right path is unreachable on this port, so losing this patch
    silently makes the setting read-only again.
    """
    dll = out / "Assembly-CSharp.dll"
    args = ["dotnet", str(_rewriter_dll()), "il", str(dll), "OptionsMenu", "OnOptionsSelected"]
    cp = C.run_host(args, check=False, timeout=300)
    lines = ((cp.stdout or "") + (cp.stderr or "")).splitlines()
    for i, line in enumerate(lines):
        if '"NGOptions"' not in line and "NGOptions" not in line:
            continue
        window = "\n".join(lines[i:i + 16])
        if "AlternateGameModes" in window and "RefreshPage" in window:
            print("[code] options-advanced-modes-confirm verified: Confirm toggles NGOptions")
            return True
    print("[code] options-advanced-modes-confirm missing: OnOptionsSelected does not handle NGOptions")
    print("\n".join(lines[:20]))
    return False


def _verify_horizontal_nav_guard(out: Path) -> bool:
    """`MenuList::Update` must test the list's horizontal controls before consuming the edge.

    `guard-horizontal-nav` errors when the block shape drifts, but a future edit could drop the
    step; read the IL back so the MS-116 contract is explicit in the build log. The guard has to
    run *before* `GetHorizontalAxisContinuous`, and the "no vertical edge" branch must enter it
    (not jump past it to the block).
    """
    dll = out / "Assembly-CSharp.dll"
    args = ["dotnet", str(_rewriter_dll()), "il", str(dll), "MenuList", "Update"]
    cp = C.run_host(args, check=False, timeout=300)
    lines = ((cp.stdout or "") + (cp.stderr or "")).splitlines()
    horizontal = None
    for i, line in enumerate(lines):
        if "GetHorizontalAxisContinuous" in line:
            horizontal = i
            break
    if horizontal is None:
        print("[code] horizontal-nav-guard missing: MenuList::Update has no horizontal block")
        print("\n".join(lines[-10:]))
        return False
    before = "\n".join(lines[max(0, horizontal - 24):horizontal])
    for member in ("ConnectedMenuLeft", "ConnectedMenuRight", "SpecialBehaviorOnHorizontalBounds",
                   "ActiveListCount"):
        if member not in before:
            print(f"[code] horizontal-nav-guard missing: {member} is not tested before the edge")
            print(before)
            return False
    # The vertical-zero branch must land on the guard, otherwise the block still runs always.
    for line in lines[max(0, horizontal - 26):horizontal]:
        if "brfalse" in line and "ldarg.0" in line:
            print("[code] horizontal-nav-guard verified: the edge is only read when the list can use it")
            return True
    print("[code] horizontal-nav-guard missing: the vertical-zero branch does not enter the guard")
    return False


def _verify_slowdown_restore(out: Path) -> bool:
    """`ActionSlowDown.OnDisable` must exist and write the stored scale back.

    The op errors when the type or its fields drift, but the step could be dropped in a future
    edit; read the IL back so the MS-117 contract is explicit in the build log. The body must
    test `isSlowedDown`, clear it, and call `Time.set_timeScale` with `scaleBeforeSlowdown`.
    """
    dll = out / "Assembly-CSharp.dll"
    args = ["dotnet", str(_rewriter_dll()), "il", str(dll), "ActionSlowDown", "OnDisable"]
    cp = C.run_host(args, check=False, timeout=300)
    text = (cp.stdout or "") + (cp.stderr or "")
    required = ("isSlowedDown", "scaleBeforeSlowdown", "Time::get_timeScale", "Time::set_timeScale")
    missing = [name for name in required if name not in text]
    if missing:
        print(f"[code] slowdown-restore missing: OnDisable has no {', '.join(missing)}")
        print("\n".join(text.strip().splitlines()[-8:]))
        return False
    print("[code] slowdown-restore verified: OnDisable writes the stored scale back")
    return True


def _verify_particle_clear(out: Path) -> bool:
    """The MS-202 pair must be present: Close clears, Open resumes.

    `append-helper-call` errors if the method/field/helper drift, but a future edit could drop a
    step; read the IL back so the contract is explicit in the build log. Both halves are required:
    Close alone leaves the previews stopped forever (run 91).
    """
    dll = out / "Assembly-CSharp.dll"
    for type_name, method_name, helper in (
        ("UIOpeningAnim", "Close", "ClearMenuParticles"),
        ("UIOpeningAnim", "Open", "ResumeMenuParticles"),
    ):
        args = ["dotnet", str(_rewriter_dll()), "il", str(dll), type_name, method_name]
        cp = C.run_host(args, check=False, timeout=300)
        text = (cp.stdout or "") + (cp.stderr or "")
        if helper not in text:
            print(f"[code] particle patch missing: {type_name}::{method_name} does not call {helper}")
            print(text[-400:])
            return False
    print("[code] particle-clear verified: Close clears, Open resumes menu particles")
    return True


def _verify_combat_overlay_deactivate(out: Path) -> bool:
    """The pre-combat overlay lifecycle must stay complete (MS-401 + MS-123).

    * `StartCombatMenu::Close` schedules the delayed deactivation via
      `MS.Vita.CombatOverlay::DeactivateAfterClose` (appending `SetActive(false)` in the same
      frame froze the close tweens and made a later reactivation show stale VS/start-menu art).
    * `OpenBackupSelect` calls `CombatOverlay::Show` before opening the in-battle switch menu.
    * `CloseBackupSelect` schedules the same delayed deactivation, so the MS-401 renderer win is
      kept.

    The check reads the IL back because a future edit could drop a step; `code` must fail here
    rather than ship a softlocked switch menu (`log/log.txt`).
    """
    dll = out / "Assembly-CSharp.dll"

    def il(method_name: str) -> list[str]:
        args = ["dotnet", str(_rewriter_dll()), "il", str(dll), "StartCombatMenu", method_name]
        cp = C.run_host(args, check=False, timeout=300)
        return ((cp.stdout or "") + (cp.stderr or "")).splitlines()

    def has_set_active(lines: list[str], value: bool) -> bool:
        """True for `this.gameObject.SetActive(value)`, not a child field's SetActive.

        `Close` already deactivates fields (`WaitForOponnent`, `StartOnlineContainer`); those
        sequences are `ldarg.0; ldfld; call get_gameObject; ldc.i4.0; callvirt SetActive`, so the
        `this` form is recognised by the bare `ldarg.0` immediately before `get_gameObject`.
        """
        flag = "ldc.i4.1" if value else "ldc.i4.0"
        def opcode(line: str) -> str:
            parts = line.split()
            return parts[1] if len(parts) > 1 else ""
        for i in range(3, len(lines)):
            if ("Component::get_gameObject" in lines[i - 2]
                    and flag in lines[i - 1]
                    and "GameObject::SetActive" in lines[i]
                    and opcode(lines[i - 3]) == "ldarg.0"):
                return True
        return False

    close = il("Close")
    if not any("CombatOverlay::DeactivateAfterClose" in line for line in close):
        print("[code] combat-overlay-deactivate missing: StartCombatMenu::Close does not call "
              "DeactivateAfterClose")
        print("\n".join(close[-20:]))
        return False
    if has_set_active(close, False):
        print("[code] combat-overlay-deactivate regressed: StartCombatMenu::Close still "
              "deactivates in the same frame (switch menu becomes unreachable)")
        return False

    open_select = il("OpenBackupSelect")
    if not any("CombatOverlay::Show" in line for line in open_select):
        print("[code] combat-overlay-switch-open missing: StartCombatMenu::OpenBackupSelect does "
              "not call CombatOverlay::Show")
        print("\n".join(open_select[:20]))
        return False

    close_select = il("CloseBackupSelect")
    if not any("CombatOverlay::DeactivateAfterClose" in line for line in close_select):
        print("[code] combat-overlay-switch-close missing: StartCombatMenu::CloseBackupSelect does "
              "not schedule the deactivation")
        print("\n".join(close_select[-20:]))
        return False

    print("[code] combat-overlay lifecycle verified: Close/CloseBackupSelect delay, "
          "OpenBackupSelect shows")
    return True


def build_rewired_stub() -> Path | None:
    """Emit the Rewired_Windows stub assembly with Cecil (mscorlib-only, no framework profile).

    The game calls exactly one member from Rewired_Windows:
        Rewired.Utils.Platforms.Windows.Main.GetPlatformInitializer()
    Returning null makes Rewired fall back to the Unity input backend.
    """
    out = C.work_dir() / "compat" / f"{C.REWIRED_WINDOWS}.dll"
    args = [
        "dotnet", str(_rewriter_dll()), "stub",
        "--out", str(out),
        "--assembly", C.REWIRED_WINDOWS,
        "--type", "Rewired.Utils.Platforms.Windows.Main",
        "--method", "GetPlatformInitializer",
    ]
    cp = C.run_host(args, check=False, timeout=300)
    print((cp.stdout or "").strip())
    if cp.returncode != 0 or not out.is_file():
        print((cp.stderr or "").strip())
        return None
    return out


def run(*, force: bool = False) -> bool:
    src = C.rip_project_dir() / "Assets" / "Plugins"
    if not src.is_dir():
        print(f"[code] no exported plugins at {src}; run the rip stage first")
        return False

    out = C.assemblies_dir()
    if out.exists() and force:
        shutil.rmtree(out)

    if not build_rewriter():
        return False

    maps: list[str] = []
    for old, new in C.ASSEMBLY_RENAMES.items():
        maps += ["--map", f"{old}={new}"]

    args = ["dotnet", str(_rewriter_dll()), "rename", str(src), str(out)] + maps
    cp = C.run_host(args, check=False, timeout=900)
    print((cp.stdout or "").strip())
    if cp.returncode != 0:
        print((cp.stderr or "").strip())
        return False

    # Replace Rewired_Core with the compatibility shim. Rewired's obfuscated metadata is what
    # both Vita scripting backends choke on (IL2CPP vtables; Mono's
    # mono_class_inflate_generic_type crash), and patching it artefact by artefact does not
    # converge. The shim implements exactly the surface the game calls, on UnityEngine.Input.
    from . import shim

    if not shim.install(out):
        print("[code] Rewired shim build failed")
        return False

    # The vendored Rewired integration inside Assembly-CSharp (input manager, controller
    # templates, user-data stores, UnityUI module) exists to drive the real Rewired. Keeping it
    # would force the shim to reproduce every virtual and interface those types override, so it
    # is dropped; the game's scenes contain no active vendored Rewired component.
    if not _patch_game_assembly(out / "Assembly-CSharp.dll", out):
        return False

    # Record what the stage did, so later stages and the docs can point at evidence.
    from .common import sha256

    stub = build_rewired_stub()
    if stub is not None:
        shutil.copy2(stub, out / f"{C.REWIRED_WINDOWS}.dll")
        print(f"[code] installed {C.REWIRED_WINDOWS} stub (unreferenced after the shim; kept for safety)")

    if not _verify_rewired_surface(out):
        return False

    # Run 103 shipped a hand-built `List<string>::get_Item` reference (concrete `string` return
    # instead of the compiler's `!0`). Cecil wrote it happily and IL2CPP only complained on the
    # console: `Error: called non-existent method List`1<string>::get_Item`, which killed the whole
    # `OptionsMenu.OnOptionsSelected` call for every row. Fail the stage here instead.
    lint = ["dotnet", str(_rewriter_dll()), "lint-generic-members",
            str(out / "Assembly-CSharp.dll")]
    for p in _managed_search_paths():
        lint += ["--path", p]
    cp = C.run_host(lint, check=False, timeout=600)
    print((cp.stdout or "").strip() or (cp.stderr or "").strip())
    if cp.returncode != 0:
        print("[code] lint-generic-members failed: a member reference on a generic instance is "
              "not compiler-shaped; IL2CPP will throw 'called non-existent method' on device")
        return False

    # MS-401: fail the stage if the map-tile cache cleanup patch is ever dropped. The rewriter's
    # append-call already errors when MapMenu.Close/Clear go missing, but a future edit could
    # remove the step itself; this check makes the IL contract explicit.
    args = ["dotnet", str(_rewriter_dll()), "find-call", str(out / "Assembly-CSharp.dll"),
            "--method", "MapMenu::Clear"]
    cp = C.run_host(args, check=False, timeout=300)
    callers = (cp.stdout or "") + (cp.stderr or "")
    if "MapMenu::Close" not in callers:
        print("[code] map-cache-clear patch missing: MapMenu::Close does not call MapMenu::Clear")
        return False
    print("[code] map-cache-clear verified: MapMenu::Close calls MapMenu::Clear")

    if not _verify_menu_close_deactivate(out):
        return False

    if not _verify_close_deactivate_delay(out):
        return False

    if not _verify_options_advanced_modes(out):
        return False

    if not _verify_horizontal_nav_guard(out):
        return False

    if not _verify_slowdown_restore(out):
        return False

    if not _verify_particle_clear(out):
        return False

    if not _verify_combat_overlay_deactivate(out):
        return False

    manifest = {
        "target": C.target_version(),
        "renames": C.ASSEMBLY_RENAMES,
        "rewired_shim": "tools/compat/RewiredShim -> Rewired_Core.dll (1.0.0.0)",
        "diagnostics": "MS_DEV_DIAG on (dev probes compiled in)" if shim.dev_diagnostics()
                       else "release (perf ring only)",
        "rewired_dropped": list(C.VENDORED_REWIRED_PREFIXES) + list(C.VENDORED_REWIRED_TYPES),
        "stubs": {f"{C.REWIRED_WINDOWS}.dll": "Main.GetPlatformInitializer() -> null"},
        "inputs": {p.name: sha256(p) for p in sorted(src.glob("*.dll"))},
        "outputs": {p.name: sha256(p) for p in sorted(out.glob("*.dll"))},
    }
    (out / "manifest.json").write_text(json.dumps(manifest, indent=2))
    print(f"[code] wrote {len(manifest['outputs'])} assemblies + manifest.json to {out}")
    return True


if __name__ == "__main__":
    raise SystemExit(0 if run(force="--force" in __import__("sys").argv) else 1)
