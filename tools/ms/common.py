"""Shared paths, pinned versions, build profiles and host mechanics.

Everything that is a *fact about the inputs* lives here so the doctor and the stage
code agree. When a pin changes, change it once, here.

Layout (relative to the workspace root that contains the repo):

    development/     license-restricted dev inputs (SDK, Unity installers, Wine prefix,
                     large third-party tools). Never published. MS_DEVELOPMENT overrides.
    ms-vita/         this repo; generated output goes to <repo>/out/ (MS_OUT overrides).
    Monster Sanctuary/  the owned PC game copy (MS_GAME overrides).
    archive/         local-only evidence and superseded material; runs land in archive/runs/.

Profile (MS_PROFILE): ``release`` (default) or ``dev``. Release builds carry the compat
fixes and an error-only log; dev builds add the full log sink and the perf ring.
"""

from __future__ import annotations

import hashlib
import os
import shutil
import subprocess
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Iterable, Sequence


# --------------------------------------------------------------------------------------
# Pinned facts about the source game (Monster Sanctuary 2.2.2.1, retail)
# --------------------------------------------------------------------------------------

GAME_VERSION = "2.2.2.1"

# Port-side version, shown as "ms-vita <PORT_VERSION>" in the bottom-left title footer.
# Single source of truth for the label, the package gate and the LiveArea/version note.
# The PC version above is deliberately left untouched — its own footer stays bottom-right.
PORT_VERSION = "1.1"

GAME_STEAM_APPID = "814370"
GAME_STEAM_BUILDID = "24389781"
GAME_UNITY_VERSION = "2018.4.30f1"

# The Windows embeddable CPython that ships inside the release patch bundle, so a player needs
# no Python installation. Pinned by version/size/sha256; the sha256 matches the "CPython" package
# checksum in python.org's own SPDX manifest for this artifact
# (https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip.spdx.json) and the
# MD5 on the 3.12.10 release page. It includes _lzma.pyd and _hashlib.pyd, which the applier needs.
# PSF licence: python/LICENSE.txt travels with it. Not distributed with this repo: put the zip in
# development/tools/ (see docs/setup.md); MS_PYTHON_EMBED overrides the extracted folder.
PYTHON_EMBED = {
    "version": "3.12.10",
    "archive": "python-3.12.10-embed-amd64.zip",
    "url": "https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip",
    "size": 11133606,
    "sha256": "4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3",
}

GAME_DLL_SHA256 = {
    "Assembly-CSharp.dll": "1b20cca3cbacbd397077c89f1d718025c8f0529e6439db8a87ba6e55491da9e1",
    "Assembly-CSharp-firstpass.dll": "bce600aaa70f5469a65b08942a3c12807737e164c3189d012cfcde921302ee52",
    "Rewired_Core.dll": "f47496f03db5f319fde9f0d5cbb3f763ba2353ea2276e7066d1efb2057390030",
}

EXPECTED_SCENES = 524
EXPECTED_FIRST_SCENE = "Assets/Scenes/MainMenu.unity"

# Counted across globalgamemanagers.assets, sharedassets*.assets and resources.assets.
# Textures are 107 asset objects; 103 become PNGs, 3 become Sprite assets, and the 3
# zero-sized font textures plus the built-in Default-Particle are not exported as images.
EXPECTED_INVENTORY = {
    "Texture2D": 107,
    "Material": 98,
    "Shader": 8,
    "AudioClip": 206,
    "RenderTexture": 2,
    "Font": 3,
    "SpriteAtlas": 0,
}

CUSTOM_SHADERS = (
    "16bitMonsters/BlendVertexColor",
    "16bitMonsters/AdditiveVertexColor",
    "tk2d/BlendVertexColor",
)
BUILTIN_SHADERS = (
    "Sprites/Default",
    "Legacy Shaders/Particles/Additive",
    "Legacy Shaders/Particles/Alpha Blended",
    "Legacy Shaders/Particles/Alpha Blended Premultiply",
    "Particles/Standard Unlit",
)

# Unity 2018 binds a plugin's MonoScripts by the *file name* of the assembly, so the file
# must be named after the assembly's internal name. A plugin called "Assembly-CSharp.dll"
# collides with the assembly Unity generates itself and every script in it fails to bind
# (GetClass() == null, so every MonoBehaviour in every scene reads as "missing script").
# Renaming both the internal name and the file name fixes it. The exported .meta (and its
# GUID) is preserved, so scene/prefab references keep resolving.
ASSEMBLY_RENAMES = {
    "Assembly-CSharp": "MS.Vita.Game",
    "Assembly-CSharp-firstpass": "MS.Vita.Firstpass",
}

# 2018.4-era modules that do not exist in 2018.2 and must not be shipped as plugins.
DROP_PLUGINS = {
    "Unity.TextMeshPro.dll": "references UnityEngine.ExecuteAlways (2018.4+); game code never uses TMPro",
    "UnityEngine.TextCoreModule.dll": "2018.4 text-core module; only TMPro needed it",
    # Both fail Mono AOT against 2018.2's CoreModule (2018.4-only profiling types) and
    # neither is used by the game.
    "Unity.MemoryProfiler.dll": "2018.4 profiling types missing from 2018.2; unused by the game",
    "Unity.Analytics.DataPrivacy.dll": "2018.4 analytics module; unused by the game",
    "UnityEngine.Purchasing.dll": "2018.4 purchasing module; no managed reference from the game",
    "UnityEngine.UnityTestProtocolModule.dll": "2018.4 test-protocol module; unused by the game",
}

# Windows-only Rewired backend, replaced by a tiny stub in tools/compat/RewiredWindows.
REWIRED_WINDOWS = "Rewired_Windows"

# Rewired ships as two plugins: Rewired_Core.dll (the runtime) and the vendored integration that
# is compiled *into* Assembly-CSharp (input manager, controller templates, user-data stores,
# UnityUI event module). The `code` stage replaces Rewired_Core with tools/compat/RewiredShim and
# drops the vendored integration, because every one of those types overrides Rewired_Core
# virtuals or implements its interfaces, which would force the shim to reproduce them.
#
# Nothing outside this folder references the dropped types (checked with `msrewriter refs-to`),
# and no game scene activates a vendored Rewired component. GameController
# still declares `public InputManager InputManager`, so `code` retypes that field first.
VENDORED_REWIRED_PREFIXES = (
    "Rewired.Integration.UnityUI.",
    "Rewired.Data.UserDataStore_",
    "Rewired.Localization.",
    "Rewired.Internal.",
)
VENDORED_REWIRED_TYPES = (
    "Rewired.InputManager",
    "Rewired.Utils.ExternalTools",
    "Rewired.GamepadTemplate",
    "Rewired.RacingWheelTemplate",
    "Rewired.HOTASTemplate",
    "Rewired.FlightYokeTemplate",
    "Rewired.FlightPedalsTemplate",
    "Rewired.SixDofControllerTemplate",
    "Rewired.IGamepadTemplate",
    "Rewired.IRacingWheelTemplate",
    "Rewired.IHOTASTemplate",
    "Rewired.IFlightYokeTemplate",
    "Rewired.IFlightPedalsTemplate",
    "Rewired.ISixDofControllerTemplate",
)


# --------------------------------------------------------------------------------------
# Pinned toolchain
# --------------------------------------------------------------------------------------

TARGET_UNITY_VERSION = "2018.2.19f1"
ASSETRIPPER_VERSION = "2.0.0"
SDK_VERSION = "3.570.071"
MONO_CECIL_VERSION = "0.10.0-beta6"  # recorded for the `code` stage design

# Windows-side install locations, relative to the Wine prefix drive_c.
UNITY_WIN_PATH = r"C:\Unity\2018.2.19f1\Editor\Unity.exe"
UNITY_INSTALL_REL = r"Unity/2018.2.19f1"
PSP2_MODULE_REL = r"Unity/2018.2.19f1/Editor/Data/PlaybackEngines/PSP2Player"
SDK_WIN_PATH = r"C:\vitasdk\PSVITA\sdk"
SDK_INSTALL_REL = r"vitasdk/PSVITA/sdk"          # where the SDK root lands inside drive_c
SCE_ROOT_WIN_PATH = r"C:\Program Files (x86)\SCE"
PSP2_TOOLS_REL = r"Program Files (x86)/SCE/PSP2/Tools"
TM_SERVER_REL = PSP2_TOOLS_REL + r"/Target Manager Server"
# The editor invokes psp2ctrl from the Target Manager Server's bin directory.
PSP2CTRL_REL = TM_SERVER_REL + r"/bin/psp2ctrl.exe"


# --------------------------------------------------------------------------------------
# Host mechanics
# --------------------------------------------------------------------------------------

def in_sandbox() -> bool:
    """True when running inside the OpenCode Flatpak, which cannot see wine/dotnet."""
    return Path("/.flatpak-info").exists()


def is_windows() -> bool:
    return sys.platform.startswith("win")


def host_env() -> dict[str, str]:
    """Environment for Unity/SDK invocations on the build host."""
    prefix = str(wine_prefix())
    env = {
        "WINEPREFIX": prefix,
        "WINEDLLOVERRIDES": "wldap32=n",
        "SCE_PSP2_SDK_DIR": SDK_WIN_PATH,
        "SCE_ROOT_DIR": SCE_ROOT_WIN_PATH,
        "WINEDEBUG": os.environ.get("MS_WINEDEBUG", "-all"),
    }
    return env


def run_host(args: Sequence[str], *, cwd: str | Path | None = None, env: dict | None = None,
             check: bool = True, capture: bool = True, timeout: int | None = None) -> subprocess.CompletedProcess:
    """Run a command on the real host, transparently crossing the Flatpak boundary.

    The sandbox has no wine/dotnet, so commands are relayed with `flatpak-spawn --host`.
    Paths are shared, so cwd still works. ``env`` entries are *merged* into the inherited
    environment — wiping it breaks Wine (it needs HOME, PATH, DISPLAY, DBUS, …).
    """
    merged = dict(os.environ)
    if env:
        merged.update({k: str(v) for k, v in env.items()})
    if in_sandbox() and not is_windows():
        parts = []
        for k, v in (env or {}).items():
            parts.append(f"export {k}={shlex_quote(str(v))}")
        quoted = " ".join(shlex_quote(a) for a in args)
        if cwd is not None:
            parts.append("cd " + shlex_quote(str(cwd)))
        parts.append(quoted)
        cmd = ["flatpak-spawn", "--host", "bash", "-lc", " && ".join(parts)]
        real_cwd = None
    else:
        cmd = list(args)
        real_cwd = str(cwd) if cwd is not None else None
    return subprocess.run(
        cmd,
        cwd=real_cwd,
        env=merged,
        check=check,
        capture_output=capture,
        text=True,
        timeout=timeout,
    )


def shlex_quote(s: str) -> str:
    import shlex
    return shlex.quote(s)


def wine(prefix: Path | None = None):
    """Locate the `wine` binary, or raise with a clear message."""
    exe = shutil.which("wine")
    if exe:
        return Path(exe)
    raise RuntimeError(
        "wine was not found on this host. The pipeline expects Wine-first (see docs/setup.md)."
    )


def winepath(win_path: str) -> str:
    """Convert a Wine Windows path to the host (Z:) path used by the host filesystem."""
    # Wine maps Z: to / by default, which is how the workspace is exposed.
    p = win_path.replace("\\", "/")
    if p.startswith("Z:"):
        return p[2:]
    if len(p) > 1 and p[1] == ":":
        drive = p[0].lower()
        rest = p[2:]
        if drive == "z":
            return rest
        return f"{wine_prefix()}/drive_{drive}{rest}"
    return p


# --------------------------------------------------------------------------------------
# Workspace layout
# --------------------------------------------------------------------------------------

def repo_root() -> Path:
    return Path(__file__).resolve().parents[2]


def workspace_root() -> Path:
    """The staging directory that holds development/, the game copy and archive/."""
    env = os.environ.get("MS_WORKSPACE")
    if env:
        return Path(env).expanduser().resolve()
    return Path(os.environ.get("MS_REPO_PARENT", repo_root().parent)).resolve()


def development_root() -> Path:
    """License-restricted development inputs (never published)."""
    return Path(os.environ.get("MS_DEVELOPMENT", workspace_root() / "development")).expanduser().resolve()


def game_dir() -> Path:
    return Path(os.environ.get("MS_GAME", workspace_root() / "Monster Sanctuary")).expanduser()


def game_data_dir() -> Path:
    return game_dir() / "Monster Sanctuary_Data"


def sdk_dir() -> Path:
    env = os.environ.get("MS_SDK")
    if env:
        return Path(env).expanduser()
    return development_root() / "psvita-sdk-3.570-devnet-full"


def assetripper_bin() -> Path:
    env = os.environ.get("MS_ASSETRIPPER")
    if env:
        return Path(env).expanduser()
    return development_root() / "tools" / "AssetRipper" / "AssetRipper.GUI.Free"


def wine_prefix() -> Path:
    env = os.environ.get("MS_WINE_PREFIX")
    if env:
        return Path(env).expanduser()
    return development_root() / "wine-prefix"


def python_embed_dir() -> Path:
    """Extracted Windows embeddable CPython used by the release patch bundle."""
    env = os.environ.get("MS_PYTHON_EMBED")
    if env:
        return Path(env).expanduser()
    return development_root() / "tools" / f"python-{PYTHON_EMBED['version']}-embed-amd64"


def out_dir() -> Path:
    """Generated build output; inside the repo so a clone is self-contained, and gitignored."""
    value = os.environ.get("MS_OUT")
    return Path(value).expanduser().resolve() if value else (repo_root() / "out").resolve()


def work_dir() -> Path:
    """Generated projects, rips and intermediate assemblies (disposable)."""
    value = os.environ.get("MS_WORK")
    return Path(value).expanduser().resolve() if value else (out_dir() / "work")


def builds_dir() -> Path:
    """Players, VPKs and the release patch bundle (disposable)."""
    value = os.environ.get("MS_BUILDS")
    return Path(value).expanduser().resolve() if value else (out_dir() / "builds")


def artifacts_dir() -> Path:
    """Host-side build plumbing: build status/log files."""
    value = os.environ.get("MS_ARTIFACTS")
    return Path(value).expanduser().resolve() if value else (out_dir() / "host")


def runs_dir() -> Path:
    """Device-run evidence: append-only, local-only, never committed or published."""
    value = os.environ.get("MS_RUNS")
    return Path(value).expanduser().resolve() if value else (workspace_root() / "archive" / "runs")


def manifest_path() -> Path:
    """Build identity written by `package`: which build this artifact is, machine-readably."""
    return builds_dir() / "manifest.json"


def profile() -> str:
    """Build profile: ``release`` (default) or ``dev``."""
    value = os.environ.get("MS_PROFILE", "release").strip().lower()
    if value not in ("release", "dev"):
        raise RuntimeError(f"MS_PROFILE={value!r}: expected 'release' or 'dev'")
    return value


def dev_profile() -> bool:
    return profile() == "dev"


def target_version() -> str:
    return os.environ.get("MS_TARGET", TARGET_UNITY_VERSION)


def rip_dir() -> Path:
    return work_dir() / f"rip-{target_version()}"


def rip_project_dir() -> Path:
    return rip_dir() / "ExportedProject"


def assemblies_dir() -> Path:
    return work_dir() / f"assemblies-{target_version()}"


def project_dir() -> Path:
    return work_dir() / f"ms-{target_version()}-vita"


def player_dir() -> Path:
    return builds_dir() / f"ms-{target_version()}-vita"


def vpk_path() -> Path:
    return builds_dir() / f"ms-{target_version()}-vita.vpk"


def shell_vpk_path() -> Path:
    """Release VPK: same app, no ``Media/`` - the data arrives from the patch bundle.

    Named for humans: ``msvita-<port version>.vpk`` is what a player downloads and installs.
    The self-contained ``ms-<target>-vita.vpk`` stays the builder/device artifact.
    """
    return builds_dir() / f"msvita-{PORT_VERSION}.vpk"


def patch_dir() -> Path:
    """The release bundle a user downloads (applier, manifest, payload delta, README)."""
    return builds_dir() / f"ms-{target_version()}-vita-patch"


def all_in_one_vpk_path() -> Path:
    """Private release convenience: shell + Media in one installable VPK.

    Kept out of the public release zip; the published path is the shell VPK plus the
    ownership-gated data zip.
    """
    return builds_dir() / f"msvita-{PORT_VERSION}-all-in-one.vpk"


def release_zip_path() -> Path:
    """One archive for the release page: shell VPK + patch bundle contents, flat."""
    return builds_dir() / f"ms-vita-{PORT_VERSION}.zip"


# --------------------------------------------------------------------------------------
# Small utilities
# --------------------------------------------------------------------------------------

def sha256(path: Path, chunk: int = 1 << 20) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        while True:
            b = fh.read(chunk)
            if not b:
                break
            h.update(b)
    return h.hexdigest()


def ensure_dirs(*paths: Path) -> None:
    for p in paths:
        Path(p).mkdir(parents=True, exist_ok=True)


@dataclass
class Check:
    name: str
    ok: bool
    detail: str = ""

    def line(self) -> str:
        mark = "PASS" if self.ok else "FAIL"
        return f"[{mark}] {self.name}" + (f" — {self.detail}" if self.detail else "")


def report(checks: Iterable[Check]) -> bool:
    checks = list(checks)
    for c in checks:
        print(c.line())
    bad = [c for c in checks if not c.ok]
    print()
    print(f"{len(checks) - len(bad)}/{len(checks)} checks passed")
    return not bad
