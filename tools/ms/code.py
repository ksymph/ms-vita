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

    # Rewired's obfuscated vtable breaks IL2CPP: a property getter and a plain override both
    # normalise to the same base method name. Renaming the (forwarding) accessors is
    # behaviour-preserving, and the Mono backend does not care either way.
    rewired = out / "Rewired_Core.dll"
    if rewired.is_file():
        patched = out / "Rewired_Core.norm.dll"
        paths = _managed_search_paths()
        path_args: list[str] = []
        for p in paths:
            path_args += ["--path", p]
        cp = C.run_host(["dotnet", str(_rewriter_dll()), "normalize-overrides", str(rewired), str(patched)]
                        + path_args, check=False, timeout=600)
        lines = (cp.stdout or "").strip().splitlines()
        for line in lines[-2:]:
            print(f"[code] {line}")
        if cp.returncode != 0 or not patched.is_file():
            print((cp.stderr or "").strip())
            return False

        # Second obfuscation artefact: an abstract property getter whose implementation the
        # obfuscator renamed (`get_Foo` -> `Foo`), leaving concrete subclasses with an
        # unfillable vtable slot ("Invalid method 'null' found in vtable for X").
        sealed_path = out / "Rewired_Core.sealed.dll"
        cp = C.run_host(["dotnet", str(_rewriter_dll()), "seal-abstract", str(patched), str(sealed_path)],
                        check=False, timeout=600)
        lines = (cp.stdout or "").strip().splitlines()
        for line in lines[-2:]:
            print(f"[code] {line}")
        if cp.returncode != 0 or not sealed_path.is_file():
            print((cp.stderr or "").strip())
            return False
        # Third artefact: interface members implemented only through a renamed twin interface,
        # which IL2CPP rejects as "not implemented on non-abstract class".
        iface_path = out / "Rewired_Core.iface.dll"
        cp = C.run_host(["dotnet", str(_rewriter_dll()), "iface-fix", str(sealed_path), str(iface_path)]
                        + path_args, check=False, timeout=600)
        lines = (cp.stdout or "").strip().splitlines()
        for line in lines[-2:]:
            print(f"[code] {line}")
        if cp.returncode != 0 or not iface_path.is_file():
            print((cp.stderr or "").strip())
            return False
        # Fourth artefact: every type reference points at the `UnityEngine` facade; the linker
        # rewrites interface lists but not always the MethodImpl declarations, and IL2CPP then
        # reports the interface as unimplemented. Re-scope to the real module up front.
        facade_path = out / "Rewired_Core.facade.dll"
        cp = C.run_host(["dotnet", str(_rewriter_dll()), "retarget-facade", str(iface_path), str(facade_path)]
                        + path_args, check=False, timeout=600)
        lines = (cp.stdout or "").strip().splitlines()
        for line in lines[-2:]:
            print(f"[code] {line}")
        if cp.returncode != 0 or not facade_path.is_file():
            print((cp.stderr or "").strip())
            return False
        facade_path.replace(rewired)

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
