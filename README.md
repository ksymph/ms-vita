# ms-vita

A port of Monster Sanctuary to the PS Vita. Requires Monster Sanctuary 2.2.2.1 from Steam.

There are plenty of bugfixes and optimizations still to be made, but the game is playable from start to finish at a reasonable-ish FPS -- 60fps in most areas, drops down to ~25-30 in battles and effects-heavy areas. Some minor changes have been made, like Vita controller prompts, controller button rebinding, removal of various PC-specific settings, and so on; the aim of this port is to feel like a native Vita game.

## Installation

1. Download the latest release zip (`ms-vita-*.zip`) from the releases page and extract
2. Run the patcher:
    - **Windows:** double-click `APPLY_PATCH.bat`
    - **macOS:** double-click `apply-patch.command`
    - **Linux:** run `chmod +x ./apply-patch.sh & ./apply-patch.sh`

    This creates a folder titled `MSVT00001` next to the script. It should find your Steam / Monster Sanctuary installation automatically if it's in a standard location, otherwise, either put the `Monster Sanctuary` folder into the script's folder, or pass the location like so: `./apply-patch.sh --game "D:/Games/Monster Sanctuary"`.
3. Copy `msvita-1.0.vpk` to the Vita and install it with VitaShell (must be done before the next step)
4. Copy `MSVT00001/Media/` on your PC to `ux0:app/MSVT00001/` (so it should look like `ux0:app/MSVT00001/Media/...`)
5. Launch the game and start playing. If it crashes on startup, try zipping the `MSVT00001/Media/` folder before transferring, and extract on the Vita

## Known issues

- Low FPS in more complex areas; torches, water, snowfall, and so on all cause significant FPS drops
- Low FPS and stutters in battles
- FPS cap in settings doesn't work
- Background torches don't display properly in some areas
- Viewport is offset from the screen by a couple pixels on the top and left
- Scripted camera animations overshoot their targets
- Text is slightly jittery in the opening cutscene
- Very rarely, battle UI will fail to appear on starting a battle
- Stutter on opening menus, especially more complex ones (normally the game leaves menus running and just hides them to avoid this, but that comes with a significant performance hit)
- Slight overall performance drop as you play (can be fixed with a restart) (this is connected to the above -- the heaviest menus are now removed and recreated to avoid the background performance hit, but I haven't tracked down every bit of UI that stays in the background, so over time bits and pieces accumulate and slow the game down)

## Development

This port was created using DeepSeek Flash 4.1-1017, running in OpenCode, on Fedora Linux, with no special Vita tooling. Setting up the build toolchain can be pretty fiddly, and requires some proprietary Sony / Unity stuff I of course can't include here; you'll find a full list of requirements in docs/setup.md, but feel free to send me an email at flicsmo at vivaldi dot net for help with sourcing, or just setup in general. Warning: the majority of code and developer documentation is AI-generated, and can be pretty obtuse to a human eye.
