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
The target is the concatenated contents of the payload files; the applier writes them into
a store-only zip. Blocks are either COPY (a byte range of the user's game files) or ADD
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
# The payload file is the game's data folder. The zip must carry this name so that
# extracting into ux0:app/<TITLE_ID>/ produces ux0:app/<TITLE_ID>/Media/<file>.
PAYLOAD_PREFIX = "Media"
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
# Reference zip (what the applier must reproduce byte for byte)
# --------------------------------------------------------------------------------------

def write_reference_zip(payload: Path, entries: list[list], out: Path,
                        prefix: str = PAYLOAD_PREFIX) -> str:
    A = _applier()
    out.parent.mkdir(parents=True, exist_ok=True)
    if out.exists():
        out.unlink()
    z = A.PayloadZip(out)
    try:
        for rel, size, _sha, _crc in entries:
            z.open_entry(f"{prefix}/{rel}" if prefix else rel, size)
            with open(payload / rel, "rb") as fh:
                for chunk in iter(lambda: fh.read(1 << 20), b""):
                    z.write(chunk)
            z.close_entry()
    finally:
        z.close()
    return C.sha256(out)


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
           targets: list[list], zip_sha: str, out_patch: Path) -> dict:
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
            "zip_name": "MonsterSanctuaryVITA.zip",
            "zip_prefix": PAYLOAD_PREFIX,
            "files": targets,
            "total": sum(f[1] for f in targets),
            "zip_sha256": zip_sha,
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


def _write_wrappers(bundle: Path) -> None:
    (bundle / "APPLY_PATCH.bat").write_text(
        "@echo off\r\n"
        "setlocal\r\n"
        "cd /d \"%~dp0\"\r\n"
        "echo Monster Sanctuary for PS Vita - data patch\r\n"
        "echo:\r\n"
        "rem Find a real Python 3. \"python\" may be the Microsoft Store alias stub,\r\n"
        "rem so each candidate has to actually execute something.\r\n"
        "set \"PYCMD=\"\r\n"
        "for %%C in (\"py -3\" \"python\" \"python3\") do (\r\n"
        "    if not defined PYCMD %%~C -c \"import sys\" >nul 2>nul && set \"PYCMD=%%~C\"\r\n"
        ")\r\n"
        "if not defined PYCMD goto nopython\r\n"
        "%PYCMD% apply_patch.py %*\r\n"
        "echo:\r\n"
        "if errorlevel 1 echo The patch did not complete - read the message above.\r\n"
        "goto end\r\n"
        ":nopython\r\n"
        "echo Python 3 was not found.\r\n"
        "echo Install it from https://www.python.org/downloads/ and tick \"Add Python to PATH\",\r\n"
        "echo or run: winget install Python.Python.3.12\r\n"
        "echo Then run this file again.\r\n"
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
    text = f"""Monster Sanctuary for the PS Vita - data patch
==============================================

This patch turns YOUR OWN copy of Monster Sanctuary (PC, Steam or GOG) into the
data the Vita build needs. It contains no game assets of its own - it must be
applied to a copy you already own, and it only works on the exact version below.

    Game          : Monster Sanctuary {manifest['game']['version']}
    Port          : ms-vita {manifest['port']['version']}
    Needs Python  : 3.8 or newer (standard library only)
    Disk space    : about {t['total'] / 2**30:.1f} GB free for the output zip
    Time          : about a minute on a recent PC

What you need
-------------
1. Monster Sanctuary {manifest['game']['version']} from Steam, unmodified (no mods, no edited
   files). The Steam build the patch was made against is {C.GAME_STEAM_BUILDID}; a GOG copy whose
   files are identical works too, and anything else is rejected by the file check.
2. The shell VPK ({shell.name}) installed first with VitaShell. It installs
   the bubble and the program, but NOT the game data - do not launch yet.
3. Python 3 on the PC you will run this on.

Steps
-----
1. Copy your "Monster Sanctuary" folder (the one containing
   "{manifest['game']['data_dir']}") into THIS folder, next to apply_patch.py.
   The folder name must stay "Monster Sanctuary".

2. Run the patcher:
     Windows : double-click APPLY_PATCH.bat
     macOS   : double-click apply-patch.command (if that does nothing, open Terminal,
               drag apply_patch.py in, and press return)
     Linux   : ./apply-patch.sh

   If the game is somewhere else, pass the path instead:
     python3 apply_patch.py --game "D:/Steam/steamapps/common/Monster Sanctuary"

   It first checks every file against the reference copy, then rebuilds
   {t['zip_name']} ({t['total'] / 2**30:.1f} GB). Expect about a minute.

3. Copy {t['zip_name']} to your Vita (USB mode in VitaShell).

4. On the Vita, in VitaShell, open the zip and extract it into
   ux0:app/{title_id}/
   When asked, choose "replace the files". The zip contains a Media/ folder, so
   you should end up with ux0:app/{title_id}/Media/level0, .../Media/Metadata, and
   so on - not level0 directly inside the app folder.

5. Launch the game.

Troubleshooting
---------------
"missing file" / "expected N B" / "contents do not match"
    The patch is built for Steam build {C.GAME_STEAM_BUILDID} of version
    {manifest['game']['version']} only. Verify the game in Steam, make sure it is a
    clean install, and try again.

"The payload did not rebuild to the expected image"
    Either the game copy is modified, or payload.msp is damaged.
    Re-download this patch folder and try again.

Python was not found (Windows)
    Install Python 3 from https://www.python.org/downloads/ and tick
    "Add Python to PATH", or run: winget install Python.Python.3.12

Why a patch instead of the files
--------------------------------
The payload is {t['total'] / 2**30:.1f} GB of Monster Sanctuary assets, and shipping them
would be redistribution. The Vita build re-encodes the PC data (downscaled textures,
Vita audio, reserialised scenes), so almost nothing is byte-identical and the bundle has to
carry the whole payload - {add_pct:.0f}% of it. What makes this a patch rather than a copy is
the key: those bytes are masked with a keystream derived from a digest of your own game files,
and that digest is not in this bundle. Without a real installation of the exact version above,
the bundle cannot be turned back into the game.

    sha256 of {t['zip_name']}: {t['zip_sha256']}
"""
    (bundle / README_FILE).write_text(text, encoding="utf-8")


# --------------------------------------------------------------------------------------
# Stage
# --------------------------------------------------------------------------------------

def run(*, verify: bool = True) -> bool:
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

    # 1. shell VPK
    size, digest = package.make_vpk(player, shell_vpk, exclude_media=True)
    print(f"[patch] {shell_vpk.name} ({size:,} B) sha256={digest[:16]}…")

    # 2. manifests
    sources, seed = source_entries(game_data)
    targets = target_entries(player / "Media")
    src_total = sum(f[1] for f in sources)
    tgt_total = sum(f[1] for f in targets)
    print(f"[patch] source    : {len(sources)} files, {src_total:,} B")
    print(f"[patch] target    : {len(targets)} files, {tgt_total:,} B")

    # 3. reference zip (the image the applier must reproduce)
    ref_zip = C.work_dir() / "patch-reference.zip"
    zip_sha = write_reference_zip(player / "Media", targets, ref_zip)
    print(f"[patch] reference zip sha256={zip_sha[:16]}… ({ref_zip.stat().st_size:,} B)")

    # 4. patch
    if bundle.exists():
        shutil.rmtree(bundle)
    bundle.mkdir(parents=True)
    patch = bundle / PATCH_FILE
    manifest = encode(game_data, player / "Media", sources, seed, targets, zip_sha, patch)
    stats = manifest["stats"]
    shared = 100.0 * stats["copy_bytes"] / max(tgt_total, 1)
    print(f"[patch] {patch.name} ({patch.stat().st_size:,} B) "
          f"reused {stats['copy_bytes']:,} B ({shared:.2f}%) "
          f"carried {stats['add_bytes']:,} B in {stats['blocks']} block(s)")

    # 5. bundle
    title_id = _title_id(player)
    shutil.copy2(C.repo_root() / "tools" / "release" / APPLY_SCRIPT, bundle / APPLY_SCRIPT)
    _write_wrappers(bundle)
    _write_readme(bundle, manifest, title_id, shell_vpk)
    (bundle / MANIFEST_FILE).write_text(
        json.dumps(manifest, indent=1, sort_keys=False) + "\n", encoding="utf-8")
    print(f"[patch] bundle    : {bundle}")

    # 6. checks + round trip through the shipped applier
    checks = verify_artifacts(shell_vpk, bundle, player, manifest, ref_zip)
    if verify:
        checks.append(_roundtrip(bundle, game_data, ref_zip, zip_sha))
    ok = C.report(checks)
    if ok:
        for leftover in (ref_zip, C.work_dir() / "patch-roundtrip.zip"):
            leftover.unlink(missing_ok=True)
    return ok


def verify_artifacts(shell_vpk: Path, bundle: Path, player: Path, manifest: dict,
                     reference_zip: Path | None = None) -> list[C.Check]:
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

    for name in (PATCH_FILE, APPLY_SCRIPT, MANIFEST_FILE, README_FILE,
                 "APPLY_PATCH.bat", "apply-patch.sh"):
        checks.append(C.Check(f"bundle {name}", (bundle / name).is_file()))

    tgt = manifest["target"]
    payload_count = len(_walk(player / "Media", PAYLOAD_SKIP))
    checks.append(C.Check("patch covers every payload file",
                          len(tgt["files"]) == payload_count,
                          f"{len(tgt['files'])} files, payload has {payload_count}"))
    # The archive layout is what the player's file system has to look like: every entry
    # under Media/, or the game cannot find its data after extraction.
    if reference_zip and reference_zip.is_file():
        with zipfile.ZipFile(reference_zip) as zf:
            entries = zf.namelist()
        stray = [n for n in entries if not n.startswith(PAYLOAD_PREFIX + "/")]
        checks.append(C.Check("payload zip is rooted at Media/", not stray,
                              f"{len(entries)} entries, all under {PAYLOAD_PREFIX}/"
                              if not stray else f"{len(stray)} outside {PAYLOAD_PREFIX}/ e.g. {stray[:3]}"))
        checks.append(C.Check("payload zip matches the payload tree",
                              sorted(entries) == sorted(f"{PAYLOAD_PREFIX}/{f[0]}"
                                                        for f in tgt["files"])))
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


def _roundtrip(bundle: Path, game_data: Path, ref_zip: Path, zip_sha: str) -> C.Check:
    """Run the shipped applier exactly like a user would, then compare the result."""
    out = C.work_dir() / "patch-roundtrip.zip"
    if out.exists():
        out.unlink()
    cmd = [sys.executable, str(bundle / APPLY_SCRIPT), "--quiet",
           "--game", str(game_data.parent), "--out", str(out)]
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if proc.returncode != 0:
        return C.Check("applier round trip", False,
                       (proc.stderr or proc.stdout).strip().splitlines()[-1] if (proc.stderr or proc.stdout) else "failed")
    got = C.sha256(out)
    ok = got == zip_sha
    detail = f"rebuilt {out.stat().st_size:,} B, sha256 {got[:16]}…" if ok else f"sha256 {got[:16]}… != {zip_sha[:16]}…"
    return C.Check("applier round trip", ok, detail)
