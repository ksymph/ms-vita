"""Release distribution: shell VPK + ownership-gated payload patch.

The problem
-----------
The Vita build needs Monster Sanctuary's own assets in ``Media/``. Shipping them would be
redistribution, but asking users to stand up Unity + the Vita SDK + Wine to build their own
copy (the normal pipeline) is not a release process either.

What this stage produces
------------------------
Two artifacts, neither of which contains usable game assets:

``ms-<ver>-vita-shell.vpk``
    The app without ``Media/``: eboot, ``sce_module/``, ``sce_sys/`` (bubble, LiveArea,
    param.sfo). Installs with VitaShell and registers the bubble; it cannot boot until the
    payload is applied.

``ms-<ver>-vita-patch/``
    ``payload.msp`` (a delta from the user's own ``Monster Sanctuary_Data`` to the payload),
    ``apply_patch.py`` (standard library only), platform wrappers, ``patch.json`` and a
    generated ``README.txt``.

How the delta works
-------------------
The target is the concatenated contents of the payload files; the applier writes them as
``Media/...`` entries in ``<TITLE_ID>.zip``. Blocks are either COPY (a byte range of the user's game files) or ADD
(literal bytes, DEFLATE-compressed, then XOR-masked with a SHAKE-256 keystream keyed by the
digest of the user's whole source stream). The seed is never published, so the patch alone
cannot be turned into the payload: it only works on a copy you already own. This is the same
"bring your own game" model Hollow Knight's Vita port uses, with the gate made structural.

The port's assets share almost no bytes with the PC build (textures are downscaled, audio
re-encoded, scenes reserialised), so in practice nearly everything is ADD: the patch is the
payload, compressed, and the delta machinery costs nothing when there is nothing to reuse.
The encoder reports the measured split every run so a future build cannot quietly turn into
a plain redistribution.
"""

from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import shutil
import struct
import subprocess
import sys
import zipfile
import zlib
from pathlib import Path

from . import common as C, package

APPLY_SCRIPT = "apply_patch.py"
PATCH_FILE = "payload.msp"
MANIFEST_FILE = "patch.json"
README_FILE = "README.txt"

# Files that a user's install can grow or modify and that are therefore never part of the
# reference stream. The manifest is an allow-list (only these paths are read), so this is a
# safety net for a dirty reference copy, not a user-facing requirement.
VOLATILE_NAMES = {
    "config.ini", "player.log", "output_log.txt", "prev.log",
    ".ds_store", "thumbs.db", "desktop.ini",
}
VOLATILE_SUFFIXES = (".log",)

PAYLOAD_SKIP = {"SymbolMap"}     # debug map, excluded from every VPK (package.py)
# The payload is copied to ux0:app/<TITLE_ID>/<subdir>/. "Media" is not our choice: the
# Unity PSP2 player hardcodes app0:/Media/... (Media/Modules/*.suprx, Media/StreamingAssets)
# and the engine's player template ships that folder name, so the on-device name is fixed.
# The applier puts that folder at the root of <TITLE_ID>.zip.
PAYLOAD_SUBDIR = "Media"
# LZMA2 rather than DEFLATE: 224.8 MB vs 308.1 MB for the current payload (measured
# 2026-11-22), and it is in the Python standard library on every official build.
# The manifest records the codec, so the applier does not depend on this constant.
CODEC = "lzma2"
BLOCK_SIZE = 1 << 20             # source index granularity for the differ
ADD_FLUSH = 8 << 20              # coalesce literals into ~8 MiB compressed units


# --------------------------------------------------------------------------------------
# Helpers
# --------------------------------------------------------------------------------------

def _applier():
    """Load the shipped applier as the format authority (no second implementation)."""
    path = C.repo_root() / "tools" / "release" / APPLY_SCRIPT
    spec = importlib.util.spec_from_file_location("ms_apply_patch", path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def _hash_file(path: Path) -> tuple[str, int, int]:
    """(sha256, crc32, size) in one read."""
    h = hashlib.sha256()
    crc = 0
    size = 0
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
            crc = zlib.crc32(chunk, crc)
            size += len(chunk)
    return h.hexdigest(), crc & 0xFFFFFFFF, size


def _is_volatile(rel: str) -> bool:
    name = rel.rsplit("/", 1)[-1].lower()
    return name in VOLATILE_NAMES or name.endswith(VOLATILE_SUFFIXES)


def _walk(root: Path, skip_names: set[str] = frozenset()) -> list[str]:
    out = []
    for path in sorted(root.rglob("*")):
        if not path.is_file():
            continue
        rel = path.relative_to(root).as_posix()
        if rel.rsplit("/", 1)[-1] in skip_names or _is_volatile(rel):
            continue
        out.append(rel)
    return out


# --------------------------------------------------------------------------------------
# Manifests
# --------------------------------------------------------------------------------------

def source_entries(game_data: Path) -> tuple[list[list], bytes]:
    """The user's data folder as a declared list, plus the digest that seeds the mask.

    The digest is over the concatenated bytes in manifest order, so it cannot be derived
    from the per-file hashes that ship in the patch.
    """
    files = _walk(game_data)
    entries: list[list] = []
    digest = hashlib.sha256()
    for rel in files:
        path = game_data / rel
        h = hashlib.sha256()
        size = 0
        with open(path, "rb") as fh:
            for chunk in iter(lambda: fh.read(1 << 20), b""):
                h.update(chunk)
                digest.update(chunk)
                size += len(chunk)
        entries.append([rel, size, h.hexdigest()])
    return entries, digest.digest()


def target_entries(payload: Path) -> list[list]:
    entries: list[list] = []
    for rel in _walk(payload, PAYLOAD_SKIP):
        sha, crc, size = _hash_file(payload / rel)
        entries.append([rel, size, sha, crc])
    return entries


# --------------------------------------------------------------------------------------
# Reference image (what the applier must reproduce exactly)
# --------------------------------------------------------------------------------------

def tree_digest(entries: list[list]) -> str:
    """One hash over paths, sizes and content hashes - the applier's end-to-end proof."""
    return _applier().tree_digest(entries)


# --------------------------------------------------------------------------------------
# The differ
# --------------------------------------------------------------------------------------

def _plan(source, targets: list[list], payload: Path) -> list[tuple]:
    """Decide COPY vs ADD for every payload byte.

    Whole-file matches first (a file that is byte-identical to one in the user's copy), then
    BLOCK_SIZE-aligned chunks. Nothing here assumes the port's data resembles the PC data;
    when it does not, the plan is one long ADD and the patch is simply the compressed payload.
    """
    whole: dict[str, tuple[int, int]] = {}
    blocks: dict[str, tuple[int, int]] = {}
    offset = 0
    for entry in source.files:
        rel, size, sha = entry[0], entry[1], entry[2]
        whole.setdefault(sha, (offset, size))
        path = source.root / rel
        pos = 0
        with open(path, "rb") as fh:
            while pos < size:
                chunk = fh.read(BLOCK_SIZE)
                if not chunk:
                    break
                blocks.setdefault(hashlib.sha256(chunk).hexdigest(), (offset + pos, len(chunk)))
                pos += len(chunk)
        offset += size

    plan: list[tuple] = []
    tgt_off = 0
    add_start = None
    add_len = 0

    def flush_add():
        nonlocal add_start, add_len
        if add_start is not None:
            plan.append(("add", add_start, add_len))
            add_start = None
            add_len = 0

    for rel, size, sha, _crc in targets:
        hit = whole.get(sha)
        if hit and hit[1] == size:
            flush_add()
            plan.append(("copy", tgt_off, hit[0], size))
            tgt_off += size
            continue
        pos = 0
        with open(payload / rel, "rb") as fh:
            while pos < size:
                chunk = fh.read(BLOCK_SIZE)
                if not chunk:
                    break
                block = blocks.get(hashlib.sha256(chunk).hexdigest())
                if block and block[1] == len(chunk):
                    flush_add()
                    plan.append(("copy", tgt_off + pos, block[0], len(chunk)))
                else:
                    if add_start is None:
                        add_start = tgt_off + pos
                    add_len += len(chunk)
                    if add_len >= ADD_FLUSH:
                        flush_add()
                pos += len(chunk)
        tgt_off += size
    flush_add()
    return plan


def encode(game_data: Path, payload: Path, sources: list[list], seed: bytes,
           targets: list[list], tree_sha: str, folder: str, out_patch: Path) -> dict:
    """Write the patch file. Returns the stats that go in the manifest."""
    A = _applier()
    src = A.SourceStream(game_data, sources)
    tgt = A.SourceStream(payload, targets)

    plan = _plan(src, targets, payload)
    copy_bytes = sum(p[3] for p in plan if p[0] == "copy")
    add_bytes = sum(p[2] for p in plan if p[0] == "add")

    manifest = {
        "format": A.FORMAT_VERSION,
        "game": {
            "name": "Monster Sanctuary",
            "version": C.GAME_VERSION,
            "data_dir": game_data.name,
        },
        "port": {"version": C.PORT_VERSION, "build": C.player_dir().name},
        "codec": CODEC,
        "source": {"files": sources, "total": sum(f[1] for f in sources)},
        "target": {
            "folder": folder,
            "subdir": PAYLOAD_SUBDIR,
            "files": targets,
            "total": sum(f[1] for f in targets),
            "tree_sha256": tree_sha,
        },
        "stats": {
            "copy_bytes": copy_bytes,
            "add_bytes": add_bytes,
            "blocks": len(plan),
        },
    }
    body = json.dumps(manifest, separators=(",", ":")).encode("utf-8")

    out_patch.parent.mkdir(parents=True, exist_ok=True)
    if out_patch.exists():
        out_patch.unlink()
    with open(out_patch, "wb") as fh:
        fh.write(A.MAGIC)
        fh.write(bytes([A.FORMAT_VERSION]))
        fh.write(struct.pack("<I", len(body)))
        fh.write(body)
        add_index = 0
        for step in plan:
            if step[0] == "copy":
                _, tgt_off, src_off, length = step
                fh.write(bytes([A.BLOCK_COPY]))
                fh.write(A.pack_varint(length))
                fh.write(A.pack_varint(src_off))
            else:
                _, tgt_off, length = step
                raw = tgt.read(tgt_off, length)
                packed = A.mask_block(seed, add_index, A.compress(CODEC, raw))
                add_index += 1
                fh.write(bytes([A.BLOCK_ADD]))
                fh.write(A.pack_varint(length))
                fh.write(A.pack_varint(len(packed)))
                fh.write(packed)
    return manifest


# --------------------------------------------------------------------------------------
# Bundle
# --------------------------------------------------------------------------------------

def _title_id(player: Path) -> str:
    sfo = player / "sce_sys" / "param.sfo"
    if not sfo.is_file():
        return "MSVT00001"
    return str(package.read_sfo(sfo).get("TITLE_ID") or "MSVT00001")


def windows_python() -> Path:
    """The Windows embeddable CPython that ships in the bundle, from development/tools/.

    Players on Windows need no Python installation. The artifact is pinned by size + sha256 and
    verified on every use, but it is neither distributed with this repo nor downloaded by the
    pipeline: put the zip (or an extracted folder) in development/tools/ — see docs/setup.md.
    ``MS_PYTHON_EMBED`` points at an already-extracted copy.
    """
    override = os.environ.get("MS_PYTHON_EMBED")
    if override:
        path = Path(override).expanduser()
        if not (path / "python.exe").is_file():
            raise SystemExit(f"MS_PYTHON_EMBED={path} has no python.exe")
        return path

    pin = C.PYTHON_EMBED
    cache = C.python_embed_dir()
    if (cache / "python.exe").is_file():
        return cache

    archive = cache.parent / pin["archive"]   # keep the real python.org file name
    if not archive.is_file():
        raise SystemExit(
            f"Windows embeddable CPython {pin['version']} not found.\n"
            f"Download {pin['url']}\n"
            f"and put it at {archive}\n"
            f"(sha256 {pin['sha256']}), or extract it and set MS_PYTHON_EMBED=<folder>.")
    got = C.sha256(archive)
    if got != pin["sha256"]:
        raise SystemExit(f"{pin['archive']}: sha256 {got[:16]}… does not match the pin")

    tmp_dir = cache.with_name(cache.name + ".tmp")
    shutil.rmtree(tmp_dir, ignore_errors=True)
    with zipfile.ZipFile(archive) as zf:
        zf.extractall(tmp_dir)
    shutil.rmtree(cache, ignore_errors=True)
    tmp_dir.rename(cache)
    return cache


def _write_wrappers(bundle: Path) -> None:
    (bundle / "APPLY_PATCH.bat").write_text(
        "@echo off\r\n"
        "setlocal\r\n"
        "cd /d \"%~dp0\"\r\n"
        "echo Monster Sanctuary for PS Vita - data patch\r\n"
        "echo:\r\n"
        "rem Use the bundled interpreter; only fall back to a system one if it is missing.\r\n"
        "rem A system \"python\" may be the Microsoft Store alias stub, so each candidate has\r\n"
        "rem to actually execute something before it is accepted.\r\n"
        "set \"PYCMD=\"\r\n"
        "rem The bundle ships its own interpreter; nothing needs to be installed.\r\n"
        "if exist \"python\\python.exe\" set \"PYCMD=python\\python.exe\"\r\n"
        "if not defined PYCMD (\r\n"
        "    for %%C in (\"py -3\" \"python\" \"python3\") do (\r\n"
        "        if not defined PYCMD %%~C -c \"import sys\" >nul 2>nul && set \"PYCMD=%%~C\"\r\n"
        "    )\r\n"
        ")\r\n"
        "if not defined PYCMD goto nopython\r\n"
        "%PYCMD% apply_patch.py %*\r\n"
        "echo:\r\n"
        "if errorlevel 1 echo The patch did not complete - read the message above.\r\n"
        "goto end\r\n"
        ":nopython\r\n"
        "echo No Python found. This folder should contain a python\\ subfolder.\r\n"
        "echo Re-extract the whole patch archive (do not move files out of it), or install\r\n"
        "echo Python 3 from https://www.python.org/downloads/ and run this file again.\r\n"
        ":end\r\n"
        "echo:\r\n"
        "pause\r\n",
        encoding="utf-8",
    )
    (bundle / "apply-patch.sh").write_text(
        "#!/bin/sh\n"
        "# Monster Sanctuary for PS Vita - data patch (Linux)\n"
        "cd \"$(dirname \"$0\")\" || exit 1\n"
        "if command -v python3 >/dev/null 2>&1; then\n"
        "    exec python3 apply_patch.py \"$@\"\n"
        "fi\n"
        "echo \"Python 3 is required: install it with your package manager, then retry.\" >&2\n"
        "exit 1\n",
        encoding="utf-8",
    )
    # Double-clickable on macOS.
    (bundle / "apply-patch.command").write_text(
        "#!/bin/sh\n"
        "cd \"$(dirname \"$0\")\" || exit 1\n"
        "python3 apply_patch.py \"$@\"\n"
        "echo\necho \"Press return to close this window.\"\n"
        "read _\n",
        encoding="utf-8",
    )
    for name in ("apply-patch.sh", "apply-patch.command"):
        (bundle / name).chmod(0o755)


def _write_readme(bundle: Path, manifest: dict, title_id: str, shell: Path) -> None:
    t = manifest["target"]
    s = manifest["stats"]
    add_pct = 100.0 * s["add_bytes"] / max(t["total"], 1)
    text = f"""Monster Sanctuary for the PS Vita - game data
=============================================

This turns YOUR OWN copy of Monster Sanctuary (PC, Steam) into the game data the
Vita build needs. It contains no game assets of its own: it must be applied to a
copy you already own, and it only works on the exact version below.

    Game          : Monster Sanctuary {manifest['game']['version']} (Steam build {C.GAME_STEAM_BUILDID})
    Port          : ms-vita {manifest['port']['version']}
    Needs Python  : none on Windows (a bundled interpreter is in the python/ folder);
                    macOS/Linux: Python 3.8 or newer (standard library only)
    Disk space    : at least 2 GB free (bundle + generated data)
    Time          : about a minute

What you need
-------------
1. Monster Sanctuary {manifest['game']['version']} installed from Steam, unmodified
   (no mods, no edited files).
2. The app VPK ({shell.name}) installed first with VitaShell. It installs the
   bubble and the program, but NOT the game data - do not launch yet.
3. Windows needs nothing else. On macOS/Linux you need Python 3.8+ (standard
   library only; "python3 --version" to check).

Steps
-----
1. Run the patcher (it finds the game by itself):
     Windows : double-click APPLY_PATCH.bat (uses the bundled Python - nothing to install)
     macOS   : double-click apply-patch.command (if that does nothing, open Terminal,
               drag apply_patch.py in, and press return)
     Linux   : ./apply-patch.sh

   It looks for "Monster Sanctuary" in this folder first, then in your Steam
   library. If the game lives somewhere else:
     python3 apply_patch.py --game "D:/Games/Monster Sanctuary"

   It checks every file against the reference copy, then writes
   {t['folder']}.zip next to this script ({t['total'] / 2**30:.1f} GB,
   {len(t['files'])} files). The zip contains Media/ at its root.

2. Copy {t['folder']}.zip to your Vita with VitaShell, install the app VPK first if
   you have not already, then open the zip in VitaShell and extract the Media folder
   into ux0:app/  -  so you end up with:

     ux0:app/{t['folder']}/Media/...

   Extract "Media" as-is. Do not rename it or move its contents; the game fails to
   start otherwise.

3. Launch the game.

Troubleshooting
---------------
"missing file" / "expected N B" / "contents do not match"
    The patch is built for Steam build {C.GAME_STEAM_BUILDID} of version
    {manifest['game']['version']} only. Verify the game in Steam, make sure it is a
    clean install, and try again.

"could not find your Monster Sanctuary folder"
    The patcher lists every place it looked. Either copy your game folder next to
    this script or pass --game with its path.

"The data did not rebuild to the expected image"
    Either the game copy is modified, or payload.msp is damaged.
    Re-download this patch archive and try again.

"No Python found" (Windows)
    The python\\ subfolder is missing, which means the archive was not fully
    extracted or files were moved out of it. Re-extract the whole patch archive.
    (As a fallback, installing Python 3 also works.)

Why a patch instead of the files
--------------------------------
The data is {t['total'] / 2**30:.1f} GB of Monster Sanctuary assets, and shipping them would be
redistribution. The Vita build re-encodes the PC data (downscaled textures, Vita audio,
reserialised scenes), so almost nothing is byte-identical and the bundle has to carry
the whole payload - {add_pct:.0f}% of it. What makes this a patch rather than a copy is the key:
those bytes are masked with a keystream derived from a digest of your own game files,
and that digest is not in this bundle. Without a real installation of the exact
version above, the bundle cannot be turned back into the game.

    tree sha256 (paths + sizes + file hashes): {t['tree_sha256']}

The python/ folder is the official Windows embeddable CPython {C.PYTHON_EMBED['version']}
(python.org, PSF licence in python/LICENSE.txt), unmodified, so this runs without
installing anything.
"""
    (bundle / README_FILE).write_text(text, encoding="utf-8")


# --------------------------------------------------------------------------------------
# Stage
# --------------------------------------------------------------------------------------

def run(*, verify: bool = True) -> bool:
    if C.profile() != "release":
        print("[patch] refusing: release artifacts must be built with --profile release")
        return False
    game_data = C.game_data_dir()
    player = C.player_dir()
    shell_vpk = C.shell_vpk_path()
    bundle = C.patch_dir()

    if not game_data.is_dir():
        print(f"[patch] missing {game_data} - set MS_GAME to the game folder")
        return False
    if not (player / "eboot.bin").is_file():
        print(f"[patch] missing {player / 'eboot.bin'} - run the package stage first")
        return False

    print(f"[patch] reference : {game_data}")
    print(f"[patch] payload   : {player / 'Media'}")

    # 1. shell VPK (named for humans: msvita-<port version>.vpk)
    size, digest = package.make_vpk(player, shell_vpk, exclude_media=True)
    print(f"[patch] {shell_vpk.name} ({size:,} B) sha256={digest[:16]}…")

    # Private convenience artifact: the same release player with Media/ included, so it can be
    # installed as one VPK. It is intentionally not added to the public release zip.
    all_in_one = C.all_in_one_vpk_path()
    canonical = C.vpk_path()
    if canonical.is_file():
        shutil.copy2(canonical, all_in_one)
        full_size, full_digest = all_in_one.stat().st_size, C.sha256(all_in_one)
    else:
        full_size, full_digest = package.make_vpk(player, all_in_one)
    print(f"[patch] {all_in_one.name} ({full_size:,} B) sha256={full_digest[:16]}… (private)")

    # 2. manifests
    sources, seed = source_entries(game_data)
    targets = target_entries(player / "Media")
    src_total = sum(f[1] for f in sources)
    tgt_total = sum(f[1] for f in targets)
    title_id = _title_id(player)
    tree_sha = tree_digest(targets)
    print(f"[patch] source    : {len(sources)} files, {src_total:,} B")
    print(f"[patch] target    : {len(targets)} files, {tgt_total:,} B")
    print(f"[patch] tree      : {title_id}/{PAYLOAD_SUBDIR}/ sha256={tree_sha[:16]}…")

    # 3. patch
    if bundle.exists():
        shutil.rmtree(bundle)
    bundle.mkdir(parents=True)
    patch = bundle / PATCH_FILE
    manifest = encode(game_data, player / "Media", sources, seed, targets, tree_sha,
                      title_id, patch)
    stats = manifest["stats"]
    shared = 100.0 * stats["copy_bytes"] / max(tgt_total, 1)
    print(f"[patch] {patch.name} ({patch.stat().st_size:,} B) "
          f"reused {stats['copy_bytes']:,} B ({shared:.2f}%) "
          f"carried {stats['add_bytes']:,} B in {stats['blocks']} block(s)")

    # 4. bundle
    shutil.copy2(C.repo_root() / "tools" / "release" / APPLY_SCRIPT, bundle / APPLY_SCRIPT)
    interp = windows_python()
    shutil.copytree(interp, bundle / "python")
    interpreter_bytes = sum(p.stat().st_size for p in (bundle / "python").rglob("*") if p.is_file())
    print(f"[patch] python/   : CPython {C.PYTHON_EMBED['version']} embeddable, "
          f"{interpreter_bytes / 2**20:.1f} MiB (no install needed on Windows)")
    _write_wrappers(bundle)
    _write_readme(bundle, manifest, title_id, shell_vpk)
    (bundle / MANIFEST_FILE).write_text(
        json.dumps(manifest, indent=1, sort_keys=False) + "\n", encoding="utf-8")
    print(f"[patch] bundle    : {bundle}")

    # 5. one flat archive for the release page: the shell VPK + the bundle's contents
    release_zip = C.release_zip_path()
    zip_size, zip_digest = _write_release_zip(bundle, shell_vpk, release_zip)
    print(f"[patch] release   : {release_zip.name} ({zip_size:,} B) sha256={zip_digest[:16]}…")

    # 6. checks + round trip through the shipped applier
    checks = verify_artifacts(shell_vpk, bundle, player, manifest)
    checks.append(_check_release_zip(release_zip, shell_vpk))
    checks.append(_check_all_in_one(all_in_one))
    if verify:
        checks.append(_roundtrip(bundle, game_data, manifest))
    ok = C.report(checks)
    if ok:
        shutil.rmtree(C.work_dir() / "patch-roundtrip", ignore_errors=True)
    return ok


def _check_all_in_one(vpk: Path) -> C.Check:
    if not vpk.is_file():
        return C.Check("all-in-one VPK", False, "missing")
    with zipfile.ZipFile(vpk) as zf:
        names = zf.namelist()
    media = [n for n in names if n == "Media" or n.startswith("Media/")]
    ok = bool(media) and "eboot.bin" in names and "sce_sys/param.sfo" in names
    return C.Check("all-in-one VPK includes Media/", ok,
                   f"{len(names)} entries, {len(media)} under Media/" if ok else "incomplete")


def _check_release_zip(zip_path: Path, shell_vpk: Path) -> C.Check:
    if not zip_path.is_file():
        return C.Check("release zip", False, "missing")
    with zipfile.ZipFile(zip_path) as zf:
        names = set(zf.namelist())
    needed = {shell_vpk.name, APPLY_SCRIPT, MANIFEST_FILE, README_FILE, "python/python.exe"}
    missing = sorted(needed - names)
    return C.Check("release zip", not missing,
                   f"{len(names)} entries: VPK + applier + bundled interpreter"
                   if not missing else f"missing {missing}")


def _write_release_zip(bundle: Path, shell_vpk: Path, out: Path) -> tuple[int, str]:
    """One flat archive: the shell VPK plus the bundle's contents (applier, python/, README).

    Reproducible like the VPK (sorted entries, zip-epoch timestamps), so the release page can
    record a stable sha256.
    """
    out.parent.mkdir(parents=True, exist_ok=True)
    if out.exists():
        out.unlink()
    fixed = (1980, 1, 1, 0, 0, 0)
    entries: list[tuple[str, Path]] = [(shell_vpk.name, shell_vpk)]
    entries += [(p.relative_to(bundle).as_posix(), p) for p in sorted(bundle.rglob("*")) if p.is_file()]
    with zipfile.ZipFile(out, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for name, path in sorted(entries):
            info = zipfile.ZipInfo(name, date_time=fixed)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.create_system = 3
            info.external_attr = 0o100644 << 16
            with open(path, "rb") as src, zf.open(info, "w") as dst:
                shutil.copyfileobj(src, dst, 1 << 20)
    return out.stat().st_size, C.sha256(out)


def verify_artifacts(shell_vpk: Path, bundle: Path, player: Path, manifest: dict) -> list[C.Check]:
    checks: list[C.Check] = []
    names = []
    if shell_vpk.is_file():
        with zipfile.ZipFile(shell_vpk) as zf:
            names = zf.namelist()
    media = [n for n in names if n == "Media" or n.startswith("Media/")]
    checks.append(C.Check("shell VPK has no Media/", shell_vpk.is_file() and not media,
                          f"{len(names)} entries, {len(media)} under Media/" if names else "missing"))
    checks.append(C.Check("shell VPK has eboot.bin", "eboot.bin" in names))
    checks.append(C.Check("shell VPK has param.sfo", "sce_sys/param.sfo" in names))
    checks.append(C.Check("shell VPK has sce_module/",
                          any(n.startswith("sce_module/") for n in names)))
    checks.append(C.Check("shell VPK is named msvita-<version>.vpk",
                          shell_vpk.name == f"msvita-{C.PORT_VERSION}.vpk",
                          shell_vpk.name))

    for name in (PATCH_FILE, APPLY_SCRIPT, MANIFEST_FILE, README_FILE,
                 "APPLY_PATCH.bat", "apply-patch.sh"):
        checks.append(C.Check(f"bundle {name}", (bundle / name).is_file()))

    # Windows needs no Python installation: the bundle carries its own interpreter.
    pydir = bundle / "python"
    needed = ["python.exe", "python3.dll", "python312.dll", "python312.zip",
              "_lzma.pyd", "_hashlib.pyd", "LICENSE.txt"]
    missing = [n for n in needed if not (pydir / n).is_file()]
    checks.append(C.Check("bundled Windows interpreter", not missing,
                          f"CPython {C.PYTHON_EMBED['version']}, {len(list(pydir.glob('*')))} files"
                          if not missing else f"missing {', '.join(missing)}"))

    tgt = manifest["target"]
    payload_count = len(_walk(player / "Media", PAYLOAD_SKIP))
    checks.append(C.Check("patch covers every payload file",
                          len(tgt["files"]) == payload_count,
                          f"{len(tgt['files'])} files, payload has {payload_count}"))
    checks.append(C.Check("output layout is <TITLE_ID>/Media/",
                          tgt.get("folder") == _title_id(player)
                          and tgt.get("subdir") == PAYLOAD_SUBDIR,
                          f"{tgt.get('folder')}/{tgt.get('subdir')}/"))
    # No payload file may appear in the bundle under any name: compare content hashes, not
    # just names (a renamed copy would otherwise slip through).
    payload_hashes = {f[2] for f in tgt["files"]}
    leaked = [p.name for p in bundle.iterdir()
              if p.is_file() and C.sha256(p) in payload_hashes]
    checks.append(C.Check("bundle contains no payload file", not leaked,
                          "every bundle file is instructions or the masked delta"
                          if not leaked else f"found {leaked[:3]}"))
    patch = bundle / PATCH_FILE
    checks.append(C.Check("bundle is smaller than the payload",
                          patch.is_file() and patch.stat().st_size < tgt["total"],
                          f"{patch.stat().st_size:,} B vs {tgt['total']:,} B"
                          if patch.is_file() else "missing"))
    checks.append(C.Check("source manifest is a declared list",
                          bool(manifest["source"]["files"]) and
                          all(".." not in f[0] for f in manifest["source"]["files"]),
                          f"{len(manifest['source']['files'])} files, all relative"))
    return checks


def _roundtrip(bundle: Path, game_data: Path, manifest: dict) -> C.Check:
    """Run the shipped applier exactly like a user would, then inspect the tree it wrote."""
    tgt = manifest["target"]
    out = C.work_dir() / "patch-roundtrip" / f"{tgt['folder']}.zip"
    shutil.rmtree(out.parent, ignore_errors=True)
    cmd = [sys.executable, str(bundle / APPLY_SCRIPT), "--quiet",
           "--game", str(game_data.parent), "--out", str(out)]
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if proc.returncode != 0:
        text = (proc.stderr or proc.stdout).strip().splitlines()
        return C.Check("applier round trip", False, text[-1] if text else "failed")

    if not out.is_file():
        return C.Check("applier round trip", False, "no output zip")
    missing, wrong, count = [], [], 0
    prefix = tgt["subdir"] + "/"
    with zipfile.ZipFile(out) as zf:
        names = set(zf.namelist())
        for rel, size, sha, _crc in tgt["files"]:
            name = prefix + rel
            count += 1
            if name not in names:
                missing.append(rel)
                continue
            data = zf.read(name)
            if len(data) != size or hashlib.sha256(data).hexdigest() != sha:
                wrong.append(rel)
        stray = [n for n in names if not n.startswith(prefix)]
    ok = not missing and not wrong and not stray and count == len(tgt["files"])
    detail = (f"{count} files under {tgt['folder']}/{prefix}, sha256 {tgt['tree_sha256'][:16]}…"
              if ok else
              ("missing " + ", ".join(missing[:3]) if missing else
               "wrong " + ", ".join(wrong[:3]) if wrong else
               "stray " + ", ".join(stray[:3]) if stray else "file count"))
    return C.Check("applier round trip", ok, detail)
