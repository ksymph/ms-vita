# Monster Sanctuary for PlayStation Vita

A port of the PC (Steam) version of **Monster Sanctuary** to the **PlayStation Vita**, built on
Unity's official PS Vita support. The game itself comes from your own copy — this project contains
no game assets, and no download of it does.

## Install (players)

You need:

- an owned, unmodified **Monster Sanctuary 2.2.2.1** installation from Steam;
- a PS Vita with homebrew enabled and **VitaShell** installed;
- a Windows, macOS or Linux PC with ~2 GB free disk space and a USB cable (FTP works too).

1. Download the release zip (`ms-vita-1.0.zip`) from the **Releases** page and extract it on your PC.
2. Copy `msvita-1.0.vpk` to the Vita and install it with VitaShell. **Do not launch it yet** — the
   game data is not there.
3. Back on the PC, run the patcher from the extracted folder:
   - **Windows:** double-click `APPLY_PATCH.bat`
   - **macOS:** double-click `apply-patch.command`
   - **Linux:** run `./apply-patch.sh`

   It finds your Steam install automatically and writes a folder named `MSVT00001` next to the
   script. If your game is somewhere else, pass the folder: `apply_patch.py --game "D:/Games/Monster Sanctuary"`.
4. Copy the whole `MSVT00001` folder to the Vita, into `ux0:app/`, so the result is
   `ux0:app/MSVT00001/Media/…`. One-file transfer: zip the `MSVT00001` folder itself, copy the zip,
   and extract it on the Vita with VitaShell into `ux0:app/`.
5. Launch the game from the LiveArea.

The patcher only works on the exact game version above; a Steam update makes it stop with a clear
message. It writes only files on your own machine and needs no installation (Windows uses the
bundled interpreter). If something fails, the extracted `README.txt` lists the common causes.

## What is different from the PC version

A short list; the full table is in [docs/player-differences.md](docs/player-differences.md).

- Saves, options and controller bindings live in `ux0:data/MonsterSanctuary/`; cloud/achievements
  are not available.
- There is no Exit item — leave the game with the PS button → *Close Application*.
- Keyboard and mouse are replaced by the pad and the front touchscreen; every action is rebindable
  and prompts use Vita glyphs, including redrawn START/SELECT.
- Social links open a scannable QR popup instead of the OS browser.
- The video options lose *Screen Mode*; gameplay options lose *Controller Icons*; input options
  lose the *Keyboard* row.
- Textures, shaders and audio are re-encoded for the Vita; the authored 960×540 frame is kept on the
  960×544 screen.

## Development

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
