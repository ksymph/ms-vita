"""AssetRipper 2.0 (Free) driver + rip verification.

AssetRipper's Free build has no CLI export: it is an HTTP UI. The endpoints used here
were confirmed against 2.0.0's own ``/openapi.json`` (see docs/build-process.md §4):

    POST /Settings/Update      form fields: TargetVersion, ShaderExportMode, ...
    POST /LoadFolder           form field: path
    POST /Export/UnityProject  form field: path

Important: ``ScriptExportMode=DllExportWithoutRenaming`` does *not* copy the assemblies
byte-for-byte. AssetRipper round-trips their metadata (tokens get renumbered), so the
SHA-256 of ``Assembly-CSharp.dll`` changes while types, methods, fields, references and
IL bodies stay semantically identical. Verification therefore compares structure, and
optionally an ilspycmd decompile diff, instead of the source hash.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import socket
import subprocess
import time
import urllib.parse
import urllib.request
from collections import Counter
from pathlib import Path

from . import common as C


DEFAULT_SETTINGS = {
    "TargetVersion": C.TARGET_UNITY_VERSION,
    "DefaultVersion": C.TARGET_UNITY_VERSION,
    "ShaderExportMode": "Dummy",
    "ScriptExportMode": "DllExportWithoutRenaming",
    "ScriptContentLevel": "Level2",
    "ScriptLanguageVersion": "AutoSafe",
    "ImageExportFormat": "Png",
    "AudioExportFormat": "Default",
    "TextExportMode": "Parse",
    "SpriteExportMode": "Yaml",
    "LightmapTextureExportFormat": "Yaml",
    "BundledAssetsExportMode": "DirectExport",
    "PreferOriginalTextureExtension": "true",
}


class AssetRipperServer:
    def __init__(self, port: int = 8123, binary: Path | None = None, log: Path | None = None):
        self.port = port
        self.binary = Path(binary or C.assetripper_bin())
        self.log_path = Path(log) if log else C.artifacts_dir() / "assetripper.log"
        self.proc: subprocess.Popen | None = None

    @property
    def base(self) -> str:
        return f"http://127.0.0.1:{self.port}"

    def __enter__(self) -> "AssetRipperServer":
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        self.log = open(self.log_path, "w")
        self.proc = subprocess.Popen(
            [str(self.binary), "--headless", "--port", str(self.port)],
            stdout=self.log, stderr=subprocess.STDOUT,
            cwd=str(C.workspace_root()),
        )
        self.wait_ready()
        return self

    def __exit__(self, *exc) -> None:
        if self.proc and self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=20)
            except subprocess.TimeoutExpired:
                self.proc.kill()
        try:
            self.log.close()
        except Exception:
            pass

    def wait_ready(self, timeout: float = 90.0) -> None:
        deadline = time.time() + timeout
        while time.time() < deadline:
            try:
                with socket.create_connection(("127.0.0.1", self.port), timeout=1):
                    return
            except OSError:
                time.sleep(0.5)
        raise RuntimeError(f"AssetRipper did not start on port {self.port}; see {self.log_path}")

    def _post(self, path: str, fields: dict, timeout: float = 3600.0) -> int:
        data = urllib.parse.urlencode(fields).encode()
        req = urllib.request.Request(self.base + path, data=data, method="POST")
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.status

    def settings(self, values: dict | None = None) -> None:
        merged = dict(DEFAULT_SETTINGS)
        if values:
            merged.update(values)
        self._post("/Settings/Update", merged, timeout=60)

    def load_folder(self, path: Path) -> None:
        self._post("/LoadFolder", {"path": str(path)})

    def export_project(self, path: Path) -> None:
        self._post("/Export/UnityProject", {"path": str(path)})


# --------------------------------------------------------------------------------------
# Rip verification
# --------------------------------------------------------------------------------------

def _guid_index(assets: Path) -> dict[str, str]:
    index: dict[str, str] = {}
    for meta in assets.rglob("*.meta"):
        try:
            head = meta.read_text(encoding="utf-8", errors="replace")[:400]
        except OSError:
            continue
        m = re.search(r"^guid: ([0-9a-f]{32})$", head, re.M)
        if m:
            index[m.group(1)] = str(meta.with_suffix(""))
    return index


def _is_builtin_guid(guid: str) -> bool:
    return guid.startswith("0000000000000000")


# AssetRipper cannot resolve exactly one script GUID in this game: `MainScene`'s `EventSystem`
# uses a UGUI `StandaloneInputModule` from the `com.unity.ugui` package, which the PC build does
# not ship as a plugin, so there is no `.meta` to export. The game's own menus are tk2d and never
# use that EventSystem, and `project` (scene_rules) removes the component. This is the *expected*
# state of a correct export (docs/build-process.md §4); any other unresolved GUID is a new export
# problem and fails the stage.
KNOWN_MISSING_GUIDS = {
    "f5f67c52d1564df4a8936ccd202a3bd8": "UGUI EventSystem script on MainScene (package not exported)",
}


def verify(proj: Path | None = None) -> bool:
    proj = Path(proj or C.rip_project_dir())
    if not proj.is_dir():
        return C.report([C.Check("rip export", False, f"missing: {proj}")])

    checks: list[C.Check] = []

    pv = proj / "ProjectSettings" / "ProjectVersion.txt"
    version_ok = pv.is_file() and C.target_version() in pv.read_text(errors="replace")
    checks.append(C.Check("ProjectVersion", version_ok,
                          pv.read_text(errors="replace").strip() if pv.is_file() else "missing"))

    scenes_dir = proj / "Assets" / "Scenes"
    scenes = sorted(scenes_dir.rglob("*.unity")) if scenes_dir.is_dir() else []
    checks.append(C.Check("scene count", len(scenes) == C.EXPECTED_SCENES, f"{len(scenes)}"))

    build_settings = proj / "ProjectSettings" / "EditorBuildSettings.asset"
    first = ""
    order_ok = False
    if build_settings.is_file():
        text = build_settings.read_text(errors="replace")
        paths = re.findall(r"path: (Assets/\S+\.unity)", text)
        first = paths[0] if paths else ""
        order_ok = first == C.EXPECTED_FIRST_SCENE and len(paths) == C.EXPECTED_SCENES
    checks.append(C.Check("first scene is MainMenu", order_ok, f"{first or 'none'} ({len(paths) if first else 0} in build)"))

    assets = proj / "Assets"
    counts = {
        "Material": len(list((assets / "Material").glob("*.mat"))) if (assets / "Material").is_dir() else 0,
        "AudioClip": len([p for p in (assets / "AudioClip").glob("*") if not p.name.endswith(".meta")]) if (assets / "AudioClip").is_dir() else 0,
        "RenderTexture": len([p for p in (assets / "RenderTexture").glob("*") if not p.name.endswith(".meta")]) if (assets / "RenderTexture").is_dir() else 0,
        "Font": len([p for p in (assets / "Font").glob("*") if not p.name.endswith(".meta")]) if (assets / "Font").is_dir() else 0,
        "Shader": len([p for p in assets.rglob("*.shader")]),
        "Texture2D(png)": len([p for p in assets.rglob("*.png")]),
        "Sprite": len([p for p in (assets / "Sprite").glob("*.asset")]) if (assets / "Sprite").is_dir() else 0,
    }
    expect = {
        "Material": C.EXPECTED_INVENTORY["Material"],
        "AudioClip": C.EXPECTED_INVENTORY["AudioClip"],
        "RenderTexture": C.EXPECTED_INVENTORY["RenderTexture"],
        "Font": C.EXPECTED_INVENTORY["Font"],
        "Shader": C.EXPECTED_INVENTORY["Shader"] - 2,  # Sprites/Default + Particles/Standard Unlit are engine builtins
    }
    for k, want in expect.items():
        got = counts[k]
        checks.append(C.Check(f"inventory {k}", got == want, f"{got} (want {want})"))
    # Textures: 103 PNG + 3 Sprite assets == 106 exported of 107 objects; the three
    # zero-sized font textures and the built-in Default-Particle are not images.
    tex_total = counts["Texture2D(png)"] + counts["Sprite"]
    checks.append(C.Check("inventory Texture2D", tex_total >= 100,
                          f"{counts['Texture2D(png)']} png + {counts['Sprite']} sprite = {tex_total} of 107"))

    # Script references: every non-builtin GUID used by a scene/prefab/material must resolve.
    guid_index = _guid_index(assets)
    unresolved = Counter()
    total_refs = 0
    for path in list(assets.rglob("*.unity")) + list(assets.rglob("*.prefab")) + list(assets.rglob("*.asset")) + list(assets.rglob("*.mat")):
        try:
            text = path.read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        for guid in re.findall(r"guid: ([0-9a-f]{32})", text):
            total_refs += 1
            if guid not in guid_index and not _is_builtin_guid(guid):
                unresolved[guid] += 1
    unexpected = {g: n for g, n in unresolved.items() if g not in KNOWN_MISSING_GUIDS}
    allowed = sorted(g for g in unresolved if g in KNOWN_MISSING_GUIDS)
    detail = f"{total_refs - sum(unresolved.values())}/{total_refs} resolved"
    if allowed:
        detail += f", known exception: {', '.join(allowed)} ({KNOWN_MISSING_GUIDS[allowed[0]].split(' (')[0]})"
    if unexpected:
        detail += f", UNEXPECTED {len(unexpected)}: {list(unexpected)[:3]}"
    checks.append(C.Check("GUID references resolve", not unexpected, detail))

    # tk2d: collection data must reference real atlas materials and textures.
    tk2d_ok, tk2d_detail = _check_tk2d(assets, guid_index)
    checks.append(C.Check("tk2d sprite collections", tk2d_ok, tk2d_detail))

    # MainMenu component scripts must be in the exported assembly.
    menu = assets / "Scenes" / "MainMenu.unity"
    if menu.is_file():
        text = menu.read_text(encoding="utf-8", errors="replace")
        scripts = re.findall(r"m_Script: \{fileID: -?\d+, guid: ([0-9a-f]{32}), type: (\d+)\}", text)
        bad = [g for g, _ in scripts if g not in guid_index and not _is_builtin_guid(g)]
        checks.append(C.Check("MainMenu scripts resolve", not bad,
                              f"{len(scripts)} components, {len(set(scripts))} distinct scripts"
                              + ("" if not bad else f", missing {bad[:2]}")))
    else:
        checks.append(C.Check("MainMenu scene", False, "missing"))

    # Shaders present by name (dummy bodies are expected in the Free build).
    shader_names = set()
    for p in assets.rglob("*.shader"):
        m = re.search(r'Shader "([^"]+)"', p.read_text(encoding="utf-8", errors="replace")[:500])
        if m:
            shader_names.add(m.group(1))
    found_custom = [s for s in C.CUSTOM_SHADERS if s in shader_names]
    checks.append(C.Check("custom shaders by name", len(found_custom) == len(C.CUSTOM_SHADERS),
                          f"{len(found_custom)}/{len(C.CUSTOM_SHADERS)}: {', '.join(found_custom)}"))

    dll = assets / "Plugins" / "Assembly-CSharp.dll"
    checks.append(C.Check("assembly exported", dll.is_file(), str(dll)))

    return C.report(checks)


def _check_tk2d(assets: Path, guid_index: dict[str, str]) -> tuple[bool, str]:
    """Find tk2d collection data and confirm its materials -> textures resolve."""
    collections = 0
    sprite_count = 0
    unresolved = 0
    for prefab in assets.rglob("*.prefab"):
        try:
            text = prefab.read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        if "spriteDefinitions" not in text:
            continue
        collections += 1
        sprite_count += text.count("name: ")
        for guid in re.findall(r"material: \{fileID: -?\d+, guid: ([0-9a-f]{32}), type: 2\}", text):
            if guid not in guid_index:
                unresolved += 1
    if collections == 0:
        return False, "no tk2d collection data found in prefabs"
    return unresolved == 0, f"{collections} collections, {sprite_count} sprite defs, {unresolved} unresolved materials"


# --------------------------------------------------------------------------------------
# Stage entry point
# --------------------------------------------------------------------------------------

def run(port: int = 8123, *, force: bool = False) -> bool:
    out = C.rip_dir()
    if out.exists() and not force:
        print(f"[rip] {out} already exists; verifying instead (use --force to re-export)")
        return verify()
    if out.exists():
        shutil.rmtree(out)
    C.ensure_dirs(out.parent, C.artifacts_dir())

    game = C.game_dir()
    if not (game / "Monster Sanctuary_Data").is_dir():
        print(f"[rip] game data not found under {game}")
        return False

    print(f"[rip] exporting {game} -> {out} (TargetVersion={C.target_version()})")
    with AssetRipperServer(port=port) as ar:
        ar.settings()
        print("[rip] loading folder…")
        ar.load_folder(game)
        print("[rip] exporting Unity project…")
        ar.export_project(out)
    print("[rip] export finished")

    return verify()


if __name__ == "__main__":
    raise SystemExit(0 if run(force="--force" in os.sys.argv) else 1)
