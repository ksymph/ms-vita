"""Stage dispatch: doctor/setup -> rip -> code -> project -> build -> package -> patch.

Each stage is kept separate so it can be reasoned about and compared (input hash, output hash,
evidence) in isolation.
"""

from __future__ import annotations

import os
import shutil
from pathlib import Path

try:
    import fcntl
except ImportError:  # Windows host: the pipeline already does not support a native build there
    fcntl = None

from . import code as code_mod
from . import common as C
from . import dist as dist_mod
from . import doctor as doctor_mod
from . import package as package_mod
from . import audio_rules, cursor_rules, glyph_rules, particle_rules, platform_setup, qr_rules, rip as rip_mod, scene_coverage, scene_rules, shader_rules, splash_rules, sprite_color_rules, texture_rules, yaml_rules

STAGES = ("rip", "code", "project", "build", "package")


# --------------------------------------------------------------------------------------
# Helpers
# --------------------------------------------------------------------------------------

def _win(path: Path) -> str:
    """Host path -> Wine Z: path for Unity arguments."""
    p = str(Path(path).resolve())
    return "Z:" + p.replace("/", "\\")


def _log(stage: str, msg: str) -> None:
    print(f"[{stage}] {msg}")


def _require(path: Path, stage: str, hint: str) -> bool:
    if Path(path).exists():
        return True
    _log(stage, f"missing {path} — {hint}")
    return False


# --------------------------------------------------------------------------------------
# Stages
# --------------------------------------------------------------------------------------

def stage_doctor(**_) -> bool:
    return doctor_mod.run()


def stage_preflight(**_) -> bool:
    """Environment checks for a first build, before the rip exists.

    ``doctor`` also verifies the exported rip, which a fresh checkout does not have yet;
    `build-vpk.sh` runs this stage first and the full `doctor` after the rip stage.
    """
    return doctor_mod.run(include_rip=False)


def stage_setup(**_) -> bool:
    return platform_setup.run()


def stage_rip(force: bool = False, **_) -> bool:
    if not _require(C.game_dir() / "Monster Sanctuary_Data", "rip", "set MS_GAME to the game folder"):
        return False
    return rip_mod.run(force=force)


def stage_code(force: bool = False, **_) -> bool:
    return code_mod.run(force=force)


def stage_project(**_) -> bool:
    """Assemble the buildable project from the rip, the rewritten assemblies and editor scripts.

    The stage deletes and recreates ``out/work/ms-<ver>-vita``; two copies running at once
    corrupt each other (``ENOTEMPTY`` while deleting, missing assets while copying), so it is
    serialized with an advisory lock.
    """
    if fcntl is None:
        return _stage_project()
    lock_path = C.work_dir() / ".project.lock"
    lock_path.parent.mkdir(parents=True, exist_ok=True)
    with open(lock_path, "w") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            _log("project", "another project stage is already running; refusing to race it")
            return False
        try:
            return _stage_project()
        finally:
            fcntl.flock(lock, fcntl.LOCK_UN)


def _stage_project() -> bool:
    """Assemble the buildable project from the rip, the rewritten assemblies and editor scripts."""
    rip = C.rip_project_dir()
    if not _require(rip, "project", "run the rip stage first"):
        return False
    assemblies = C.assemblies_dir()
    if not _require(assemblies, "project", "run the code stage first"):
        return False

    out = C.project_dir()
    cache = C.work_dir() / f".library-cache-{C.target_version()}"
    if out.exists():
        # The Library/ import cache is worth tens of minutes (audio transcoding for the PSP2
        # target is the slow part), so keep it across rebuilds. It is tens of GB; move it,
        # never copy it.
        lib = out / "Library"
        if lib.is_dir():
            if cache.exists():
                shutil.rmtree(cache)
            _log("project", f"preserving import cache -> {cache}")
            shutil.move(str(lib), str(cache))
        shutil.rmtree(out)
    _log("project", f"copying rip -> {out}")
    # The rip carries a Library/ that AssetRipper's first editor pass populated; it is the
    # baseline import state and the only thing that makes a first build finish in reasonable
    # time (a completely cold import of the 16k-asset project can sit on a single asset for
    # tens of minutes). When a *cached* Library exists it must replace this copy - putting it
    # inside the copy nested one cache per rebuild (measured: 61 levels, 35 GB) and Unity never
    # found it, so every build cold-imported anyway.
    shutil.copytree(rip, out)
    if cache.is_dir():
        shutil.rmtree(out / "Library", ignore_errors=True)
        shutil.move(str(cache), str(out / "Library"))
        # Older pipeline builds nested the cache inside the rip's Library/ instead of replacing
        # it (see above). If one of those trees is ever restored, drop the nested copies so they
        # cannot grow again.
        for nested in (out / "Library").glob(".library-cache-*"):
            _log("project", f"removing nested import cache {nested.name} (old pipeline bug)")
            shutil.rmtree(nested, ignore_errors=True)
        # The cached asset database can still list scripts that no longer exist (that showed
        # up as `error CS2001: Source file 'Assets/Editor/SpikeInspect.cs' could not be found`).
        # Dropping ScriptAssemblies/ScriptMapper is cheap; the expensive part (imported
        # textures/audio) stays cached.
        for stale in ("ScriptAssemblies", "ScriptMapper"):
            p = out / "Library" / stale
            if p.exists():
                shutil.rmtree(p, ignore_errors=True)
        # A killed build leaves a marker here; Unity may skip those imports on the next run.
        crashed = out / "Library" / "CrashedAssetImports.txt"
        if crashed.exists():
            crashed.unlink()
            _log("project", "cleared a stale CrashedAssetImports.txt from the import cache")
        _log("project", "import cache restored (script assemblies invalidated)")

    plugins = out / "Assets" / "Plugins"

    # Drop spike-only artefacts that must never ship.
    for stale in (out / "Assets" / "Editor" / "SpikeInspect.cs",
                  out / "Assets" / "Editor" / "SpikeInspect.cs.meta"):
        if stale.exists():
            stale.unlink()

    # 2018.4-era modules that do not exist in 2018.2.
    for name, why in C.DROP_PLUGINS.items():
        p = plugins / name
        if p.exists():
            p.unlink()
            meta = p.with_suffix(p.suffix + ".meta")
            if meta.exists():
                meta.unlink()
            _log("project", f"removed {name}: {why}")

    # Install the renamed assemblies. The exported .meta (with its GUID) travels with the
    # file, so every scene/prefab reference keeps resolving.
    for old, new in C.ASSEMBLY_RENAMES.items():
        src_dll = assemblies / f"{old}.dll"
        src_meta = plugins / f"{old}.dll.meta"
        if not src_dll.is_file():
            _log("project", f"missing rewritten assembly {src_dll}")
            return False
        dst_dll = plugins / f"{new}.dll"
        shutil.copy2(src_dll, dst_dll)
        if src_meta.is_file():
            shutil.copy2(src_meta, plugins / f"{new}.dll.meta")
        else:
            _log("project", f"warning: no exported .meta for {old}; references may break")
        (plugins / f"{old}.dll").unlink(missing_ok=True)
        (plugins / f"{old}.dll.meta").unlink(missing_ok=True)
        _log("project", f"installed {new}.dll (was {old}.dll), GUID preserved")

    # Install the Rewired Windows stub in place of the native-backed backend. The exported
    # .meta (GUID) stays, so Rewired_Core's reference keeps resolving.
    stub = assemblies / f"{C.REWIRED_WINDOWS}.dll"
    if stub.is_file():
        shutil.copy2(stub, plugins / f"{C.REWIRED_WINDOWS}.dll")
        _log("project", f"installed {C.REWIRED_WINDOWS}.dll stub (GUID preserved)")

    # Rewired_Core is replaced by the compatibility shim (tools/compat/RewiredShim) in `code`;
    # the rip's copy in Assets/Plugins is the original obfuscated runtime, so install the shim
    # and keep the exported .meta (its GUID is what any remaining reference resolves through).
    rewired = assemblies / "Rewired_Core.dll"
    if rewired.is_file():
        shutil.copy2(rewired, plugins / "Rewired_Core.dll")
        if not (plugins / "Rewired_Core.dll.meta").is_file():
            _log("project", "warning: no exported .meta for Rewired_Core.dll; references may break")
        _log("project", "installed Rewired_Core.dll shim (replaces the obfuscated Rewired runtime)")

    # Boot assembly: the error-only log sink and the compat fixes that ride on the boot object.
    boot = assemblies / "MS.Vita.Boot.dll"
    if boot.is_file():
        shutil.copy2(boot, plugins / "MS.Vita.Boot.dll")
        _log("project", "installed MS.Vita.Boot.dll (log sink -> ux0:data/MonsterSanctuary/log.txt)")
    else:
        _log("project", "warning: MS.Vita.Boot.dll missing; log.txt will not be written")

    # Editor-side build script (C# 4 compatible).
    src = C.repo_root() / "tools" / "unity" / "BuildPSP2.cs"
    dst = out / "Assets" / "Editor" / "BuildPSP2.cs"
    dst.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(src, dst)
    _log("project", f"installed {dst.relative_to(out)}")

    # Linker preservation: MS.Vita.Boot is only reachable through RuntimeInitializeOnLoadMethod,
    # so without this the linker drops it and the build has no log.txt.
    link_src = C.repo_root() / "tools" / "unity" / "link.xml"
    link_dst = out / "Assets" / "link.xml"
    shutil.copy2(link_src, link_dst)
    _log("project", f"installed {link_dst.relative_to(out)} (preserves MS.Vita.Boot, Rewired_Core, Assembly-CSharp)")

    # Unity YAML: quoting fixes AssetRipper's unquoted ' #' scalars, which Unity's reader would
    # truncate at the comment marker (duplicate loca key -> GameController.Awake throws).
    if not yaml_rules.fix_plain_scalars_with_hash(out):
        _log("project", "asset text still contains scalars Unity would truncate")
        return False

    # AssetRipper wrote 0.5 grey as the default _color on most tk2d sprite components; the
    # runtime sets grey/white explicitly for disabled/light states, so the prefab default is
    # white. This is the device-visible "trees/UI/sprites dim, ground normal" fix.
    if not sprite_color_rules.apply(out):
        _log("project", "no grey sprite defaults found; check the export changed shape")
        return False

    # Operator-drawn Vita glyphs (MS-106): pixels go into the UI atlas and the tk2d sprite
    # definition is kept consistent with them. No art supplied is a valid no-op.
    if not glyph_rules.apply(out):
        _log("project", "glyph art injection failed; refusing to ship an inconsistent UI atlas")
        return False

    # Boot splash (MS-101): recompose the three logo sheets into full-frame 960x544 art so the
    # PSP2 splash renderer cannot draw them small in the lower-left. Must run before texture
    # rules, which read the final PNG sizes when writing the PSP2 import caps.
    if not splash_rules.apply(out):
        _log("project", "splash rule failed; refusing to ship the small lower-left logos")
        return False

    # Cursor (MS-107): the shipped default cursor is drawn under the finger on the touchscreen.
    # Make the texture transparent; leave Cursor.visible alone because the game uses it as a mode
    # flag for touch edge-scrolling.
    if not cursor_rules.apply(out):
        _log("project", "cursor rule failed; the on-screen cursor would remain visible")
        return False

    # Social links (MS-110): render the five QR codes from assets/qr/ into Resources and install the
    # popup behaviour as a loose script. Must run before texture rules so the generated PNGs get
    # their PSP2 format caps.
    if not qr_rules.apply(out):
        _log("project", "QR rule failed; refusing to ship a social popup without its codes")
        return False

    # Texture rules: Unity resolves "automatic" to BC7 for PSP2, which the Vita cannot sample,
    # so every sprite/text atlas rendered black (the menu was invisible with only particles
    # drawing). Force PVRTC_RGBA4 for POT and RGBA32 for NPOT.
    if not texture_rules.apply(out):
        _log("project", "texture format rules failed; the player would ship desktop formats")
        return False

    # Shader rules: hand-authored sources replace AssetRipper's dummy bodies, and the
    # built-in particle stubs are deleted (materials are re-pointed at the engine shaders).
    if not shader_rules.apply(out):
        _log("project", "shader rules failed; refusing to hand over a project with error shaders")
        return False

    # Audio rules: the PSP2 FMOD backend has no Vorbis decoder. Force HEVAG (the Vita-native
    # compressed format) via the PSP2 AudioImporter override; projects built before this rule
    # were silent. ATRAC9 imports but the Vita backend rejects it at runtime.
    if not audio_rules.apply(out):
        _log("project", "audio format rules failed; the player would ship undecodable Vorbis")
        return False

    # Particle rules: the water entry/exit splash's parent birth-sub-emitter spawns a full child
    # burst for every parent particle. Halve that child burst (parent splash unchanged); full
    # counts made a single water crossing cost ~775 particles and a visible frame-time dip.
    if not particle_rules.apply(out):
        _log("project", "particle rule failed; splash prefabs no longer match the expected shape")
        return False

    if not _trim_build_scenes(out):
        return False

    # Scenes carry two leftovers of the AssetRipper export that break the build: components
    # whose Rewired script was dropped, and an asset -> scene reference that makes Unity's
    # dependency walker loop forever. See tools/ms/scene_rules.py.
    if not scene_rules.apply(out):
        _log("project", "scene/asset rules failed; the build would hang or ship dead components")
        return False
    return True


# The build needs its bootstrap pair (MainMenu + MainScene) plus the New Game scene chain.
#
# MainMenu's Start() reloads MainScene whenever no GameController exists yet, and MainScene is
# the bootstrap that creates GameController, GlobalScript and friends before loading MainMenu
# again additively. With MainScene left out of the build settings the reload fails, MainMenu
# never leaves its intro state, and every ButtonView/MouseEventHandler logs "… is null" forever
# (measured on device, 2026-11-13).
#
# New Game -> `GameController.LoadStartingArea()` -> `MountainPath_Intro`. That cutscene's last
# node changes to `KeepersStronghold_Intro`, whose last node changes to `MountainPath_North1`, the
# first playable area. Missing any link leaves the transition fade covering a black screen while
# the intro BGM keeps playing (device run 18), so all three are kept together.
_POC_SCENES = (
    "Assets/Scenes/MainMenu.unity",
    "Assets/Scenes/MainScene.unity",
    "Assets/Scenes/Intro/MountainPath_Intro.unity",
    "Assets/Scenes/Intro/KeepersStronghold_Intro.unity",
    "Assets/Scenes/MountainPath/MountainPath_North1.unity",
    # The two screens reachable from MountainPath_North1 on the world map
    # (North2 is due east of North1; Center2 is south of North2). Without them a transition
    # calls LoadScene on an unpacked scene, Unity logs an error, and the game dereferences the
    # missing map/player.
    "Assets/Scenes/MountainPath/MountainPath_North2.unity",
    "Assets/Scenes/MountainPath/MountainPath_Center2.unity",
)


def _trim_build_scenes(project: Path) -> bool:
    """Select the build scene list without hand-editing the generated project.

    ``MS_SCENE_MODE`` — ``all`` (default; the release scene set), ``poc`` (seven hand-picked
    scenes, for a fast bisect build) or ``list`` (the generated coverage list from
    ``scene_coverage.py``), optionally narrowed with ``MS_SCENE_REGIONS=MountainPath,…``.
    Bootstrap and New Game scenes always stay in, so a region build is bootable.

    ``MS_SCENE_LIMIT`` truncates any selected list to N (the required scenes are never
    dropped) — an experiment escape hatch. The selected paths are applied as a filter to the
    rip's order, so build indices are stable.
    """
    import re

    path = project / "ProjectSettings" / "EditorBuildSettings.asset"
    if not path.is_file():
        _log("project", "EditorBuildSettings.asset missing; cannot set the build scene list")
        return False
    text = path.read_text()
    m = re.search(r"(  m_Scenes:\n)((?:  - enabled: \d+\n    path: [^\n]+\n    guid: [^\n]+\n)+)", text)
    if not m:
        _log("project", "could not parse EditorBuildSettings; leaving scene list untouched")
        return False
    entries = re.findall(r"  - enabled: \d+\n    path: [^\n]+\n    guid: [^\n]+\n", m.group(2))
    paths = [re.search(r"path: ([^\n]+)", e).group(1) for e in entries]

    missing = [s for s in _POC_SCENES if s not in paths]
    if missing:
        _log("project", f"build settings are missing a required scene: {', '.join(missing)}")
        return False

    mode = os.environ.get("MS_SCENE_MODE", "all")
    limit_text = os.environ.get("MS_SCENE_LIMIT")
    regions: tuple[str, ...] = ()
    try:
        if mode == "poc":
            selected = list(_POC_SCENES)
            detail = {"mode": "poc", "selected": len(selected)}
        else:
            if mode == "list":
                # Regenerate the coverage artifacts from this rip so a stale list
                # can never silently drive a build.
                report = scene_coverage.analyze(C.rip_project_dir())
                for out in scene_coverage.write(report):
                    _log("project", f"coverage artifact -> {out}")
            regions = tuple(r.strip() for r in os.environ.get("MS_SCENE_REGIONS", "").split(",") if r.strip())
            selected, detail = scene_coverage.select_scenes(
                C.rip_project_dir(), mode=mode, regions=regions, required=_POC_SCENES)
            if limit_text is not None:
                limit = int(limit_text)
                if limit > 0:
                    trimmed = selected[:limit]
                    selected = trimmed + [p for p in _POC_SCENES if p not in trimmed]
                    detail["limit"] = limit
                    detail["selected"] = len(selected)
    except (ValueError, scene_coverage.CoverageError) as exc:
        _log("project", f"scene selection failed: {exc}")
        return False

    keep = set(selected)
    kept = [p for p in paths if p in keep]
    if len(keep) != len(kept):
        _log("project", f"selected scene list has {len(keep) - len(kept)} path(s) not in the rip")
        return False

    if kept != paths:
        kept_set = set(kept)
        new_text = text[:m.start(2)] + "".join(e for e, p in zip(entries, paths) if p in kept_set) + text[m.end(2):]
        path.write_text(new_text)
    _log("project", f"build scenes {len(paths)} -> {len(kept)} (mode={detail['mode']}"
                     + (f", regions={', '.join(regions)}" if regions else "")
                     + (f", limit={detail['limit']}" if "limit" in detail else "") + ")")
    return True


def stage_build(**_) -> bool:
    """Build the PSP2 player.

    Delegates to tools/run-build.sh so the exact same steps run whether a human starts it or
    the pipeline does. When running inside the Flatpak sandbox, use tools/build-host.sh
    instead: `flatpak-spawn` children are reaped when the agent shell exits.
    """
    project = C.project_dir()
    if not _require(project, "build", "run the project stage first"):
        return False
    C.ensure_dirs(C.builds_dir(), C.artifacts_dir())

    script = C.repo_root() / "tools" / "run-build.sh"
    status = C.artifacts_dir() / "unity-build-status.txt"
    out = C.player_dir()
    if status.exists():
        status.unlink()

    env = {"MS_WORKSPACE": str(C.workspace_root()), "MS_PROFILE": C.profile()}
    for key in ("MS_SCRIPTING_BACKEND", "MS_LOG_FILE", "MS_BUILD_LOG_FILTER", "MS_WINE_PREFIX",
                "MS_TARGET", "MS_DEV_PLAYER"):
        if os.environ.get(key):
            env[key] = os.environ[key]

    _log("build", f"profile={C.profile()} player -> {out}")
    _log("build", f"status -> {status}")
    cp = C.run_host(["bash", str(script)], env=env, check=False, timeout=None)
    rc = cp.returncode

    _log("build", f"runner exited rc={rc}")
    if status.is_file():
        for line in status.read_text(errors="replace").splitlines()[-12:]:
            _log("build", line)
    else:
        _log("build", "no status file — did the runner start? see out/host/unity-build-runner.stdout")
        return False

    self_files = sorted(out.glob("*.self")) if out.is_dir() else []
    if self_files:
        _log("build", "player: " + ", ".join(f"{p.name} ({p.stat().st_size:,} B)" for p in self_files))
    else:
        _log("build", "no .self produced")
    return rc == 0 and bool(self_files)


def stage_package(**_) -> bool:
    return package_mod.run()


def stage_patch(verify: bool = True, **_) -> bool:
    """Release artifacts: shell VPK + ownership-gated payload patch (see dist.py)."""
    return dist_mod.run(verify=verify)


# --------------------------------------------------------------------------------------
# Dispatch
# --------------------------------------------------------------------------------------

DISPATCH = {
    "doctor": stage_doctor,
    "preflight": stage_preflight,
    "setup": stage_setup,
    "rip": stage_rip,
    "code": stage_code,
    "project": stage_project,
    "build": stage_build,
    "package": stage_package,
    "patch": stage_patch,
}


def run(stage: str, **kwargs) -> bool:
    if stage not in DISPATCH:
        print(f"unknown stage {stage!r}; choose from {', '.join(DISPATCH)}")
        return False
    return bool(DISPATCH[stage](**kwargs))
