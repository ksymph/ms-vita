"""Stage dispatch: rip -> code -> link -> project -> build -> package.

The six stages of the upstream model are kept, so each one can be reasoned about and
compared (input hash, output hash, evidence) in isolation.
"""

from __future__ import annotations

import shutil
from pathlib import Path

from . import code as code_mod
from . import common as C
from . import doctor as doctor_mod
from . import package as package_mod
from . import platform_setup, rip as rip_mod

STAGES = ("rip", "code", "link", "project", "build", "package")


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


def stage_setup(**_) -> bool:
    return platform_setup.run()


def stage_rip(force: bool = False, **_) -> bool:
    if not _require(C.game_dir() / "Monster Sanctuary_Data", "rip", "set MS_GAME to the game folder"):
        return False
    return rip_mod.run(force=force)


def stage_code(force: bool = False, **_) -> bool:
    return code_mod.run(force=force)


def stage_link(**_) -> bool:
    _log("link", "IL2CPP/linker stage is deferred; the POC targets the Mono AOT backend")
    return False


def stage_project(**_) -> bool:
    """Assemble the buildable project from the rip, the rewritten assemblies and editor scripts."""
    rip = C.rip_project_dir()
    if not _require(rip, "project", "run the rip stage first"):
        return False
    assemblies = C.assemblies_dir()
    if not _require(assemblies, "project", "run the code stage first"):
        return False

    out = C.project_dir()
    if out.exists():
        shutil.rmtree(out)
    _log("project", f"copying rip -> {out}")
    shutil.copytree(rip, out)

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

    # Editor-side build script (C# 4 compatible).
    src = C.repo_root() / "tools" / "unity" / "BuildPSP2.cs"
    dst = out / "Assets" / "Editor" / "BuildPSP2.cs"
    dst.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(src, dst)
    _log("project", f"installed {dst.relative_to(out)}")

    _log("project", "asset/shader rules are not applied yet (data-driven rules come after the first player)")
    return True


def stage_build(**_) -> bool:
    project = C.project_dir()
    if not _require(project, "build", "run the project stage first"):
        return False
    C.ensure_dirs(C.builds_dir(), C.artifacts_dir())
    out = C.player_dir()
    log = C.artifacts_dir() / "unity-build.log"
    status = C.artifacts_dir() / "unity-build-status.txt"

    env = dict(C.host_env())
    env["MS_BUILD_OUTPUT"] = _win(out / "TempBuild")
    env["MS_BUILD_STATUS"] = _win(status)

    if status.exists():
        status.unlink()

    args = [
        "wine", C.UNITY_WIN_PATH,
        "-batchmode", "-nographics", "-quit",
        "-accept-apiupdate",
        "-buildTarget", "PSP2",
        "-projectPath", _win(project),
        "-executeMethod", "MSBuild.Build",
        # Unity writes one line per object read while packing 524 scenes; that reached
        # multiple GB and throttled the build. Progress comes from unity-build-status.txt.
        "-logFile", "NUL",
    ]
    _log("build", f"output={out}")
    _log("build", f"status={status}")
    try:
        cp = C.run_host(args, env=env, check=False, timeout=None)
        rc = cp.returncode
    except Exception as exc:  # pragma: no cover - host failures
        _log("build", f"{type(exc).__name__}: {exc}")
        return False

    _log("build", f"Unity exited rc={rc}")
    if status.is_file():
        for line in status.read_text(errors="replace").splitlines()[-12:]:
            _log("build", line)
    else:
        _log("build", "no status file was written — check the Wine prefix and the wldap32 stub")
        return False

    self_files = sorted(out.glob("*.self")) if out.is_dir() else []
    ok = rc == 0 and bool(self_files)
    _log("build", "player: " + (", ".join(f"{p.name} ({p.stat().st_size:,} B)" for p in self_files) or "none"))
    return ok


def stage_package(**_) -> bool:
    return package_mod.run()


# --------------------------------------------------------------------------------------
# Dispatch
# --------------------------------------------------------------------------------------

DISPATCH = {
    "doctor": stage_doctor,
    "setup": stage_setup,
    "rip": stage_rip,
    "code": stage_code,
    "link": stage_link,
    "project": stage_project,
    "build": stage_build,
    "package": stage_package,
}


def run(stage: str, **kwargs) -> bool:
    if stage not in DISPATCH:
        print(f"unknown stage {stage!r}; choose from {', '.join(DISPATCH)}")
        return False
    return bool(DISPATCH[stage](**kwargs))
