# Debugging: technical notes

Parked knowledge for whoever redesigns the debug system. Facts and hard-won lessons, no design.
The removed diagnostics are recoverable from git history (they were deleted at the 1.0 cleanup).

## What shipped until 1.0

An always-loaded sidecar assembly (`MS.Vita.Boot`) installed by a `RuntimeInitializeOnLoadMethod`
and kept alive by a reference from the Rewired shim's static constructor. It provided:

- a log sink writing `ux0:data/MonsterSanctuary/log.txt` (`Application.logMessageReceivedThreaded`,
  250 ms buffered flush, errors immediate, repeated lines collapsed with `(xN)`); the Vita exposes
  no `Player.log` and the game writes none;
- a 5 s heartbeat (`alive frame=… heap=… alloc=… reserved=…`) and per-scene lines;
- a 300-frame perf ring (`perf: n=300 p50=… p95=… p99=… max=… slow=…`) plus rate-limited
  `slow frame` lines over 50 ms with the game state, scene, heap and the age of the last GC/unload;
- dev-only probes: frame capture to PNG, particle/asset inventory, a scene warp (`L+R+Select`,
  `warp.txt`), on-demand dumps, key-edge proof;
- functional compat that must not be mistaken for diagnostics: slow-motion restore, BGM crossfade
  mirror, GC guard, menu particle cleanup, combat overlay lifecycle.

At 1.0 the release profile keeps an error-only sink; the dev profile keeps the full sink, heartbeat
and perf ring; everything else was deleted.

## Lessons

- **A diagnostic must not change what it measures.** A back-buffer readback for a per-scene PNG cost
  a 1.76 s frame on every area load. Read-only reflection probes shipped; anything that touched
  cameras, quads or materials corrupted the picture.
- **A probe's one-shot gate must never wrap behaviour.** An unused-asset unload lived at the end of a
  once-per-scene probe, so only first visits paid ~1.8 s. Memory operations hang off scene events
  only.
- **Log writes are syscalls on `ux0:`.** `AutoFlush` per line cost ~10 fps when the pad was mashed.
- **Per-line logging is a trap in hot paths.** A per-glyph `Debug.Log` allocated a string 400–600×/s;
  the strip is an IL patch and a metadata gate.
- **Metadata is the honest gate.** IL2CPP keeps string literals (UTF-16) and method names in
  `Media/Metadata/global-metadata.dat`, so package-time checks can prove a class was linked in or a
  string is gone.
- **One profile knob beats several switches.** Overlapping env vars (`dev build`, `dev diag`,
  `guard init`) produced combinations nobody tested; `MS_PROFILE` is passed through `code`, `build`
  and `package`.
- **Guarding every `Awake`/`Start` masks bugs.** The opt-in exception wrappers were removed with the
  rest; the failure they hid (a skipped `Start()`) is better surfaced by a dev player.

## Crash dumps (`.psp2dmp`)

A Vita crash writes `psp2core-<pid>-<addr>-<eboot>.psp2dmp` into the app data directory: a
**gzip-compressed ELF core** with Sony `SceCoredump` notes, not Linux `NT_PRSTATUS`. `gdb -c` finds
no registers; the filename address is not the crash PC. `tools/ms/crash.py` parses it.

```bash
python3 tools/ms/crash.py                 # newest dump under ../archive/runs
python3 tools/ms/crash.py <dump> --no-symbols
python3 tools/ms/crash.py <dump> --assume-base 0x83b00000   # truncated dump salvage
```

The report: crashed thread + all-thread table, stop reason/status, `PC/LR/SP/CPSR`, `IFSR/IFAR`,
`DFSR/DFAR`, module+segment+offset, linker-map symbol, disassembly around PC/LR, RX pointers near SP,
`TTY_INFO` tail.

### Note layout (little-endian, offsets from the note's description/record)

`THREAD_INFO` (8-byte header): record size 0x00, uid 0x04, name 0x08, status 0x30, stop reason 0x74,
PC 0x9C. `THREAD_REG_INFO` (0x178-byte records): r0–r15 0x08, CPSR 0x48, NEON 0x54–0x154,
IFSR/IFAR 0x168/0x16C, DFSR/DFAR 0x170/0x174 (`r13` SP, `r14` LR, `r15` PC). `MODULE_INFO`: uid
0x04, name 0x24, segment count 0x4C, segments from 0x50 (0x14 each: attr 0x04, start 0x08, size 0x0C,
`4=R 5=RX 6=RW`). Stop reasons seen: `0x30003` prefetch abort, `0x30004` data abort (use `DFAR`),
`0x60080` integer divide-by-zero, `0x80xxx` unrecoverable.

### Facts that save time

- **Truncated dump** (Vita says "core dump failed"): a `.psp2dmp.tmp` often holds the first 16 KB.
  `crash.py` falls back to a partial zlib stream and scans for note markers; such a core usually has
  no `MODULE_INFO`, so pass a known IL2CPP RX base with `--assume-base` (the tool warns `WARNING:
  assumed …`; treat as tentative).
- **Incomplete program-header table**: the note bytes may be present without a phdr. `crash.py`
  scans the decompressed image for note names; Sony pads `namesz` to 4 bytes.
- **Symbolizing**: the crash PC is in `LIBIL2CPP_PRX` (runtime base e.g. `0x83b00000`); map/ELF are
  linked at `0x81000000`:
  `map_address = elf_rx_vaddr + (runtime_address − module_rx_start)`. The ELF starts at the SCE
  header length (`u32` at 0x10, often `0x1000`) inside `Il2CppAssemblies.suprx`; there is a decoy ELF
  header at 0xa0. Thumb functions have the low bit set (`addr & ~1`); use `objdump -Mforce-thumb`.
- **IL2CPP folds identical functions**, so the PC symbol can be an alias: read the LR/caller and the
  game IL. (Seen: `get_WorldData` labelled for a shared instruction actually called as `get_map`.)
- **A fault in `psp2_get_mem` / `GC_expand_hp_inner` is OOM, not a bad pointer.** Reconstruct from
  the last heartbeat (`heap=`, `alloc=`, `reserved=`) and the state at crash.
- **Build matching**: `crash.py` matches a dump to a build by the `LIBIL2CPP_PRX` RX segment size vs
  the ELF's first executable `PT_LOAD`; a wrong map silently symbolizes everything wrong. Extracted
  ELFs are cached in `out/work/crash/`.
- System modules have no ELF/map here; they print as `module@segment + offset`. The main executable
  needs `--module … --elf …`.
- Alternatives that read the same notes: `vita-crashdump`, `vita-parse-core`, `psp2_core_parse`.
