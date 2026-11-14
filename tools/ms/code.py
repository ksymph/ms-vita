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


def _drop_vendored_rewired(game_assembly: Path, out: Path) -> bool:
    """Remove the vendored Rewired integration from the renamed game assembly.

    Two edits, both required before the types can be dropped:

    * ``GameController::InputManager`` is a public field typed ``Rewired.InputManager``; retype
      it to ``UnityEngine.MonoBehaviour`` so the type is not still referenced.
    * the integration types themselves (see ``C.VENDORED_REWIRED_TYPES``) are removed. Nothing
      outside that folder references them (checked with ``msrewriter refs-to``), and the POC
      builds only ``MainMenu.unity``, which has no Rewired components.
    """
    if not game_assembly.is_file():
        print(f"[code] missing {game_assembly}")
        return False

    staged = out / "MS.Vita.Game.rewired-drop.dll"
    cp = C.run_host([
        "dotnet", str(_rewriter_dll()), "field-type", str(game_assembly), str(staged),
        "--field", "GameController::InputManager", "--type", "UnityEngine.MonoBehaviour",
    ], check=False, timeout=300)
    print((cp.stdout or "").strip())
    if cp.returncode != 0 or not staged.is_file():
        print((cp.stderr or "").strip())
        return False

    final = out / "MS.Vita.Game.types-dropped.dll"
    args = ["dotnet", str(_rewriter_dll()), "drop-types", str(staged), str(final)]
    for prefix in C.VENDORED_REWIRED_PREFIXES:
        args += ["--prefix", prefix]
    for name in C.VENDORED_REWIRED_TYPES:
        args += ["--name", name]
    cp = C.run_host(args, check=False, timeout=300)
    lines = (cp.stdout or "").strip().splitlines()
    print(f"[code] {lines[0] if lines else '(no output)'}")
    if cp.returncode != 0 or not final.is_file():
        print((cp.stderr or "").strip())
        return False

    staged.unlink(missing_ok=True)
    final.replace(game_assembly)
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
    # is dropped. The POC builds only the title scene, which uses none of them.
    if not _drop_vendored_rewired(out / "Assembly-CSharp.dll", out):
        return False

    # Record what the stage did, so later stages and the docs can point at evidence.
    from .common import sha256

    stub = build_rewired_stub()
    if stub is not None:
        shutil.copy2(stub, out / f"{C.REWIRED_WINDOWS}.dll")
        print(f"[code] installed {C.REWIRED_WINDOWS} stub (unreferenced after the shim; kept for safety)")

    if not _verify_rewired_surface(out):
        return False

    manifest = {
        "target": C.target_version(),
        "renames": C.ASSEMBLY_RENAMES,
        "rewired_shim": "tools/compat/RewiredShim -> Rewired_Core.dll (1.0.0.0)",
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
