# Testing and device runs

The Vita cannot be attached to a debugger, so every claim is judged by evidence: a log, a dump, and
a repeatable route. Device cycles are the scarce resource — design each session to check several
things, but change one variable per build.

## Profiles

| Build | Command | What it carries |
|---|---|---|
| release | `python3 build.py code && python3 build.py project && tools/build-host.sh` | error-only `log.txt`; what ships |
| dev | `MS_PROFILE=dev python3 build.py code && MS_PROFILE=dev python3 build.py project && MS_PROFILE=dev tools/build-host.sh` | full `log.txt`: heartbeat, scene summaries, `perf:` ring, `slow frame` lines |

Run the **whole chain** in one profile: `code` compiles the diagnostics and `build` packages the
same project. `package` enforces it (release: diagnostics absent; dev: perf ring present). A dev
build is a normal player plus diagnostics; a Development player is a separate opt-in
(`MS_DEV_PLAYER=1`) and is not usable for evidence here — it crashed on launch on this toolchain.
Use the dev profile for perf/memory evidence, and a release build for the soak that certifies the
shipped artifact.

The device writes everything to `ux0:data/MonsterSanctuary/`: `log.txt`, `saves/` (including
`Input1.xml`), and a `.psp2dmp` after a crash. A release build captures nothing else.

## Installing a build

1. Install the VPK with VitaShell FTP (port 1337) or vitacompanion (1338).
2. Launch from the bubble.
3. When the session ends, copy `ux0:data/MonsterSanctuary/{log.txt,saves/}` (plus any
   `*.psp2dmp`) into the run directory.

There is no way to use VitaShell while the game is running, so anything the game must read from
`ux0:data/` has to be placed **before** launch.

### Testing the release artifacts

The release is a shell VPK plus a data patch, not the self-contained VPK. To test what players get:

1. `python3 build.py patch`; then run `apply-patch.sh` (Linux/macOS) or `APPLY_PATCH.bat` (Windows)
   from `out/builds/ms-<ver>-vita-patch/`. It finds the game, verifies every file against the pinned
   build and writes `MSVT00001.zip` with `Media/` inside.
2. Install `out/builds/msvita-<ver>.vpk`. **Do not launch it** — no data yet.
3. Copy `MSVT00001.zip` to the Vita; open it in VitaShell and extract the `Media` folder into
   `ux0:app/MSVT00001/`, ending at `ux0:app/MSVT00001/Media/`.
4. Launch. A partial extraction leaves stale files: delete `ux0:app/MSVT00001/Media` and extract again.
   The private `msvita-<ver>-all-in-one.vpk` is equivalent for local testing but is never published.

## Evidence protocol

One directory per session, created by the tool so the identity cannot drift:

```bash
python3 tools/ms/runlog.py new --label soak --route "title -> save -> North1 -> North2 -> battles" \
    --tester "<name>"
# play; copy the device files into the printed directory
python3 tools/ms/runlog.py close ../../archive/runs/2026-11-25-soak --result pass
python3 tools/ms/runlog.py check --all
```

`new` writes `run.json` (date, profile, VPK name/size/sha256, the build manifest, route, tester,
result) and `notes.md` (expected/observed). `close` refuses `pass` without a `log.txt` (or an
explicit `device-report.txt`) and records the evidence files present. `check` re-validates every
recorded run; directories without `run.json` are legacy evidence and are skipped.

Rules:

- Never edit a captured log; write observations in `notes.md`.
- One directory per session, dated label — no shared run counter.
- Evidence lives in `../archive/runs/` (local-only; never committed or published).
- A release candidate's record must include the VPK sha256 and the full log.

## Regression suite

Run after any change touching boot, input, scenes, rendering, audio, memory or packaging.
**M** = minimum for a change of that kind.

### Boot and title (**M**)

- [ ] Fresh install boots without a dump; splash → title renders.
- [ ] Release `log.txt` holds the boot ident line and no errors (dev: heartbeat, `perf:`).
- [ ] Title colours and framing match the baseline.

### Input (**M**)

- [ ] Left stick and D-pad navigate; Cross confirms, Circle cancels; Start/Select open their menus.
- [ ] Every options value row changes with Cross (including **Advanced Game Modes**); pad
      Left/Right changes a selected value in place and still pages inventory/journal/status.
- [ ] Options → Input: button and stick-direction rebinds take effect, show the new element, undo,
      defaults and unassign behave, and the bindings survive a reboot.
- [ ] Breaking a breakable wall plays slow motion and returns to normal speed within half a second.
- [ ] Touch hovers/taps in the title and menus; the pad still works; no pointer is drawn.

### New Game chain (**M**)

- [ ] New Game → slot → character sprite → the name-entry letter grid opens (no Text Input
      prompt) → confirm → `MountainPath_Intro`.
- [ ] Both intro cutscenes play; familiar choice; the world loads into `MountainPath_North1`.
- [ ] Walk/jump/interact; a wild battle starts and completes.

### Scene transitions (**M**)

- [ ] `MountainPath_North1` ↔ `North2` both directions; `North2` → `Center2`.
- [ ] No `Scene '…' couldn't be loaded`, no black `ChangingScene` state, no visible load hitch.
- [ ] On a release build: walk one route through every region.

### Menus and battles (**M**)

- [ ] Every pause-menu page opens without OOM.
- [ ] **Switch** in battle opens the switch screen, cancels with Circle, swaps with Cross; a faint
      shows the forced backup selection and it accepts input.
- [ ] After a battle the pre-combat overlay is gone (renderer count returns to baseline) and no BGM
      layers.

### Persistence (**M**)

- [ ] In-game save creates the file + `Backup/`; relaunch restores the scene.
- [ ] Resolution/volume/language/bindings survive a cold boot.
- [ ] No `InitSavegames`/`Fallback Savegame`/`options save/load failed` lines.

### Graphics / audio (**M** for those areas)

- [ ] Text, sprites, backgrounds and hover pulse match the baseline; no transparent-square
      artifacts, sticky darkness or seams at 480×272 and 960×544.
- [ ] Title music, menu SFX, level BGM and the combat hand-off all play; no `Cannot create
      FMOD::Sound` loop.

### Console shell

- [ ] No Exit item in the title menu; leaving is PS button → *Close Application*; relaunch works.
- [ ] LiveArea icon/title/background/startup are custom.
- [ ] Every social item opens its QR popup; the code scans to the matching URL; **Open in browser**
      and **Back** behave.

## Soak

Baseline 8 minutes; the release gate is **15 minutes**:

- Start from New Game or a `MountainPath_North1` save.
- Walk North1 ↔ North2 twice, enter Center2, start/finish three battles, open every pause-menu page,
  save once, return to the title if possible.
- Pass: no crash/dump; managed heap bounded; native `alloc`/`reserved` plateau after warmup; no
  upward `dt` trend; no missing-scene errors.
- Keep the full dev log: the `perf:`/`alive` lines are the memory and frame-time evidence.

## Performance gate

This gate is about **stability**, not one fast frame:

- No upward trend in p50/p95 across the soak (compare the first and last two minutes).
- p95 ≤ 33 ms gameplay, ≤ 16.7 ms menus, or a documented re-baseline.
- No frame > 100 ms outside a scene load/unload.
- No OOM; after warmup, `alloc`/`reserved` drift is bounded and explained.
- No audio dropouts correlated with GC/unload.
- **GUI-persistence check:** with everything closed, open each menu once and fight one battle; the
  active-renderer count must return to baseline. A screen that stays active was closed visually only.
- Measure with the frame cap off or the CPU underclocked: at 60 fps a 2–3 ms step hides under
  16.7 ms.
- For a torch-heavy step, the dev build's torch probe shows FPS/ms, torch/glow counts and live
  particles. `base`/`noparticles`/`norender`/`nocull`/`nocap` isolate the remaining costs. Controls
  and log format are in [debug-notes.md](debug-notes.md#torch--dark-room-probe-dev-profile-only).

## Failure triage

| Symptom | First checks |
|---|---|
| Black screen but music plays | scene lines, `Scene '…' couldn't be loaded`, fade/overlay state |
| Crash / dump | `python3 tools/ms/crash.py <dump>` (see [debug-notes.md](debug-notes.md)) |
| OOM | last `heap=`/`alloc=`, `memory:` lines, `psp2_get_mem`/`GC_expand_hp_inner` |
| Input dead | `shim initialised`, null `InputManager`/`ButtonView` lines, input mapping table |
| No audio | `Cannot create FMOD::Sound`, packed clip formats, encoder check |
| Save failure | save path patch, `BinaryFormatter` options, `saves/` contents |
| Visual regression | texture formats in the packed player, shader errors at build, baseline frame |

After a crash, always run `crash.py` before reading the whole log.

## Release gate

1. Clean build from an empty `Library/` cache; `doctor` green; `package` gates green.
2. Fresh install of the **release artifacts** (shell VPK + patch); boot/title; input; New Game; both
   intros; familiar; North1.
3. Full scene route (every region, doors, teleporters, cutscenes, battles).
4. Save/load, options and bindings across a cold boot.
5. PS-button exit and relaunch; touch; LiveArea assets; QR popups.
6. 15-minute soak with the performance gate.
7. No unexplained log lines, no dump; VPK sha256 recorded in the run record.
