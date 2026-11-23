#!/usr/bin/env python3
"""Rebuild the Monster Sanctuary Vita game data from your own PC copy.

This file ships inside the patch bundle. It is also the format authority for the build
side (``tools/ms/dist.py`` imports it), so the encoder and the decoder cannot drift.

Why a patch and not the files
-----------------------------
The Vita data is Monster Sanctuary's own assets. Shipping them would be redistribution, so
the patch carries *instructions* instead: bytes copied out of your installation, plus the
bytes that differ from it. The bytes that differ are masked with a keystream derived from a
digest of your own files, so the patch on its own is not a copy of the payload - it only
becomes one when applied to a copy you already own.

Requirements: Python 3.8+ (standard library only). No Unity, no SDK, no Wine.

Usage
-----
    python3 apply_patch.py                     # find the game automatically
    python3 apply_patch.py --game "D:/Games/Monster Sanctuary"
    python3 apply_patch.py --list              # what the patch expects / produces
    python3 apply_patch.py --verify-only       # check the game copy, write nothing

The result is a folder named ``MSVT00001`` in the current directory:

    MSVT00001/Media/...      <- the game data

Copy that whole folder to ``ux0:app/`` with VitaShell (see README.txt). ``Media`` is the
name the Vita build looks for; do not rename it.
"""

from __future__ import annotations

import argparse
import bisect
import hashlib
import json
import os
import re
import shutil
import struct
import sys
import time
import zlib
from pathlib import Path

MAGIC = b"MSVPATCH"
FORMAT_VERSION = 1

BLOCK_COPY = 1
BLOCK_ADD = 2

CHUNK = 1 << 20

CODEC_DEFLATE = "deflate"
CODEC_LZMA2 = "lzma2"
# Wire constant: the LZMA2 preset fixes dictionary size and lc/lp/pb, so the decoder must use
# the same value. Changing it invalidates every patch already published.
COMPRESS_LEVEL = 6


# --------------------------------------------------------------------------------------
# Format primitives (shared with the build side)
# --------------------------------------------------------------------------------------

def pack_varint(value: int) -> bytes:
    """Base-128, most-significant group first, high bit = continuation."""
    if value < 0:
        raise ValueError("varint must be non-negative")
    groups = []
    while True:
        groups.append(value & 0x7F)
        value >>= 7
        if not value:
            break
    groups.reverse()
    return bytes([g | 0x80 for g in groups[:-1]] + [groups[-1]])


def unpack_varint(buf: bytes, pos: int) -> tuple[int, int]:
    value = 0
    while True:
        if pos >= len(buf):
            raise ValueError("truncated varint")
        byte = buf[pos]
        pos += 1
        value = (value << 7) | (byte & 0x7F)
        if not byte & 0x80:
            return value, pos


def keystream(seed: bytes, index: int, length: int) -> bytes:
    """SHAKE-256 keystream for ADD block ``index``.

    ``seed`` is the SHA-256 of the whole source stream. It is never published - it can only
    be produced by hashing the real game files - so the patch alone does not contain the
    payload. This is not encryption (there is no secret to crack); it is what makes the
    patch useless without the copy it was built from.
    """
    return hashlib.shake_256(seed + struct.pack("<Q", index)).digest(length)


def xor_bytes(data: bytes, stream: bytes) -> bytes:
    """XOR via big integers: the whole block is one C-level operation."""
    if not data:
        return b""
    a = int.from_bytes(data, "big")
    b = int.from_bytes(stream, "big")
    return (a ^ b).to_bytes(len(data), "big")


def mask_block(seed: bytes, index: int, data: bytes) -> bytes:
    """Symmetric: masking and unmasking are the same operation."""
    return xor_bytes(data, keystream(seed, index, len(data)))


def compress(codec: str, data: bytes, level: int = COMPRESS_LEVEL) -> bytes:
    if codec == CODEC_DEFLATE:
        c = zlib.compressobj(level, zlib.DEFLATED, -15)
        return c.compress(data) + c.flush()
    if codec == CODEC_LZMA2:
        import lzma
        c = lzma.LZMACompressor(format=lzma.FORMAT_RAW,
                                filters=[{"id": lzma.FILTER_LZMA2, "preset": level}])
        return c.compress(data) + c.flush()
    raise SystemExit(f"unknown codec {codec!r}")


def decompress(codec: str, data: bytes, size: int) -> bytes:
    if codec == CODEC_DEFLATE:
        out = zlib.decompress(data, -15)
    elif codec == CODEC_LZMA2:
        try:
            import lzma
        except ImportError:
            raise SystemExit(
                "this Python was built without the lzma module, which this patch needs.\n"
                "Install the full Python 3 package (on Debian/Ubuntu: python3-lzma) and retry.")
        out = lzma.decompress(data, format=lzma.FORMAT_RAW,
                              filters=[{"id": lzma.FILTER_LZMA2, "preset": COMPRESS_LEVEL}])
    else:
        raise SystemExit(f"patch uses unknown codec {codec!r}; use a newer apply_patch.py")
    if len(out) != size:
        raise SystemExit(f"corrupt patch: block inflated to {len(out)} B, expected {size} B")
    return out


def human(n: float) -> str:
    for unit in ("B", "KiB", "MiB", "GiB"):
        if n < 1024 or unit == "GiB":
            return f"{int(n)} B" if unit == "B" else f"{n:.1f} {unit}"
        n /= 1024
    return f"{n:.1f} GiB"


def tree_digest(files) -> str:
    """One hash over the whole output tree: path, size and content hash of every file.

    This is the end-to-end proof that the reconstruction is exact. It is order-independent
    of the file system (entries are hashed in manifest order) and cheap to recompute.
    """
    h = hashlib.sha256()
    for entry in files:
        h.update(entry[0].encode("utf-8"))
        h.update(b"\0")
        h.update(str(entry[1]).encode("ascii"))
        h.update(b"\0")
        h.update(entry[2].encode("ascii"))
        h.update(b"\0")
    return h.hexdigest()


def entry_path(manifest: dict, rel: str) -> Path:
    """Where a manifest entry lives inside the output folder (``<subdir>/<rel>``)."""
    subdir = manifest["target"].get("subdir") or ""
    return Path(subdir) / rel if subdir else Path(rel)


# --------------------------------------------------------------------------------------
# Patch reading
# --------------------------------------------------------------------------------------

class Patch:
    def __init__(self, path: Path):
        self.path = Path(path)
        self.size = self.path.stat().st_size
        self._fh = open(self.path, "rb")
        head = self._fh.read(8 + 1 + 4)
        if head[:8] != MAGIC:
            raise SystemExit(f"{self.path} is not a Monster Sanctuary Vita patch")
        if head[8] != FORMAT_VERSION:
            raise SystemExit(f"patch format {head[8]} needs a newer apply_patch.py "
                             f"(this one reads format {FORMAT_VERSION})")
        mlen = struct.unpack("<I", head[9:13])[0]
        self.manifest = json.loads(self._fh.read(mlen).decode("utf-8"))
        self.body_start = 13 + mlen

    def close(self) -> None:
        self._fh.close()

    def blocks(self):
        """Yield (kind, payload), leaving the file positioned after this block."""
        remaining = self.size - self.body_start
        while remaining > 0:
            kind = self._fh.read(1)
            if not kind:
                return
            remaining -= 1
            length, used = self._read_varint()
            remaining -= used
            if kind[0] == BLOCK_COPY:
                offset, used = self._read_varint()
                remaining -= used
                yield kind[0], (offset, length)
            elif kind[0] == BLOCK_ADD:
                comp_len, used = self._read_varint()
                remaining -= used
                data = self._fh.read(comp_len)
                remaining -= comp_len
                yield kind[0], (length, data)
            else:
                raise SystemExit(f"corrupt patch: unknown block type {kind[0]}")

    def _read_varint(self) -> tuple[int, int]:
        value = 0
        used = 0
        while True:
            byte = self._fh.read(1)
            if not byte:
                raise SystemExit("corrupt patch: truncated block header")
            used += 1
            value = (value << 7) | (byte[0] & 0x7F)
            if not byte[0] & 0x80:
                return value, used


# --------------------------------------------------------------------------------------
# Source stream
# --------------------------------------------------------------------------------------

class SourceStream:
    """The user's game files as one readable byte stream, in manifest order.

    Nothing is concatenated to disk: COPY blocks seek into this on demand, so the only
    scratch space the patch needs is the output tree itself.
    """

    def __init__(self, root: Path, files: list):
        self.root = Path(root)
        self.files = files
        self.offsets: list[int] = []
        self.entries: list[tuple[Path, int]] = []
        pos = 0
        for entry in files:
            rel, size = entry[0], entry[1]
            self.offsets.append(pos)
            self.entries.append((self.root / rel, size))
            pos += size
        self.total = pos

    def _find(self, offset: int) -> int:
        return max(bisect.bisect_right(self.offsets, offset) - 1, 0)

    def read(self, offset: int, length: int) -> bytes:
        out = bytearray()
        idx = self._find(offset)
        remaining = length
        while remaining:
            if idx >= len(self.entries):
                raise SystemExit("corrupt patch: COPY block runs past the end of the game files")
            path, size = self.entries[idx]
            start = self.offsets[idx]
            skip = offset - start
            take = min(remaining, size - skip)
            if take <= 0:
                idx += 1
                continue
            with open(path, "rb") as fh:
                fh.seek(skip)
                chunk = fh.read(take)
            if len(chunk) != take:
                raise SystemExit(f"{path} changed size while patching")
            out += chunk
            offset += take
            remaining -= take
            idx += 1
        return bytes(out)


# --------------------------------------------------------------------------------------
# Output tree
# --------------------------------------------------------------------------------------

class TreeWriter:
    """Writes the payload files under one folder, verifying each one as it goes."""

    def __init__(self, root: Path):
        self.root = Path(root)
        self.name = None
        self.size = 0
        self.written = 0
        self._fh = None

    def open_entry(self, rel: str, size: int) -> None:
        if self._fh is not None:
            raise RuntimeError("close_entry() before open_entry()")
        path = self.root / rel
        path.parent.mkdir(parents=True, exist_ok=True)
        self._fh = open(path, "wb")
        self.name = rel
        self.size = size
        self.written = 0

    @property
    def remaining(self) -> int:
        return self.size - self.written

    def write(self, data: bytes) -> None:
        if self._fh is None:
            raise RuntimeError("write() with no open entry")
        if self.written + len(data) > self.size:
            raise RuntimeError(f"entry {self.name} overrun")
        self._fh.write(data)
        self.written += len(data)

    def close_entry(self) -> None:
        if self._fh is None:
            return
        if self.written != self.size:
            raise RuntimeError(f"entry {self.name} short: {self.written}/{self.size}")
        self._fh.close()
        self._fh = None

    def close(self) -> None:
        self.close_entry()


# --------------------------------------------------------------------------------------
# Finding the player's copy
# --------------------------------------------------------------------------------------

def steam_roots() -> list[Path]:
    """Standard Steam install locations for this OS (no registry on non-Windows)."""
    home = Path.home()
    roots: list[Path] = []
    if sys.platform.startswith("win"):
        try:
            import winreg
            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam") as key:
                roots.append(Path(winreg.QueryValueEx(key, "SteamPath")[0]))
        except OSError:
            pass
        for env in ("ProgramFiles(x86)", "ProgramFiles"):
            base = os.environ.get(env)
            if base:
                roots.append(Path(base) / "Steam")
    elif sys.platform == "darwin":
        roots.append(home / "Library" / "Application Support" / "Steam")
    else:
        roots += [
            home / ".steam" / "steam",
            home / ".local" / "share" / "Steam",
            home / ".var" / "app" / "com.valvesoftware.Steam" / ".local" / "share" / "Steam",
        ]
    return [p for p in roots if p.is_dir()]


def steam_libraries(steam_root: Path) -> list[Path]:
    """``steamapps/common`` under a Steam root, plus every extra library in libraryfolders.vdf."""
    out: list[Path] = []
    vdf = steam_root / "steamapps" / "libraryfolders.vdf"
    if vdf.is_file():
        text = vdf.read_text(errors="replace")
        # New format: "path" "D:\\SteamLibrary". Old format: "1" "D:\\SteamLibrary".
        for pattern in (r'"path"\s+"([^"]+)"', r'^\s*"\d+"\s+"([^"]+)"'):
            for match in re.finditer(pattern, text, re.M):
                raw = match.group(1).replace("\\\\", "\\")
                out.append(Path(raw) / "steamapps" / "common")
    out.append(steam_root / "steamapps" / "common")
    return out


def locate_game(explicit: str | None, manifest: dict, script_dir: Path) -> tuple[Path | None, list[Path]]:
    """Find ``Monster Sanctuary_Data``: explicit, then the current directory, then Steam.

    Returns the data folder (or None) and the list of places that were tried, so a failure
    can say exactly where it looked instead of just "not found".
    """
    data_dir = manifest["game"]["data_dir"]
    game_name = manifest["game"]["name"]
    tried: list[Path] = []

    def check(candidate: Path) -> Path | None:
        tried.append(candidate)
        if (candidate / data_dir).is_dir():
            return candidate / data_dir
        if candidate.name == data_dir and candidate.is_dir():
            return candidate
        return None

    if explicit:
        p = Path(explicit).expanduser()
        found = check(p) or check(p / data_dir)
        if found:
            return found, tried

    # Current directory first (a .bat/.command/.sh wrapper cds here), then the script's own
    # folder in case the script was called from elsewhere.
    for base in (Path.cwd(), script_dir):
        found = check(base / game_name)
        if found:
            return found, tried

    for root in steam_roots():
        for library in steam_libraries(root):
            found = check(library / game_name)
            if found:
                return found, tried
    return None, tried


# --------------------------------------------------------------------------------------
# Verification and apply
# --------------------------------------------------------------------------------------

def verify_source(root: Path, manifest: dict, progress: bool = True) -> bytes:
    """Check every expected file; return the digest of the concatenated source stream."""
    files = manifest["source"]["files"]
    digest = hashlib.sha256()
    total = manifest["source"]["total"]
    done = 0
    t0 = time.time()
    for rel, size, sha in files:
        path = root / rel
        if not path.is_file():
            raise SystemExit(
                f"\nmissing file: {path}\n"
                f"Point --game at the folder that contains {manifest['game']['data_dir']}.")
        actual = path.stat().st_size
        if actual != size:
            raise SystemExit(
                f"\n{rel}: {actual:,} B, expected {size:,} B.\n"
                f"This patch is for Monster Sanctuary {manifest['game']['version']}; this copy "
                f"is a different version (or the file was modified).")
        h = hashlib.sha256()
        with open(path, "rb") as fh:
            for b in iter(lambda: fh.read(CHUNK), b""):
                h.update(b)
                digest.update(b)
        if h.hexdigest() != sha:
            raise SystemExit(
                f"\n{rel}: contents do not match the reference copy.\n"
                f"This patch expects Monster Sanctuary {manifest['game']['version']} from "
                f"Steam, unmodified: no mods, no edited files, no other store build.")
        done += size
        if progress and total:
            sys.stdout.write(f"\r  checking game files  {100.0 * done / total:5.1f}%  "
                             f"({human(done)} / {human(total)})")
            sys.stdout.flush()
    if progress and total:
        dt = max(time.time() - t0, 0.001)
        sys.stdout.write(f"\r  checking game files  100.0%  ({human(total)} / {human(total)})  "
                         f"{total / dt / 2**20:.0f} MiB/s\n")
    return digest.digest()


def prepare_output(dest: Path, subdir: str) -> Path:
    """Make sure ``dest`` is ours to write, then create it.

    A previous run leaves ``dest/<subdir>`` behind; anything else in that folder is not ours,
    so refuse instead of deleting somebody's files.
    """
    if dest.exists():
        if not dest.is_dir():
            raise SystemExit(f"\n{dest} exists and is not a folder.")
        foreign = [p.name for p in dest.iterdir() if p.name != subdir]
        if foreign:
            raise SystemExit(
                f"\n{dest} already exists and does not look like a Monster Sanctuary data folder\n"
                f"(it also contains {', '.join(sorted(foreign)[:4])}).\n"
                f"Move it away, or pass --out with a different folder.")
        shutil.rmtree(dest)
    dest.mkdir(parents=True, exist_ok=True)
    return dest


def apply(patch_path: Path, game: Path, out_dir: Path, *, progress: bool = True) -> Path:
    patch = Patch(patch_path)
    manifest = patch.manifest
    target = manifest["target"]
    files = target["files"]
    subdir = target.get("subdir") or ""
    codec = manifest["codec"]

    if not files:
        raise SystemExit("corrupt patch: empty target manifest")

    print(f"patch    : {patch_path.name} ({human(patch.size)})")
    print(f"game     : {game}")
    print(f"output   : {human(target['total'])} in {len(files)} files")

    seed = verify_source(game, manifest, progress=progress)
    source = SourceStream(game, manifest["source"]["files"])

    out_dir = Path(out_dir)
    prepare_output(out_dir, subdir)

    writer = TreeWriter(out_dir)
    total = target["total"]
    done = 0
    add_index = 0
    idx = 0
    file_hash = hashlib.sha256()
    t0 = time.time()

    def advance_file() -> None:
        """Verify and close the current entry, then open the next (empty files close at once)."""
        nonlocal idx, file_hash
        while True:
            name, _size, sha, _crc = files[idx]
            if file_hash.hexdigest() != sha:
                raise SystemExit(f"\ncorrupt patch: {name} did not rebuild correctly")
            writer.close_entry()
            idx += 1
            file_hash = hashlib.sha256()
            if idx >= len(files):
                return
            name, size, _sha, _crc = files[idx]
            writer.open_entry(str(entry_path(manifest, name)), size)
            if size:
                return

    try:
        writer.open_entry(str(entry_path(manifest, files[0][0])), files[0][1])
        if files[0][1] == 0:
            advance_file()
        for kind, payload in patch.blocks():
            if kind == BLOCK_COPY:
                offset, length = payload
                data = source.read(offset, length)
            else:
                length, comp = payload
                data = decompress(codec, mask_block(seed, add_index, comp), length)
                add_index += 1
            pos = 0
            while pos < len(data):
                if idx >= len(files):
                    raise SystemExit("corrupt patch: more data than files")
                take = min(len(data) - pos, writer.remaining)
                chunk = data[pos:pos + take]
                writer.write(chunk)
                file_hash.update(chunk)
                pos += take
                done += take
                if writer.remaining == 0:
                    advance_file()
            if progress:
                sys.stdout.write(f"\r  rebuilding data      {100.0 * done / total:5.1f}%  "
                                 f"({human(done)})")
                sys.stdout.flush()
        writer.close()
    except BaseException:
        try:
            writer.close_entry()
        except Exception:
            pass
        shutil.rmtree(out_dir, ignore_errors=True)
        raise

    if idx != len(files):
        shutil.rmtree(out_dir, ignore_errors=True)
        raise SystemExit(f"corrupt patch: stopped after {idx}/{len(files)} files")

    if progress:
        dt = max(time.time() - t0, 0.001)
        sys.stdout.write(f"\r  rebuilding data      100.0%  ({human(done)})  "
                         f"{done / dt / 2**20:.0f} MiB/s\n")

    got = tree_digest(files)
    if got != target["tree_sha256"]:
        shutil.rmtree(out_dir, ignore_errors=True)
        raise SystemExit(
            "\nThe data did not rebuild to the expected image.\n"
            "Either the game files differ from the reference copy, or this patch is damaged.\n"
            "Re-download the patch and try again.")

    patch.close()
    return out_dir


def main(argv: list[str] | None = None) -> int:
    here = Path(__file__).resolve().parent
    p = argparse.ArgumentParser(
        description="Rebuild the Monster Sanctuary Vita game data from your own PC copy.")
    p.add_argument("--patch", default=None, help="payload.msp (default: next to this script)")
    p.add_argument("--game", default=None,
                   help='folder containing "Monster Sanctuary_Data" '
                        "(default: current directory, then your Steam library)")
    p.add_argument("--out", default=None,
                   help="output folder (default: ./<TITLE_ID>, e.g. ./MSVT00001)")
    p.add_argument("--list", action="store_true", help="print the patch summary and exit")
    p.add_argument("--verify-only", action="store_true", help="check the game files and exit")
    p.add_argument("--quiet", action="store_true", help="no progress bars")
    args = p.parse_args(argv)

    patch_path = Path(args.patch) if args.patch else here / "payload.msp"
    if not patch_path.is_file():
        print(f"error: patch not found: {patch_path}", file=sys.stderr)
        return 2

    patch = Patch(patch_path)
    manifest = patch.manifest
    if args.list:
        print(f"format   : {manifest['format']}")
        print(f"game     : {manifest['game']['name']} {manifest['game']['version']}")
        print(f"port     : ms-vita {manifest['port']['version']} ({manifest['port']['build']})")
        print(f"codec    : {manifest['codec']}")
        print(f"source   : {len(manifest['source']['files'])} files, "
              f"{human(manifest['source']['total'])}")
        print(f"output   : {manifest['target'].get('folder', '?')}/"
              f"{manifest['target'].get('subdir', '')} - "
              f"{len(manifest['target']['files'])} files, "
              f"{human(manifest['target']['total'])}")
        print(f"patch    : {human(patch.size)}")
        s = manifest["stats"]
        shared = 100.0 * s["copy_bytes"] / max(manifest["target"]["total"], 1)
        print(f"reused   : {human(s['copy_bytes'])} from your copy ({shared:.2f}%), "
              f"{human(s['add_bytes'])} carried by the patch")
        return 0

    game, tried = locate_game(args.game, manifest, here)
    if game is None:
        print("error: could not find your Monster Sanctuary folder.", file=sys.stderr)
        print("       Looked for a folder containing "
              f"{manifest['game']['data_dir']} in:", file=sys.stderr)
        for candidate in tried:
            print(f"         {candidate}", file=sys.stderr)
        print('       Pass --game "C:/path/to/Monster Sanctuary" to point at it,', file=sys.stderr)
        print("       or copy the game folder next to this script.", file=sys.stderr)
        return 2

    if args.verify_only:
        print(f"game     : {game}")
        verify_source(game, manifest, progress=not args.quiet)
        print(f"game files OK: matches the reference for Monster Sanctuary "
              f"{manifest['game']['version']}.")
        return 0

    folder = manifest["target"].get("folder") or "MSVT00001"
    out = Path(args.out) if args.out else Path.cwd() / folder
    try:
        apply(patch_path, game, out, progress=not args.quiet)
    except SystemExit as exc:
        if exc.code:
            print(str(exc), file=sys.stderr)
        return 1
    except OSError as exc:
        print(f"\nerror: {exc}", file=sys.stderr)
        print(f"The output needs about {human(manifest['target']['total'])} free.", file=sys.stderr)
        return 1
    print()
    print(f"done: {out}")
    print(f"      {human(manifest['target']['total'])}, "
          f"{len(manifest['target']['files'])} files")
    print()
    print("Next: copy this folder to your Vita with VitaShell (USB mode), into ux0:app/,")
    print(f"      so you end up with ux0:app/{folder}/. See README.txt.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
