# Monster Sanctuary → PS Vita

A port of the owned PC build of **Monster Sanctuary 2.2.2.1** (Unity 2018.4.30f1, Mono) to the
**PlayStation Vita** using Unity’s PS Vita build support. The VPK boots on retail hardware, renders
the title and gameplay, accepts Vita input, plays HEVAG audio, and round-trips saves/options. All
**524 scenes** are packed.

The port is at **1.0 release-candidate** status: console-complete UI/input/touch/LiveArea, accepted
presentation fixes, and stable memory (an 8-minute soak has passed; the 15-minute release soak is
the remaining gate). Work is frozen at the 2026-11-22 scope decision — only final verification and
packaging remain. The plan and release gate are in [`../docs/roadmap.md`](../docs/roadmap.md);
current state in [`../docs/status.md`](../docs/status.md).

## Documentation

The docs live at the workspace root, outside this repository (they describe the workspace, not just
this package):

- [`../docs/README.md`](../docs/README.md) — the index and conventions
- [`../docs/status.md`](../docs/status.md) — current truth, known issues, baseline
- [`../docs/roadmap.md`](../docs/roadmap.md) — 1.0 milestones and release gate
- [`../docs/tasks/1.0.md`](../docs/tasks/1.0.md) — task cards
- [`../docs/build-process.md`](../docs/build-process.md) — stages, host, packaging, knobs
- [`../docs/port-rules.md`](../docs/port-rules.md) — the patch catalogue
- [`../docs/testing.md`](../docs/testing.md) — device-run protocol and regression suite
- [`../docs/blueprint.md`](../docs/blueprint.md) — generalizable Unity → PS Vita playbook
- [`../docs/release-cleanup.md`](../docs/release-cleanup.md) — release candidate identity and the cleanup checklist

## Layout

```text
build.py                 # CLI: doctor, setup, rip, code, project, build, package
tools/ms/
  common.py              # pinned versions/hashes, paths, host + Wine mechanics
  doctor.py              # environment checks (fails loudly, tells you what to run)
  platform_setup.py      # idempotent Wine workarounds (wldap32, psp2ctrl)
  pe_stubs.py            # generated PE stubs for those workarounds
  rip.py                 # AssetRipper 2.0 HTTP driver + rip verification
  code.py                # Cecil rewrites, shim install, reference gates
  pipeline.py            # stage dispatch, scene list
  yaml_rules.py          # quote ' #' scalars Unity would truncate
  texture_rules.py       # force Vita-samplable texture formats
  shader_rules.py        # install authored shaders, remap built-ins
  audio_rules.py         # HEVAG import overrides, preload/streaming
  scene_rules.py         # dropped components, asset→scene cycles
  qr_rules.py            # social-link QR art → scaled Resources textures + popup script
  shim.py                # build the Rewired shim and the boot log sink
  package.py             # .self -> eboot.bin (trial flag) -> VPK
  dist.py                # shell VPK + ownership-gated data patch (release artifacts)
  test_dist.py           # patch-format round trip in seconds, no game copy needed
tools/release/
  apply_patch.py         # the applier that ships to players (stdlib only; format authority)
tools/rewriter/          # Mono.Cecil tool: rename/stub/drop/guard/method ops/resolve
tools/compat/            # RewiredShim (Rewired_Core replacement), VitaBoot (log sink)
tools/unity/BuildPSP2.cs # editor-side PSP2 build entry point (C# 4)
tools/unity/QrPopup.cs   # social QR popup (loose script, MS-110)
```

Generated output lives **outside** this repo, in the staging workspace: `work/` (rips,
generated projects), `builds/` (players, VPKs), `artifacts/` (logs), `log/` (device dumps).

## Host model

| Stage | Runs on |
|---|---|
| `rip`, `code`, `project`, `package` | Linux native |
| `build` | Linux host via **Wine** (`~/.wine-unity2018`) |

Inside the OpenCode Flatpak sandbox, host commands are relayed automatically with
`flatpak-spawn --host`; on the host itself they run directly.

## Usage

```bash
./build-vpk.sh                   # one command: owned game folder -> packaged VPK (+ size/sha256)
./build-vpk.sh --dry-run         # show the resolved plan without running anything

# Or run the stages by hand:
python3 build.py doctor          # verify game, Wine prefix, SDK, stubs, HEVAG encoder, disk
python3 build.py setup           # (re)inject the Wine stubs, idempotently
python3 build.py rip             # AssetRipper export at TargetVersion=2018.2.19f1
python3 build.py code            # rename assemblies + Rewired shim + IL patches + manifest
python3 build.py project         # assemble the buildable project and apply asset rules
tools/build-host.sh              # build the PSP2 player (detached on the host)
tail -f ../artifacts/unity-build-status.txt
python3 build.py package         # eboot.bin + trial-flag patch + VPK
```

`build-host.sh` exists because `flatpak-spawn` children are reaped when the agent’s shell exits: a
build started from the sandbox dies mid-flight and poisons the next run. Start builds through the
wrapper, never with a bare `python3 build.py build` inside the sandbox.

The editor log is discarded (`NUL`) by default: Unity 2018.2 writes one warning *per object* while
packing scenes. Progress comes from `artifacts/unity-build-status.txt`; set
`MS_BUILD_LOG_FILTER=1` for phase lines, or `MS_LOG_FILE=...` for the raw log.

Environment overrides: `MS_GAME`, `MS_WORKSPACE`, `MS_WINE_PREFIX`, `MS_TARGET`, `MS_WORK`,
`MS_BUILDS`, `MS_ARTIFACTS`, `MS_SCENE_MODE` (`poc` = 7 scenes, `all` = 524, `list` = generated
coverage list — use `list` for release builds), `MS_SCENE_REGIONS`, `MS_SCENE_LIMIT` (experiments
only), `MS_SCRIPTING_BACKEND` (`IL2CPP` is the only supported backend), `MS_TEXTURE_MAX` (512),
`MS_TEXTURE_MAX_DETAIL` (2048), `MS_TEXTURE_MAX_BACKGROUND` (2048), `MS_AUDIO_STREAM_KB` (512),
`MS_LOG_FILE`, `MS_BUILD_LOG_FILTER`, `MS_DEV_BUILD`, `MS_DEV_DIAG`, `MS_GUARD_INIT`,
`MS_GUARD_COMPONENTS`. The full table is in
[`../docs/build-process.md`](../docs/build-process.md#9-environment-variables-and-knobs).

## Distribution

`build-vpk.sh` is the one-command build: it takes an owned game folder and produces a versioned VPK
in `builds/`, with all IL/asset/packaging rules applied. It never writes inside the game folder or
downloads anything. See [`../docs/build-process.md`](../docs/build-process.md#one-command-build-for-distribution-build-vpksh)
for the exact prerequisites and stage order.

A VPK contains the game's data, and the Unity PSP2 module and Sony SDK are licensed, so end users
must supply their own game copy and a prepared build host; they cannot build a VPK from the script
alone. Distribute the finished VPK to players, and this repository (pipeline + original art) to
other builders. Never commit or redistribute game data, SDK files, rips, players or VPKs.

## Licences

The pipeline code here is original. It follows the architecture of
[`xob0t/crow-country-vita`](https://github.com/xob0t/crow-country-vita) (MIT), which is **not**
vendored in this repository. Game data, the Sony SDK, Unity installers, rips, players and VPKs are
never committed.
