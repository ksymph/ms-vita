# Monster Sanctuary → PS Vita (POC)

A proof-of-concept port of the owned PC build of **Monster Sanctuary 2.2.2.1** (Unity
2018.4.30f1, Mono) to the **PlayStation Vita**, producing one bootable VPK that reaches the
title screen and accepts D-pad/left-stick + Cross input.

Scope is deliberately tiny: all 524 scenes, save integrity, audio fidelity, framerate tuning,
LiveArea polish and online play are out of scope.

## Status

See [`docs/status.md`](docs/status.md) for what has actually been proven, with logs, and
[`docs/analysis.md`](docs/analysis.md) for the measured facts about the game and the rip.

## Layout

```text
build.py                 # CLI: doctor, setup, rip, code, link, project, build, package
tools/ms/
  common.py              # pinned versions/hashes, paths, host + Wine mechanics
  doctor.py              # environment checks (fails loudly, tells you what to run)
  platform_setup.py      # idempotent Wine workarounds (wldap32, psp2ctrl)
  pe_stubs.py            # generated PE stubs for those workarounds
  rip.py                 # AssetRipper 2.0 HTTP driver + rip verification
  pipeline.py            # stage dispatch
  package.py             # .self -> eboot.bin (trial flag) -> VPK
tools/unity/BuildPSP2.cs # editor-side PSP2 build entry point (C# 4)
```

Generated output lives **outside** this repo, in the staging workspace: `work/` (rips,
generated projects), `builds/` (players, VPKs), `artifacts/` (logs).

## Host model

The stages are split by what each one actually needs:

| Stage | Runs on |
|---|---|
| `rip`, `project`, `package` | Linux native |
| `code` (Mono.Cecil rewrite) | Linux native (planned) |
| `link`, `build` | Linux host via **Wine** (`~/.wine-unity2018`) |

Inside the OpenCode Flatpak sandbox, host commands are relayed automatically with
`flatpak-spawn --host`; on the host itself they run directly.

## Usage

```bash
python3 build.py doctor          # verify game, Wine prefix, SDK, stubs, disk
python3 build.py setup           # (re)inject the two Wine stubs, idempotently
python3 build.py rip             # AssetRipper export at TargetVersion=2018.2.19f1
python3 build.py code            # rename assemblies (Cecil) + Rewired stub + hash manifest
python3 build.py project         # assemble the buildable project
python3 build.py package         # eboot.bin + trial-flag patch + VPK

tools/build-host.sh              # build the PSP2 player (detached on the host)
tail -f ../artifacts/unity-build-status.txt
```

`build-host.sh` exists because `flatpak-spawn` children are reaped when the agent's shell exits:
a build started from the sandbox dies mid-flight and poisons the next run. Start builds through
the wrapper, never with a bare `python3 build.py build` inside the sandbox.

The editor log is discarded (`NUL`) by default: Unity 2018.2 writes one warning *per object* it
reads while packing scenes, which reached 1.3 GB and 5.2 GB and dominated wall time. Progress
comes from `artifacts/unity-build-status.txt`; set `MS_LOG_FILE=...` only when diagnosing.

Environment overrides: `MS_GAME`, `MS_WORKSPACE`, `MS_WINE_PREFIX`, `MS_TARGET`, `MS_WORK`,
`MS_BUILDS`, `MS_ARTIFACTS`, `MS_SCENE_LIMIT` (default 1 scene), `MS_SCRIPTING_BACKEND`
(`Mono2x` or `IL2CPP`), `MS_LOG_FILE`.

## Licences

The pipeline code here is original. It follows the architecture of
[`xob0t/crow-country-vita`](https://github.com/xob0t/crow-country-vita) (MIT), which is
**not** vendored in this repository. Game data, the Sony SDK, Unity installers, rips, players
and VPKs are never committed.
