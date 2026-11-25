# ms-vita

A port of Monster Sanctuary to the PS Vita. Requires a Vita with homebrew and Monster Sanctuary 2.2.2.1 from Steam.

The game is playable from start to finish at a reasonable FPS (usually a solid 60 in world, drops down to ~30 in battles). Some minor changes have been made, like Vita controller prompts, controller button rebinding, removal of various irrelevant PC-specific settings, and so on; aside from unavoidable issues with performance due to the Vita's underpowered hardware, the goal is to make this port feel like a native Vita game.

## Installation

1. Download the release zip (`ms-vita-*.zip`) from https://tangled.org/k.moonlemon.nexus/ms-vita/tags/latest and extract
2. Run the patcher:
    - **Windows:** double-click `APPLY_PATCH.bat`
    - **macOS:** double-click `apply-patch.command`
    - **Linux:** run `./apply-patch.sh`

    This should create a folder titled `MSVT00001` next to the script. It should find your Steam / Monster Sanctuary installation automatically if it's in a standard location, otherwise, either put the `Monster Sanctuary` folder into the script's folder, or pass the location like so: `./apply-patch.sh --game "D:/Games/Monster Sanctuary"`.
3. Copy `msvita-1.0.vpk` to the Vita and install it with VitaShell (must be done before the next step)
4. Copy `MSVT00001/Media` on your PC to `ux0:app/MSVT00001`, so the result is `ux0:app/MSVT00001/Media/…`.
5. Launch the game and start playing. If it crashes on startup, try zipping the `MSVT00001/Media` folder before transferring 

## Known issues

- General low FPS and stutters, especially in battles and menus
- FPS cap in settings doesn't work
- Background torches have a square around them
- Viewport is offset from the screen by a couple pixels on the top and left

## Development

This port was created using DeepSeek Flash 4.1-1017 running in OpenCode, with no special Vita tooling. Warning: all code and developer documentation (including the text below this paragraph) is AI-generated, and may be rather unsightly to a human eye.

The port is a pipeline around a licensed toolchain, not a Unity project you can open and build on
any machine. Prerequisites:

- a Linux host (Wine runs the Windows Unity editor), `wine` + `winetricks`, `dotnet` 8 SDK,
  Python 3.10+;
- **Unity 2018.2.19f1** with the **PS Vita build module** (the last Unity with Vita support) and the
  **Sony PS Vita SDK 3.570.071**, both installed into a Wine prefix;
- **AssetRipper 2.0.0 Free** (Linux x64);
- your own Monster Sanctuary copy.

The license-restricted parts live in `development/` next to this repo and are never committed:

```
workspace/
├── development/          Wine prefix, Unity installers, Sony SDK, external tools
├── ms-vita/              this repository
├── Monster Sanctuary/    your PC copy
└── archive/              local-only evidence (never published)
```

Setup is one document: [docs/setup.md](docs/setup.md). Then, from this directory:

```bash
python3 build.py doctor        # verify the host, tools, game copy and rip
python3 build.py all           # rip -> code -> project -> build -> package -> patch
```

`build.py all` is the slow path; during development the stages are run individually and
`./build-vpk.sh` wraps the whole chain. Outputs land in `out/` (gitignored, disposable). The build
and distribution details are in [docs/build.md](docs/build.md); the patch catalogue is
[docs/port-reference.md](docs/port-reference.md); the test protocol is
[docs/testing.md](docs/testing.md).

## Legal

This repository (pipeline, shims, documentation and authored art) is licensed under the
**GNU General Public License v3.0** — see [LICENSE](LICENSE). It contains no game data, no Sony SDK
files and no Unity files. The port requires a legally owned copy of the game; the release download
contains only the port's own code and a data patch that rebuilds game data from a copy the player
already owns.
