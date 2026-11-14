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

import hashlib
import shutil
import struct
import zipfile
from pathlib import Path

from . import common as C

SELF_MAGIC = b"SCE\0"
TRIAL_FLAG_OFFSET = 0x80
TRIAL_PNG = b"trial.png"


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


def make_vpk(player: Path, vpk: Path) -> tuple[int, str]:
    """Zip the runtime player, excluding build/debug-only artifacts.

    Unity writes ``SymbolFiles/`` next to the player (a second SELF + a second IL2CPP
    ``.suprx`` + ``pthread.suprx``). The Vita never opens it, and it is ~72 MB of dead weight
    in the VPK. ``Media/SymbolMap`` is the matching debug map. Keep both on disk for crash
    triage, but do not ship them.
    """
    vpk.parent.mkdir(parents=True, exist_ok=True)
    if vpk.exists():
        vpk.unlink()
    with zipfile.ZipFile(vpk, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for path in sorted(player.rglob("*")):
            if not path.is_file():
                continue
            rel = path.relative_to(player).as_posix()
            if rel.startswith("SymbolFiles/") or rel == "Media/SymbolMap":
                continue
            zf.write(path, rel)
    digest = hashlib.sha256(vpk.read_bytes()).hexdigest()
    return vpk.stat().st_size, digest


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

    # The POC's own evidence requirement: the boot log sink must survive the linker. It is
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
    else:
        checks.append(C.Check("global-metadata.dat", False, f"missing {metadata}"))
    return checks


def run(player: Path | None = None, vpk: Path | None = None, *, keep_watermark: bool = False) -> bool:
    player = Path(player or C.player_dir())
    vpk = Path(vpk or C.vpk_path())

    if not player.is_dir():
        print(f"[package] player directory not found: {player}")
        return False

    self_path = _find_self(player)
    if self_path is None:
        # Already packaged once: eboot.bin is the patched SELF. Repackaging is a no-op on the
        # binary, so only the VPK is rebuilt (handy when only packaging rules change).
        if (player / "eboot.bin").is_file():
            print(f"[package] no .self left; reusing {player / 'eboot.bin'}")
            size, digest = make_vpk(player, vpk)
            print(f"[package] {vpk} ({size:,} B) sha256={digest[:16]}…")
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

    size, digest = make_vpk(player, vpk)
    print(f"[package] {vpk} ({size:,} B) sha256={digest[:16]}…")

    ok = C.report(verify_player(player))
    return ok


if __name__ == "__main__":
    raise SystemExit(0 if run() else 1)
