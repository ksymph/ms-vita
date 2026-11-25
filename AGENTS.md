# AGENTS.md — operational contract

Read [`docs/`](docs/README.md) for facts; this page is the short version. Update the owning doc in
the same change that changes a fact.

## Project

A port of an owned PC copy of **Monster Sanctuary 2.2.2.1** (Unity 2018.4.30f1) to the
**PlayStation Vita**, built with Unity **2018.2.19f1** + the PS Vita module and Sony SDK
**3.570.071**. The port is feature-complete; the release gate is in
[`docs/testing.md`](docs/testing.md#release-gate).

The repo is one of four sibling directories; everything outside it is local-only:

| Path | Role |
|---|---|
| `development/` | Wine prefix, Unity installers, Sony SDK, AssetRipper, CPython embed. Never published. |
| `ms-vita/` | this repository — the project's home |
| `Monster Sanctuary/` | the owned PC copy. Read-only input; never modify. |
| `archive/` | device evidence (`runs/`) and superseded material. Never published or committed. |

Generated output goes to `out/` (gitignored, disposable): `work/`, `builds/`, `host/`.

```
build.py              pipeline entry point (stages, --profile, --dry-run)
build-vpk.sh          one-command release build
docs/                 the documentation (start at docs/README.md)
assets/               authored inputs: glyphs, livearea, qr, shaders
tools/ms/             pipeline stages and rules
tools/compat/         runtime shims (RewiredShim, VitaBoot)
tools/rewriter/       Mono.Cecil rewriter (C#)
tools/unity/          editor-side scripts installed into the generated project
tools/release/        apply_patch.py — ships to players
```

## Hard rules

- Own copy only. Never commit or publish game data, the SDK, installers, rips, players, VPKs, logs
  or screenshots.
- Never modify the game folder, the Sony SDK, or the Wine prefix in place.
- The original managed DLLs are the source of truth: patch with Mono.Cecil; never
  decompile-and-recompile the game.
- Keep asset rules data-driven (`tools/ms/*_rules.py`). Never hand-edit the generated Unity project —
  `project` rebuilds it from the rip.
- Long builds **must** go through `tools/build-host.sh`; `flatpak-spawn` children are reaped when the
  agent shell exits.
- Two profiles: `release` (default, ships) and `dev` (evidence builds). Never ship a `dev` build;
  `package` and `patch` enforce the boundary.
- Ask before `sudo`, destructive actions, or downloads over ~1 GB. Scratch files go in
  `/tmp/opencode`.

## Working loop

```bash
cd ms-vita
python3 build.py doctor                 # fail loudly before touching anything
python3 build.py rip | code | project   # native Linux stages
tools/build-host.sh                     # detached host build (IL2CPP)
tail -f out/host/unity-build-status.txt
python3 build.py package                # VPK + gates + out/builds/manifest.json
python3 build.py patch                  # shell VPK + data patch (release artifacts)
```

`build.py --dry-run` prints every resolved path. `build.py doctor` explains what is missing.
A release artifact is identified by `out/builds/manifest.json`, not by a file name — do not rename
builds by hand.

## Device sessions

One command creates the evidence directory; the tool records the build identity so it cannot drift:

```bash
python3 tools/ms/runlog.py new --label soak --route "title -> North1 -> battles"
# copy ux0:data/MonsterSanctuary/{log.txt,saves/} into the printed directory
python3 tools/ms/runlog.py close ../../archive/runs/<date>-<label> --result pass
```

Rules: one directory per session, dated label; never edit a captured log (write `notes.md`); a
`pass` needs a `log.txt`; a dev-profile build is required for perf/memory evidence; a release build
must be the one that ships. Device protocol, regression suite and the performance gate:
[`docs/testing.md`](docs/testing.md). After a crash run `tools/ms/crash.py` first
([`docs/debug-notes.md`](docs/debug-notes.md)).

## Communication and device instructions

The operator is a programmer, not a mind reader; every unclear device step costs a cycle.

- Separate the three layers: what and why (one paragraph), what changed (plain sentences), technical
  detail (paths, hashes, log lines).
- Device instructions are a numbered checklist: one action per step, named controls, what should
  appear before moving on, what to send back, and what to do if nothing happens.
- Check the hardware constraint first — the Vita cannot run VitaShell while a game is running.
- No internal shorthand (`MS-xxx`, `ToStartScene`, `MS_PROFILE`) in device steps; say "press L + R +
  Start", "send `log.txt`".
- Keep reports skimmable: task, state (done/partial/blocked), files changed, gates, then the device
  ask.

## Documentation map

| Doc | Owns |
|---|---|
| [`docs/setup.md`](docs/setup.md) | host, Wine prefix, Unity/SDK install, external tools, path knobs |
| [`docs/build.md`](docs/build.md) | profiles, stages, outputs, packaging, distribution, tuning knobs |
| [`docs/port-reference.md`](docs/port-reference.md) | every game change: IL patches, shim contracts, asset/scene rules, packaging gates, accepted limitations |
| [`docs/testing.md`](docs/testing.md) | device protocol, regression suite, soak, performance gate, release gate |
| [`docs/input-mapping.md`](docs/input-mapping.md) | measured Vita→Unity input, glyphs, touch, rebinding |
| [`docs/player-differences.md`](docs/player-differences.md) | player-visible differences |
| [`docs/debug-notes.md`](docs/debug-notes.md) | crash-dump triage and parked debug knowledge |
| [`docs/playbook.md`](docs/playbook.md) | generalizable Unity→Vita playbook (reference only) |
