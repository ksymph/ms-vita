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


def build_rewired_stub() -> Path | None:
    """Build the Rewired_Windows stub assembly (netstandard2.0, no dependencies)."""
    project = C.repo_root() / "tools" / "compat" / "RewiredWindows" / "RewiredWindows.csproj"
    if not project.is_file():
        print(f"[code] no stub project at {project}")
        return None
    out = C.work_dir() / "compat" / C.REWIRED_WINDOWS
    out.mkdir(parents=True, exist_ok=True)
    cp = C.run_host(["dotnet", "publish", str(project), "-c", "Release", "-o", str(out),
                     "--nologo", "-v", "quiet"], check=False, timeout=600)
    dll = out / f"{C.REWIRED_WINDOWS}.dll"
    if cp.returncode != 0 or not dll.is_file():
        print("[code] failed to build the Rewired_Windows stub")
        print((cp.stdout or "")[-1500:])
        print((cp.stderr or "")[-1500:])
        return None
    return dll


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

    # Record what the stage did, so later stages and the docs can point at evidence.
    from .common import sha256

    stub = build_rewired_stub()
    if stub is not None:
        shutil.copy2(stub, out / f"{C.REWIRED_WINDOWS}.dll")
        print(f"[code] installed {C.REWIRED_WINDOWS} stub (game calls only Main.GetPlatformInitializer)")

    manifest = {
        "target": C.target_version(),
        "renames": C.ASSEMBLY_RENAMES,
        "stubs": {f"{C.REWIRED_WINDOWS}.dll": "Main.GetPlatformInitializer() -> null"},
        "inputs": {p.name: sha256(p) for p in sorted(src.glob("*.dll"))},
        "outputs": {p.name: sha256(p) for p in sorted(out.glob("*.dll"))},
    }
    (out / "manifest.json").write_text(json.dumps(manifest, indent=2))
    print(f"[code] wrote {len(manifest['outputs'])} assemblies + manifest.json to {out}")
    return True


if __name__ == "__main__":
    raise SystemExit(0 if run(force="--force" in __import__("sys").argv) else 1)
