"""Environment doctor.

Every check here corresponds to something a previous session had to discover the hard
way (see docs/setup.md). A failing check should say what to run, not just what
is wrong.
"""

from __future__ import annotations

import os
import re
import shutil
from pathlib import Path

from . import common as C


def _exists(p: Path) -> bool:
    return Path(p).exists()


def check_host_mode() -> list[C.Check]:
    sandbox = C.in_sandbox()
    detail = "flatpak sandbox: host commands relayed via flatpak-spawn" if sandbox else "native host"
    return [C.Check("host mode", True, detail)]


def check_game() -> list[C.Check]:
    checks: list[C.Check] = []
    g = C.game_dir()
    d = C.game_data_dir()
    checks.append(C.Check("game dir", d.is_dir(), str(g)))
    if not d.is_dir():
        return checks

    for name, want in C.GAME_DLL_SHA256.items():
        p = d / "Managed" / name
        if not p.is_file():
            checks.append(C.Check(f"assembly {name}", False, "missing"))
            continue
        got = C.sha256(p)
        checks.append(C.Check(f"assembly {name}", got == want, "hash matches pin" if got == want
                              else f"expected {want[:12]}… got {got[:12]}…"))
    return checks


def check_assetripper() -> list[C.Check]:
    b = C.assetripper_bin()
    if not b.is_file():
        return [C.Check("AssetRipper", False,
                        f"missing: {b} (place AssetRipper {C.ASSETRIPPER_VERSION} at "
                        f"{C.development_root() / 'tools' / 'AssetRipper'}; see docs/setup.md)")]
    try:
        cp = C.run_host([str(b), "--version"], check=False, timeout=120)
        out = (cp.stdout or "") + (cp.stderr or "")
        m = re.search(r"(\d+\.\d+\.\d+)", out)
        ver = m.group(1) if m else "?"
        ok = ver == C.ASSETRIPPER_VERSION or ver == "?"
        return [C.Check("AssetRipper", ok, f"{b.name} version {ver}")]
    except Exception as exc:  # pragma: no cover - defensive
        return [C.Check("AssetRipper", False, f"{type(exc).__name__}: {exc}")]


def check_python_embed() -> list[C.Check]:
    """The release patch bundle needs the pinned Windows CPython in development/tools/."""
    cache = C.python_embed_dir()
    if (cache / "python.exe").is_file():
        return [C.Check("Windows CPython (patch bundle)", True,
                        f"{C.PYTHON_EMBED['version']} at {cache}")]
    archive = cache.parent / C.PYTHON_EMBED["archive"]
    if archive.is_file():
        return [C.Check("Windows CPython (patch bundle)", True,
                        f"{archive.name} (extracted on first patch run)")]
    return [C.Check("Windows CPython (patch bundle)", False,
                    f"missing {archive.name} in {cache.parent} (only needed for `build.py patch`; "
                    f"see docs/setup.md)")]


def check_wine_prefix() -> list[C.Check]:
    checks: list[C.Check] = []
    prefix = C.wine_prefix()
    if not prefix.is_dir():
        return [C.Check("wine prefix", False,
                        f"missing: {prefix} (build it once by hand — see docs/setup.md §Wine prefix)")]
    checks.append(C.Check("wine prefix", True, str(prefix)))

    try:
        cp = C.run_host(["wine", "--version"], env=C.host_env(), check=False, timeout=60)
        out = ((cp.stdout or "") + (cp.stderr or "")).strip()
        checks.append(C.Check("wine binary", cp.returncode == 0 and bool(out), out or "not found"))
    except Exception as exc:  # pragma: no cover
        checks.append(C.Check("wine binary", False, f"{type(exc).__name__}: {exc}"))

    unity = prefix / "drive_c" / C.UNITY_INSTALL_REL / "Editor" / "Unity.exe"
    checks.append(C.Check("Unity editor", unity.is_file(), str(unity)))

    module = prefix / "drive_c" / C.PSP2_MODULE_REL
    ver = module / "version.txt"
    checks.append(C.Check("PSP2 build module", module.is_dir(), f"{module}"
                          + (f" ({ver.read_text().strip()})" if ver.is_file() else "")))

    # Workaround 1: app-local wldap32 stub.
    stub = unity.parent / "wldap32.dll"
    checks.append(C.Check("wldap32 stub", stub.is_file(),
                          str(stub) if stub.is_file() else "missing — run `build.py setup`"))

    # HEVAG encoder: the Vita-native audio format. Without it the PSP2 audio importer drops
    # every AudioClip and the player ships silent (the build still succeeds, so fail loudly).
    hevag = prefix / "drive_c" / C.UNITY_INSTALL_REL / "Editor" / "Data" / "PlaybackEngines" / \
        "PSP2Player" / "Tools" / "FSBTool" / "x64" / "vagconv2.dll"
    checks.append(C.Check("HEVAG encoder", hevag.is_file(),
                          str(hevag) if hevag.is_file()
                          else "missing — reinstall the PSP2 build module"))

    # Workaround 3: psp2ctrl stubbed, original preserved.
    ctrl = prefix / "drive_c" / C.PSP2CTRL_REL
    orig = ctrl.with_suffix(".exe.orig")
    if ctrl.is_file():
        size = ctrl.stat().st_size
        checks.append(C.Check("psp2ctrl stub", size < 200_000,
                              f"{size} B at {ctrl}" + ("" if orig.is_file() else " (no .orig backup!)")))
    else:
        checks.append(C.Check("psp2ctrl stub", False, f"missing: {ctrl}"))

    # SDK + Publishing Tools
    sdk = prefix / "drive_c" / C.SDK_INSTALL_REL
    for rel in ("host_tools/build/bin/psp2snc.exe", "host_tools/build/bin/psp2ld.exe",
                "host_tools/bin/psp2psarc.exe"):
        p = sdk / rel
        checks.append(C.Check(f"SDK {Path(rel).name}", p.is_file(), str(p)))

    pub = prefix / "drive_c" / C.PSP2_TOOLS_REL / "Publishing Tools" / "bin" / "psp2pubcmd.exe"
    checks.append(C.Check("psp2pubcmd", pub.is_file(), str(pub)))

    hdr = sdk / "target" / "include" / "sdk_version.h"
    if hdr.is_file():
        m = re.search(r"SCE_PSP2_SDK_VERSION\s+(0x[0-9A-Fa-f]+)", hdr.read_text(errors="replace"))
        got = int(m.group(1), 16) if m else 0
        want = 0x03570071
        checks.append(C.Check("SDK version", got == want, f"0x{got:08X}" + ("" if got == want else f" (want 0x{want:08X})")))
    return checks


def check_disk() -> list[C.Check]:
    checks: list[C.Check] = []
    for label, p in (("out/work", C.work_dir()), ("out/builds", C.builds_dir()), ("runs", C.runs_dir())):
        try:
            usage = shutil.disk_usage(p if p.exists() else p.parent)
            free_gb = usage.free / (1 << 30)
            checks.append(C.Check(f"disk {label}", free_gb > 20, f"{free_gb:.0f} GiB free"))
        except Exception as exc:  # pragma: no cover
            checks.append(C.Check(f"disk {label}", False, str(exc)))
    return checks


def check_rip() -> list[C.Check]:
    proj = C.rip_project_dir()
    if not proj.is_dir():
        return [C.Check("rip", False, f"not exported yet: {proj}")]
    pv = proj / "ProjectSettings" / "ProjectVersion.txt"
    ok = pv.is_file() and C.target_version() in pv.read_text(errors="replace")
    scenes = len(list((proj / "Assets" / "Scenes").rglob("*.unity"))) if (proj / "Assets").is_dir() else 0
    return [
        C.Check("rip ProjectVersion", ok, pv.read_text().strip() if pv.is_file() else "missing"),
        C.Check("rip scenes", scenes == C.EXPECTED_SCENES, f"{scenes} scenes"),
        C.Check("rip assemblies", (proj / "Assets" / "Plugins" / "Assembly-CSharp.dll").is_file(), ""),
    ]


def run(*, include_rip: bool = True) -> bool:
    checks: list[C.Check] = []
    checks += check_host_mode()
    checks += check_game()
    checks += check_assetripper()
    checks += check_python_embed()
    checks += check_wine_prefix()
    checks += check_disk()
    if include_rip:
        checks += check_rip()
    return C.report(checks)


if __name__ == "__main__":
    raise SystemExit(0 if run() else 1)
