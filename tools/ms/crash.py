#!/usr/bin/env python3
"""Post-mortem analysis for PS Vita .psp2dmp core dumps.

The Vita writes Sony's own ELF-core notes (not Linux NT_PRSTATUS), so gdb/generic
core tools cannot read the registers. This script parses the notes directly, finds
the crashed thread, resolves PC/LR through the IL2CPP link map, and (when the
VitaSDK tools are available) disassembles around the fault.

Usage:
    python3 tools/ms/crash.py                 # newest log/*.psp2dmp
    python3 tools/ms/crash.py log/foo.psp2dmp
    python3 tools/ms/crash.py --no-symbols log/foo.psp2dmp
    python3 tools/ms/crash.py --map <map> --elf <elf> log/foo.psp2dmp

The IL2CPP map/ELF are auto-detected by matching the dump's LIBIL2CPP_PRX code
segment size against the IL2CPP ELF's RX LOAD segment. That matters when an old
dump and a newer build coexist in work/: the wrong map silently resolves every
symbol to the wrong function.
"""

from __future__ import annotations

import argparse
import gzip
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import zlib
from bisect import bisect_right
from dataclasses import dataclass, field
from pathlib import Path

# --- psp2dmp note layouts (Sony SceCoredump) ---------------------------------

THREAD_INFO_HEADER = 8
THREAD_INFO_UID = 4
THREAD_INFO_NAME = 8
THREAD_INFO_STATUS = 0x30
THREAD_INFO_STOP = 0x74
THREAD_INFO_PC = 0x9C

THREAD_REG_HEADER = 8
THREAD_REG_TID = 4
THREAD_REG_GPR = 8
THREAD_REG_CPSR = 0x48
THREAD_REG_IFSR = 0x168
THREAD_REG_IFAR = 0x16C
THREAD_REG_DFSR = 0x170
THREAD_REG_DFAR = 0x174

MODULE_HEADER = 8
MODULE_ENTRY = 0x50
MODULE_UID = 0x04
MODULE_NAME = 0x24
MODULE_NUM_SEGS = 0x4C
MODULE_FOOTER = 0x10
MODULE_SEG = 0x14
SEG_ATTR = 0x04
SEG_START = 0x08
SEG_SIZE = 0x0C

SEG_ATTR_R = 4
SEG_ATTR_RX = 5
SEG_ATTR_RW = 6

STOP_REASONS = {
    0x00000: "No reason",
    0x10001: "Suspend process",
    0x10002: "Suspend thread",
    0x10003: "Application is suspended",
    0x10004: "AppMgr detected hung",
    0x10005: "Spontaneous exit",
    0x10006: "Stack overflow",
    0x10007: "Syscall error: illegal context",
    0x10008: "Syscall error: critical usage",
    0x10009: "Syscall error: illegal number",
    0x20001: "Hardware watchpoint",
    0x20002: "Software watchpoint",
    0x20003: "Hardware breakpoint",
    0x20004: "Software breakpoint",
    0x20005: "Startup failed",
    0x20006: "PRX stop init",
    0x20007: "DTrace breakpoint",
    0x30002: "Undefined instruction exception",
    0x30003: "Prefetch abort exception",
    0x30004: "Data abort exception",
    0x40001: "FPU exception (VFP)",
    0x40002: "FPU exception (NEON)",
    0x60080: "Integer division by zero",
    0x70000: "GPU exception",
}

STATUSES = {
    0x01: "Running",
    0x02: "Ready",
    0x04: "Standby",
    0x08: "Waiting",
    0x10: "Dormant",
    0x20: "Deleted",
    0x40: "Dead",
    0x80: "Stagnant",
}


def u16(buf: bytes, off: int) -> int:
    return struct.unpack_from("<H", buf, off)[0]


def u32(buf: bytes, off: int) -> int:
    return struct.unpack_from("<I", buf, off)[0]


def cstr(buf: bytes, off: int) -> str:
    end = buf.find(b"\0", off)
    if end < 0:
        end = len(buf)
    return buf[off:end].decode("latin1", "replace")


def stop_reason(code: int) -> str:
    if 0x80000 <= code <= 0x800FF:
        return "Unrecoverable error"
    return STOP_REASONS.get(code, "Unknown")


def attr_name(attr: int) -> str:
    return {SEG_ATTR_R: "R", SEG_ATTR_RX: "RX", SEG_ATTR_RW: "RW"}.get(attr, "?")


# --- core parsing ------------------------------------------------------------


@dataclass
class Segment:
    num: int
    attr: int
    start: int
    size: int


@dataclass
class Module:
    uid: int
    name: str
    segments: list[Segment] = field(default_factory=list)

    def rx(self) -> Segment | None:
        for seg in self.segments:
            if seg.attr == SEG_ATTR_RX:
                return seg
        return None


@dataclass
class Thread:
    index: int
    uid: int
    name: str
    status: int
    stop: int
    pc: int
    gpr: list[int] | None = None
    cpsr: int = 0
    ifsr: int = 0
    ifar: int = 0
    dfsr: int = 0
    dfar: int = 0


@dataclass
class LoadSegment:
    vaddr: int
    data: bytes
    flags: int


def read_core(path: Path) -> tuple[dict[str, bytes], list[LoadSegment], bool]:
    """Read a core; return (notes, loads, truncated).

    When the Vita reports "core dump failed" it may leave only the first 16 KB of
    the gzip stream in a `.psp2dmp.tmp`. gzip.decompress needs the end-of-stream
    marker, so fall back to a zlib stream that yields the intact prefix.
    """
    raw = path.read_bytes()
    truncated = False
    if raw[:2] == b"\x1f\x8b":
        try:
            data = gzip.decompress(raw)
        except (EOFError, zlib.error):
            data = zlib.decompressobj(16 + zlib.MAX_WBITS).decompress(raw)
            truncated = True
    else:
        data = raw
    if data[:4] != b"\x7fELF" or data[4] != 1 or data[5] != 1:
        raise ValueError(f"{path}: not a 32-bit little-endian ELF core")

    e_phoff = u32(data, 0x1C)
    e_phentsize = u16(data, 0x2A)
    e_phnum = u16(data, 0x2C)

    notes: dict[str, bytes] = {}
    loads: list[LoadSegment] = []
    for i in range(e_phnum):
        off = e_phoff + i * e_phentsize
        p_type, p_offset, p_vaddr, _p_paddr, p_filesz, _p_memsz, p_flags, _align = struct.unpack_from(
            "<8I", data, off
        )
        if p_type == 4:  # PT_NOTE
            seg = data[p_offset:p_offset + p_filesz]
            n = 0
            while n + 12 <= len(seg):
                namesz, descsz, _ntype = struct.unpack_from("<3I", seg, n)
                n += 12
                name = cstr(seg, n) if namesz else ""
                n += (namesz + 3) & ~3
                desc = seg[n:n + descsz]
                n += (descsz + 3) & ~3
                notes[name] = desc
        elif p_type == 1:  # PT_LOAD
            loads.append(LoadSegment(p_vaddr, data[p_offset:p_offset + p_filesz], p_flags))

    _recover_orphan_notes(data, notes)
    return notes, loads, truncated


# Notes the analysis actually uses. A dump written while the process was dying can lose part of
# its program-header table: run 50's core had the MODULE_INFO note bytes in the file but no
# phdr pointing at them, so the loader names could not be read. The note records keep their own
# header (namesz, descsz, type) in front of the name, so they can be found by scanning.
_NOTE_NAMES = (
    "MODULE_INFO", "THREAD_INFO", "THREAD_REG_INFO", "STACK_INFO", "PROCESS_INFO",
    "SYSTEM_INFO", "APP_INFO", "TTY_INFO", "TTY_INFO2", "COREFILE_INFO",
)


def _recover_orphan_notes(data: bytes, notes: dict[str, bytes]) -> None:
    for name in _NOTE_NAMES:
        if name in notes:
            continue
        marker = name.encode("ascii") + b"\0"
        pos = 0
        while True:
            i = data.find(marker, pos)
            if i < 0:
                break
            pos = i + 1
            header = i - 12
            if header < 0:
                continue
            namesz, descsz, _ntype = struct.unpack_from("<3I", data, header)
            # Sony stores the name size padded up to a 4-byte boundary; accept both forms.
            if namesz < len(marker) or namesz > len(marker) + 4:
                continue
            if descsz == 0 or i + namesz >= len(data):
                continue
            # A truncated core can cut a note description short. Keep the bytes we have;
            # parse_threads/parse_stack_usage stop at the first incomplete record.
            notes[name] = data[i + namesz:i + namesz + descsz]
            break


def parse_modules(note: bytes) -> list[Module]:
    count = u32(note, 4)
    off = MODULE_HEADER
    mods: list[Module] = []
    for _ in range(count):
        if off + MODULE_ENTRY > len(note):
            break
        uid = u32(note, off + MODULE_UID)
        name = cstr(note, off + MODULE_NAME)
        nseg = u32(note, off + MODULE_NUM_SEGS)
        off += MODULE_ENTRY

        segs: list[Segment] = []
        for s in range(nseg):
            so = off + s * MODULE_SEG
            if so + MODULE_SEG > len(note):
                break
            segs.append(Segment(s + 1, u32(note, so + SEG_ATTR), u32(note, so + SEG_START), u32(note, so + SEG_SIZE)))
        off += nseg * MODULE_SEG + MODULE_FOOTER
        mods.append(Module(uid, name, segs))
    return mods


def parse_threads(thread_note: bytes, reg_note: bytes | None) -> list[Thread]:
    count = u32(thread_note, 4)
    off = THREAD_INFO_HEADER
    threads: list[Thread] = []
    for i in range(count):
        if off + 4 > len(thread_note):
            break
        size = u32(thread_note, off)
        if size == 0 or off + size > len(thread_note):
            break
        rec = thread_note[off:off + size]
        threads.append(
            Thread(
                index=i,
                uid=u32(rec, THREAD_INFO_UID),
                name=cstr(rec, THREAD_INFO_NAME),
                status=u16(rec, THREAD_INFO_STATUS),
                stop=u32(rec, THREAD_INFO_STOP),
                pc=u32(rec, THREAD_INFO_PC),
            )
        )
        off += size

    if not reg_note:
        return threads

    by_id = {t.uid: t for t in threads}
    count = u32(reg_note, 4)
    off = THREAD_REG_HEADER
    for _ in range(count):
        if off + 4 > len(reg_note):
            break
        size = u32(reg_note, off)
        if size == 0 or off + size > len(reg_note):
            break
        rec = reg_note[off:off + size]
        tid = u32(rec, THREAD_REG_TID)
        t = by_id.get(tid)
        if t:
            t.gpr = [u32(rec, THREAD_REG_GPR + 4 * j) for j in range(16)]
            if len(rec) >= THREAD_REG_DFAR + 4:
                t.cpsr = u32(rec, THREAD_REG_CPSR)
                t.ifsr = u32(rec, THREAD_REG_IFSR)
                t.ifar = u32(rec, THREAD_REG_IFAR)
                t.dfsr = u32(rec, THREAD_REG_DFSR)
                t.dfar = u32(rec, THREAD_REG_DFAR)
        off += size
    return threads


def parse_stack_usage(note: bytes | None) -> dict[int, tuple[int, int]]:
    if not note:
        return {}
    count = u32(note, 4)
    off = 8
    out: dict[int, tuple[int, int]] = {}
    for _ in range(count):
        if off + 16 > len(note):
            break
        off += 4
        tid = u32(note, off)
        out[tid] = (u32(note, off + 4), u32(note, off + 8))
        off += 12
    return out


def parse_tty(notes: dict[str, bytes]) -> str:
    for key in ("TTY_INFO", "TTY_INFO2"):
        data = notes.get(key)
        if not data or len(data) < 12:
            continue
        length = u32(data, 8)
        if 12 + length > len(data):
            length = len(data) - 12
        text = data[12:12 + length].decode("latin1", "replace").rstrip("\0")
        if text.strip():
            return text
    return ""


# --- modules / symbols -------------------------------------------------------


def find_module(modules: list[Module], addr: int) -> tuple[Module, Segment] | None:
    best = None
    for mod in modules:
        for seg in mod.segments:
            if seg.start <= addr < seg.start + seg.size:
                if best is None or seg.attr == SEG_ATTR_RX:
                    best = (mod, seg)
    return best


def read_mem(loads: list[LoadSegment], addr: int, size: int) -> bytes:
    for seg in loads:
        if seg.vaddr <= addr and addr + size <= seg.vaddr + len(seg.data):
            off = addr - seg.vaddr
            return seg.data[off:off + size]
    return b""


@dataclass
class Symbol:
    start: int
    size: int
    name: str
    thumb: bool


class SymbolTable:
    """Minimal reader for the IL2CPP linker map (`Il2CppAssemblies.map`)."""

    def __init__(self, path: Path):
        text_start = text_end = None
        raw: list[Symbol] = []
        with path.open("r", errors="replace") as fh:
            for line in fh:
                # Keep the rest of the line as the symbol name: C++ names contain spaces
                # (e.g. `dynamic_array<Il2CppObject*, 4u>*`), so parts[-1] truncates them.
                parts = line.split(None, 3)
                if len(parts) < 4 or not re.fullmatch(r"[0-9a-fA-F]{8}", parts[0]):
                    continue
                try:
                    addr = int(parts[0], 16)
                    size = int(parts[1], 16)
                except ValueError:
                    continue
                name = parts[3].strip()
                if name == ".text" and (text_start is None or size > text_end - text_start):
                    # The first .text line is the top-level output section; object-file
                    # .text lines follow with small sizes and must not shrink the range.
                    text_start, text_end = addr, addr + size
                raw.append(Symbol(addr & ~1, size, name, bool(addr & 1)))

        if text_start is not None and text_end is not None:
            raw = [s for s in raw if text_start <= s.start < text_end]
        raw.sort(key=lambda s: s.start)
        self.entries = raw
        self.starts = [s.start for s in raw]
        self.text_start = text_start
        self.text_end = text_end

    def resolve(self, addr: int) -> tuple[Symbol, int] | None:
        if not self.entries:
            return None
        if self.text_start is not None and not (self.text_start <= addr < self.text_end):
            return None

        i = bisect_right(self.starts, addr) - 1
        if i < 0:
            return None

        best: Symbol | None = None
        for j in range(max(0, i - 4), min(len(self.entries), i + 2)):
            sym = self.entries[j]
            if sym.size and sym.start <= addr < sym.start + sym.size:
                if best is None or sym.size < best.size:
                    best = sym
        if best is not None:
            return best, addr - best.start

        # Zero-sized symbols: use the nearest preceding entry.
        sym = self.entries[i]
        return sym, addr - sym.start


# --- ELF / SELF extraction ---------------------------------------------------


def valid_elf_header(data: bytes, off: int) -> bool:
    if off + 0x34 > len(data) or data[off:off + 4] != b"\x7fELF":
        return False
    if data[off + 4] != 1 or data[off + 5] != 1:
        return False
    if u16(data, off + 0x12) != 40:  # EM_ARM
        return False
    e_phoff = u32(data, off + 0x1C)
    e_phentsize = u16(data, off + 0x2A)
    e_phnum = u16(data, off + 0x2C)
    return e_phentsize == 32 and 1 <= e_phnum <= 32 and e_phoff + e_phnum * e_phentsize <= len(data)


def find_elf_offset(data: bytes) -> int | None:
    if data[:4] == b"\x7fELF":
        return 0
    if data[:4] == b"SCE\0":
        # SCE header: u32 at 0x10 is the header length; the embedded ELF follows it.
        off = u32(data, 0x10)
        if off and off + 4 <= len(data) and valid_elf_header(data, off):
            return off

    # Fallback: choose the last valid ELF candidate (the SCE header also contains
    # a decoy ELF header at 0xa0 on some files).
    best = None
    pos = data.find(b"\x7fELF")
    while pos >= 0:
        if valid_elf_header(data, pos):
            best = pos
        pos = data.find(b"\x7fELF", pos + 1)
    return best


def elf_rx_info(path: Path) -> tuple[int, int] | None:
    """Return (p_memsz, p_vaddr) of the first executable PT_LOAD."""
    with path.open("rb") as fh:
        head = fh.read(0x4000)
    off = find_elf_offset(head)
    if off is None:
        return None
    e_phoff = u32(head, off + 0x1C)
    e_phentsize = u16(head, off + 0x2A)
    e_phnum = u16(head, off + 0x2C)
    end = off + e_phoff + e_phnum * e_phentsize
    if end > len(head):
        with path.open("rb") as fh:
            head = fh.read(end)
    for n in range(e_phnum):
        o = off + e_phoff + n * e_phentsize
        p_type, _p_offset, p_vaddr, _p_paddr, _p_filesz, p_memsz, p_flags, _align = struct.unpack_from(
            "<8I", head, o
        )
        if p_type == 1 and (p_flags & 1):
            return p_memsz, p_vaddr
    return None


def extract_elf(path: Path, cache_dir: Path) -> Path | None:
    data = path.read_bytes()
    off = find_elf_offset(data)
    if off is None:
        return None
    if off == 0:
        return path
    cache_dir.mkdir(parents=True, exist_ok=True)
    out = cache_dir / f"{path.stem}-{path.stat().st_size:x}.elf"
    if not out.is_file() or out.stat().st_size != len(data) - off:
        out.write_bytes(data[off:])
    return out


# --- workspace / build matching ---------------------------------------------


def workspace_root() -> Path:
    env = os.environ.get("MS_WORKSPACE")
    if env:
        return Path(env)
    here = Path(__file__).resolve()
    for parent in here.parents:
        if (parent / "work").is_dir() and (parent / "builds").is_dir():
            return parent
    return Path.cwd()


def find_dump(root: Path) -> Path | None:
    dumps = list(root.glob("log/**/*.psp2dmp")) + list(root.glob("log/**/*.psp2dmp.tmp"))
    return max(dumps, key=lambda p: p.stat().st_mtime) if dumps else None


def find_matching_build(root: Path, module: Module) -> tuple[Path, Path] | None:
    """Pick the Il2CppAssemblies map whose ELF RX size matches the dump's module."""
    rx = module.rx()
    if rx is None:
        return None

    candidates: list[tuple[float, Path, Path]] = []
    for map_path in root.glob("work/**/linkresult_*/Il2CppAssemblies.map"):
        prx = map_path.with_name("Il2CppAssemblies.suprx")
        if not prx.is_file():
            continue
        info = elf_rx_info(prx)
        if info and info[0] == rx.size:
            candidates.append((map_path.stat().st_mtime, map_path, prx))
    if candidates:
        _mtime, map_path, prx = max(candidates, key=lambda item: item[0])
        return map_path, prx

    # No exact size match: fall back to the newest map, but say so.
    maps = list(root.glob("work/**/linkresult_*/Il2CppAssemblies.map"))
    if not maps:
        return None
    map_path = max(maps, key=lambda p: p.stat().st_mtime)
    prx = map_path.with_name("Il2CppAssemblies.suprx")
    return (map_path, prx) if prx.is_file() else None


# --- host tools --------------------------------------------------------------


def find_tool(name: str) -> list[str] | None:
    direct = shutil.which(name)
    if direct:
        return [direct]

    candidates = []
    if os.environ.get("VITASDK"):
        candidates.append(Path(os.environ["VITASDK"]) / "bin" / name)
    candidates.append(Path("/usr/local/vitasdk/bin") / name)

    for candidate in candidates:
        if candidate.is_file() and os.access(candidate, os.X_OK):
            return [str(candidate)]

    if shutil.which("flatpak-spawn"):
        for candidate in candidates:
            probe = subprocess.run(
                ["flatpak-spawn", "--host", "test", "-x", str(candidate)],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )
            if probe.returncode == 0:
                return ["flatpak-spawn", "--host", str(candidate)]
    return None


def disassemble(elf: Path | None, addr: int, thumb: bool) -> list[str]:
    tool = find_tool("arm-vita-eabi-objdump")
    if not tool or not elf:
        return []
    start = max(0, addr - 0x20)
    end = addr + 0x40
    cmd = tool + [
        "-d",
        f"--start-address=0x{start:x}",
        f"--stop-address=0x{end:x}",
    ]
    if thumb:
        cmd.append("-Mforce-thumb")
    cmd.append(str(elf))
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True)
    except OSError:
        return []
    if proc.returncode != 0:
        return []
    lines = []
    for line in proc.stdout.splitlines():
        if "Disassembly of section" in line or "is out of bounds" in line or "file format" in line:
            continue
        if line.strip():
            lines.append(line)
    return lines


# --- reporting ---------------------------------------------------------------


def fmt_symbol(sym: tuple[Symbol, int] | None) -> str:
    if sym is None:
        return ""
    entry, off = sym
    return f"  => {entry.name}" + (f"+0x{off:x}" if off else "")


def describe_addr(
    addr: int,
    modules: list[Module],
    symbols: SymbolTable | None,
    symbol_module: str,
    link_base: int,
) -> str:
    found = find_module(modules, addr)
    if found is None:
        return f"0x{addr:08x}  (no loaded module)"
    mod, seg = found
    target = addr & ~1 if seg.attr == SEG_ATTR_RX else addr
    off = target - seg.start
    text = f"0x{addr:08x}  {mod.name}@{seg.num}({attr_name(seg.attr)})+0x{off:x}"
    if symbols is not None and mod.name == symbol_module and seg.attr == SEG_ATTR_RX:
        text += fmt_symbol(symbols.resolve(link_base + off))
    return text


def fmt_hex(value: int) -> str:
    return f"0x{value:08x}"


def print_thread_table(threads: list[Thread]) -> None:
    print("THREADS")
    print(f"  {'#':>2}  {'name':32s} {'status':10s} {'stop':10s}  pc")
    for t in threads:
        marker = ">>>" if t.stop else "   "
        print(
            f"{marker} {t.index:2d}  {t.name[:32]:32s} "
            f"{STATUSES.get(t.status, f'0x{t.status:x}'):10s} "
            f"{stop_reason(t.stop):24s} {fmt_hex(t.pc)}"
        )


def print_disasm(title: str, addr: int, thumb: bool, elf: Path | None) -> None:
    lines = disassemble(elf, addr, thumb)
    if not lines:
        return
    print(f"\n{title} (0x{addr:x}):")
    for line in lines:
        m = re.match(r"\s*([0-9a-fA-F]+):", line)
        marker = ">>> " if m and int(m.group(1), 16) == addr else "    "
        print(marker + line)


def print_tty(text: str, lines: int) -> None:
    if not text.strip():
        return
    raw = text.splitlines()[-lines:]
    print("\nTTY (tail):")
    previous = None
    count = 0
    for line in raw:
        if line == previous:
            count += 1
            continue
        if previous is not None:
            print(f"  {previous}" + (f"   (x{count})" if count > 1 else ""))
        previous = line
        count = 1
    if previous is not None:
        print(f"  {previous}" + (f"   (x{count})" if count > 1 else ""))


def main() -> int:
    parser = argparse.ArgumentParser(description="Parse a PS Vita .psp2dmp core dump.")
    parser.add_argument("dump", nargs="?", help="core dump path (default: newest log/*.psp2dmp)")
    parser.add_argument("--map", help="Il2CppAssemblies.map (default: auto-match the dump)")
    parser.add_argument("--elf", help="ELF for disassembly (default: extract from the matching .suprx)")
    parser.add_argument("--module", default="LIBIL2CPP_PRX", help="module the map belongs to")
    parser.add_argument("--assume-base", type=lambda s: int(s, 0), metavar="ADDR",
                        help="for a truncated core with no MODULE_INFO: assume the module's RX "
                             "base is ADDR (e.g. 0x83b00000); symbol names are then tentative")
    parser.add_argument("--no-symbols", action="store_true", help="skip map/symbol/disassembly")
    parser.add_argument("--no-disasm", action="store_true", help="skip objdump")
    parser.add_argument("--no-stack", action="store_true", help="skip stack scan")
    parser.add_argument("--all-modules", action="store_true", help="print every loaded module")
    parser.add_argument("--tty-lines", type=int, default=20)
    args = parser.parse_args()

    root = workspace_root()
    dump = Path(args.dump) if args.dump else find_dump(root)
    if not dump or not dump.is_file():
        print(f"error: no dump found (looked in {root / 'log'})", file=sys.stderr)
        return 2

    notes, loads, truncated = read_core(dump)
    modules = parse_modules(notes["MODULE_INFO"]) if "MODULE_INFO" in notes else []
    prx: Path | None = None
    threads = parse_threads(notes["THREAD_INFO"], notes.get("THREAD_REG_INFO")) if "THREAD_INFO" in notes else []
    stack_usage = parse_stack_usage(notes.get("STACK_INFO"))
    tty = parse_tty(notes)

    print(f"DUMP: {dump}")
    print(f"NOTE: the address in the .psp2dmp filename is not the crash PC; THREAD_REG_INFO has it.")
    if truncated:
        print("WARNING: truncated gzip core; salvageable notes kept, but MODULE_INFO/TTY_INFO "
              "are usually missing")
    if not modules and threads:
        print("WARNING: no MODULE_INFO note; addresses are raw unless --assume-base is given")
        if args.assume_base is not None:
            maps = list(root.glob("work/**/linkresult_*/Il2CppAssemblies.map"))
            if maps:
                chosen = max(maps, key=lambda p: p.stat().st_mtime)
                prx = chosen.with_name("Il2CppAssemblies.suprx")
                info = elf_rx_info(prx) if prx.is_file() else None
                if info:
                    modules = [Module(0, args.module,
                                      [Segment(1, SEG_ATTR_RX, args.assume_base, info[0])])]
                    print(f"WARNING: assumed {args.module} RX base {fmt_hex(args.assume_base)} "
                          f"(size 0x{info[0]:x}); symbol names are tentative")
    print()

    if not threads:
        print("error: dump has no THREAD_INFO note", file=sys.stderr)
        return 1

    symbol_module = next((m for m in modules if m.name == args.module), None)
    symbols: SymbolTable | None = None
    elf: Path | None = None
    map_path: Path | None = None
    link_base = 0x81000000
    matched = False

    if not args.no_symbols:
        if args.map:
            map_path = Path(args.map)
            prx = Path(args.elf) if args.elf else map_path.with_name("Il2CppAssemblies.suprx")
        else:
            if symbol_module is not None:
                found = find_matching_build(root, symbol_module)
                if found:
                    map_path, prx = found
                    matched = True
                else:
                    prx = Path(args.elf) if args.elf else None
            else:
                prx = Path(args.elf) if args.elf else None

        if map_path and map_path.is_file():
            symbols = SymbolTable(map_path)

        # Always extract the embedded ELF from a SCE/SELF container; objdump cannot
        # read the .suprx directly.
        elf_source = Path(args.elf) if args.elf else prx
        if elf_source and elf_source.is_file():
            elf = extract_elf(elf_source, root / "work" / "crash")
            if elf and elf.is_file():
                info = elf_rx_info(elf)
                if info:
                    link_base = info[1]

        if map_path and map_path.is_file():
            print(f"MAP:  {map_path}" + ("" if matched or args.map else "   (newest fallback)"))
        if elf:
            print(f"ELF:  {elf}")
        if symbols is None and not args.no_symbols:
            print("SYM:  no map found; addresses will be module+offset only")
        print()

    crashed = [t for t in threads if t.stop]
    if not crashed:
        print("No thread has a non-zero stop reason; printing the thread table only.")
        print_thread_table(threads)
        return 0

    for t in crashed:
        print(f"CRASH: [{t.index}] {t.name} <{fmt_hex(t.uid)}>")
        print(f"  stop: {fmt_hex(t.stop)} ({stop_reason(t.stop)})")
        print(f"  status: {fmt_hex(t.status)} ({STATUSES.get(t.status, 'Unknown')})")
        gpr = t.gpr
        if gpr is None:
            print("  registers: not captured")
            print()
            continue

        pc = t.pc
        lr = gpr[14]
        sp = gpr[13]
        print(f"  PC: {describe_addr(pc, modules, symbols, args.module, link_base)}")
        print(f"  LR: {describe_addr(lr, modules, symbols, args.module, link_base)}")
        print(f"  SP: {fmt_hex(sp)}")
        print(f"  CPSR: {fmt_hex(t.cpsr)}  IFSR/IFAR: {fmt_hex(t.ifsr)}/{fmt_hex(t.ifar)}  "
              f"DFSR/DFAR: {fmt_hex(t.dfsr)}/{fmt_hex(t.dfar)}")
        if t.stop == 0x30004:
            print(f"  fault: DFAR {fmt_hex(t.dfar)} (data abort address)")
        elif t.stop == 0x30003:
            print(f"  fault: IFAR {fmt_hex(t.ifar)} (prefetch abort address)")
        if (peak := stack_usage.get(t.uid)):
            print(f"  stack: {peak[1]} / {peak[0]} bytes (current/peak)")

        print("\n  registers:")
        for i, value in enumerate(gpr[:13]):
            print(f"    R{i:<2} {fmt_hex(value)}")
        print(f"    SP  {fmt_hex(sp)}")
        print(f"    LR  {fmt_hex(lr)}")
        print(f"    PC  {fmt_hex(pc)}")

        if not args.no_disasm:
            pc_found = find_module(modules, pc)
            if pc_found and elf and pc_found[0].name == args.module and pc_found[1].attr == SEG_ATTR_RX:
                target = pc & ~1
                map_addr = link_base + (target - pc_found[1].start)
                sym = symbols.resolve(map_addr) if symbols else None
                thumb = bool(sym[0].thumb) if sym else False
                print_disasm("disassembly around PC", map_addr, thumb, elf)
            lr_found = find_module(modules, lr)
            if lr_found and elf and lr_found[0].name == args.module and lr_found[1].attr == SEG_ATTR_RX:
                target = lr & ~1
                map_addr = link_base + (target - lr_found[1].start)
                sym = symbols.resolve(map_addr) if symbols else None
                thumb = bool(sym[0].thumb) if sym else False
                print_disasm("disassembly around LR", map_addr, thumb, elf)

        if not args.no_stack:
            print("\n  stack candidates (RX addresses near SP):")
            seen = set()
            found_any = False
            for i in range(64):
                addr = sp + 4 * i
                raw = read_mem(loads, addr, 4)
                if len(raw) < 4:
                    continue
                value = u32(raw, 0)
                if value in seen:
                    continue
                mod = find_module(modules, value)
                if mod is None or mod[1].attr != SEG_ATTR_RX:
                    continue
                seen.add(value)
                found_any = True
                print(f"    SP+0x{i*4:02x}: {describe_addr(value, modules, symbols, args.module, link_base)}")
                if len(seen) >= 16:
                    break
            if not found_any:
                print("    (no captured stack memory or no RX pointers found)")

        print()

    print_thread_table(threads)

    if args.all_modules:
        print("\nMODULES")
        for mod in modules:
            print(f"  {mod.name:24s} uid={fmt_hex(mod.uid)}")
            for seg in mod.segments:
                print(f"    [{seg.num}] {attr_name(seg.attr):2s} {fmt_hex(seg.start)}+0x{seg.size:x}")

    if tty:
        print_tty(tty, args.tty_lines)

    if symbols is not None:
        print("\nNOTE: IL2CPP can fold identical functions. If the PC symbol looks unrelated,")
        print("      use the LR (caller) and the game IL to identify the intended method.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
