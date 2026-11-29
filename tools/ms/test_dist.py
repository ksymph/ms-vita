#!/usr/bin/env python3
"""Round-trip test for the release patch format (no game copy, no 800 MB payload).

    python3 tools/ms/test_dist.py

Builds a synthetic "game" and "payload", encodes a patch with dist.encode(), then applies
it with the *shipped* applier as a subprocess - the same path a user runs. Also checks the
output layout (``MSVT00001.zip`` with ``Media/...`` inside), the Steam lookup, and that a
tampered source is rejected, which is the ownership gate doing its job.

This is deliberately small (a few hundred KB) so it runs in seconds; the real end-to-end
proof is the `patch` stage's round trip against the actual 870 MB payload.
"""

from __future__ import annotations

import hashlib
import os
import shutil
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))

from ms import dist  # noqa: E402

TITLE_ID = "MSVT00001"


def _write(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def _make_fixture(root: Path) -> tuple[Path, Path]:
    game = root / "Monster Sanctuary"
    data = game / "Monster Sanctuary_Data"
    payload = root / "payload" / "Media"

    blob_a = bytes(range(256)) * 40                      # 10 KiB, byte-identical in both
    blob_b = os.urandom(96 * 1024)                       # 96 KiB, rewritten in the payload
    blob_c = b"row\n" * 3000                             # 12 KiB, partially shared

    _write(data / "shared.bin", blob_a)
    _write(data / "rewritten.bin", blob_b)
    _write(data / "shared_prefix.txt", blob_c)
    _write(data / "nested" / "deep.bin", os.urandom(7000))

    # Payload: one identical file (COPY path), one changed (ADD path), one new,
    # one partial (block-level), one empty file, and a nested tree.
    _write(payload / "shared.bin", blob_a)
    _write(payload / "rewritten.bin", blob_b[:40000] + b"changed" * 100 + blob_b[40700:])
    _write(payload / "new_asset.resource", os.urandom(150 * 1024))
    _write(payload / "shared_prefix.txt", blob_c[:16000] + b"tail")
    _write(payload / "empty.bin", b"")
    _write(payload / "sub" / "dir" / "level0", os.urandom(4096))
    return data, payload


def _apply(bundle: Path, game: Path, out: Path) -> subprocess.CompletedProcess:
    return subprocess.run(
        [sys.executable, str(bundle / "apply_patch.py"), "--quiet",
         "--game", str(game), "--out", str(out)],
        capture_output=True, text=True)


def main() -> int:
    failures = 0

    def check(name: str, ok: bool, detail: str = "") -> None:
        nonlocal failures
        print(f"[{'PASS' if ok else 'FAIL'}] {name}" + (f" — {detail}" if detail else ""))
        if not ok:
            failures += 1

    with tempfile.TemporaryDirectory(prefix="ms-dist-") as tmp:
        root = Path(tmp)
        data, payload = _make_fixture(root)
        game = data.parent

        # --- encoder -------------------------------------------------------------------
        sources, seed = dist.source_entries(data)
        targets = dist.target_entries(payload)
        check("source manifest", len(sources) == 4, f"{len(sources)} files")
        check("target manifest", len(targets) == 6, f"{len(targets)} files")
        check("seed is not in the manifest",
              all(seed.hex() != e[2] for e in sources), "stream digest differs from file digests")

        tree_sha = dist.tree_digest(targets)
        check("tree digest is stable", dist.tree_digest(targets) == tree_sha)

        bundle = root / "bundle"
        bundle.mkdir()
        shutil.copy2(HERE.parent / "release" / "apply_patch.py", bundle / "apply_patch.py")
        dist._write_wrappers(bundle)
        bat = (bundle / "APPLY_PATCH.bat").read_text()
        check("Windows wrapper prefers the bundled interpreter",
              'if exist "python\\python.exe"' in bat
              and 0 < bat.index("python\\python.exe") < bat.index('\"py -3\"'),
              "python\\python.exe before any system fallback")
        patch = bundle / "payload.msp"
        manifest = dist.encode(data, payload, sources, seed, targets, tree_sha, TITLE_ID, patch)
        stats = manifest["stats"]
        check("patch encoded", patch.stat().st_size > 0, f"{patch.stat().st_size:,} B")
        check("identical file is reused", stats["copy_bytes"] >= 10 * 1024,
              f"copy {stats['copy_bytes']:,} B / add {stats['add_bytes']:,} B")
        check("manifest names the output layout",
              manifest["target"]["folder"] == TITLE_ID
              and manifest["target"]["subdir"] == "Media",
              f"{manifest['target']['folder']}/{manifest['target']['subdir']}/")

        # --- applier -------------------------------------------------------------------
        out = root / "out" / f"{TITLE_ID}.zip"
        proc = _apply(bundle, game, out)
        check("applier succeeds", proc.returncode == 0,
              (proc.stderr or proc.stdout).strip().splitlines()[-1] if proc.returncode else "")
        if proc.returncode == 0:
            with zipfile.ZipFile(out) as zf:
                names = zf.namelist()
                media = [n for n in names if n.startswith("Media/")]
                check("output layout is <TITLE_ID>.zip with Media/ at root",
                      len(media) == len(targets) and not [n for n in names if not n.startswith("Media/")],
                      f"{len(media)} files under Media/")
                check("payload content",
                      zf.read("Media/new_asset.resource") == (payload / "new_asset.resource").read_bytes())
                check("copy block content",
                      zf.read("Media/shared.bin") == (payload / "shared.bin").read_bytes())
                check("add block content",
                      zf.read("Media/rewritten.bin") == (payload / "rewritten.bin").read_bytes(),
                      "partially changed file")
                check("empty file preserved", zf.read("Media/empty.bin") == b"")

        # --- rebuild over the previous output: same bytes, no leftovers ---------------
        proc = _apply(bundle, game, out)
        same = False
        if proc.returncode == 0:
            with zipfile.ZipFile(out) as zf:
                same = zf.read("Media/shared.bin") == (payload / "shared.bin").read_bytes()
        check("second run replaces the previous output", same)

        # --- an unrelated folder at --out must not be deleted -------------------------
        victim = root / "victim"
        _write(victim / "my-notes.txt", b"do not delete me")
        proc = _apply(bundle, game, victim)
        stderr = (proc.stderr or "") + (proc.stdout or "")
        check("refuses to overwrite an unrelated folder",
              proc.returncode != 0 and (victim / "my-notes.txt").is_file(),
              stderr.strip().splitlines()[-1] if stderr.strip() else "no message")

        # --- automatic game lookup: no --game, run from a directory holding the game ---
        here = root / "cwd"
        shutil.copytree(game, here / "Monster Sanctuary")
        proc = subprocess.run(
            [sys.executable, str(bundle / "apply_patch.py"), "--quiet",
             "--out", str(here / "found.zip")],
            cwd=here, capture_output=True, text=True)
        check("finds the game in the current directory", proc.returncode == 0,
              (proc.stderr or proc.stdout).strip().splitlines()[-1] if proc.returncode else "applied")

        # --- Steam library parsing (pure) --------------------------------------------
        A = dist._applier()
        steam = root / "steam"
        _write(steam / "steamapps" / "libraryfolders.vdf",
               b'"libraryfolders"\n{\n\t"0"\n\t{\n\t\t"path"\t\t"/games/SteamLibrary"\n\t}\n}\n')
        libs = [str(p) for p in A.steam_libraries(steam)]
        check("parses libraryfolders.vdf",
              any("SteamLibrary/steamapps/common" in p for p in libs)
              and any(p.endswith("steam/steamapps/common") for p in libs),
              f"{len(libs)} libraries")

        # --- corrupting one byte of the source must be rejected ----------------------
        victim = data / "rewritten.bin"
        original = victim.read_bytes()
        victim.write_bytes(original[:100] + bytes([original[100] ^ 0xFF]) + original[101:])
        proc = _apply(bundle, game, root / "out3" / f"{TITLE_ID}.zip")
        stderr = (proc.stderr or "") + (proc.stdout or "")
        check("tampered source is rejected", proc.returncode != 0 and "do not match" in stderr,
              stderr.strip().splitlines()[-1] if stderr.strip() else "no message")
        check("no partial output left behind", not (root / "out3" / f"{TITLE_ID}.zip").exists())
        victim.write_bytes(original)

        # --- a different game version (size change) must be rejected ------------------
        (data / "shared.bin").write_bytes(original[:10])
        proc = _apply(bundle, game, root / "out4" / f"{TITLE_ID}.zip")
        stderr = (proc.stderr or "") + (proc.stdout or "")
        check("wrong version is rejected", proc.returncode != 0 and "expected" in stderr,
              stderr.strip().splitlines()[-1] if stderr.strip() else "no message")

        # --- a damaged patch must be rejected ----------------------------------------
        (data / "shared.bin").write_bytes(bytes(range(256)) * 40)
        patched = bytearray(patch.read_bytes())
        patched[len(patched) // 2] ^= 0xFF
        (bundle / "payload.msp").write_bytes(bytes(patched))
        proc = _apply(bundle, game, root / "out5" / f"{TITLE_ID}.zip")
        stderr = (proc.stderr or "") + (proc.stdout or "")
        check("damaged patch is rejected", proc.returncode != 0,
              stderr.strip().splitlines()[-1] if stderr.strip() else "")
        check("no partial output from the damaged patch",
              not (root / "out5" / f"{TITLE_ID}.zip").exists())

    print()
    print("all good" if not failures else f"{failures} check(s) failed")
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
