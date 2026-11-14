"""Minimal PE stub generators for the Wine build host.

Two stubs are required and both are injected *inside* the Wine prefix, never into a
shared system directory:

* ``wldap32.dll`` — Wine 11.20 ships no wldap32 builtin, but Unity's
  ``umbraoptimizer64.dll`` imports ``WLDAP32.dll`` ordinal 32, so Unity fails to load
  with ``status c0000135``. The stub is placed app-local next to ``Unity.exe`` and the
  loader is pointed at it with ``WINEDLLOVERRIDES=wldap32=n``.

* ``psp2ctrl.exe`` — Unity's PSP2 postprocessor runs ``psp2ctrl.exe plist``, which hangs
  forever because Target Manager needs the Windows-only FSD kernel driver. The stub
  exits 0 immediately; the original is preserved as ``psp2ctrl.exe.orig``.

Both stubs are byte-for-byte the ones validated during the Phase 0 spike.
"""

from __future__ import annotations

import struct
from pathlib import Path

# --- shared PE layout ---------------------------------------------------------------
CODE_RVA = 0x1000
SECTION_VA = 0x1000
SECTION_RAW = 0x200
IMAGE_SIZE = 0x2000


def _dos_header() -> bytearray:
    dos = bytearray(0x80)
    dos[0:2] = b"MZ"
    struct.pack_into("<I", dos, 0x3C, 0x80)
    return dos


def _section_header() -> bytes:
    return struct.pack(
        "<8sIIIIIIHHI",
        b".text\0\0\0",
        0x200,        # VirtualSize
        SECTION_VA,   # VirtualAddress
        SECTION_RAW,  # SizeOfRawData
        SECTION_RAW,  # PointerToRawData
        0, 0, 0, 0,
        0x60000020,   # CODE | EXECUTE | READ
    )


def build_exit_stub() -> bytes:
    """PE32+ console EXE: ``xor eax,eax; ret`` — process exits with status 0."""
    optional = struct.pack("<H", 0x20B)          # PE32+
    optional += struct.pack("<BB", 14, 0)
    optional += struct.pack("<III", 0x200, 0, 0)
    optional += struct.pack("<II", CODE_RVA, CODE_RVA)  # entry point, base of code
    optional += struct.pack("<Q", 0x140000000)
    optional += struct.pack("<II", 0x1000, SECTION_RAW)
    optional += struct.pack("<HHHHHH", 6, 0, 0, 0, 6, 0)
    optional += struct.pack("<IIII", 0, IMAGE_SIZE, SECTION_RAW, 0)
    optional += struct.pack("<HH", 3, 0)         # subsystem = console
    optional += struct.pack("<QQQQ", 0x100000, 0x1000, 0x100000, 0x1000)
    optional += struct.pack("<II", 0, 16)
    optional += b"\0" * (16 * 8)
    assert len(optional) == 0xF0, len(optional)

    coff = struct.pack("<HHIIIHH", 0x8664, 1, 0, 0, 0, 0xF0, 0x0022)
    headers = (bytes(_dos_header()) + b"PE\0\0" + coff + optional + _section_header())
    headers = headers.ljust(SECTION_RAW, b"\0")

    body = bytearray(SECTION_RAW)
    body[0:3] = b"\x33\xc0\xc3"
    return headers + bytes(body)


def build_wldap32() -> bytes:
    """PE32+ DLL exporting exactly one function: WLDAP32 ordinal 32."""
    export_rva = 0x1020
    addr_funcs_rva = 0x1050
    dll_name_rva = 0x1060

    optional = struct.pack("<H", 0x20B)
    optional += struct.pack("<BB", 14, 0)
    optional += struct.pack("<III", 0x200, 0x200, 0)
    optional += struct.pack("<I", 0)             # no entry point
    optional += struct.pack("<I", CODE_RVA)      # base of code
    optional += struct.pack("<Q", 0x180000000)
    optional += struct.pack("<II", 0x1000, SECTION_RAW)
    optional += struct.pack("<HHHHHH", 6, 0, 0, 0, 6, 0)
    optional += struct.pack("<IIII", 0, IMAGE_SIZE, SECTION_RAW, 0)
    optional += struct.pack("<HH", 3, 0)
    optional += struct.pack("<QQQQ", 0x100000, 0x1000, 0x100000, 0x1000)
    optional += struct.pack("<II", 0, 16)
    optional += struct.pack("<II", export_rva, 40)
    optional += b"\0" * (15 * 8)
    assert len(optional) == 0xF0, len(optional)

    coff = struct.pack("<HHIIIHH", 0x8664, 1, 0, 0, 0, 0xF0, 0x2022)  # DLL | LARGE_ADDRESS_AWARE
    headers = (bytes(_dos_header()) + b"PE\0\0" + coff + optional + _section_header())
    headers = headers.ljust(SECTION_RAW, b"\0")

    body = bytearray(SECTION_RAW)

    def put(rva: int, data: bytes) -> None:
        body[rva - SECTION_VA:rva - SECTION_VA + len(data)] = data

    put(CODE_RVA, b"\x33\xc0\xc3")  # xor eax,eax ; ret

    export = struct.pack(
        "<IIHHIIIIIII",
        0, 0, 0, 0,
        dll_name_rva,
        32,   # Base ordinal
        1,    # NumberOfFunctions
        0,    # NumberOfNames (export by ordinal only)
        addr_funcs_rva,
        0, 0,
    )
    put(export_rva, export)
    put(addr_funcs_rva, struct.pack("<I", CODE_RVA))
    put(dll_name_rva, b"wldap32.dll\0")
    return headers + bytes(body)


def write_if_changed(path: Path, data: bytes) -> bool:
    """Write only when the bytes differ. Returns True when the file changed."""
    path = Path(path)
    if path.is_file() and path.read_bytes() == data:
        return False
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    return True


if __name__ == "__main__":
    import sys
    which = sys.argv[1]
    out = Path(sys.argv[2])
    payload = build_wldap32() if which == "wldap32" else build_exit_stub()
    write_if_changed(out, payload)
    print(f"wrote {out} ({len(payload)} B)")
