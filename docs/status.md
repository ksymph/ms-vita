# Status — Monster Sanctuary → PS Vita

**Last updated:** 2026-11-14

**Current phase:** Phase 0 (Wine host) PASS · Phase 1 (rip + script binding) **PASS** ·
Phase 2 pipeline **PASS** (`doctor` 22/22) · **player boots, builds `GameController`, loads
`MainMenu` additively and receives pad input on hardware** (IL2CPP, 60 fps, heap 56 MB) ·
the display is still black, which is now a rendering problem; the current build dumps cameras,
visible renderers and an ASCII frame map into `log.txt` (see `AGENTS.md` §4.27–§4.32).

**Read next:** `../../docs/handoff.md` (session start), then `analysis.md` (why things are the
way they are).

---

## Verified

### 1. AssetRipper rip (the gate) — PASS

`TargetVersion=2018.2.19f1`, native Linux, driven over the HTTP UI.

| Check | Result |
|---|---|
| `ProjectVersion.txt` | `2018.2.19f1` |
| Scenes | 524, `MainMenu` first, 524 build entries |
| Inventory | 98 Material, 206 AudioClip, 2 RenderTexture, 3 Font, 8 Shader, 103 PNG + 3 Sprite |
| GUID references | 237,872 scanned, 1 non-builtin unresolved (UGUI `EventSystem`, `MainScene`) |
| tk2d collections | intact; atlas materials → textures resolve |
| Assemblies | rewritten by AssetRipper but semantically identical (decompile diff: 1 equivalent line in `Assembly-CSharp`, 0 in firstpass) |

Details: [`analysis.md`](analysis.md) §1.

### 2. Script binding — the blocking bug, fixed

Unity 2018 binds plugin MonoScripts by the **plugin file name**. An exported plugin called
`Assembly-CSharp.dll` collides with Unity's own generated assembly, so `GetClass()` returned
null for all 842 classes and **every** MonoBehaviour in `MainMenu` was missing (196/196), while
`Rewired_Core.dll` bound 45/45 in the same run.

Renaming the assembly *and* the file, keeping the exported `.meta` GUID, fixes it:

```text
Assembly-CSharp.dll           -> MS.Vita.Game.dll
Assembly-CSharp-firstpass.dll -> MS.Vita.Firstpass.dll
```

Result: **`missingScripts=0`**, 23 bound MonoBehaviour types, all six `Shader.Find` lookups
resolve. Details: [`analysis.md`](analysis.md) §2.

### 3. Pipeline

`build.py` with `doctor` (22/22), `setup`, `rip`, `code`, `project`, `build`, `package`.
`code` uses a Mono.Cecil rewriter (`tools/rewriter`) and installs a `Rewired_Windows` stub
(`tools/compat/RewiredWindows`) because the game calls exactly one member from it:
`Main.GetPlatformInitializer()`.

### 4. Device run 2026-11-13: launches, logs, and the MainScene bootstrap bug

The player installs, survives the SCE splash and writes `ux0:data/MonsterSanctuary/log.txt`
(265 lines). The title screen did not appear: `MainMenu.Start` reloads `MainScene` to create
`GameController`, and that scene was not in the build, so `GameController.Instance` stayed null
(`MouseEventHandler`/`ButtonView` null spam, no `InputController.Awake`). Full analysis and
evidence: `AGENTS.md` §4.27 and `../../docs/status.md` (Session 2026-11-14).

`_POC_SCENES` now keeps `MainMenu` **and** `MainScene` (`MS_SCENE_LIMIT` default 2), the
heartbeat logs `frame`/`real`/`dt` as well as time, and every scene load is logged. Rebuilt
player: `Media/` 150 MB, VPK 102,974,136 B, `package` 10/10.

### 5. Device run 2026-11-14: black screen in MainScene, caused by a YAML `#`

`MainScene` loads and runs at 60 fps, but `GameController.Awake` threw
`ArgumentException: An item with the same key has already been added. Key: Monster Journal`, so
Unity skipped its `Start()` — the method that reloads `MainMenu` additively.

The duplicate is a rip artefact: AssetRipper exported the loca entry
`Key: Monster Journal #` **unquoted**, and YAML's ` #` comment marker truncated it to the
existing key `Monster Journal` inside `Dictionary<string, LocaDataEntry>`.

* `ms-vita/tools/ms/yaml_rules.py` (`project`) now quotes every unquoted scalar containing ` #`
  and fails the stage if any survive: 5 scalars, 1 file, 16,411 scanned.
* Editor audit (`ms-vita/tools/unity/WorldDataAudit.cs`, `artifacts/run-worlddata-audit.sh`):
  duplicate loca keys 1 → **0**; duplicate referenceable IDs 0 both times.
* Debug tooling: `msrewriter guard` (+ `MS_GUARD_INIT` / `MS_GUARD_COMPONENTS`), and
  `MS_DEV_BUILD=1` now reaches the build through `build-host.sh`. Normal builds carry neither.
* Rebuilt: `TempBuild.self` 40,367,426 B, `Media/` 150 MB, VPK 102,958,509 B, `package` 10/10;
  the packed `sharedassets0.assets` contains `Monster Journal #`.

Known and non-blocking: the 206 Vorbis clips do not decode on Vita (38 `Cannot create
FMOD::Sound` errors when `MainScene` loads). Audio is out of POC scope; the title music will be
silent until the clips are re-imported as AT9 or muted.

### 6. Device run 2026-11-14 (later): `XmlSerializer` is not IL2CPP-compatible

With the loca fix in, `GameController.Awake` got further and threw
`NotSupportedException: … AssemblyBuilder::basic_init — System.Reflection.Emit is not supported`
from `SaveGameManager.LoadOptions`, which constructs
`new XmlSerializer(typeof(OptionsSaveGameData))` **outside** its try/catch. Unity then skipped
`Start()` again.

`code` now rewrites those four settings methods with `msrewriter method-return`
(`LoadOptions`/`LoadVideoOptions` → `false`, `SaveOptions`/`SaveVideoOptions` → nothing), so
`OptionsManager` applies defaults and continues. Rebuilt: `TempBuild.self` 40,367,426 B,
VPK 100,542,008 B (`XmlSerializer` is linked out), `package` 10/10.

The same device log measured the pad: joystick 0 (`'PS Vita'`), left stick on `Joy1Axis4` (X) /
`Joy1Axis5` (Y) — **not** axes 1/2 as assumed — and Cross as `joystick button 0`. `InputBackend`
now maps that, negates `Vertical`, and logs each interpreted `Vertical`/`Horizontal` crossing.
Rebuilt with that mapping: VPK 100,542,099 B.

### 8. Device run 2026-11-14 (late): the pixel-camera rig never reaches the display

The probe resolved the black screen: `FinalCam` (the only camera targeting the display) is
parked at its serialized scene position `(99999, -99999, -10)`, as is `SecondCam`; only `Camera`
is moved to a live position `(400, 250, 0)` and it renders the menu into the `MinResolution`
render texture. The display camera sees 1 of 659 renderers (it draws the `FinalCamRect` quad and
clears), and that quad samples `MaxResolution`, which the parked `SecondCam` never fills — black.
Clearing the display camera red lit only 6000 of 522,240 pixels, i.e. the composite quads cover
everything except a letterbox sliver.

Probe v3 disables the composite quads, retires the parked display camera, points `Camera` at the
screen (green clear first, to prove which camera draws) and adds a camera framed on the UI bounds
as a fallback; each step logs a frame map and the workaround is left applied.
`MS.Vita.Boot.dll` 19,968 B, VPK 100,603,953 B, `package` 10/10.

### 7. Device run 2026-11-14 (night): boot completes, screen black

Run 4 shows the full chain on hardware: `Graphics Device: Gxm`, `Game Version: 2.2.2.1`,
`scene loaded 'MainMenu' (Additive)`, tk2d sprite collections initialising, Cross and stick
events arriving, 60 fps, heap 56 MB, no exceptions — and a black display.

`MainMenu.unity` has no camera of its own: `MainScene`'s cameras (including `PixelCamera2D`,
which renders into a RenderTexture shown on a full-screen quad) draw the picture. So the probe
added to `MS.Vita.Boot` now dumps, ~6 s after boot, every camera (name/depth/clear/mask/rect/
target), the renderer count with `isVisible`, and a 32x16 ASCII luminance map of the back buffer
(`lit=`, `mean=`). The sink also collapses repeated identical lines into `(xN)`.

Rebuilt: `MS.Vita.Boot.dll` 14,336 B, VPK 100,565,889 B, `package` 10/10.

---

## Build findings (Phase 2)

### Backend status: solved by replacing Rewired

Both backends used to be blocked by one assembly each. Four Cecil repair passes on
`Rewired_Core.dll` each removed exactly one obfuscator artefact (`normalize-overrides`,
`seal-abstract`, `iface-fix`, `retarget-facade`), but the fifth
(`Invalid method 'null' found in vtable for Rewired.Controller/Axis/…`) showed the repair loop
would not converge. Mono AOT was not an alternative: `mono-xcompiler.exe` crashes under Wine in
`mono_class_inflate_generic_type` on the game assemblies.

**Fix (2026-11-13): replace `Rewired_Core.dll` with a purpose-built shim.**
`tools/compat/RewiredShim` implements exactly the API surface the game references, on
`UnityEngine.Input`:

| Step | Result |
|---|---|
| Surface derived with `msrewriter deps` | 83 types / 224 members before the vendored integration is dropped |
| Vendored integration dropped from `Assembly-CSharp` | 25 types (InputManager, templates, user-data stores, localization, template factory, UnityUI module); nothing outside that folder references them |
| `GameController::InputManager` field | retyped to `UnityEngine.MonoBehaviour` |
| Surface the shim provides | **34 types / 87 members** |
| Gate | `msrewriter resolve --members` → **0 unresolved Rewired references** |
| Shim | `Rewired_Core, 1.0.0.0`, 28,672 B, Roslyn-compiled against `MonoPSP2/mscorlib` 2.0.0.0 |
| Boot log sink | `MS.Vita.Boot` (8,704 B) writes `ux0:data/MonsterSanctuary/log.txt` + a 5 s heartbeat |
| IL2CPP | `il2cpp.exe … exited after 60792 ms`, `psp2ld` links |
| Player / VPK | `TempBuild.self` 40,367,426 B / VPK 86,567,089 B (sha256 `e78ee31e…`), `package` 10/10 |

Input mapping is deliberately provisional: `Confirm` accepts face buttons 0–7 and the shim logs
every joystick button press plus every `Joy1Axis1..8` crossing 0.5, so the first device run pins
the real indices and the stick/D-pad axis pair.

### Shader errors are expected — and now have a decided fix

All six exported shaders are AssetRipper dummy bodies, so PSP2 shader compilation fails
(`expected type specifier, but found 'identifier'`, `undeclared identifier '_MainTex'`). The
build continues; the player would render those materials with the error shader.

**Decision (2026-11-13): hand-author the three custom shaders; do not decompile.** The shipped
data pins the whole contract (one `_MainTex`, one pass, Transparent queue, `Cull Off`,
`Lighting Off`, `ZTest LEqual`; alpha vs additive is the only difference). The three
`Legacy Shaders/Particles/*` stubs are engine built-ins and only need deleting. Details:
[`../shaders/README.md`](../shaders/README.md).

### Self-inflicted time sinks, now handled

- Unity logs `Do not use ReadObjectThreaded on scene objects!` with a stack trace per object
  while packing scenes: 1.3 GB and 5.2 GB logs, and the logging dominated wall time. The build
  now sends the editor log to NUL and follows `artifacts/unity-build-status.txt`.
- Unity 2018.2 **asserts and cancels** the build if the previous attempt left
  `Temp/StagingArea` behind (`!IsDirectoryCreated(kManagedDllsFolder)`). The runner deletes it.
- Packing all 524 scenes took 56+ minutes without reaching the native stage. The `project`
  stage now trims the build to `MainMenu` (`MS_SCENE_LIMIT`, default 1) because the POC target
  is the title screen.
- The `project` stage preserves `Library/` across rebuilds; a cold import plus PSP2 audio
  transcoding of 206 clips costs ~30 minutes.

---

## Not yet done

- **On-device run** — install `builds/ms-2018.2.19f1-vita.vpk`, reach the title screen, confirm
  D-pad/left stick + Cross, pull `ux0:data/MonsterSanctuary/log.txt`. This is the only POC item
  left, and it also yields the real input mapping.
- **Input mapping** — `Confirm`/`Cancel`/`Menu` indices and the stick vs D-pad axis pair are
  provisional until the first device log arrives (`InputBackend.cs`).
- UGUI `EventSystem` GUID repair for `MainScene`.
- Steamworks / `Team17.Online` stubs, `link.xml`, save-path redirection to `ux0:data`.
- Memory budget: the player's `Media/` is 120 MB and the texture set is ~206 MB uncompressed;
  measure on device before adding any scene.
- **Shaders — DONE.** `shader_rules` installs the three hand-authored shaders, deletes the three
  legacy particle stubs and re-points 57 materials; a real build emits zero `Shader error` lines.
  The "5 materials with no shader" never existed — they reference built-in `Sprites/Default`
  and `Particles/Standard Unlit`.
- **Backend — DONE (2026-11-13).** IL2CPP builds a full PSP2 player with the Rewired shim; see
  "Backend status" above.

## Build tooling

| File | Purpose |
|---|---|
| `tools/run-build.sh` | The build itself; must run on the host |
| `tools/build-host.sh` | Starts `run-build.sh` detached so it survives the agent shell |
| `tools/unity/BuildPSP2.cs` | Editor entry point (C# 4); locates either player output shape and flattens it |
| `tools/unity/SpikeInspect.cs` | Opens `MainMenu`, reports missing scripts / shaders / `Shader.Find` |
| `tools/unity/SpikeProbe.cs` | Dumps the MonoScript file IDs Unity assigns to a plugin |
| `tools/compat/RewiredShim/` | The replacement `Rewired_Core.dll` (34 types / 87 members) |
| `tools/compat/VitaBoot/` | `RuntimeInitializeOnLoadMethod` log sink → `ux0:data/MonsterSanctuary/log.txt` |
| `tools/ms/shim.py` | Compiles both compat assemblies with Roslyn against the PSP2 profile |
| `tools/rewriter/` | Cecil `info` / `rename` / `stub` / `drop-types` / `field-type` / `refs-to` / `resolve --members` |
