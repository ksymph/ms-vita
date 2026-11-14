"""Idempotent reproduction of the Wine build host.

The Phase 0 prefix (~45 minutes of work, three workarounds) must never be rebuilt by an
agent. This stage therefore *verifies* the prefix and repairs only the pieces that are
cheap and reversible:

1. ``wldap32.dll`` app-local stub next to ``Unity.exe``
2. ``psp2ctrl.exe`` no-op stub, with the original preserved as ``psp2ctrl.exe.orig``
3. Publishing Tools presence (installed with the ``NETFRAMEWORK35_SP_LEVEL=1`` property)
4. The PSP2 module's HEVAG encoder (``vagconv2.dll``) in ``FSBTool/x64``; without it the
   Vita-native HEVAG audio import fails and Unity silently drops every AudioClip

Anything that would require reinstalling Unity or the SDK is reported, never attempted.
"""

from __future__ import annotations

import shutil
from pathlib import Path

from . import common as C
from . import pe_stubs

def _log(msg: str) -> None:
    print(f"[setup] {msg}")


def ensure_prefix() -> bool:
    prefix = C.wine_prefix()
    if not prefix.is_dir():
        _log(f"REFUSING to create {prefix}: build it once by hand (docs/build-process.md §2)")
        return False
    _log(f"wine prefix present: {prefix}")
    return True


def ensure_wldap32() -> bool:
    unity = C.wine_prefix() / "drive_c" / C.UNITY_INSTALL_REL / "Editor" / "Unity.exe"
    if not unity.is_file():
        _log(f"Unity.exe not found at {unity}")
        return False
    stub = unity.parent / "wldap32.dll"
    changed = pe_stubs.write_if_changed(stub, pe_stubs.build_wldap32())
    _log(("wrote " if changed else "ok ") + f"wldap32 stub: {stub}")
    return True


def ensure_psp2ctrl() -> bool:
    ctrl = C.wine_prefix() / "drive_c" / C.PSP2CTRL_REL
    orig = ctrl.with_suffix(".exe.orig")
    if not ctrl.is_file() and not orig.is_file():
        _log(f"psp2ctrl.exe not found at {ctrl}; is TMServer installed?")
        return False
    if not orig.is_file():
        if ctrl.stat().st_size < 200_000:
            _log("psp2ctrl.exe already looks like a stub but no .orig exists; leaving as is")
            return True
        shutil.copy2(ctrl, orig)
        _log(f"preserved original as {orig}")
    changed = pe_stubs.write_if_changed(ctrl, pe_stubs.build_exit_stub())
    _log(("wrote " if changed else "ok ") + f"psp2ctrl stub: {ctrl}")
    return True


def ensure_hevag() -> bool:
    """Verify the PSP2 module's HEVAG encoder is present.

    HEVAG is the native Vita compressed format. FSBTool uses ``vagconv2.dll`` for it; the DLL
    ships with the PSP2 build module, so this is a check rather than a copy.
    """
    dll = (
        C.wine_prefix() / "drive_c" / C.UNITY_INSTALL_REL / "Editor"
        / "Data" / "PlaybackEngines" / "PSP2Player" / "Tools" / "FSBTool" / "x64" / "vagconv2.dll"
    )
    if dll.is_file():
        _log(f"ok HEVAG encoder: {dll}")
        return True
    _log(f"HEVAG encoder missing: {dll} — reinstall the PSP2 build module")
    return False

def check_publishing_tools() -> bool:
    pub = C.wine_prefix() / "drive_c" / C.PSP2_TOOLS_REL / "Publishing Tools" / "bin" / "psp2pubcmd.exe"
    if pub.is_file():
        _log(f"Publishing Tools present: {pub}")
        return True
    _log(
        "Publishing Tools missing. Install the MSI with the launch condition satisfied:\n"
        "  wine msiexec /i <PublishingTools.msi> /qn ALLUSERS=1 NETFRAMEWORK35_SP_LEVEL=1\n"
        "Do NOT install dotnet35 — psp2pubcmd.exe is native."
    )
    return False


def check_env() -> bool:
    """Print the environment every Unity/PSP2 command needs."""
    env = C.host_env()
    ok = True
    for k, v in env.items():
        print(f'  export {k}="{v}"')
    for k in ("SCE_PSP2_SDK_DIR", "SCE_ROOT_DIR"):
        if not env.get(k):
            ok = False
    return ok


def run() -> bool:
    _log(f"host mode: {'sandbox (flatpak-spawn)' if C.in_sandbox() else 'native'}")
    results = [
        ensure_prefix(),
        ensure_wldap32(),
        ensure_psp2ctrl(),
        ensure_hevag(),
        check_publishing_tools(),
    ]
    print("\nRequired environment:")
    results.append(check_env())
    print()
    if all(results):
        _log("setup complete")
        return True
    _log("setup incomplete — see messages above")
    return False


if __name__ == "__main__":
    raise SystemExit(0 if run() else 1)
