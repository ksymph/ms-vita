# Development host setup

One Linux host builds everything. The pipeline stages that touch the host (AssetRipper, Wine, dotnet)
run natively or through `flatpak-spawn --host`; long builds must be detached (see
[build.md](build.md#host-build)).

Nothing in this document is redistributable: the game copy, the Sony SDK, the Unity installers and
the Wine prefix stay in `development/` and are never committed or published.

## Host requirements

| Component | Version used | Notes |
|---|---|---|
| Linux x86-64 | Fedora 44 | any recent distribution with Wine available |
| Python | 3.10+ | pipeline + host tools |
| dotnet SDK | 8.x | compiles the Cecil rewriter (`tools/rewriter`) and the C# shims |
| Wine | 11.20 staging (≥ 9 works) | runs Unity and the Windows-side SDK tools |
| `winetricks` | current | prefix components |
| Disk | ~40 GiB | prefix ~7 GiB, rip 1.5 GiB, project 3 GiB, player + VPK ~1.5 GiB |

Optional host extras used by diagnostics: `ilspycmd` (`dotnet tool install -g ilspycmd`).

## `development/` layout

```
development/
├── psvita-sdk-3.570-devnet-full/     Sony SDK 3.570.071 (licensed; user-provided)
├── unity-installers/                 UnitySetup64-2018.2.19f1.exe + PSP2 support module
├── wine-prefix/                      the build host prefix (created once, see below)
└── tools/
    ├── AssetRipper/                  AssetRipper 2.0.0 Free, native Linux
    └── python-3.12.10-embed-amd64.zip   Windows CPython for the release patch bundle
```

Every path can be overridden with an environment variable (table at the end of this page).
`python3 build.py doctor` checks the whole layout and says what is missing.

## Wine prefix (build it once)

The prefix is the expensive part (~45 minutes plus three workarounds). The pipeline never creates
or rebuilds it; `build.py setup` only re-applies the cheap, reversible pieces.

```bash
export WINEPREFIX="$PWD/development/wine-prefix"
export WINEARCH=win64
winetricks -q win10
winetricks -q corefonts vcrun2015 d3dcompiler_47 gdiplus dotnet40 dotnet48
```

Install the components one at a time and re-check; `dotnet35` in a win64 prefix is the usual source
of breakage.

### Unity + PS Vita module

```bash
wine development/unity-installers/UnitySetup64-2018.2.19f1.exe /S /D=C:\\Unity\\2018.2.19f1
wine development/unity-installers/UnitySetup-Playstation-Vita-Support-for-Editor-2018.2.19f1.exe /S
```

The PS Vita build target is not offered to a normal editor licence; expose it with `unigate`
(upstream: `https://github.com/xob0t/unigate`):

```bash
python3 unigate/unigate.py --editor "$WINEPREFIX/drive_c/Unity/2018.2.19f1/Editor"
```

### Sony SDK, Target Manager Server, Publishing Tools

```bash
unzip "development/psvita-sdk-3.570-devnet-full/SDK Software/PSVITA.zip" -d "$WINEPREFIX/drive_c/vitasdk"
# Both SDK patches contain a top-level sdk/ directory: extract into PSVITA/, not PSVITA/sdk/.
unzip -o ".../SDK-3_570_021-patch.zip" -d "$WINEPREFIX/drive_c/vitasdk/PSVITA"
unzip -o ".../SDK-3_570_071-P03460462-patch.zip" -d "$WINEPREFIX/drive_c/vitasdk/PSVITA"
grep SCE_PSP2_SDK_VERSION "$WINEPREFIX/drive_c/vitasdk/PSVITA/sdk/target/include/sdk_version.h"
# expect 0x03570071

wine msiexec /i "$(winepath -w '.../Target Manager Server/TMServer-3_60_0_2.msi')" /qn
# Publishing Tools' launch condition wants .NET 3.5 SP1, but psp2pubcmd.exe is native:
wine msiexec /i "$(winepath -w '.../Publishing Tools/PublishingTools.msi')" /qn ALLUSERS=1 \
    NETFRAMEWORK35_SP_LEVEL=1
```

Set `SCE_PSP2_SDK_DIR=C:\vitasdk\PSVITA\sdk` and `SCE_ROOT_DIR=C:\Program Files (x86)\SCE` for
every Unity/SDK invocation; `tools/run-build.sh` exports them itself.

### The three workarounds

| Problem | Fix |
|---|---|
| `umbraoptimizer64.dll` (imported by `Unity.exe`) needs `WLDAP32.dll` ordinal 32, which Wine 11 does not ship; Unity dies at load with `c0000135` | generated stub `wldap32.dll` next to `Unity.exe` plus `WINEDLLOVERRIDES="wldap32=n"` — `build.py setup` writes it |
| Unity's PSP2 postprocessor runs `psp2ctrl plist`, which needs the Windows-only FSD kernel driver and never returns | `psp2ctrl.exe` replaced with an exit stub; original kept as `psp2ctrl.exe.orig` — `build.py setup` writes it. Consequence: Target Manager is unusable; deploy over VitaShell FTP |
| Without Sony's HEVAG encoder (`vagconv2.dll`, ships with the PSP2 module) the audio import fails and Unity **silently drops every AudioClip** while exiting 0 | `doctor`/`setup` verify the DLL; nothing to install |

## External tools (not committed)

| Tool | Where | Pinned by |
|---|---|---|
| AssetRipper 2.0.0 Free (Linux x64) | `development/tools/AssetRipper/` (the directory with `AssetRipper.GUI.Free`) | `doctor` checks the reported version |
| Windows embeddable CPython 3.12.10 | `development/tools/python-3.12.10-embed-amd64.zip` (extracted on the first `patch` run) | size + sha256 in `common.py`; `doctor` checks the file |
| PSVita-Unity-Utilities | not needed at build time; its `BuildVPK.cs` informed `package.py` | — |

The CPython zip is needed only by `build.py patch` (it ships inside the player-facing bundle).
Download it from `https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip`; the
sha256 is `4acbed6d…25a3c3`. Extract it yourself and point `MS_PYTHON_EMBED` at the folder if you
prefer.

## Environment overrides

| Variable | Default | Effect |
|---|---|---|
| `MS_WORKSPACE` | the repo's parent directory | root that holds `development/`, `Monster Sanctuary/`, `archive/` |
| `MS_DEVELOPMENT` | `<workspace>/development` | license-restricted inputs |
| `MS_GAME` | `<workspace>/Monster Sanctuary` | owned PC copy |
| `MS_WINE_PREFIX` | `<development>/wine-prefix` | Wine prefix |
| `MS_SDK` | `<development>/psvita-sdk-3.570-devnet-full` | Sony SDK |
| `MS_ASSETRIPPER` | `<development>/tools/AssetRipper/AssetRipper.GUI.Free` | AssetRipper binary |
| `MS_PYTHON_EMBED` | `<development>/tools/python-3.12.10-embed-amd64` | extracted CPython for the bundle |
| `MS_OUT` | `<repo>/out` | generated output (`work/`, `builds/`, `host/`) |
| `MS_WORK` / `MS_BUILDS` / `MS_ARTIFACTS` | `<out>/work`, `<out>/builds`, `<out>/host` | individual output dirs |
| `MS_RUNS` | `<workspace>/archive/runs` | device-run evidence |
| `MS_TARGET` | `2018.2.19f1` | Unity target version |

## Verify

```bash
python3 build.py doctor        # host, game copy, tools, prefix, SDK, disk, rip
python3 build.py preflight     # the same without the rip checks (first build)
python3 build.py --dry-run     # print every resolved path
```
