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

## Torch / dark-room probe (dev profile only)

Torch-heavy rooms are the largest remaining frame-time step. The dev profile carries
`MS.Vita.TorchTune`, which scans each loaded scene and logs:

```
torch: scan mode=base scene='StrongholdDungeon_East1' torches=10 lit=10 glow=20 bg=0 particles=50
       lao=13 mgr=1 mgrMax=18 glowVisible=1.24x glowTotal=2.31x
```

`glowVisible` is the summed screen-space area of the enabled torch glow sprites divided by the
camera's world area (1.00 = one full screen of overdraw). `mgr` is `DarkRoomLightManager`
(only in dark rooms), `lao` is `LightAffectedObject`. Every `perf:` window carries the active mode
as `tag=torch:<mode>`.

Controls (one action per press, L + R held):

| Chord | Action |
|---|---|
| L + R + Triangle | next mode |
| L + R + Circle | previous mode |
| L + R + Square | overlay on/off (fps/ms + current mode) |

Modes are deliberately small now: `base` (production), `noparticles` (stop every torch
ParticleSystem), `norender` (hide every particle renderer; isolates fill-rate), `nocull` (offscreen
pauser off), and `nocap` (looping cap off). `budget` is accepted as an alias for `base`. Write a
mode name/index into `ux0:data/MonsterSanctuary/torch.txt` before launch to start in it, or use the
chord to A/B in one session. The overlay can be turned off for the cleanest measurement.

Particle census from the exported project: 4,895 `ParticleSystem`s, 4,774 at Unity's default
1,000-particle capacity and 72 at 10,000. Almost all (4,788) use the legacy
`Particles/Alpha Blended` billboard shader. 754 have sub-emitters, 2,243 clamp velocity, 119
trails, 37 collision and 20 trigger modules. The extreme ambient case is `SnowyPeaks`: three
looping snow layers with a combined estimated ~18,000 live particles before their 10,000 caps.
`ParticleLite` pauses only pure-visual systems that are offscreen (renderer enabled, particles
live, no sub-emitters/collision/trigger) and caps looping systems at 1,024 live particles. Both
were validated on device: SnowyPeaks is slightly less dense but much faster. The BlueCave waterfall
is a different shape — four 180/s parent systems with collision and death sub-emitters (Splash /
SplashSmall / Cloud), so neither offscreen culling nor the looping cap touches it. Device evidence:
device evidence attributed ~3.3 ms to sub-emitter spawning (disabling the module took the
waterfall from ~20–22 ms to 16.7 ms); fill-rate and collision were minor. Production keeps the
effect but emits high-volume looping sub-emitter parents at 40% and enables their child module on
1 of 4 frames. For the player's water-crossing splash, `particle_rules` scales the whole
`P *SplashBig/Small` hierarchy to 75% of the earlier child-only cut: parent 25→19 / 18→14, child
30→7 / 20→5. A big crossing is ~152 particles instead of ~250 (first cut) or ~775 (original).
The operator validated exactly this level with the temporary `splash75` tester; the tester was
removed after pinning it.

Torch-room log (`KeeperStronghold_CenterStairwell`, 8 lit torches): `base` p50 ≈24.2 ms,
`noparticles` ≈23.0 ms, but `notorch` ≈16.7 ms. The particle count is not the torch cost; the
three `tk2dBaseSprite.set_color` mesh uploads in `Torch.Update` are. Production applies the same
idea as `noflicker` once per scene from `TorchLite`: flicker speeds/amplitudes are zeroed, colours
become constant and `set_color` early-outs, while the enkindle timer and activation flags keep
working. The `P Ignite` parent that births the three flame layers is emitted at 40%, those birth
bursts are scaled to 50%, and torch systems can cull offscreen despite their sub-emitters; torch
particle work drops roughly fivefold. Monster-owned particle systems are excluded so roaming and
companion creatures keep full effects. An IL guard was tried first but crashed the IL2CPP
converter, so the production fix is runtime-only.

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
