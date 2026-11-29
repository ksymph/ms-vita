# Blueprint — porting a Unity game to the PS Vita

A playbook distilled from a complete Unity → PS Vita port (Monster Sanctuary), kept deliberately
exhaustive as a starting point for other ports. What to measure, how to structure the pipeline, and
the pitfalls that cost the most time. Everything here was measured on **Unity 2018.2.19f1 + PS Vita
SDK 3.570.071**, but the patterns generalize to other Unity versions that still ship PS Vita
support.

For the concrete implementation in this repository see [build.md](build.md) and
[port-reference.md](port-reference.md). The measured input table is
[input-mapping.md](input-mapping.md). This page is reference material; it is not needed to build or
change the port.

---

## 1. When this approach applies

- You own the game and have no source code.
- It is a Unity game whose player data (`*_Data/` with `Managed/`, `globalgamemanagers`, `*.assets`)
 you can read.
- You have a Unity editor version that still supports PS Vita (2018.2.19f1 is the last usable one
 here) plus the PS Vita build module and a licensed Sony SDK.
- You are willing to patch the shipped managed assemblies and reuse the shipped assets.

This approach **patches** the assemblies; it never decompiles the game into C# and rebuilds it.
Scene/prefab references resolve by assembly name, type name and field name, and recompiling breaks
all three.

---

## 2. Reconnaissance (before writing any code)

Collect these facts; every later decision depends on them.

| Question | How | Why it matters |
|---|---|---|
| Unity version, target platform, scripting backend | `globalgamemanagers` header, `*_Data/app.info`, `Managed/Assembly-CSharp.dll` headers | Determines the editor version you must obtain |
| Rendering path / colour space | `PlayerSettings` in `globalgamemanagers` | Gamma vs linear changes every shader |
| Scene list and order | `BuildSettings` in `globalgamemanagers` | The **first** scene is usually not the “menu” |
| Managed assemblies and their references | `dnfile`, `ilspycmd -l`, or Mono.Cecil | Finds middleware (Rewired, Steamworks, DOTween, TMP) before you hit it |
| Custom shaders | asset inventory (`UnityPy`) | AssetRipper 2.0 exports dummies; old 1.3.5 exposes the compressed DXBC blob |
| Texture inventory and sizes | `UnityPy` (`m_CompleteImageSize`) | The memory budget, and whether atlases may need splitting |
| Audio inventory and formats | `UnityPy` (`m_Resource.m_Size`) | Vita may not decode them (§4.11) |
| Input middleware | assembly references, `Rewired_Core.dll`, `InControl`, `InputSystem` | These break IL2CPP/AOT and usually must be replaced |
| Platform services | `Steamworks`, `Team17.*`, `XboxLive`, `PS4/*` types | They call native code that does not exist on Vita |
| Use of `System.Reflection.Emit` / `XmlSerializer` | grep the decompiled IL | IL2CPP cannot run them (§4.5) |
| Persistence paths | grep `persistentDataPath`, `GetFolderPath` | Empty on PSP2; saves need redirecting (§4.12) |
| Scene/map graph | scene `MapSettings`/`MapData`, or a serialized `WorldData` asset | The first playable area is a chain of scenes; a missing link is a crash (§4.15, §4.20) |

Cosmetic but useful: `ilspycmd -p -o out Assembly-CSharp.dll` decompiles the whole game in seconds
and makes grepping for behaviours (`Awake`, `Start`, `Update`) practical.

---

## 3. Pipeline architecture

Five core stages, each independently re-runnable, with generated output outside version control:

| Stage | Input | Output | Host |
|---|---|---|---|
| `rip` | game folder | Unity project at the target editor version | native |
| `code` | exported assemblies | patched assemblies + shims | native |
| `project` | rip + patched assemblies | buildable Unity project | native |
| `build` | project | player (`*.self` + `Media/`) | Windows/Wine |
| `package` | player | VPK | native |

Keep `rip`/`project`/`package` native: they are file manipulation with a Python driver, and every
minute inside Wine is a minute that can hang. Only `build` (and linking, when the backend is
IL2CPP) genuinely needs the editor.

**Stage discipline:** one change per stage, verify each stage’s output, and keep a manifest of
input/output hashes. When something breaks later, the stage boundary tells you where to look.
Data-driven rules (`*_rules.py`) are better than hand edits because the project is rebuilt from the
rip every time.

---

## 4. The pitfall catalogue

Ordered roughly by how much time each one cost. Each entry: symptom → cause → fix.

### 4.1 Unity binds plugin MonoScripts by **file name**

- **Symptom:** every `MonoBehaviour` in every scene is “missing script”; `MonoScript.GetClass()`
 returns null; the scene loads but nothing runs.
- **Cause:** a plugin named `Assembly-CSharp.dll` collides with the assembly Unity generates from
 loose scripts.
- **Fix:** rename the assembly **and the file** to a non-reserved name (e.g. `MyPort.Game.dll`),
 keeping the exported `.meta` so the GUID survives. Binding is all-or-nothing per assembly: one
 unresolvable `AssemblyRef` zeroes the whole assembly.

### 4.2 AssetRipper’s `DllExportWithoutRenaming` rewrites assemblies

- **Symptom:** the exported `Assembly-CSharp.dll` has a different size and SHA-256 than the source.
- **Cause:** metadata tokens are renumbered during export.
- **Fix:** do not use the source hash as the exit criterion. Compare structure (types, methods,
 fields, references) and reference resolution; diff a decompile for release confidence.

### 4.3 Editor version downgrade (e.g. 2018.4 assets into a 2018.2 project)

- **Symptom:** `TypeLoadException: UnityEngine.ExecuteAlways`, thousands of stack traces during
 preview generation, a multi-GB editor log.
- **Cause:** 2018.4 modules (`Unity.TextMeshPro.dll`, `UnityEngine.TextCoreModule.dll`) cannot load
 in 2018.2.
- **Fix:** drop modules the game’s managed code never references (check `AssemblyRef` first). Also
 remember Unity 2018.2’s editor compiles **C# 4**: no expression-bodied members, no `out var`, no
 pattern matching in editor scripts.

### 4.4 Texture compression: the backend’s “automatic” can be unsamplable

- **Symptom:** the game runs (scene loaded, 60 fps, input works) but **everything textured is
 invisible**; only a few sprites draw — typically generated textures (`Font Texture`,
 `Default-Particle`) and particles.
- **Cause:** `platformSettings` left at `Automatic`, and the PS Vita backend resolves that to
 **DXT5**; shipped assets may also be **BC7**. The PowerVR SGX543 samples both as black.
- **Diagnosis that actually finds it** (do this early!):
 1. draw a quad with a *generated* texture (proves the render path),
 2. draw the same quad with the game’s atlas texture (proves the texture),
 3. inspect the **packed player** with `UnityPy` and read `m_TextureFormat` per `Texture2D`.
 `RGBA32 = 4`, `DXT5 = 12`, `RGBA4444 = 13`, `BC7 = 25`, `PVRTC_RGBA4 = 33`.
- **Fix:** write an explicit `buildTarget: PSP2` override into every `*.png.meta`. PVRTC/ETC2 are
 accepted by the importer but converted to DXT5 by the player build. Only uncompressed formats
 survive; `RGBA32` and `RGBA4444` both render. Use `RGBA4444` to halve memory on large, visually
 tolerant sheets.
- **Verify in the player, not the project.** The editor’s importer settings lie about what the
 player build actually packed.

### 4.5 IL2CPP cannot do `Reflection.Emit`, and `Awake()` throwing is silent

- **Symptom:** boot stops with an exception in `Awake`, and the game then does nothing at all — no
 menu, no input, steady frame rate.
- **Cause:** `UnityEngine` skips a behaviour’s `Start()` when its `Awake()` throws, and IL2CPP
 cannot implement `XmlSerializer` (`AssemblyBuilder::basic_init`) or similar Emit-based code.
- **Fix:** replace those methods (`method-return`/a serializer helper), and instrument the boot with
 a `guard` that wraps init methods in `try/catch` and logs `Type::Method threw: …`. Release IL2CPP
 stack traces are usually empty (`at <0>:0`); a development player gives real frames.

### 4.6 YAML ` #` silently truncates strings

- **Symptom:** a duplicate-key exception from a dictionary built from serialized data
 (`ArgumentException: An item with the same key has already been added. Key: X`).
- **Cause:** AssetRipper writes scalars containing ` #` unquoted; YAML treats ` #` as a comment, so
 `Key: Monster Journal #` imports as `Monster Journal` and collides.
- **Fix:** quote every unquoted scalar containing ` #` across `*.prefab`/`*.unity`/`*.asset` in the
 `project` stage and fail if any remain. Text scanning cannot detect it — compare the *imported*
 data (a small editor audit).

### 4.7 The linker drops assemblies nothing references

- **Symptom:** a subsystem’s log line never appears; strings from that assembly are absent from
 `global-metadata.dat`; `link.xml` appears to be ignored.
- **Cause:** UnityLinker removes whole assemblies that are unreachable, regardless of `preserve`
 attributes.
- **Fix:** make something the game already calls reference it (e.g. a static constructor in a class
 the game uses), and assert its strings exist in the built player’s metadata.

### 4.8 “Just build the menu scene” is wrong more often than you think

- **Symptom:** the menu scene loads, `GameController.Instance` is null forever, everything logs
 “… is null”, no input path exists.
- **Cause:** the menu is one half of a bootstrap: `Menu.Start()` reloads a bootstrap scene when the
 game’s root object does not exist yet, and that scene re-loads the menu **additively**.
- **Fix:** read the menu’s `Start()` before trimming the scene list. Keep the bootstrap scene in the
 build, and remember that additive loads do not change `SceneManager.GetActiveScene()`.

### 4.9 Input middleware (Rewired/InControl) usually has to be replaced

- **Symptom:** IL2CPP fails inside `il2cpp.exe` on the middleware’s obfuscated metadata
 (`Invalid method 'null' found in vtable`, unfillable interface slots); Mono AOT crashes in
 `mono_class_inflate_generic_type`.
- **Fix:** derive the *surface* the game actually uses (`deps`/`refs-to` analysis), write a small
 shim over `UnityEngine.Input`, drop the vendored integration types that override the middleware’s
 contract, and **gate the stage** on “0 unresolved references”.
- **Controller identity is part of the shim.** If `GetLastActiveController` returns the keyboard
 whenever the pad is idle, the game switches to keyboard UI between presses (text fields, key-name
 prompts). On a device with no hardware keyboard, report the pad as last active unconditionally.
- **Glyph prompts need template element names.** An empty `Controller.Templates` makes the game
 fall back to a neutral button even when the pad is active. Mirror the platform’s
 `hardwareTypeGuid` and the `IControllerTemplateElement.descriptiveName` strings its glyph
 dictionary uses (for PlayStation, `Action Bottom Row 1` → Cross).
- **Empty shim collections are not automatically safe.** A shim that returns `new T[0]` for a
 save-data array can still crash: IL2CPP release codegen may emit an unchecked `ldelem.ref`, and a
 game that assumes at least one entry (`OptionsSnapshot` reads `keyboardMapSaveData[0]`) then
 dereferences null. Match the count the game indexes and give each entry a valid object; seed any
 element-map lists the UI walks so “no binding” checks do not lock menus.

### 4.10 Rendering rigs: measure, do not assume

- **Symptom:** the game is alive and 60 fps, the frame is 100 % black, and cameras/positions look
 “obviously wrong”.
- **What actually helps:** dump every camera (name, depth, clearFlags, cullingMask, ortho size,
 position, rect, render-texture target), read the cameras’ render textures, and **capture the back
 buffer to a PNG**. `Renderer.isVisible` is per frame across all cameras; use
 `GeometryUtility.CalculateFrustumPlanes` when you need “does *this* camera see it”.
- **Cautionary tale:** a camera with `m00 = 0.004` where its siblings had `1.13` looked like a
 degenerate projection; it was a correct pixel-perfect ortho. The real bug was the texture format
 (§4.4). Two independent-looking oddities may share one cause.

### 4.11 Audio clips may not decode

- **Symptom:** `Cannot create FMOD::Sound … Unsupported file or audio format` at roughly one per
 second, forever.
- **Cause:** Vorbis assets on a Vita audio backend without a Vorbis decoder.
- **Fix:** re-import to the platform-native compressed format (HEVAG on Vita,
 `AudioCompressionFormat.HEVAG = 5`) in the `project` stage via a platform `AudioImporter`
 override; or mute the play entry points (`method-return`) so the log stays usable. Never leave a
 per-frame error loop in a port: it buries real failures and costs CPU.
- **ATRAC9 trap:** the enum contains ATRAC9 (9), and Sony’s `libatrac9.dll` makes the editor import
 it, but the PSP2 FMOD backend rejects the packed ATRAC9 data at runtime with
 `Cannot create FMOD::Sound … (Error loading file.)`. The enum being present does not mean the
 backend implements it. Trust the platform manual’s native format and verify **audible playback**,
 not just that the player contains `AudioClip` objects.
- **Silent-failure trap:** if the platform’s encoder DLL is missing, the import fails and Unity
 **drops every AudioClip from the player while the build still exits 0**. Add a doctor check and
 verify the packed player contains `AudioClip` objects with the expected compression format.
- **Platform key shape:** Unity’s audio override is keyed by the integer `BuildTargetGroup` value
 (`18` for PSP2 on 2018.2), unlike texture overrides which use `buildTarget: PSP2`.
- **Memory trap:** `preloadAudioData` is independent of compression. The rip preloaded most clips;
 a scene-load preload then allocated a 24 MB decoded FMOD sample and exhausted the app heap. Set
 `preloadAudioData: 0` on every clip and use `AudioClipLoadType.Streaming` for long music; keep only
 short effects compressed-in-memory. Verify `m_PreloadAudioData = false` in the packed player.

### 4.12 Persistence and platform checks

- `Application.persistentDataPath` is **empty** on PSP2 and `Environment.GetFolderPath(Personal)`
 resolves under the read-only `/app0` image. A game that builds `Personal/My Games/...` plus a
 `persistentDataPath` fallback therefore fails on both paths. Rewrite the game’s path-builder
 methods, not one call site: Monster Sanctuary has five (`GetSavegamePath`,
 `GetRelativeSavegamePath`, `GetFalllbackPath`, `GetBaseSavegamePath`, `GetSavegameReadPath`), all
 `string -> string`, so the `code` stage replaces each body with
 `"ux0:data/<Game>/saves/" + fileName` (`ret-concat`). Disable the PC-to-Vita legacy-save migration:
 it parses paths with `\` and mis-handles Vita `/` paths.
- After the path is writable, the serializer is the next risk. `XmlSerializer` builds its serializer
 with `Reflection.Emit` (unsupported by IL2CPP). If the options classes are plain `[Serializable]`
 field bags, `BinaryFormatter` is the shortest path; put it behind a helper in the always-loaded
 boot assembly and patch the four game methods. The helper creates the directory and catches/logs
 failures so a bad file falls back to defaults instead of crashing. Still verify it on the target
 — a save that fails silently is worse than a crash.
- Platform services (Steamworks, Xbox, PSN) call native libraries that do not exist. Patch the entry
 points so they take the game’s own “offline” branch; a `DllNotFoundException` caught by the game
 is usually fine, but a catch-all that calls `Application.Quit()` is not.

### 4.13 Wine-specific traps (if the build host is Linux)

| Trap | Fix |
|---|---|
| Unity dies at load with `c0000135` | Missing `wldap32`; generate an ordinal-32 stub + `WINEDLLOVERRIDES="wldap32=n"` |
| Build hangs after `CountProjectFiles` | Unity’s PSP2 postprocessor runs `psp2ctrl plist`, which needs the Windows-only FSD driver; stub `psp2ctrl.exe` |
| MSI refuses to install (`rc=67`) | Publishing Tools’ launch condition wants.NET 3.5 SP1; pass `NETFRAMEWORK35_SP_LEVEL=1` |
| Build dies when the agent shell exits | Detach it (`setsid nohup`) — children of `flatpak-spawn` are reaped |
| Multi-GB editor logs / slow builds | Unity 2018.2 logs one warning per object while packing scenes; send the log to `NUL` and use a status file |
| “Build Cancelled” in 25 s | Stale `Temp/StagingArea`; delete it before each build |

### 4.14 Shader bodies: recover the DXBC before hand-authoring

AssetRipper Free/2.0 exports `//DummyShaderTextExporter` bodies. Read the contract from the shipped
assets first — properties, blend mode, cull/ztest/queue, and which materials use it — but do **not**
stop there if the visual result depends on shader math. Old AssetRipper **1.3.5** exposes the
shader’s `m_CompressedBlob`; the blob is LZ4 with compressed/decompressed length tables, and
decompressing it yields the actual `DXBC` vertex/fragment programs. Disassemble those with 3Dmigoto’s
`cmd_Decompiler.exe -d` (runs under Wine) or an equivalent DXBC tool. The resulting few instructions
tell you the exact transfer, alpha handling and any piecewise curve.

This matters because static colours can fit a simpler model by accident. Monster Sanctuary’s menu
tint looked like a plain 2× from #FE/#FF screenshots, but the real fragment was
`2*min(tint,0.5)*tex` plus a `2*max(tint-0.5,0)` highlight blended toward white. Every value <= 0.5
matched the 2× exactly; only the 0.75 hover endpoint differed, so the static colours were perfect
while the hover pulse vanished. Recover the code when an animation disappears.

Keep the `.meta`/GUID when replacing the exported shader. Engine built-ins shadowed by dummies should
be deleted and their materials re-pointed at the real built-in fileIDs.

### 4.15 “New Game” loads a *chain* of scenes

The first playable scene is rarely the scene the menu names. Decompile the menu’s action (for Unity:
`GameController.LoadStartingArea` → `SceneManager.LoadScene("…")`) and then follow the cutscene
graph: every `ScriptOwner` in a scene references node assets, and the node with a `TargetMap` field
names the next scene. Monster Sanctuary’s chain is `MountainPath_Intro` →
`KeepersStronghold_Intro` → `MountainPath_North1`; building only the first one still ends on the
transition fade (black screen, music playing) because the second `LoadScene` fails. Add every link
together, and log every `sceneLoaded` event so a missing link is one line, not a mystery.

### 4.16 Preserve the editor import cache correctly

Rebuilding the generated project from the rip on every `project` run is right (it keeps the tree
reproducible), but the `Library/` import cache is tens of GB and is the difference between a
5-minute and a 20+ minute build. Move it aside, copy the rip, then **replace** the copied `Library/`
with the cache — never `move(cache, out/Library)` while `out/Library` already exists, because that
nests a full cache inside the previous one on every rebuild (measured: 61 levels, 35 GB, and Unity
still cold-imported because it only reads the top-level cache). Keep the rip’s own `Library/` as the
baseline for a first build. Verify the layout after `project`: one `Library/`, no
`.library-cache-*` inside it.

### 4.17 Asset → scene references can hang the build dependency walker

A serialized asset (ScriptableObject/MonoBehaviour `.asset`) that references a GameObject in a
scene, where that scene also references the asset, produces a cycle Unity’s build dependency walker
does not survive. Symptom: staging data is written normally, then the editor spends 40+ minutes
inside `BuildPlayerInternalNoCheck` logging `Do not use ReadObjectThreaded on scene objects!` per
object, with RSS climbing past 6 GB and no child process (so it is *not* IL2CPP or the linker). The
same project without that asset builds in ~2 minutes; the cycle is visible as
`{fileID: <scene object>, guid: <scene guid>, type: 2}` inside an `.asset`.

Fix it by removing the reference: if the field is only a convenience object (a coroutine/`Timer`
host), null it and rewrite the read to a live object (`redirect-field-get`) rather than pointing it
at another scene — that still imports a whole scene as a dependency and can loop again. When the
reference is gameplay data (cutscene `ScriptNode.Target`/`Narrator`), inlining is better: copy the
offending asset YAML into the scene with fresh fileIDs, rewrite the scene's GUID reference and the
asset's scene-object references to local `{fileID: …}` values, and leave the original `.asset`
unreferenced. Two subtle traps cost two failed builds here: (1) check the **whole asset closure**,
not just assets directly referenced by the scene — `scene → A → B → C → scene` still hangs if C is
the only one that points back; (2) build the complete old→new fileID map before rewriting any
copied document, otherwise earlier documents keep external references to later ones. Map and
rewrite in two separate phases. Add an exit criterion to the asset stage: scan the build scenes'
referenced `.asset` closure for their own scene GUID. Exclude Unity's `LightingData.asset`, which
is a legitimate scene sub-asset.

### 4.22 A "harmless" per-frame Debug.Log is a real allocation and CPU cost

A log sink that coalesces identical lines still pays for the string construction, boxing and
`Debug.Log` call on **every** invocation. `ButtonView::GetSpriteIDMapForGUID` was called 400–600
times a second while a prompt was visible and emitted 722 coalesced lines in a 10-minute run;
removing the five-instruction log prefix and caching the result by GUID is a cheap, measurable win.
Gate it in the build stage (assert the exact IL prefix and that no branch targets it) and in
packaging (the literal must be absent from IL2CPP metadata), so a game update cannot silently bring
the hot path back. A thin cache wrapper that keeps the original method name avoids changing call
sites — **but** a `Dictionary<Guid, Dictionary<string,string>>` static field made Unity 2018.2
IL2CPP abort with `Assertion failed: m_ArrayField != SCRIPTING_NULL`. Measure the log removal on
its own before adding generic caching back.

### 4.18 `AudioMixer` parameters may be ignored by the console backend

A common BGM pattern is two `AudioSource`s faded with
`AudioMixer.SetFloat("Volume1"/"Volume2", dB)`. The PSP2 backend accepts the call and does nothing,
so the “faded out” source keeps playing at full volume — the symptom is two music tracks layered
after a battle or a track change. `AudioSource.volume` *is* honoured. Mirror the crossfade into it
from a sidecar component (read the game’s `isCrossFading`/`isFadingOut`/timer/max-volume fields by
reflection and set `volume` every frame); the game usually never touches `AudioSource.volume`, so
the fallback cannot fight it. Respect the game’s silence/fade-out flags or you will un-mute a
`FadeOutBGM`.

### 4.19 A GC expand failure in the dump is OOM, not a bug

A prefetch abort at `psp2_get_mem` ending in `bkpt`, with `GC_expand_hp_inner` /
`GC_collect_or_expand` / `GC_allocobj` near SP, means the Boehm heap could not get its next 64 KB
block. The game did not dereference anything bad; it hit the app memory ceiling. Correlate the crash
time with the log’s last `heap=` and add profiler telemetry
(`Profiler.GetTotalAllocatedMemoryLong/ReservedMemoryLong`) rather than guessing.

Typical causes on a port: the game only cleans up on Single-mode scene loads while levels are
additive (so old-scene atlases stay resident), and it never calls `Resources.UnloadUnusedAssets`.
Call it at safe points (scene *unload*, combat/menu closed). The managed heap needs its own watchdog:
Unity titles often allocate per-frame garbage (debug strings, UI/pathfinding temporaries) and collect
only on scene changes, so a port that plays for a few minutes can climb 10 MB without doing anything
unusual (measured: ~10 MB in 20 s of walking). Sample `GC.GetTotalMemory(false)` a few times a second
and call `GC.Collect()` after a few MB of growth **in every game state**, plus before known
allocation bursts (combat start, scene load). Collecting only while a menu is open is too narrow —
the crash will happen at the next battle. If periodic collection is not enough, the parked levers
are texture resolution/format and in-memory SFX.

**Measure what an unload reclaims before you keep it.** An unload costs one main-thread liveness
traversal of the live object graph, so it scales with how much is loaded, not with how much is
garbage. In the 2026-11-24 47-minute log all 72 unloads of the session reclaimed **0 MB** (`alloc=` before and after are
equal to the megabyte) and each still cost 0.4–1.9 s. Log before/after `alloc` plus the wall time and
the `GC.Collect` time; an unload that prints `90MB -> 90MB` on every transition is pure stall.
Unloading *after* the new scene is up is the expensive, useless case — the old scene's assets became
unreferenced at `sceneUnloaded`, which is where the request belongs.

**The collection threshold is a stall budget, not a safety margin.** Time the collection itself
(`gc=`): on the Vita a full Boehm mark-sweep of a 57 MB live heap is a flat **~340 ms** whatever it
frees, and the session cost is `garbage generated / threshold × 340 ms`. Where the garbage comes from
decides whether the threshold matters at all — in the same log 90 of 96 threshold collections were in
combat (one per 12.7 s, ~19 MB/min of managed growth) against 150–300 s apart while exploring (under
1 MB/min). Raising the threshold buys proportionally fewer pauses for a proportionally higher peak
heap, so get the soak before trading headroom.

### 4.20 A “next screen” crash can be an unpacked scene

When a port packs only a hand-picked scene list, map transitions to any scene outside that list call
`LoadScene` on a missing scene: Unity logs `Scene '…' couldn't be loaded`, the old scene is already
unloaded, and the game then dereferences the missing map/player (often with no useful dump). Before
testing a route, look up the world-map graph: each `MapSettings`/`MapData` has a minimap `Position`
and `Size`, and neighbours are the entries whose rectangles touch. In Monster Sanctuary the first
area is `MountainPath_North1` at (-7,1), 2×1; east is `MountainPath_North2` (-5,1), and
`MountainPath_Center2` (-5,0) is south of North2. Add the reachable screens (they often share
atlases, so the VPK grows by only a few hundred KB), or guard `ChangeScene` with
`Application.CanStreamedLevelBeLoaded` so a missing scene is a message, not a black screen.

### 4.21 A Unity PS Vita player cannot quit cleanly — do not ship an Exit item

`Application.Quit()` is a no-op in a Unity 2018.2 PSP2 player, so a PC menu's Exit item does
nothing. Calling `sceKernelExitProcess(0)` looks like the fix and is not: called from the menu
callback the console reports a crash and writes no dump; called from a managed worker thread it can
return to the LiveArea, but only because the worker was still sleeping when the C runtime began its
teardown. The teardown asks libc for thread-specific data and Unity's main thread is not a pthread
thread, so `pthread_getspecific` dereferences `-1` inside Unity's `pthread.suprx` (`DFAR=0xdf`,
`R0=-1`). `_Exit` would skip the teardown, but IL2CPP's generated C++ cannot name it (`_Exit` is
ambiguous with `std::_Exit`), and a `DllImport("SceKernel")` is a runtime module load that fails
with `DllNotFoundException` unless it uses `__Internal`.

**Fix:** do not ship the item. Vita games are left with the PS button → *Close Application*. Hide
the PC item in **two** places: drop it from the runtime list (the list is normally built in `Start`)
and deactivate its GameObject. One half alone is wrong — the menu item component calls
`gameObject.SetActive(true)` when it is added, so a deactivated item that is still listed is
selectable and invisible; an item that is dropped from the list but left active still draws at its
authored position. If the menu uses fixed item positions, the remaining items keep their slots, so
expect a gap rather than a re-layout.

### 4.22 Correlate frame time with *resident object counts*, not just elapsed time

A session-long FPS slide is easy to misread as thermal throttling or GC tuning, because both frame
time and time-in-session rise together. In one 25-minute session, p50 rose 19.8→53 ms and looked
like a time problem. Partial correlation showed the truth: r(p50, meshes)=0.835 but
partial r(p50, time | meshes)=0.169, and when mesh growth stopped at ~4,750 the p50 stopped with it.
The cause was a UI cache that instantiates one prefab per explored map tile and never cleans up;
each clone owns a tk2d `Mesh` flagged `DontSave | DontUnloadUnusedAsset` (52), so it cannot be
reclaimed by `UnloadUnusedAssets`.

**Method:** sample resident object counts (`Mesh`, `Texture2D`, `Material`, `AudioClip`, renderer
counts) at each on-demand dev dump, exclude perf windows with few samples (transition hitches have
n=7–99 and p50 dominated by one multi-second stall), then compute partial correlations to separate
"growth" from "time". A cache that is *bounded* explains a plateau; a leak keeps climbing. On a
memory-constrained console, a PC build's harmless high-water-mark cache becomes a per-frame cost —
audit `Instantiate` sites whose only cleanup is a `Clear()` nobody calls.

### 4.23...but the frame cost is in what is *active*, not in what is *resident*

A resident object that is inactive costs memory only. For frame time, count **active and
`isVisible`** renderers, enabled `Camera`s and playing `ParticleSystem`s — not the asset totals.
This project spent two runs attributing a frame-time slide to a mesh count that was, in the end,
mostly inert: the real cost was one-time, per screen, and the mesh count rose for the same reason
(first use). The discriminator that settled it was a **step-function test**: perform the suspected
action once, then five more times. A monotone step per action means accumulation; a single step
that never repeats means a one-time switch or a screen left alive.

The most common Unity cause is a UI screen that closes visually but never deactivates. `tk2d`-era
menus often "close" by tweening the panel to zero scale and off-screen; the GameObject stays
active, and if the UI root is `DontDestroyOnLoad`, its update/render cost persists across scene
loads and until the app exits. Two choke points found in this game:

- `UIOpeningAnim.Close(bool disableGameObject = false)` — callers that rely on the default only
 tween; pass `true` (the map menu already did, which is why it was the control that stayed fast).
- `MenuList.Close(bool animate = true, bool disableGameObject = false)` — `MenuList.Awake`
 guarantees the opening anim's root is the list's own GameObject, so forcing `true` at that one
 internal call covers every list-driven screen at once. Screens built without a `MenuList` need
 their own `gameObject.SetActive(false)`.

**Measure with the cap off.** At a 60 fps cap, a 2–3 ms step hides under a 16.7 ms p50 and the
`perf:` line looks flat; underclock the CPU (or disable vsync/cap) so the step is visible.

### 4.24 A loose runtime script is often better than an IL patch or a helper DLL

When new behaviour needs the game's own types (`Menu`, `Button`, tk2d), three routes exist. The
usual reflex is Cecil-injecting IL, or a precompiled plugin. A **loose `.cs` in `Assets/`** is
usually the cheapest: Unity compiles it into `Assembly-CSharp`, which auto-references the game
plugin, so the script can call game types directly — no MonoScript fileID to guess (a `Runtime
InitializeOnLoadMethod` installer needs no scene reference), no IL to hand-write, and no
`MS.Vita.Boot`-style corlib juggling. Two caveats:

- the loose assembly has no serialized reference, so add it to `link.xml` (`Assembly-CSharp`,
 `preserve="all"`) and gate on one of its log strings in `global-metadata.dat`;
- confirm the plugin is referenceable for the **Editor** compile too. Here the game DLL is
 Editor-disabled in its importer, yet a batch-mode `Unity -batchmode -quit -buildTarget PSP2`
 compile still produced a 12 KB `Assembly-CSharp.dll` referencing it — a two-minute check that
 beats discovering it after a 25-minute player build.

Hook into an existing `delegate` field (e.g. a menu's `OnItemSelected`) instead of replacing a
method. Re-assign it every frame while `field != cachedHook`: `Start()` may run after the scene
load callback that found the object, and the check is a pointer comparison.

For a popup that must match an existing one, **clone the existing GameObject at runtime** and trim
it, rather than authoring a parallel copy in YAML — the style cannot drift, and the layout data
(field references inside the clone) is remapped by Unity automatically. Do the trimming while the
clone is inactive and disable/destroy any component whose `Start()` would hide it.

Depth in a tk2d UI is world z, and it decides what covers what: here the popup panel is 10 units
in front of the menu and the Credits content sits 0.1 units in front of that panel. Put anything
drawn *inside* the panel at the content plane; a sprite at the menu's plane is painted over by the
0.9-alpha panel.

### 4.25 QR codes: scale modules as blocks, never resample

For a QR that must be scannable, resampling art with 1-pixel modules is the whole problem. Do it at
**build time**: read the matrix, replicate each module as an N×N block, add the standard 4-module
quiet zone, and display the result with a Point-filtered, uncompressed texture — never scale it at
runtime. All codes in a set must share N (a smaller QR version simply comes out smaller). Verify
the result by decoding the **scaled** image (crop the quiet zone, sample block centres) and
comparing it to the expected URL; a clean matrix needs no Reed-Solomon, so a small host-side
reader is enough.

**Measure the UI-unit-to-screen-pixel scale before choosing N.** "One texture texel per world
unit" does not mean one screen pixel: this game's tk2d UI camera renders at 480×270 and the
display double-scales it, so one unit is two pixels at 960×544. A sprite whose authored size is
102 units is 204 pixels on the panel. Derive the ratio from a known authored sprite (here the menu
panel and the 12×12 button glyphs), then pick N so the *screen* size is right; assuming 1:1 makes
the popup twice as large as intended.

**A new tk2d sprite starts `Color.gray`, and that only works with one of this game's two
shaders.** `16bitMonsters/BlendVertexColor` applies `2*min(tint,0.5)` so grey renders as white;
`tk2d/BlendVertexColor` has no transfer, so grey renders at half brightness. `tk2dSpriteFromTexture`
builds its material with the latter — force the sprite's `color` to white or a scannable black/white
QR comes out dark grey. Check which shader the surrounding collection's material uses instead of
assuming the UI is uniform.

### 4.26 A closed menu can leave its VFX playing — trace the emitter's parent, not the effect

A particle streak left behind by a closing screen looks like a detached world emitter, but the
common cause is simpler: the effect is a **Local-space particle system parented under the panel**,
and the panel's close tween moves/scales the emitter while the system keeps emitting. This game's
`UIOpeningAnim.Close` scales the panel to `(1,0)` and slides it 100 units left over 0.1 s; menu
monster previews are instantiated by `MonsterVisuals` as children of the preview sprite and are
never stopped on close. The result is a bright, leftward-tapering line at mid-screen that persists
until the panel is deactivated (or forever on overlays that are never deactivated). The fix is a
**symmetric pair**, not just a close hook: `Stop(true, StopEmittingAndClear)` every `ParticleSystem`
under the closing `RootElement` **before** the tween, and `Play()` them again when the panel opens
(after it is active). Both halves are required. A stopped `ParticleSystem` does **not** restart just
because its GameObject is re-enabled, and owners that reactivate previews with `SetActive(true)`
alone (this game's `MonsterVisuals.Init`) will leave them silent — shipping only the close half
turned every preview permanently invisible. Do not deactivate the particle GameObjects as
a shortcut either, for the same reason. Follower and world effects are not under a menu panel, so a
root-scoped sweep leaves them alone.

**Diagnose with a particle census, not a guess.** A dev dump of every instantiated
`ParticleSystem` (name, world position, `main.simulationSpace`, `isPlaying`, `particleCount`,
`activeInHierarchy`, parent chain) settled it in one run: 24 systems, `sim=Local playing=True
active=True`, at the streak's screen position, parented under the closed menu's preview objects.
Two details mattered: `FindObjectsOfType` skips inactive objects, so report both active and resident
counts; and AssetRipper's YAML omitted `m_SimulationSpace`, so the device value was authoritative.
The pair was **device-verified** — the streak gone and previews back on reopen — after a close-only
attempt proved the resume half is not optional.

### 4.27 A one-pixel screen-edge strip is usually a composite rig, and it is calibrated in *base* pixels
A 4 px black strip on the left and a 2 px one on the top of a 960×544 panel looks like a camera
offset, but the render textures were clean — the strip was introduced by the **final composite
quad** that blits a 960×540 render texture to the display. Three lessons from the six-run fix:

1. **Localise before patching.** Capture the intermediate render textures directly and a direct
 back-buffer capture. If those are clean, the defect is in the final blit. Comparing a
 framebuffer capture with a render-texture capture by best-fit translation (not by eye) gave
 the exact (+4, +2) offset immediately.
2. **When appending code to a method, check its return count.** `append-helper-call --position end`
 patched only the last `ret` of `PixelCamera2D.ScaleBehaviour`; the real path took the *other*
 return, so the helper never ran and the log line was absent. An IL dump showing the call before
 both returns, and a one-shot log line with the measured inputs, turn "nothing changed" into a
 concrete diagnosis. A rewriter op that inserts before *every* `ret` (`--position all-rets`) is
 the general fix for void methods with branches.
3. **Calibrate in base pixels, and measure the pivot.** The image was 956 px wide — 478 of the
 480 base pixels — and the visible width moved in **two-device-pixel steps** (one base pixel)
 as the quad scale changed; the extra width grew from the quad's **pivot**, not symmetrically,
 so shifting the quad only relocated the gap. A 2-base-pixel margin plus the full-deficit shift
 filled the panel, but only by resampling every pixel (rejected — see below). Fit the
 quad to the camera's real projection matrix and the mesh's real bounds, then add the measured
 base-pixel margin; deriving the size from `Screen.width` and the authored base resolution alone
 was wrong on this backend.

A one-shot `[boot] edge-fit: …` line and, on each settled probe, the final quad's transform, the
camera's `pixelRect` and the projection entries are enough to converge on-device without a
debugger. The 0 px version was device-verified but reverted (see below).

**Do not fill a non-integer panel by rescaling the final quad.** Filling 960×544 from a 480×270
source needs a fractional scale (the run-99 quad was 1.7795 × 1.0 world); every source pixel is
then resampled, and with Point filtering some pixels become two screen pixels wide while their
neighbours stay one — visibly irregular, even though the black border is gone. The operator
rejected that trade. A second attempt presented the native composite at 1:1 and shifted
it by half the 4 px inset; the transform was applied (`fp=-0.003676`) but the rendered image did
not move, so the 4 px could not be split into 2 px + 2 px by translation. Only a scale change moved
it, and any scale large enough to recover the 4 px resamples.

Two honest options remain: **expand the world viewport at an integer scale** (render 272 base rows
instead of 270) so the panel is filled with 2×2 pixels, or **accept the authored border**. The
viewport expansion touches the base render textures and all three tk2dCamera native resolutions,
and shows two extra rows of world (risk of void at scene edges). The fix was **dropped** and the
original 4 px left / 2 px top framing is accepted. Measure the integer relationship first:
`960/480 = 2` but `544/270 = 2.015`, so the panel is not a multiple of the game's base resolution
and *some* border or extra world is unavoidable. **Do not spend more runs on quad translation or
sub-pixel scaling: neither can fill this panel cleanly.**

### 4.28 Shipping a port without redistributing the game: shell VPK + ownership-gated patch

A finished port VPK contains the game's own assets, so handing it out is redistribution. The
alternative ("build it yourself") means every player installs Unity + the console SDK + Wine.
The working compromise is two artifacts:

1. **A shell VPK** — `eboot.bin`, `sce_module/`, `sce_sys/` (bubble, LiveArea, `param.sfo`), and
 *no* data directory. It installs and registers the app; it cannot boot.
2. **A patch bundle** — an applier plus a delta that rebuilds the data from the player's own PC
 installation.

Four things make this work, and each cost a mistake to learn:

- **Declare the source files, do not walk the folder.** Ship an allow-list of relative paths with
 size + sha256 and read only those. A player's logs, saves or a different install path then do not
 matter, and a wrong game version fails on a specific *file* with a readable message instead of
 producing a corrupt payload.
- **A real diff will usually find nothing, and that is fine.** Console builds re-encode data
 (downscaled textures, platform audio, reserialised scenes), so measured reuse was **0 B of
 870 MB** here and 0.11% in the Hollow Knight port. Keep a cheap differ (whole-file match + aligned
 1 MiB blocks) because it captures identical files when they exist and costs nothing when they do
 not; report the reuse percentage every build so a silent change is visible.
- **Compress the literals, then mask them.** Raw LZMA2 cut the bundle from 308 MB (DEFLATE) to
 225 MB. Masking the compressed literals with a keystream keyed by a digest of the player's own
 concatenated files is what makes the bundle an *update* rather than a copy: the per-file hashes
 ship so errors are precise, but the stream digest does not, so the bundle alone is useless. Do not
 ship plain literals with a checksum guard and call it a gate.
- **Make the output verifiable and copy-free.** The applier writes the tree directly and hashes
 every file as it does so, finishing with one digest over (path, size, content-hash). That is the
 same end-to-end proof a zip hash gives. The Vita port instead writes a single
 ``<TITLE_ID>.zip`` with ``Media/`` at its root, which is one transfer and one extraction on the
 device. Let the build stage run the *shipped* applier as a subprocess and inspect the zip it
 produced — test the artifact the player downloads, not a reimplementation of it.
- **Name the folder the engine expects, and wrap it.** Unity's PSP2 player hardcodes
 `app0:/Media/...` (modules, StreamingAssets, the data root) and the engine's player template ships
 a `Media/` folder, so that name is not a packaging choice. Wrap it in a folder named after the
 title id (`MSVT00001.zip` containing `Media/…`): the player installs one zip and extracts one
 folder, so the opaque name stops mattering. Check the binary before promising a rename.

Ship one implementation of the format: the applier file is imported by the build side, so encoder
and decoder cannot drift. Ship per-platform launchers, and test the rejection paths (tampered file,
wrong version, damaged patch) on a synthetic tree in seconds.

**Bundle the interpreter before rewriting the applier.** The obvious "no dependencies" move is a
native script or a compiled binary. Native scripts lose first:.NET/PowerShell has no LZMA2 and no
SHAKE-256, so a Windows-native applier either costs ~35% more download (DEFLATE) or loses Windows,
and it adds a second decoder that can drift from the tested one. Compiled binaries are the right
long-term answer but need per-OS builds in CI and an unsigned `.exe` triggers SmartScreen. The
official **embeddable CPython** (~11 MB, PSF-licensed, signed `python.exe`, ships `_lzma` and
`_hashlib`) costs 5% of a 230 MB payload, installs nothing, and runs the exact script you already
round-trip-test — including under Wine, which is how to verify the Windows path without a Windows
box. Keep a system-interpreter fallback and a pinned sha256.

### 4.29 A diagnostic that reads the framebuffer is a visible hitch, not a free probe

Capturing the finished frame is the only way to prove from a *log* that a scene draws something, so
it is tempting to leave it in the release player. On the Vita a 960×544 `Texture2D.ReadPixels` +
`GetPixels32` + `EncodeToPNG` + write is **~1.7 s**, and it fires once per scene load, i.e. exactly
when the player walks through a door. This port logged `slow frame 1762.6ms … since=8.0s` next to
`frame[scene-MountainPath-North1]`; the port had shipped that for dozens of runs because the log
line never looked like a bug.

Rules that generalise: a probe must not change the thing it measures; the cheap facts
(`scene[...] loaded/settled`, camera and renderer counts, state names) stay in release, and the
pixel proof is compiled out (`#if MS_DEV_PROFILE`) and verified by grepping the built sidecar for the
API (`ReadPixels` count 0). Grep the **built assembly**, not the source: a `#if` around the call
site alone leaves the readback code reachable if someone re-adds a call.

### 4.30 A screen's own `Update` can never see an input edge that a `MenuList` already consumed

Monster Sanctuary's `InputEntry.GetKeyDown` sets `InputConsumed = true` when an axis crosses its
threshold, and `MenuList.Update` (the selecting list) calls `GetHorizontalAxisContinuous()` before
any screen-level `Update` gets a look. The options screen changes a value row with D-pad Left/Right
in `OptionsMenu.Update`; on the port that call always saw a consumed entry, so **no** value row could
be adjusted — but every other row also had a Confirm path, so the only row that *looked* broken was
`Advanced Game Modes`, the one boolean with no `OnOptionsSelected` case. Lesson: when one control is
"stuck" while its neighbours work, list the *paths* each control has, not the values; the odd one out
is usually a row that relies on a single consumed-edge path. Fix the reachability first (give it the
same path every sibling has), then fix the edge itself: make the consumer that *cannot*
act on the input stop reading it. `MenuList.Update` now reads the horizontal edge only when it has a
`ConnectedMenuLeft`/`Right`, `SpecialBehaviorOnHorizontalBounds`, or more than one list — a pure
skip, so screens with real horizontal navigation are byte-for-byte unchanged while Options/Map/Trade
get the press.

**Inserting a guard has a hidden failure mode.** `MenuList.Update` reaches its horizontal block by a
fall-through *and* by a `brfalse` from the vertical test. Adding the guard immediately before the
block leaves that `brfalse` pointing *past* it, so on the ordinary frame (no vertical edge) the
guard never runs — and the IL dump still reads correctly, because the branch target is just an
offset label. Retarget every branch whose operand is the block's first instruction to the new guard
first, then insert. `code` asserts the shape and the rewriter counts the retargeted branches, so a
future edit cannot quietly restore the bypass.

### 4.31 Cecil will happily write a member reference that only IL2CPP rejects

Building a `MethodReference` by hand is the easy part; getting the *signature* right is not. To
call `List<string>.get_Item`, the obvious Cecil code is a `MethodReference("get_Item", string,
field.FieldType)` — parent `List<string>`, return `string`. It writes, it round-trips, and
`msrewriter il` prints it next to the compiler's own call, looking correct. On device IL2CPP
throws at every call: `Error: called non-existent method
System.String System.Collections.Generic.List`1<System.String>::get_Item(System.Int32)`.

The compiler emits `!0 get_Item(int32)` on the generic *instance* — the generic **parameter**, not
the instantiated type — and IL2CPP substitutes at the call site. A concrete `string` return is a
different signature, so the method "does not exist" (the exception aborted
`OptionsMenu.OnOptionsSelected` for every row, so Cross changed no setting at all, which looks like
a much bigger regression than it is).

Two habits follow. **Prefer avoiding the generic call**: `OnOptionsSelected` already computes
`string text = optionNames[GetCurrentOptionIndex()];` into local 0, so the patch reads `ldloc.0`
instead of re-indexing a `List<string>`. **Gate it**: `msrewriter lint-generic-members` walks every
member reference and fails when the declaring type is a generic instance and a position the
definition declares as a generic parameter carries a concrete type. Run it on every `code` build —
it is the difference between a build failure and a wasted device cycle, and it also catches
`GenericInstanceMethod`-style refs that name a method the definition does not have.

### 4.32 A global setting restored from the setter's own `Update` is a lifetime bug

Monster Sanctuary's slow motion is one component, `ActionSlowDown`:

```csharp
void Update() {
 dTimeAcc += Time.deltaTime; // scaled by the effect itself
 if (!isSlowedDown) { if (dTimeAcc >= Delay) SlowDown(); }
 else if (dTimeAcc >= Delay + Duration * TimeScale) FastenUp();
}
void SlowDown() { scaleBeforeSlowdown = Time.timeScale; Time.timeScale = TimeScale * scaleBeforeSlowdown; }
void FastenUp() { Time.timeScale = scaleBeforeSlowdown; enabled = false; }
```

Three things make it fragile. It is the **only** code that writes a `timeScale` below 1, so a leak
is a *global* 10x slowdown that leaves the frame rate at a clean 60 fps — it reads as "the game is
in slow motion", not "the game is broken". The restore is driven by the **setter's own `Update`**,
so it depends on that object living long enough (the effect is a prefab with a lifetime). And there
was no `OnDisable`/`OnDestroy` restore at all, so `Destroy`/`SetActive(false)`/scene unload leaked
the scale silently (break a wall, `dt` drops to 0.002 and never returns).

Two habits. **Measure the symptom precisely before theorising**: `dt=0.002` with `p50=16.7 ms` in
the heartbeat is a `timeScale` of 0.1, not a performance problem — print `Time.timeScale` next to
`Time.deltaTime` so the two can never be confused again. **Restore global state on the object's
lifecycle**, not only in the happy path: `OnDisable` covers `Destroy`, `SetActive(false)` and
scene unload, and writing the stored value again after `FastenUp` already wrote it is idempotent.
Keep a watchdog for the states you cannot prove (a frozen owner): it may only act when the effect
has outlived every configured duration, so it can never shorten a legitimate one.

### 4.33 A memory operation must not hang off a one-shot diagnostic probe

The M0 diagnostics log one `scene[...] settled` line per gameplay scene, so `OnSceneLoaded` guards
them with `if (!ProbedScenes.Add(scene.name)) return;` — a `HashSet` of scene names, i.e. **once per
scene name per session**. The `RequestUnload("scene " + name)` that frees the previous area's
atlases was the last statement of that coroutine, so it inherited the gate. The result was a
1.7–1.9 s `Resources.UnloadUnusedAssets` frame *only on the first visit to each area*. Nobody wrote "unload once per
area"; the shape of the code did.

Rules that generalise:

- **Separate the probe's lifetime from the port's behaviour.** A diagnostics one-shot may gate log
 lines, never state the game depends on. When a coroutine both logs and acts, split it or move
 the action to its own event (`sceneUnloaded`, not "2 s after the load").
- **A hitch that is *first-time-only* is a one-shot gate, not a cache miss.** Caches that fill on
 first use also stutter once, so look for a `HashSet`, a `bool _done`, or a `static` guard on the
 exact code path before hunting for the asset loader. The `ProbedScenes`-shaped bug is invisible
 in a single visit and only shows up when you walk the same door twice.
- **Log the age of the last action on every slow frame** (`since=` for GC, `after=` for unload).
 `after=0.0s` on a 1.8 s frame is proof the unload finished *in* that frame; without it the frame
 is just "the game froze after the load".
- **Read the reclaim number, not the intent.** 72 unloads printed `alloc=90MB -> 90MB`. The log had
 the answer for dozens of runs because no one compared the two numbers in the same line.
- **No two full collections in the same frame.** A transition fires `sceneUnloaded` and
 `sceneLoaded` back to back, and both call sites wanted a collect "before the other side
 allocates". The second can only re-prove what the first just proved; stamp the frame number and
 skip. Same for a state change that lands on a transition frame.
- **`WaitForEndOfFrame` and `FindObjectOfType` are not free on this console.** The end-of-frame wait
 existed only so the dev frame capture could `ReadPixels`; left in release it makes the frame absorb
 the presentation sync. `FindObjectOfType` walks the object registry — two of them in a probe that
 runs 120 frames after a scene load cost 92–110 ms of a visible frame. Cache
 `DontDestroyOnLoad` singletons by identity and let Unity's `==` (true for destroyed objects)
 invalidate them; never `ReferenceEquals`.

---

### 4.34 A UI root can host a later screen; deactivating it is a hang, not just a memory win

`StartCombatMenu` is the pre-combat screen, but it is also the parent of the in-battle switch and
backup-selection menus (`MonsterMenu` is its `Monsters` child). The PC build never deactivated it,
so `OpenBackupSelect` could assume it was active — the method only opens the child list. The port's
memory work appended `gameObject.SetActive(false)` to `Close()` and switched off the whole
subtree after the intro. The switch action then set `IsOpen`/`IsSwitchSelect`, opened an inactive
menu, and `CombatController.IsInteractive` returned false because that menu claimed to be open:
no UI, no input, softlock.

Rules that generalise:

- **A `SetActive(false)` patch is a behavioural change, not a memory-neutral tweak.** Before adding
 one, list every entry point into the subtree, not just the screen that owns it. `grep` the
 methods that reference the root or its fields; a second `Open`-like method with no
 `SetActive(true)` is the tell.
- **A menu that "is open" but is inactive is a hang.** The open flag locks the rest of the game's
 input routing, while Unity runs no `Update` on the inactive object to cancel it. If a screen is
 both opened and hidden, suspect its ancestors.
- **Deactivate after the close tweens, not in the same frame.** The previous patch froze
 `ScaleTween`/`PositionTween` mid-flight; reactivating the root later would have shown the VS
 splash and the start menu again. A short coroutine (`WaitForSeconds(0.35f)`) lets the authored
 close finish, then releases the renderers. The coroutine must live on the root itself — an
 inactive GameObject cannot run it.
- **Mirror the activation at every entry point.** `OpenBackupSelect` calls a helper that stops any
 pending deactivation and activates the root; `CloseBackupSelect` schedules the same delayed
 deactivation, so the MenuList/backup paths (switch, forced selection after a faint, cancel, action
 commit) all work and the renderer win still holds after battle. Use the delayed path on close if
 any authored tween targets a child the next open will reuse (here the `VSSprite` shutter), or the
 tween is cut at its starting value and flashes on the next activation.
- **Log evidence for a softlock is silence.** The shim logged every D-pad/button, the state stayed
 `Combat`, and no exception appeared: that signature means input reached the shim and the game
 consumed it into a UI object that cannot draw or cancel. Compare the logged buttons with the
 game's `IsInteractive` conditions before blaming the input layer.

Observed working on device: switch, cancel, swap and the forced backup selection, with the renderer
win kept.

---

## 5. Verification without a debugger

You cannot attach to a Vita player, so build observability in from the start.

1. **Log sink assembly.** A tiny `RuntimeInitializeOnLoadMethod(BeforeSceneLoad)` component that
 writes everything (`Application.logMessageReceivedThreaded`) to `ux0:data/<Game>/log.txt`, plus a
 heartbeat (time, frames, scene, heap, `Profiler` allocated/reserved) and a line per scene load.
 Collapse runs of identical lines into `(xN)` or the first real error is invisible.
2. **Frame capture.** `Texture2D.ReadPixels` + `EncodeToPNG` once a few seconds after boot. A PNG in
 `ux0:data` turns “black screen” into something you can *look at*; an ASCII luminance map helps
 when copying files is inconvenient. Do it **per scene load**, not only at boot: a gameplay scene
 that loads behind a stuck fade looks exactly like a scene that never loaded. Log the game state,
 player position and full-screen fade alpha next to each frame.
3. **State via reflection.** `Type.GetType("Menu, MyPort.Game")` + `GetField` reaches the game’s own
 state machine from a sidecar assembly without any compile-time reference.
4. **Editor audits.** Small `-executeMethod` scripts that load a prefab/scene with the *target*
 editor and report what it really deserialised (duplicate keys, missing scripts, sprite sizes).
 These cost minutes and no device cycle.
5. **Packed-player inspection.** `UnityPy` against `Media/*.assets` for texture formats, `strings` /
 grep of `global-metadata.dat` for compiled-in evidence. Never trust the project when the player
 is the thing that runs.
6. **Input mapping by press order.** Log raw indices, press controls in a written-down order, map
 afterwards (see [input-mapping.md](input-mapping.md)).
7. **Frame-time distribution, not one `dt`.** A single heartbeat sample hides stutter. Keep a ring
 buffer and log p50/p95/p99/max plus slow-frame context (state, scene, GC, load). The ring itself
 must be allocation-free per frame (one float store); format strings only on the periodic line.
8. **Compile-gate the heavy probes.** The ring buffer is cheap enough to ship in the release
 player; `Resources.FindObjectsOfTypeAll`, particle dumps and a scene warp are not. Put them
 behind a C# define applied by the same switch as the development player, and add a packaging
 check that a distinctive dev string is absent from `global-metadata.dat`. A debug key that
 teleports the player must not be reachable in a release build.
9. **Attribute memory before guessing.** Log `heap=` (managed) separately from
 `alloc=`/`reserved=` (native); an upward native trend with a flat managed heap is caching or a
 native leak, not a GC problem.

Budget one device cycle per hypothesis and design each cycle to test several at once (time-sliced
experiments with a capture after each). Cycles are the scarcest resource.

---

## 6. Reusable Cecil tooling

A small `Mono.Cecil` rewriter pays for itself. Commands that proved useful:

| Command | Purpose |
|---|---|
| `rename` | rename assemblies and update `AssemblyRef`s |
| `stub` | emit a minimal assembly exposing one static method (for a missing native plugin) |
| `drop-types` | remove types (and their references) by name/prefix |
| `field-type` | retype a field so its declaration still resolves |
| `redirect-field-get` | replace `this.field` loads with a property getter (drop an asset→scene reference) |
| `method-calls` | replace a body with a short list of calls (`base::Awake`, `self::Init`) |
| `method-return` | replace a parameterless body with a constant return |
| `ret-concat` | replace a string-returning body with `prefix + arg` (path builders) |
| `options-persist` | replace serializer methods with a `BinaryFormatter` helper |
| `append-call` | append a call to an existing body (e.g. a renderer refresh) |
| `guard` | wrap a body in `try/catch` that logs the exception and continues |
| `resolve` | verify every reference resolves, optionally member-level (use as a stage gate) |
| `deps` / `refs-to` | derive the API surface a game needs, or who references a type |

Compile it with `dotnet`, target the *runtime profile* the game uses (for PSP2 that is
`MonoPSP2/mscorlib` **2.0.0.0**, not 4.0), and prefer generating assemblies with Cecil over a C#
compiler when they must be referenced by an old Unity project (a `netstandard2.0` plugin is rejected
by 2018.2).

---

## 7. Portable-ports checklist

1. Recon (§2). Pin versions and hashes; add them to a `doctor` command that fails loudly.
2. Stand up the toolchain and prove it with an **empty project**: editor + Vita module + SDK +
 publishing tools must produce a `.self` before you touch game data. If this fails, the problem is
 the host, not the game.
3. `rip` at a *supported* editor version; verify scenes, inventory, script GUIDs.
4. Rename the game assemblies (§4.1); confirm `missingScripts = 0` in the main scene.
5. Make the main scene’s scripts run in the editor (batch mode is enough) before trying to build a
 player.
6. Replace or stub input/platform middleware (§4.9, §4.12); gate on reference resolution.
7. Build the first player from the **bootstrap + menu** scene pair (§4.8).
8. Boot it with a log sink and a frame capture already installed (§5).
9. Fix rendering by evidence: texture formats (§4.4), shader bodies (§4.14), then cameras.
10. Before gameplay, **map the scene flow statically** (§4.15) and keep the build’s import cache
 intact (§4.16).
11. Measure input on hardware and pin the mapping (§5.6).
12. Only then start on gameplay: saves (§4.12), memory budget, scene coverage. Audio was handled at
 the asset-import layer (§4.11); re-check it as part of the first gameplay build.
13. Install the memory/audio compatibility layer up front: `Resources.UnloadUnusedAssets` at safe
 points (§4.19) and an `AudioSource.volume` fallback for mixer-based crossfades (§4.18). They are
 cheap and both are common console-port surprises.
14. **Soak the build for 5-10 minutes**, not one battle. A short run hides the steady garbage growth
 and the additive-scene native retention; an 8-minute run with a heartbeat is what proved the
 periodic collector and exposed the save-path exceptions and the next unpacked scene.
15. Add frame-time distribution and native-memory telemetry before optimizing (§5.7–5.8). Do not
 mistake a leak for a missing frame cap.

---

## 8. Facts that stay true

- **Compressed textures are unavailable on this backend.** No compressed format survives into the
 player *and* samples correctly; RGBA4444/RGBA32 are the working path (RGB565 untested). Memory has
 to come from resolution/format, not compression.
- **Touch through Unity input is partial.** On PSP2 the front touch moves `Input.mousePosition`
 (so a software cursor follows) but does **not** drive `Input.GetMouseButton(0)` or the
 `MouseAxis1/2` movement axes. A game that reads mouse clicks/axes through Rewired needs a shim
 bridge from `Input.touchCount`/`GetTouch` plus the position delta. Check position, button and axes
 separately — "the cursor moves" is not proof that touch works. `PSVitaInput` only adds the **rear**
 pad; front touch is meant to be standard `Input`. Keep a rate-limited pointer log when the cursor
 policy changes.
- **`Application.isFocused` is false on PSP2.** Any game logic gated on it (menus) silently ignores
 mouse/touch while code that does not check it (world movement, map edge-scroll) keeps working.
 That split — "works in the world and map, not in menus" — is the signature. Log the value once in
 the boot banner and force the read to `true` at the affected call sites.
- **Native memory drifts even when the managed heap is bounded.** Instrument `heap=` separately from
 `alloc=`/`reserved=` per scene; a flat managed heap with rising native memory is caching or a
 native leak.
- **Mono AOT under Wine** crashes in `mono_class_inflate_generic_type` regardless of flags; IL2CPP
 works, so AOT is not worth chasing.
- **Motion sensors** were not measured.
- **Engine splash layout cannot be fixed by texture surgery.** The PSP2 splash renderer lays the
 Sprite out from its **baked mesh/bounds** into a centred *safe area* (Unity uses
 `(w + minSide)/2 × (h + minSide)/2`, with separate rects when co-branding is on) and trims/offsets
 by the sprite UV transform. Full-frame 960×544 art with an updated `m_Rect` still drew small in a
 corner. `m_SplashScreenDrawMode`/`m_SplashScreenLogoStyle` only govern co-branding placement and
 style. The working fix is to **disable the engine splash and draw the sequence yourself** from
 managed code (`m_ShowUnitySplashScreen: 0` plus a `BeforeSceneLoad` component using full-frame
 `Resources` textures and `GUI.DrawTexture`).
- **Splash artwork carries its own outline.** The game's splash PNGs have a baked opaque white
 outline on a transparent field. Compose the art unchanged over **black**; on a light field the
 outline vanishes.
- **A time-based boot animation skips screens on this console.** The Vita renders almost no frames
 while the first scene loads (measured: frame 1 at `t=22.2 s`, next frames at `t=35.8 s`). A splash
 driven by `realtimeSinceStartup` from `Awake` expires during the stall. Hold the first screen and
 switch only after rendering has settled (consecutive frames within ~0.25 s), not after a fixed time.
