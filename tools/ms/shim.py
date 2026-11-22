"""Build the Rewired compatibility shim (replacement ``Rewired_Core.dll``).

The shim is plain C# compiled by Roslyn against the *2018.2 PSP2 profile's* mscorlib and the
PSP2 player's Unity module assemblies, not against the host .NET. That matters twice:

* a ``netstandard2.0`` plugin is rejected by Unity 2018.2 ("The Assembly netstandard is
  referenced by ... but the dll is not allowed to be included or could not be found"), and
* the game targets ``mscorlib`` 2.0.0.0 on this profile, so the shim must too.

Compiling by hand also means the shim never depends on the Wine editor being able to run a C#
compiler at build time.
"""

from __future__ import annotations

import os
import re
import shutil
from pathlib import Path

from . import common as C

SHIM_ASSEMBLY = "Rewired_Core"
SHIM_SRC_REL = "tools/compat/RewiredShim"

BOOT_ASSEMBLY = "MS.Vita.Boot"
BOOT_SRC_REL = "tools/compat/VitaBoot"


def _psp2_tools() -> Path:
    return C.wine_prefix() / "drive_c" / C.PSP2_MODULE_REL / "Tools"


def _csc() -> Path | None:
    """Locate Roslyn's csc.dll inside the dotnet SDK (host-side path).

    ``dotnet --list-sdks`` prints ``<version> [<path>]``; the compiler lives in
    ``<path>/<version>/Roslyn/bincore/csc.dll``.
    """
    cp = C.run_host(["dotnet", "--list-sdks"], check=False, timeout=120)
    best: Path | None = None
    for line in (cp.stdout or "").splitlines():
        match = re.match(r"^(\S+)\s+\[(.+)\]$", line.strip())
        if not match:
            continue
        version, root = match.group(1), match.group(2)
        candidate = Path(root) / version / "Roslyn" / "bincore" / "csc.dll"
        # The SDK lives on the host: inside the Flatpak /usr/lib64/dotnet is not mounted, so a
        # sandbox-side is_file() check would reject a perfectly good compiler. Ask the host.
        probe = C.run_host(["test", "-f", str(candidate)], check=False, timeout=60)
        if probe.returncode == 0:
            best = candidate
    return best


def reference_args() -> list[str]:
    """Reference set: the PSP2 mono profile plus the Unity module facades."""
    tools = _psp2_tools()
    mono = tools / "MonoPSP2"
    refs = [
        mono / "mscorlib.dll",
        mono / "System.dll",
        mono / "System.Core.dll",
        mono / "System.Xml.dll",
        tools / "UnityEngine.dll",
        tools / "UnityEngine.CoreModule.dll",
        # Texture2D.EncodeToPNG lives here; the boot sink uses it to dump the framebuffer so a
        # "black screen" can be looked at instead of guessed about.
        tools / "UnityEngine.ImageConversionModule.dll",
        # AudioSource lives here; the boot sink drives the BGM volume directly because the
        # PSP2 backend ignores AudioMixer.SetFloat.
        # GUI.DrawTexture lives here; the managed full-frame boot splash (MS-101) needs it.
        tools / "UnityEngine.IMGUIModule.dll",
        tools / "UnityEngine.AudioModule.dll",
        # ParticleSystem lives here; the dev-only particle dump (MS-002) needs the type.
        tools / "UnityEngine.ParticleSystemModule.dll",
    ]
    return [f"-r:{path}" for path in refs if path.is_file()]


def sources(rel: str = SHIM_SRC_REL) -> list[Path]:
    root = C.repo_root() / rel
    return sorted(root.glob("*.cs"))


def dev_diagnostics() -> bool:
    """True when the compat assemblies should carry the MS_DEV_DIAG diagnostics.

    `MS_DEV_BUILD=1` is the documented development-player switch; `MS_DEV_DIAG=1` turns on the
    diagnostics alone (a release player with the dev probes, for a short investigation). Both are
    off by default, so a normal build has no dev keys, no particle/asset dump, no scene warp and
    none of their strings in `global-metadata.dat` (`package` checks for that).
    """
    return os.environ.get("MS_DEV_BUILD") == "1" or os.environ.get("MS_DEV_DIAG") == "1"


def build_assembly(name: str, src_rel: str, out_dir: Path | None = None,
                   extra_refs: list[Path] | None = None) -> Path | None:
    """Compile one compat assembly and return the produced DLL, or None with the log printed."""
    out_dir = out_dir or C.work_dir() / "compat"
    out_dir.mkdir(parents=True, exist_ok=True)
    target = out_dir / f"{name}.dll"

    csc = _csc()
    if csc is None:
        print("[code] could not locate Roslyn csc.dll in the dotnet SDK")
        return None

    refs = reference_args()
    if len(refs) < 4:
        print("[code] PSP2 managed profile is incomplete; expected mscorlib/System/UnityEngine")
        return None
    refs += [f"-r:{path}" for path in (extra_refs or [])]

    src = sources(src_rel)
    if not src:
        print(f"[code] no sources under {C.repo_root() / src_rel}")
        return None

    args = [
        "dotnet", "exec", str(csc),
        "-noconfig", "-nostdlib+", "-target:library", "-langversion:6",
        "-deterministic", "-warn:4", "-nowarn:67",
        f"-out:{target}",
    ] + refs + [str(p) for p in src]
    if dev_diagnostics():
        args.insert(args.index("-out:" + str(target)), "-define:MS_DEV_DIAG")

    cp = C.run_host(args, check=False, timeout=600)
    if cp.returncode != 0 or not target.is_file():
        print((cp.stdout or "").strip()[-4000:])
        print((cp.stderr or "").strip()[-2000:])
        return None

    print(f"[code] built {name} ({target.stat().st_size} B) from {len(src)} sources"
          + (", MS_DEV_DIAG on" if dev_diagnostics() else ""))
    return target


def build(out_dir: Path | None = None) -> Path | None:
    """Build the Rewired shim, referencing the boot logger so the linker keeps it."""
    boot = build_boot(out_dir)
    if boot is None:
        return None
    return build_assembly(SHIM_ASSEMBLY, SHIM_SRC_REL, out_dir, extra_refs=[boot])


def build_boot(out_dir: Path | None = None) -> Path | None:
    """Build the log-sink assembly that writes ux0:data/MonsterSanctuary/log.txt."""
    return build_assembly(BOOT_ASSEMBLY, BOOT_SRC_REL, out_dir)


def install(assemblies: Path) -> bool:
    """Build the boot logger and the shim into ``<assemblies>/``.

    Order matters: the shim carries an AssemblyRef to ``MS.Vita.Boot`` (see ``ReInput``'s static
    constructor), so the boot assembly is compiled first and passed as a reference.
    """
    for name, builder in ((BOOT_ASSEMBLY, build_boot), (SHIM_ASSEMBLY, build)):
        built = builder()
        if built is None:
            return False
        target = assemblies / f"{name}.dll"
        if built.resolve() != target.resolve():
            shutil.copy2(built, target)
    return True
