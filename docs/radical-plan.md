# Preliminary plan: Monster Sanctuary on Radical

Status: draft for review (branch `radical/initial-port`).
The old Unity 2018.2 / IL2CPP / Sony SDK port in this repo is reference material only; a backup of
the whole pre-Radical workspace is at `../monster_sanctuary_old/`.

## Goal

Run the owned Steam build of **Monster Sanctuary 2.2.2.1** (Unity 2018.4.30f1, Mono, gamma)
directly on Radical — first as a repeatable, offline PC build, then as a PS Vita `dn2cpp` build.
No Unity editor, AssetRipper export, Unity project rebuild, Sony SDK, or IL2CPP is used.

## What Radical gives us

- It reads the shipped `Monster Sanctuary_Data/` serialized files directly (schema per exact Unity
  version; serialized formats 15–22) and runs the game's shipped `Managed/*.dll` through the
  clean-room `dn2cpp` AOT backend, with no IL2CPP recovery step.
- A game is described by a SHA-256-pinned `game-pack.json` plus optional repair passes, replacement
  assemblies and compatibility shims. Pipeline stages: `recover -> repair -> link -> il2cpp ->
  package` (PC) plus `vpk` (Vita).
- Tooling is driven per port (`port.py` from the port template, adapted to our repo) and checked
  against Radical's `tools/api.json`.
- PC rendering is D3D11 (native Windows, or DXVK-native on headless Linux); Vita uses `sceGxm` with
  Cg programs compiled to GXP from `vita.cg_programs`.
- Verification tools: static icall audit (`tools/audit_icalls.py`), bounded hidden runs with
  `RADICAL_RENDER_SHOT` screenshots, `RADICAL_INPUT_SCRIPT` routes, `RADICAL_STATE_HASH`,
  `RADICAL_ICALL_TRACE`, frames/spikes reports, Vita3K runner and console runner.

## Game facts (recon)

| Item | Value |
|---|---|
| Game | Monster Sanctuary 2.2.2.1, Steam build 24389781 |
| Engine | Unity **2018.4.30f1**, **Mono**, gamma, Windows 64-bit |
| Data | `Monster Sanctuary_Data/` ~730 MB, 1,107 files, 524 scenes (per old port); no `StreamingAssets`; `Resources/` has only built-in resources |
| Managed | Game DLLs + all Unity 2018.4 engine modules in `Managed/` (plus Rewired, Steamworks, Unity UI, TMP, etc.) |
| Native plugins | `Plugins/Rewired_DirectInput.dll`, `Rewired_WindowsGamingInput.dll`, `steam_api64.dll` |
| Custom shaders | 3 recovered in the old port: `16bitMonsters/BlendVertexColor`, `16bitMonsters/AdditiveVertexColor`, `tk2d/BlendVertexColor` (full inventory to verify) |
| Old port changes | Catalogue in `docs/port-reference.md` (IL patches, Rewired shim, scene fixes, glyphs/QR/livearea, audio, particle/UI optimizations) |

Recon done during planning:

- Radical's `tools/typetrees/gen_schema.py` **successfully generates a schema for 2018.4.30f1**
  from the installed `UnityPy`/`tpk_ar` package (296 classes, 271 with release layouts).
- The old port's docs already provide the game-specific knowledge (scene bootstrap chain, Rewired
  surface, save path, shader formulas, texture/memory notes), so we do not need to rediscover
  those from scratch.

## Main risk to retire first

Radical's tested direct-Mono versions are **2020.3** and **6000.3**, and its tested IL2CPP versions
are 2020.3/6000.x. **2018.4.30f1 direct Mono is new territory** even though the data format and
schema generation work. Expected gaps:

- 2018.4 engine-module IL calls icall names and uses managed layouts that Radical's bindings
  (written against 2020.3/6000) may miss or name differently.
- The game ships 2018.4 Mono class libraries (`mscorlib` etc.); `dn2cpp` runs .NET 11 CoreLib with
  a facade. Check `XmlSerializer`, `BinaryFormatter`, `Reflection.Emit` uses early.
- `Rewired_Core` and Steamworks P/Invoke Windows native plugins that do not exist on Linux/Vita.

The first milestone is therefore a PC compile + static icall audit + main-menu boot. If 2018.4
needs engine fixes, they belong in Radical as generic version guards/bindings (small, testable
without the game), not as game-specific hacks.

## Plan

### Phase 0 — Workspace and toolchain

1. Branch created: `radical/initial-port` from `master` (old tree untouched so far; full backup in
   `../monster_sanctuary_old/`).
2. Gut `ms-vita/` to the Radical port-template shape (`port.py`, `tests/`, `web/`,
   `.github/workflows/`, README, LICENSE), keeping only reusable authored assets where useful
   (`assets/shaders`, `assets/glyphs`, `assets/livearea`, `assets/qr`) and the old docs under a
   reference path or out of tree.
3. Check out Radical beside the port (or set `RADICAL_ROOT`), pin a commit, and build the native
   Linux host (`build-linux`, with DXVK-native for actual rendering). Install/verify toolchain:
   Python 3.11+ with `UnityPy` + `tpk_ar`, Mono `csc`/`mono`, .NET reference assemblies, pinned
   `dn2cpp` checkout + patch, CMake/Ninja/GCC. Note the template's `port.py` assumes Windows
   `radical.exe`; we will adapt it to the Linux host / `--arch linux-x64` where appropriate.
4. Record local-only settings (game path, engine path, build hosts) outside Git.

### Phase 1 — Game pack and first PC build

1. `port.py init` against the installed game (`--data "Monster Sanctuary_Data"`), targeting Vita
   with a title ID (reuse our own `MSVT00001` or pick a fresh homebrew ID). Review `game.game`
   managed DLL pins and `assemblies` list (starting with `Assembly-CSharp`, then
   `Assembly-CSharp-firstpass`, `Rewired_Core`, `UnityEngine.UI`, engine modules as needed).
2. Generate `work/typetrees/2018.4.30f1.bin` and validate `port.py check`.
3. Build the Windows x64 (or Linux x64) dn2cpp package with `--2d` (2D game; Physics3D/NavMesh
   off) and run `audit_icalls.py`. Triage every missing/stubbed icall back to callers.
4. Fix compile/transpile blockers:
   - 2018.4 engine-module icalls/bindings in Radical (generic, version-guarded);
   - Mono BCL/XmlSerializer issues via port replacements where Radical should stay generic;
   - first port pass: stub Steamworks so no Steam/native calls occur (`PlatformStubs.cs` model).

Exit criterion: offline package starts, loads the first scene(s), renders the main menu to a
screenshot, and logs no fatal script exceptions.

### Phase 2 — PC gameplay bring-up

1. Port-level compatibility shims, reusing the old `tools/compat/RewiredShim` contract on
   `UnityEngine.Input` (game pad as last active controller, DualShock GUID, templates/glyphs,
   touch→mouse surface, binding persistence) rather than running Rewired's native plugins.
   Keep the shim small and derived from the actual used surface; adapt to Radical's input.
2. Honour Radical's sandboxed `persistentDataPath`; only patch save paths if the game's
   `SaveGameManager` still needs it. Check options save (`XmlSerializer` / BinaryFormatter) and
   legacy-save migration paths.
3. Drive a bounded route with `RADICAL_INPUT_SCRIPT`: boot → title → New Game intro chain →
   `MountainPath_North1` → one battle, with screenshots at fixed frames. Use
   `RADICAL_ICALL_TRACE`, `RADICAL_STATE_HASH`, frames/spikes logs to chase issues.
4. Compare against an independent reference: old-port device captures where applicable, or a
   Unity reference if one is available. Keep captures private under `work/`.

Exit criterion: reproducible scripted route through first playable area and a battle on PC, 0
critical icall gaps, visuals match reference within known shader/version differences.

### Phase 3 — PS Vita bring-up

1. Add the `vita` section (title ID, staged data path under `ux0:radical-data/<ID>/Data`,
   `platform: WindowsPlayer`, `physics3d`/`navmesh` false).
2. Shader inventory of all shipped shaders; author standalone Cg under `recovered/cg/` for the
   three custom shaders using the formulas already recovered in the old port, and confirm built-in
   coverage for the rest. Build `cg_programs` manifest; precompile on PC/Vita3K (never bulk on a
   console).
3. Configure Radical's Vita build host in local config; build `--arch armv7` dn2cpp package/VPK.
4. Stage data with `vita_staging.py` and run in Vita3K first (`vita_emu.sh`, frames/screenshots),
   then the configured console with screen-off runs and lock discipline. Watch memory, GC slice,
   texture/audio paths (FSB5 audio supported natively) and frame time.
5. Fix engine gaps generically in Radical where needed; keep game knowledge in the port.

Exit criterion: title → first playable area route passes in Vita3K and on console with screenshots
and clean icall/exception log.


### Phase 4 — Port the old port's visible changes

Only after the baseline runs: migrate the old port's player-facing changes — Vita input mapping
and button glyphs, QR social popups, remapped/removed PC options, menu/combat performance fixes
that are still needed, LiveArea packaging — using the old `docs/port-reference.md` as the
checklist and re-verifying each against the game rather than assuming the old IL patches still
apply. Most old IL workarounds (Rewired dropping, IL2CPP serializer workarounds, scene inlining,
texture re-encoding, HEVAG audio) should not be needed; drop what Radical makes unnecessary.

## Immediate next steps

1. Decide workspace layout and check out/build Radical on the Linux host.
2. Reset `ms-vita` to the port-template skeleton on `radical/initial-port`.
3. Initialize the game pack, generate the 2018.4.30f1 schema, and run the first PC build + icall
   audit. This answers the biggest unknown (2018.4 direct-Mono support).

## Progress log

### 2026-12-29 — Phase 1 PC rendering milestone

PC (Linux x64, DXVK-native) package boots headless and **renders the game**: the `MainScene`
mountain terrain and sprites draw to both camera render targets and the back buffer
(`RADICAL_RENDER_SHOT`, commitment `08b1d1a` plus the engine fixes below). Steam and Rewired are
stubbed at the port level; the build reaches the title flow (`MainMenu` loaded additively) with no
fatal script exceptions.

Engine gaps found and fixed in Radical (Unity 2018.4 data differs from the 2019.3+ layouts the
bindings were written against). These are generic, version-guarded engine changes on branch
`render/unity-2018-shaders`:

- **Shader programs:** 2018 stores a flat `m_SubPrograms` list (each entry with `m_KeywordIndices`)
  instead of nested `m_PlayerSubPrograms` tiers, so no D3D11 variant was built and every shader
  loaded with "nothing drawable".
- **Shader blob entries:** the decompressed entry table is `{offset, length}` pairs with no segment
  index (8 bytes, not 12), so DXBC entries never resolved.
- **Shader parameters:** each `SerializedSubProgram` carries its parameter metadata
  (`m_ConstantBuffers`/`m_VectorParams`/`m_TextureParams`/`m_Samplers`); there is no
  `m_ParameterBlobIndices`/`m_CommonParameters`, so constant buffers and textures were empty (every
  draw was black).
- **RenderTexture format:** before 2019.3 `m_ColorFormat` is a `RenderTextureFormat` (ARGB32 = 0),
  not a `GraphicsFormat`; reading it directly made every camera target colour-less.
- **Legacy Mesh icalls:** the Unity 2018 `Mesh::SetArrayForChannelImpl`/`SetIndicesImpl`/
  `HasChannel`/`GetAllocArrayFromChannelImpl`/`RecalculateNormalsImpl` signatures differ from the
  newer entry points. tk2d builds its meshes at runtime through them, so they were empty and the
  title menu drew nothing.
- **Legacy Color32 channel dimension:** Unity 2018's `set_colors32`/`GetColors` wrappers pass
  `InternalVertexChannelType.Color` with `dim=1` (a `Color32` is one element to them), while the
  native side must expand it to four components. Storing `dim=1` kept only the red channel (and
  alpha 0), so every runtime-built tk2d mesh — menu panels, text, buttons — multiplied to black.
  The 2018 bindings now force `dim=4` for the Color channel.

Also fixed in Radical's tooling: `tools/coverage/common.py` now resolves `GameAssembly.so` on POSIX
hosts (branch `tools/verified-assembly-platform`).

The title menu now renders and is interactive. A scripted route
(`docs/routes/title-to-intro.txt`, Return as Rewired `Confirm`) drives
**title → New Game → Select save slot → Choose Character Visuals → Name your character →
MountainPath_Intro**, with screenshots under `work/menu/` and `work/route/`.

Two more gaps fixed on the way:

- **uGUI input module:** the port's Rewired pass dropped the vendored
  `RewiredStandaloneInputModule`, leaving the scene `EventSystem` with no input module. The pass
  now retypes that class to `UnityEngine.EventSystems.StandaloneInputModule` instead of dropping
  it. The Rewired shim also maps `ToggleDirectKeyboardInput` to Tab so the name screen can leave
  its on-screen-keyboard mode.
- **IMGUI Event queue:** `UnityEngine.Event`'s icalls were stubs, so a focused `InputField` never
  received characters (`Event.PopEvent` returned false). Radical now implements the native Event
  record, its properties, and a per-frame event queue built from the latched legacy Input state
  (`Input.inputString`, `GetKeyDown`/`GetKeyUp`, modifiers) in `runtime/bindings/event.cpp`.

The dialogue overlap turned out to be stale scene objects, not the panel itself: Unity 2018's
legacy `SceneManagerAPIInternal.UnloadSceneNameIndexInternal` icall was stubbed, so
`SceneManager.UnloadScene` reported failure and every intro scene stayed loaded. A stale
`ProtagonistBig` from an earlier intro drew over the familiar-selection dialog. Implementing the
legacy icall (same logic as the `_Injected` overload) unloads `MountainPath_Intro` /
`KeepersStronghold_Intro`; the familiar dialog now renders cleanly
(`work/verify/shot-4250-rt-SecondCam.png`) and the run ends with only `MainScene` +
`MountainPath_North1` loaded. The `NarrationBackground` black panel is intentional (fixed 250x50,
black at 75% alpha).

Also in this pass:

- The Rewired pass now retypes `Rewired.InputManager` to an inert `MonoBehaviour` instead of
  dropping it, so the scene's InputManager object resolves and the missing-script warning is gone.
- Custom-projection cameras (tk2dCamera/PixelCamera2D, whose pixel cameras sit off-screen) sort
  transparent draws by projection-space depth rather than the placeholder transform.

## First playable area verified (2026-12-29)

The scripted route (`docs/routes/title-to-first-area.txt`) now runs title → New Game → name →
intro scenes → familiar selection and naming → first playable map (`MountainPath_North1`) →
movement, Jump climb, first Blob encounter and full combat (skills, crits, mana) → Combat Result
reward (43G, Blob Egg, Small Potion, Copper) → egg-hatch tutorial → in-game Menu → Inventory →
hatch Blob Egg → name "Blob" → tutorial follow-up → `TransitionRight`.
Key evidence: `work/verify/play-*.png` (8300 familiar name keyboard, 13600 ledge Jump prompt,
14200 Player Turn, 14600 combat UI, 18800 reward, 19800 hatch tutorial, 22300 in-game Menu,
22600 Eggs tab, 23100 Hatch popup, 24000 Hatched: Blob!, 27300/27800 follow-up dialogue,
29300 saving failed).

Engine fix in this pass (Radical `bindings/debug-log-legacy-overload`, commit `d297f18`):
Unity 2018/2019's `DebugLogHandler.Internal_Log(LogType, string, Object)` (3-arg, no LogOption)
was stubbed, so every `Debug.Log` from the game and from the Rewired shim was silently dropped.
Implementing it surfaced ~4,000 game messages, including the shim initialisation log and the
combat/achievement messages. `GetSpriteIDMapForGUID` is logged very frequently by the game.

Route notes (not engine bugs):

- `joystick1 axis 1` is Y (down); X (right) is axis 0. Holding axis 0 through the tutorial makes
  the player walk back into `TransitionRight` after the tutorial's MovePlayerAction(-16) pushes
  them out, so the `TouchTrigger` chain (753→738→770→783→763→768) re-fires and the tutorial
  dialogue loops. Release the axis once the encounter has started.
- The in-game menu is the `Menu` action (pad Start = joystick1 button 7); Inventory opens on the
  Eggs tab; Cancel is Escape; the egg flow is Egg → Hatch popup → "Hatched: Blob!" → name keyboard
  (Done) → "Name Blob?" popup. The name keyboard ignores Confirm in direct-input mode.

## Save/load verified: BinaryFormatter surrogates + ISerializable (2026-12-29)

The map-transition autosave now succeeds, survives its immediate reload, and reloads in a fresh
process from Continue. Engine work is Radical branch `runtime/nrbf-surrogates`, commit `ea57bd4`
(upstream-clean, based on `main`); the port branch carry is `dd2eeec`.

What the NRBF runtime now implements (`runtime/dn2cpp/dn2cpp_nrbf.cpp` and friends):

- **Surrogates.** `BinaryFormatter.Serialize`/`Deserialize` pass the formatter through the new
  `dn2cpp_radical_bf_serialize_ex` / `_deserialize_ex` entry points. The runtime reads the
  formatter's `_surrogates` selector and `_context`, asks the managed
  `SurrogateSelector.GetSurrogate(type, context, out selector)` for each object type, and uses
  managed `SerializationInfo`/`FormatterConverter`: `ISerializationSurrogate.GetObjectData` builds
  the member list on write; `SetObjectData` gets the members on read and its returned object
  replaces the placeholder (so `ReferenceableSerializationSurrogate` resolves an ID back to the
  world object, and `Vector3SerializationSurrogate` round-trips the struct).
- **ISerializable.** Reference types implementing `ISerializable` (Monster Sanctuary's
  `SaveGameData.ProgressionInts` is `Dictionary<string,int>`) serialise via `GetObjectData` and the
  standard `(SerializationInfo, StreamingContext)` constructor + `IDeserializationCallback.
  OnDeserialization`, matching the .NET BinaryFormatter wire shape rather than exposing internal
  fields. Info-bearing objects are constructed after all records are read, with member slots
  patched by normal fixups, so forward references inside comparer arrays/dictionaries work.
- **Fieldless BCL helper types.** `EqualityComparer<T>.Default` is a runtime-minted stateless
  singleton (`DefaultEqualityComparer<System.String>`); zero-field BCL reference types round-trip,
  and the default comparer singleton is recovered from the generic interface on read.
- **Roots.** `EngineCalledMethods.cs` roots `SurrogateSelector.GetSurrogate`,
  `FormatterConverter..ctor`, and `SerializationInfo..ctor/AddValue/GetValue`;
  `RadicalBackend.cs` additionally roots BCL `ISerializable.GetObjectData`, serialization
  constructors, and `IDeserializationCallback.OnDeserialization` for BCL classes in the compiled
  image. Bridge test failure stubs gained the two `_ex` symbols.

Evidence:

- `docs/routes/title-to-first-area.txt` through `TransitionRight`: no `InitSavegames exception`
  after the transition, autosave + immediate `LoadSaveGame` succeed, and the run reaches
  `MountainPath_North2` (`work/verify/shot-29000-rt-SecondCam.png`). The old route's later
  `Return` taps now advance the new map's Blob encounter (`shot-29600-rt-SecondCam.png`).
- Independent `tools/coverage/nrbf.py` parse of the resulting `Savegame1.dat`:
  `CurrentSceneName = MountainPath_North2`, `PlayerName = Vita`, `Gold = 113`, `ActiveMonster`
  contains Blob and Wolf, and `ProgressionInts` is a standard ISerializable Dictionary with four
  `KeyValuePair` entries (`BlueCavePlatform1..3`, `MapRegionsFullyExplored`).
- `docs/routes/save-quit-continue.txt`: fresh process → title Continue → Load Game slot (three
  confirms) → `MountainPath_North2`; in-game Menu shows Vita with 113G, Blob Lv1 and Wolf Lv1
  (`shot-1800-rt-SecondCam.png`), nine Down presses land on **Save & Quit**
  (`shot-3000-rt-SecondCam.png`); activating it returns to the title at frame 3326
  (`shot-3800-rt-SecondCam.png`); Continue loads `MountainPath_North2` again at frame 4352
  (`shot-4500-rt-SecondCam.png`). The re-saved file still contains the four `ProgressionInts`
  entries after the load → save → load round-trip.

Not exercised yet: `ISerializable` on value types, custom surrogates whose members need
`IFormatterConverter` numeric/string coercions (exact declared types work), and reading official
PC saves with non-default dictionary comparers.

The runtime stubbed icalls are down to a handful of benign ones across this route (`BoxCollider`
getters, audio pitch/one-shot helpers, `GUIUtility.get_systemCopyBuffer`,
`Physics2D.defaultPhysicsScene`); `DebugLogHandler.Internal_Log` is now implemented.

## Vita bring-up (2026-12-30)

The pack already carries the `vita` section (`MSVT00001`, `ux0:radical-data/MSVT00001/Data`,
`WindowsPlayer`). Work so far:

- **armv7 package** builds locally with
  `build.py --pack recovered --work work --arch armv7 --backend dn2cpp recover repair link il2cpp package`
  (~37 s). The static audit (`audit_icalls.py --cpp-dir work/recovered/armv7-release-dn2cpp/il2cpp/cpp
  --no-physics3d --no-navmesh`) reports **0 Class 1 (Vita-only parity) gaps**; the 21 Class 2
  signature mismatches and 94 Class 3 stubs are identical on PC (pre-existing, mostly
  UnityWebRequest/ParticleSystem/TextMesh/PhysicsScene entries).
- **Cg** for the game-specific shaders now lives in `recovered/cg/` (`sprite.vert.cg`,
  `16bit.frag.cg`, `tk2d-blend.frag.cg`, `particle-standard-unlit.frag.cg`, `cg-programs.txt`):
  `16bitMonsters/{Blend,Additive}VertexColor`, `tk2d/BlendVertexColor` (recovered PC math with a
  guarded `_Color` fade), plus `Particles/Standard Unlit` pass 2 for the serialized
  `_ALPHABLEND_ON` and no-keyword variants (`albedo = tex * _Color * vertexColor`; alpha kept for
  `_ALPHABLEND_ON`, else 1; `Default-ParticleSystem` uses it with `_ALPHABLEND_ON`).
  `vita.cg_programs` points at the manifest and the package embeds `cg/`; everything else the
  game draws is a built-in program.
- **Unity 2018 keyword resolution fix**: 2018.4 shaders have no `m_KeywordNames`; their flat
  `m_KeywordIndices` index the pass `m_NameIndices` map. Radical now interns those names into
  `ShaderData::keyword_names` (branch `render/unity-2018-shader-keywords`, PR candidate #10 in
  `docs/upstream-prs.md`), so variant selection picks the material's keyword variant. This is what
  let `Particles/Standard Unlit` pass 2 match `_ALPHABLEND_ON` instead of logging `keywords: none`.
- **Local VPK build**: configured against the installed vitasdk (GCC 15.2) and `work/dn2cpp`
  (`RADICAL_VITA_LTO=OFF` for the first build). The `vita_host` Docker image is only needed to run
  in Vita3K, not to compile/link the VPK.
- **Linux-host transpile fix (`--dn2cpp-bcl`)**: on a Linux host, `--auto-ref` transpiles against
  the POSIX .NET CoreLib and emits `SystemNative_*`/`CryptoNative_*` P/Invokes, but the Vita
  runtime implements the Windows CoreLib P/Invokes (`dn2cpp_win32_vita_shim.cpp`), so the link
  fails. Radical's `build.py` now accepts `--dn2cpp-bcl DIR` naming a target framework directory
  (a Windows .NET 11 runtime pack); the transpile then emits `CreateFileW`/`ReadFile` etc. The
  generated cpp has 0 `SystemNative_*` references. This is generic tooling, not a game hack.
- **Local environment notes** (not repo changes): `/home/ksymph/vitasdk` needed `dlfcn.h` copied
  from `/usr/local/vitasdk` (which in turn lacks `SceNpCommunicationSignature`); the Windows
  runtime pack is under `work/dotnet-win/` (gitignored).

- **First Vita3K boot (local Vita3K 0.2.1, real display)**: the VPK installs and boots to
  `MainMenu` → `MainScene`; the title screen renders and is interactive (observed on the
  display). The game's Cg (and the built-ins it uses) compile with `libshacccg.suprx`, and 300
  frames ran to completion (`RESULT exit 0`). Steady-state frame ~16–17 ms in Vita3K; C heap
  ~31 MiB used / 60 MiB peak, CDRAM 38.5 MiB, GC heap 50 MiB, kernel free user 268 MiB.

Findings from the boot:

- **Memory**: with scene-texture prewarm and audio preload/decompress on, `MainScene` load
  reached 282 MiB C heap and hit `std::bad_alloc` in frame 1. `RADICAL_SCENE_PREWARM=0`,
  `RADICAL_AUDIO_PRELOAD=0`, `RADICAL_AUDIO_KEEP_COMPRESSED=1` drop the peak to 60 MiB. (Same
  trap the old port recorded: preloaded decoded audio.) These three defaults are now in
  `vita.env` in `recovered/game-pack.json` and emitted into `app0:radical-game.txt` (override via
  `run.txt` still wins). A rebuilt VPK verified with those `run.txt` overrides removed: the log
  shows `env RADICAL_AUDIO_KEEP_COMPRESSED=1` / `RADICAL_AUDIO_PRELOAD=0` /
  `RADICAL_SCENE_PREWARM=0` from the pack, C heap peak 60.0 MiB, `RESULT exit 0`, no `bad_alloc`.
- **Vita3K readback**: `RADICAL_RENDER_SHOT` returns all-zero pixels on this machine, and
  Radical's own engine probe fails 13 of its readback/clear/stencil/shadow/paletted checks
  identically under Vulkan and OpenGL, lavapipe and the Intel GPU, offscreen and on the display.
  So visual verification here needs the display (or a fixed emulator) rather than screenshots.
- **Particles/Standard Unlit pass 2 Cg**: the boot draw with the keyword fix is
  `_ALPHABLEND_ON`; `particle-standard-unlit.frag.cg` (with shared `sprite.vert.cg`) covers the
  `_ALPHABLEND_ON` and no-keyword variants. Both its vertex and fragment programs compile with
  `libshacccg.suprx` in Vita3K (`shader cache miss ... Particles/Standard Unlit pass 2
  vertex/fragment (the game's, for _ALPHABLEND_ON)`), and the rebuilt run has 0
  `drawn with no Cg program` lines. PC run with `--cg-programs recovered/cg/cg-programs.txt`
  also has no missing-Cg warning for it. `SOFTPARTICLES_ON` / `_ALPHATEST_ON` are not yet
  implemented (not used by `Default-ParticleSystem`).

Next: run the title → New Game route on the display and compare against the PC captures; add a
proper texture budget if needed. The manual check should record what is visible on the display
at title, New Game → intro, and the first area (`MountainPath_North1`), plus `radical.log`,
`frames.tsv` and memory/timing lines from the game's `ux0:data/radical-game/MSVT00001/` folder.

