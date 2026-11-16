# Monster Sanctuary → PS Vita (POC)

A proof-of-concept port of the owned PC build of **Monster Sanctuary 2.2.2.1** (Unity
2018.4.30f1, Mono) to the **PlayStation Vita**, producing one bootable VPK that reaches the
title screen and accepts D-pad/left-stick + Cross input.

Scope is deliberately tiny: all 524 scenes, save integrity, audio fidelity, framerate tuning,
LiveArea polish and online play are out of scope.

## Documentation

The docs live at the workspace root, outside this repository (they describe the workspace, not just
this package):

- [`../docs/build-process.md`](../docs/build-process.md) — how this port is built, stage by stage,
  with current restrictions and the improvement roadmap
- [`../docs/notes.md`](../docs/notes.md) — current state, next steps, decisions, device-run timeline
- [`../docs/blueprint.md`](../docs/blueprint.md) — generalizable Unity → PS Vita playbook
- [`../docs/vita-input-mapping.md`](../docs/vita-input-mapping.md) — measured Vita input table

Status in one line: the VPK boots on hardware, reaches the title screen, stick/D-pad + Cross
work, and the menu now matches the PC build's colours and hover pulse (`../log/frame-title.png`).

## Layout

```text
build.py                 # CLI: doctor, setup, rip, code, link, project, build, package
tools/ms/
  common.py              # pinned versions/hashes, paths, host + Wine mechanics
  doctor.py              # environment checks (fails loudly, tells you what to run)
  platform_setup.py      # idempotent Wine workarounds (wldap32, psp2ctrl)
  pe_stubs.py            # generated PE stubs for those workarounds
  rip.py                 # AssetRipper 2.0 HTTP driver + rip verification
  code.py                # Cecil rewrites, shim install, reference gates
  pipeline.py            # stage dispatch
  yaml_rules.py          # quote ' #' scalars Unity would truncate
  texture_rules.py       # force Vita-samplable texture formats
  shader_rules.py        # install hand-authored shaders, remap built-ins
  shim.py                # build the Rewired shim and the boot log sink
  package.py             # .self -> eboot.bin (trial flag) -> VPK
tools/rewriter/          # Mono.Cecil tool: rename/stub/drop/guard/method-return/resolve
tools/compat/            # RewiredShim (Rewired_Core replacement), VitaBoot (log sink)
tools/unity/BuildPSP2.cs # editor-side PSP2 build entry point (C# 4)
```

Generated output lives **outside** this repo, in the staging workspace: `work/` (rips,
generated projects), `builds/` (players, VPKs), `artifacts/` (logs).

## Host model

The stages are split by what each one actually needs:

| Stage | Runs on |
|---|---|
| `rip`, `code`, `project`, `package` | Linux native |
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
`MS_BUILDS`, `MS_ARTIFACTS`, `MS_SCENE_LIMIT` (default 2 scenes: `MainMenu` + `MainScene`),
`MS_SCRIPTING_BACKEND` (`IL2CPP` is the supported one), `MS_TEXTURE_MAX` (default 512),
`MS_LOG_FILE`, `MS_DEV_BUILD`, `MS_GUARD_INIT`, `MS_GUARD_COMPONENTS`.

## Licences

The pipeline code here is original. It follows the architecture of
[`xob0t/crow-country-vita`](https://github.com/xob0t/crow-country-vita) (MIT), which is
**not** vendored in this repository. Game data, the Sony SDK, Unity installers, rips, players
and VPKs are never committed.
