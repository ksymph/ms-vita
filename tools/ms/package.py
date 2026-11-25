"""VPK packaging — Linux-native, no Unity or Sony tools required.

Mirrors ``BuildVPK.cs`` from PSVita-Unity-Utilities:

1. find the player's ``.self`` (Unity names it after ``locationPathName``)
2. clear the trial flag at offset ``0x80``
3. zero the first byte of the ``trial.png`` reference so no watermark is drawn
4. rename it to ``eboot.bin``
5. zip the whole player directory into a ``.vpk``

A VPK is a plain ZIP, so this stage works on any host.
"""

from __future__ import annotations

import datetime
import hashlib
import json
import os
import re
import shutil
import struct
import subprocess
import zipfile
from pathlib import Path

from . import common as C, cursor_rules, glyph_rules, livearea, qr_rules, splash_rules

SELF_MAGIC = b"SCE\0"
TRIAL_FLAG_OFFSET = 0x80
TRIAL_PNG = b"trial.png"
DEV_MARKER = b"[dev] "
GLYPH_LOG_TEXT = b"GetSpriteIDMapForGUID: "


def _find_self(player: Path) -> Path | None:
    """Pick the player's main SELF, ignoring any already-packaged eboot.bin."""
    cands = [p for p in player.glob("*.self") if p.is_file()]
    if not cands:
        return None
    # Largest .self is the player; anything else would be a helper module.
    cands.sort(key=lambda p: p.stat().st_size, reverse=True)
    return cands[0]


def read_sfo(path: Path) -> dict[str, object]:
    """Minimal PSP2 param.sfo reader (enough for CATEGORY / TITLE_ID / TITLE)."""
    data = path.read_bytes()
    if data[:4] != b"\0PSF":
        raise ValueError(f"{path} is not a PSF/SFO file")
    key_table, data_table, count = struct.unpack_from("<III", data, 8)
    out: dict[str, object] = {}
    version = struct.unpack_from("<I", data, 4)[0]
    if version != 0x0101:
        # 0x0101 is the only layout PSP2 uses; be explicit rather than guess.
        pass
    for i in range(count):
        off = 20 + i * 16
        key_off = struct.unpack_from("<H", data, off)[0]
        fmt = struct.unpack_from("<H", data, off + 2)[0]
        length, max_len = struct.unpack_from("<II", data, off + 4)
        data_off = struct.unpack_from("<I", data, off + 12)[0]
        name = data[key_table + key_off:data.index(b"\0", key_table + key_off)].decode("ascii", "replace")
        raw = data[data_table + data_off:data_table + data_off + length]
        if fmt == 0x0204:
            out[name] = raw.split(b"\0")[0].decode("utf-8", "replace")
        elif fmt == 0x0404:
            out[name] = struct.unpack_from("<I", raw)[0]
        else:
            out[name] = raw
    return out


def patch_self(self_path: Path, out_path: Path, *, keep_watermark: bool = False) -> dict:
    data = bytearray(self_path.read_bytes())
    if data[:4] != SELF_MAGIC:
        raise ValueError(f"{self_path} is not a SELF (magic {data[:4]!r})")
    if len(data) <= TRIAL_FLAG_OFFSET:
        raise ValueError(f"{self_path} is too small to be a player ({len(data)} B)")

    old_flag = data[TRIAL_FLAG_OFFSET]
    data[TRIAL_FLAG_OFFSET] = 0x00

    trial_pos = -1
    if not keep_watermark:
        trial_pos = bytes(data).find(TRIAL_PNG)
        if trial_pos >= 0:
            data[trial_pos] = 0x00

    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(bytes(data))
    return {
        "size": len(data),
        "trial_flag_before": old_flag,
        "trial_flag_after": data[TRIAL_FLAG_OFFSET],
        "trial_png_offset": trial_pos,
    }


def make_vpk(player: Path, vpk: Path, *, exclude_media: bool = False) -> tuple[int, str]:
    """Zip the runtime player, excluding build/debug-only artifacts.

    ``exclude_media`` builds the *shell* VPK used by the delta-patch release: everything
    the player needs to install and register (eboot, modules, LiveArea, param.sfo) but no
    ``Media/``. The game data then arrives from the ownership-gated patch (see
    ``dist.py``), so no game assets are redistributed.

    Unity writes ``SymbolFiles/`` next to the player (a second SELF + a second IL2CPP
    ``.suprx`` + ``pthread.suprx``). The Vita never opens it, and it is ~72 MB of dead weight
    in the VPK. ``Media/SymbolMap`` is the matching debug map. Keep both on disk for crash
    triage, but do not ship them.

    The archive is **reproducible**: entries are sorted, every timestamp is pinned to
    1980-01-01 (the zip epoch — file mtimes otherwise change on every repackage, which made an
    identical player produce a different VPK hash), and the compression level is fixed. This is
    what lets the baseline record a sha256 as "the build".
    """
    vpk.parent.mkdir(parents=True, exist_ok=True)
    if vpk.exists():
        vpk.unlink()
    fixed = (1980, 1, 1, 0, 0, 0)
    with zipfile.ZipFile(vpk, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for path in sorted(player.rglob("*")):
            if not path.is_file():
                continue
            rel = path.relative_to(player).as_posix()
            if rel.startswith("SymbolFiles/") or rel == "Media/SymbolMap":
                continue
            if exclude_media and (rel == "Media" or rel.startswith("Media/")):
                continue
            info = zipfile.ZipInfo(rel, date_time=fixed)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.create_system = 3                      # Unix, so the mode below is honoured
            info.external_attr = 0o100644 << 16
            with open(path, "rb") as src, zf.open(info, "w") as dst:
                shutil.copyfileobj(src, dst, 1 << 20)
    digest = hashlib.sha256(vpk.read_bytes()).hexdigest()
    return vpk.stat().st_size, digest


def scene_manifest(project: Path | None = None) -> list[str]:
    """The packed scene paths, read back from the built project's EditorBuildSettings."""
    path = Path(project or C.project_dir()) / "ProjectSettings" / "EditorBuildSettings.asset"
    if not path.is_file():
        return []
    text = path.read_text(errors="replace")
    scenes: list[str] = []
    for match in re.finditer(r"  - enabled: (\d+)\n    path: ([^\n]+)\n", text):
        if match.group(1) != "0":
            scenes.append(match.group(2))
    return scenes


def port_version_in_project(project: Path | None = None) -> bool:
    """The authored bottom-left footer must match the single-source port version (MS-108).

    Scene text is packed into Unity's level data, not global-metadata, so the honest gate is
    the project scene that was just built: `project` writes it and `build` consumes it.
    """
    path = Path(project or C.project_dir()) / "Assets" / "Scenes" / "MainScene.unity"
    if not path.is_file():
        return False
    text = path.read_text(errors="replace")
    return ("m_Name: PortVersionInfo" in text
            and f"    text: ms-vita {C.PORT_VERSION}" in text
            and re.search(r"^    anchor: 6$", text, re.M) is not None)


def write_scene_manifest(player: Path, project: Path | None = None) -> list[str]:
    """Publish the packed scene list for a dev build; a release player carries no scene list.

    Unity has no runtime API for the build-settings scene list, so the dev profile reads this
    text file. `project` already gates the list; this only copies it into the player.
    """
    if not C.dev_profile():
        return []
    scenes = scene_manifest(project)
    if not scenes:
        return []
    media = player / "Media"
    if not media.is_dir():
        return []
    lines = ["# packed scenes (EditorBuildSettings order) — written by `package`"] + scenes
    (media / "scenes.txt").write_text("\n".join(lines) + "\n")
    return scenes


def write_build_manifest(vpk: Path, size: int, digest: str) -> Path:
    """Record the build identity next to the artifacts: the manifest *is* the build name."""
    commit, dirty = _git_state()
    data = {
        "generated": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "profile": C.profile(),
        "game": {"version": C.GAME_VERSION, "steam_build": C.GAME_STEAM_BUILDID},
        "port": {"version": C.PORT_VERSION, "unity": C.target_version()},
        "vpk": {"name": vpk.name, "size": size, "sha256": digest},
        "scenes": len(scene_manifest()),
        "git": {"commit": commit, "dirty": dirty},
    }
    path = C.manifest_path()
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2) + "\n")
    return path


def _git_state() -> tuple[str | None, bool | None]:
    try:
        commit = subprocess.run(["git", "-C", str(C.repo_root()), "rev-parse", "--short", "HEAD"],
                                capture_output=True, text=True, timeout=30)
        status = subprocess.run(["git", "-C", str(C.repo_root()), "status", "--porcelain"],
                                capture_output=True, text=True, timeout=30)
        if commit.returncode != 0:
            return None, None
        return commit.stdout.strip(), bool(status.stdout.strip())
    except (OSError, subprocess.SubprocessError):
        return None, None


def verify_player(player: Path) -> list[C.Check]:
    checks: list[C.Check] = []
    eboot = player / "eboot.bin"
    checks.append(C.Check("eboot.bin", eboot.is_file()))
    if eboot.is_file():
        data = eboot.read_bytes()[:8]
        checks.append(C.Check("eboot SELF magic", data[:4] == SELF_MAGIC, repr(data[:4])))
        flag = eboot.read_bytes()[TRIAL_FLAG_OFFSET] if eboot.stat().st_size > TRIAL_FLAG_OFFSET else None
        checks.append(C.Check("trial flag cleared", flag == 0, f"0x{flag:02X}" if flag is not None else "short file"))

    sfo = player / "sce_sys" / "param.sfo"
    if sfo.is_file():
        fields = read_sfo(sfo)
        checks.append(C.Check("param.sfo CATEGORY", fields.get("CATEGORY") == "gd", str(fields.get("CATEGORY"))))
        checks.append(C.Check("param.sfo TITLE_ID", bool(fields.get("TITLE_ID")), str(fields.get("TITLE_ID"))))
        attrs = fields.get("ATTRIBUTE_MINOR")
        if isinstance(attrs, int):
            # bit 0x10 is the "+109 MB" memory mode hint on some configurations
            checks.append(C.Check("param.sfo ATTRIBUTE_MINOR", True, f"0x{attrs:02X}"))
    else:
        checks.append(C.Check("param.sfo", False, f"missing {sfo}"))

    checks.append(C.Check("sce_module", (player / "sce_module").is_dir()))
    checks.append(C.Check("Media", (player / "Media").is_dir() or (player / "Media").is_file()))

    if C.dev_profile():
        # The packed-scene manifest is a dev aid; a release player has no scenes.txt.
        scenes = scene_manifest_of_player(player)
        authored = scene_manifest()
        manifest_ok = bool(scenes) and scenes == authored
        checks.append(C.Check("packed scene manifest", manifest_ok,
                              f"{len(scenes)} scene(s), matches EditorBuildSettings"
                              if manifest_ok else
                              f"mismatch: player={len(scenes)} project={len(authored)}"))

    # MS-108: the port footer is authored into MainScene by `project` from C.PORT_VERSION.
    footer_ok = port_version_in_project()
    checks.append(C.Check("port version footer", footer_ok,
                          f"MainScene reads ms-vita {C.PORT_VERSION}" if footer_ok
                          else f"MISSING or stale - expected ms-vita {C.PORT_VERSION}"))

    # MS-101: the splash sheets must be full-frame, or the PSP2 renderer draws them small in
    # the lower-left again. The built project is the honest place to check (level/texture data).
    splash_ok, splash_detail = splash_rules.verify(C.project_dir())
    checks.append(C.Check("full-screen boot splash", splash_ok, splash_detail))

    # MS-107: the default cursor is drawn under the finger; it must ship transparent.
    cursor_ok, cursor_detail = cursor_rules.verify(C.project_dir())
    checks.append(C.Check("on-screen cursor hidden", cursor_ok, cursor_detail))

    # MS-110: the five social QR sheets must be generated, Point-filtered, and the popup script
    # installed. A missing texture would make the popup draw nothing at runtime.
    qr_ok, qr_detail = qr_rules.verify(C.project_dir())
    checks.append(C.Check("social QR sheets", qr_ok, qr_detail))

    # MS-106: every supplied glyph PNG must be reflected in the built sprite collection.
    for name, ok, detail in glyph_rules.verify(C.project_dir()):
        checks.append(C.Check(name, ok, detail))

    # MS-109: the bubble art and param.sfo identity are package-time only.
    for name, ok, detail in livearea.verify(player):
        checks.append(C.Check(name, ok, detail))

    # The port's own evidence requirement: the boot log sink must survive the linker. It is
    # preserved only because Rewired_Core references it, so a metadata check catches a silent
    # regression that would otherwise be invisible until someone goes looking for log.txt.
    metadata = player / "Media" / "Metadata" / "global-metadata.dat"
    if metadata.is_file():
        blob = metadata.read_bytes()
        checks.append(C.Check("log sink compiled in", b"boot sink ready" in blob,
                              "found 'boot sink ready'" if b"boot sink ready" in blob
                              else "MISSING - UnityLinker dropped MS.Vita.Boot"))
        checks.append(C.Check("Rewired shim compiled in", b"shim initialised" in blob,
                              "found 'shim initialised'" if b"shim initialised" in blob
                              else "MISSING - Rewired_Core shim not in the player"))
        # MS-107: front touch moves Input.mousePosition but not the mouse button/axes; without the
        # bridge the cursor moves and taps do nothing. The method name is the stable marker
        # (the per-touch log line is dev-profile only).
        checks.append(C.Check("touch->mouse bridge compiled in", b"SamplePointer" in blob,
                              "found SamplePointer" if b"SamplePointer" in blob
                              else "MISSING - touch bridge not in the player"))
        # MS-101: the managed full-frame splash lives in MS.Vita.Boot; without it the engine splash
        # would be disabled with nothing replacing it, so this is a hard gate.
        checks.append(C.Check("managed splash compiled in", b"[boot] splash: done" in blob,
                              "found '[boot] splash: done'" if b"[boot] splash: done" in blob
                              else "MISSING - SplashOverlay not in the player"))
        # MS-110: the social popup is a loose script; its install line proves Assembly-CSharp
        # made it into the player and the linker kept the class.
        checks.append(C.Check("social QR popup compiled in", b"[qr] installed" in blob,
                              "found '[qr] installed'" if b"[qr] installed" in blob
                              else "MISSING - QrPopup not in the player"))
        # MS-202: menu-preview particles are cleared on close and resumed on open. Both helper
        # names are in IL2CPP metadata, so this catches a rebuilt player that lost either patch.
        particle_pair = b"ClearMenuParticles" in blob and b"ResumeMenuParticles" in blob
        checks.append(C.Check("menu particle clear compiled in", particle_pair,
                              "found ClearMenuParticles + ResumeMenuParticles" if particle_pair
                              else "MISSING - VfxCleanup pair not in the player"))
        # MS-402: the hot per-call glyph log must never come back. The string literal lives in
        # IL2CPP's metadata, so its absence is an honest gate rather than a source-code check.
        glyph_log_absent = GLYPH_LOG_TEXT not in blob
        checks.append(C.Check("glyph hot log absent", glyph_log_absent,
                              "no per-call 'GetSpriteIDMapForGUID:' string in metadata"
                              if glyph_log_absent else "FOUND hot glyph log string"))
        # The port has no Exit item (every native exit path faulted in Unity's pthread shim). The
        # bridge that used to back it must not come back: its method name is a stable marker.
        checks.append(C.Check("exit bridge absent", b"ExitToLivearea" not in blob,
                              "no MS.Vita.Native exit bridge in the player"
                              if b"ExitToLivearea" not in blob
                              else "FOUND 'ExitToLivearea' - the exit bridge is back"))

        # The debug boundary: release compiles the diagnostics out; dev carries the perf ring.
        perf_present = b"perf: n=" in blob
        dev_present = (DEV_MARKER in blob
                       or DEV_MARKER.decode("ascii").encode("utf-16-le") in blob)
        if C.dev_profile():
            checks.append(C.Check("perf ring compiled in", perf_present,
                                  "dev profile: found 'perf: n='" if perf_present
                                  else "MISSING - PerfProbe not in the dev player"))
            checks.append(C.Check("no legacy dev probes", not dev_present,
                                  "no [dev] probe strings" if not dev_present
                                  else "FOUND legacy [dev] probe strings"))
        else:
            clean = not perf_present and not dev_present
            checks.append(C.Check("diagnostics absent (release)",
                                  clean,
                                  "no perf ring, no dev markers"
                                  if clean else
                                  "FOUND diagnostics in a release player"
                                  + (" (perf ring)" if perf_present else "")
                                  + (" ([dev] markers)" if dev_present else "")))
    else:
        checks.append(C.Check("global-metadata.dat", False, f"missing {metadata}"))
    return checks


def scene_manifest_of_player(player: Path) -> list[str]:
    path = player / "Media" / "scenes.txt"
    if not path.is_file():
        return []
    out = []
    for line in path.read_text(errors="replace").splitlines():
        line = line.strip()
        if line and not line.startswith("#"):
            out.append(line)
    return out


def run(player: Path | None = None, vpk: Path | None = None, *, keep_watermark: bool = False) -> bool:
    player = Path(player or C.player_dir())
    vpk = Path(vpk or C.vpk_path())

    if not player.is_dir():
        print(f"[package] player directory not found: {player}")
        return False

    if not livearea.apply(player):
        print("[package] LiveArea asset/SFO rule failed")
        return False

    self_path = _find_self(player)
    if self_path is None:
        # Already packaged once: eboot.bin is the patched SELF. Repackaging is a no-op on the
        # binary, so only the VPK is rebuilt (handy when only packaging rules change).
        if (player / "eboot.bin").is_file():
            print(f"[package] no .self left; reusing {player / 'eboot.bin'}")
            scenes = write_scene_manifest(player)
            if scenes:
                print(f"[package] Media/scenes.txt: {len(scenes)} packed scene(s) (dev profile)")
            size, digest = make_vpk(player, vpk)
            manifest = write_build_manifest(vpk, size, digest)
            print(f"[package] {vpk} ({size:,} B) sha256={digest[:16]}…")
            print(f"[package] manifest -> {manifest}")
            return C.report(verify_player(player))
        print(f"[package] no .self found in {player}")
        return False

    print(f"[package] player SELF: {self_path.name} ({self_path.stat().st_size:,} B)")
    info = patch_self(self_path, player / "eboot.bin", keep_watermark=keep_watermark)
    print(f"[package] eboot.bin written; trial flag 0x{info['trial_flag_before']:02X} -> 0x00"
          + (f"; trial.png ref zeroed at 0x{info['trial_png_offset']:X}" if info["trial_png_offset"] >= 0
             else "; no trial.png reference found"))
    if self_path.name != "eboot.bin":
        self_path.unlink()

    scenes = write_scene_manifest(player)
    if scenes:
        print(f"[package] Media/scenes.txt: {len(scenes)} packed scene(s) (dev profile)")

    size, digest = make_vpk(player, vpk)
    manifest = write_build_manifest(vpk, size, digest)
    print(f"[package] {vpk} ({size:,} B) sha256={digest[:16]}…")
    print(f"[package] profile={C.profile()} manifest -> {manifest}")

    ok = C.report(verify_player(player))
    return ok


if __name__ == "__main__":
    raise SystemExit(0 if run() else 1)
