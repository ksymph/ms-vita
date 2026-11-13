# Analysis — Monster Sanctuary → PS Vita

Facts marked **[verified]** were measured in this workspace; everything else is planned.

---

## 1. Rip: AssetRipper 2.0.0 Free

### 1.1 Driving the HTTP API **[verified]**

AssetRipper Free has no CLI export. `--headless --port <n>` serves a web UI; the endpoints
below were read from the running instance's `/openapi.json`:

| Call | Body | Notes |
|---|---|---|
| `POST /Settings/Update` | `application/x-www-form-urlencoded`, fields from `/Settings/Edit` | returns 302 → `/Settings/Edit` |
| `POST /LoadFolder` | `path=<abs path>` | returns 302 after the import completes |
| `POST /Export/UnityProject` | `path=<abs path>` | returns 302 after the export completes |

Settings used for the spike:

```text
TargetVersion            2018.2.19f1
DefaultVersion           2018.2.19f1
ShaderExportMode         Dummy
ScriptExportMode         DllExportWithoutRenaming
ScriptContentLevel       Level2
ScriptLanguageVersion    AutoSafe
ImageExportFormat        Png
AudioExportFormat        Default
TextExportMode           Parse
SpriteExportMode         Yaml
LightmapTextureExportFormat Yaml
BundledAssetsExportMode  DirectExport
PreferOriginalTextureExtension true
```

Import of the 762 MB game: **≈13 s**. Export of 17,375 objects: **≈2 min**, producing a
1.1 GB project.

### 1.2 Downgrade result at `TargetVersion=2018.2.19f1` **[verified]**

| Exit criterion | Result |
|---|---|
| `ProjectVersion.txt` | `m_EditorVersion: 2018.2.19f1` |
| Scenes | **524**, `Assets/Scenes/MainMenu.unity` first in `EditorBuildSettings.asset` (524 entries) |
| Materials | 98 ✓ |
| AudioClips | 206 ✓ |
| RenderTextures | 2 ✓ |
| Fonts | 3 ✓ |
| Shaders | 8 accounted for (6 `.shader` files + the `Sprites/Default` and `Particles/Standard Unlit` engine builtins) |
| Textures | 103 PNG + 3 Sprite assets; 107 asset objects = 103 + 3 zero-sized font textures (embedded in the Font assets) + 1 built-in `Default-Particle` |
| Assembly hashes | **do not match the source** — see §1.3 |
| tk2d sprite collections | **intact**, see §1.4 |
| GUID references | 237,872 scanned; **1** non-builtin unresolved, see §1.5 |
| Custom shaders | all 3 present by name (dummy bodies, as expected in Free) |

### 1.3 The assemblies are rewritten, not copied **[verified]**

`ScriptExportMode=DllExportWithoutRenaming` does **not** copy the DLLs byte-for-byte.
AssetRipper round-trips the metadata (tokens are renumbered), so:

| Assembly | source SHA-256 | exported SHA-256 |
|---|---|---|
| `Assembly-CSharp.dll` | `1b20cca3…91da9e1` (1,738,240 B) | `6eb55bac…40b44b3` (1,688,576 B) |
| `Assembly-CSharp-firstpass.dll` | `bce600aa…302ee8e` | `39439630…07a82e2` |

This is **not** a recompile. Verified structurally in two independent ways:

1. **Metadata equality** — same 1,453 types, 10,296 methods, 8,185 fields; the same 18
   assembly references (only reordered).
2. **Decompile equality** — `ilspycmd 9.1.0.7988` on both DLLs:
   - `Assembly-CSharp`: 129,547 vs 129,543 lines; the only difference is one explicit
     interface implementation rendered as a property instead of a method
     (`ICanvasElement.transform`) — semantically identical.
   - `Assembly-CSharp-firstpass`: **0 diff lines** (16,677 lines each).

**Consequence for the pipeline:** the "assembly hash must equal the pin" exit criterion is
the wrong test. `rip.verify()` compares structure and reference resolution instead, and the
source hashes stay pinned in `common.py` to detect an unexpected game build.

Raw IL-body hashes are *not* a valid comparison (token renumbering changes the bytes), which
is why the decompile diff is the check of record.

### 1.4 tk2d survived the downgrade **[verified]**

tk2d collection data exports inside prefabs (e.g. `Assets/GameObject/Protagonist.prefab`,
4.9 MB) with full `spriteDefinitions`: names, bounds, UVs, indices, `material`,
`sourceTextureGUID`, regions and collider data.

Reference chain verified end to end:

```text
tk2dSpriteAnimator.clips[].spriteCollection  → <character>.prefab (collection data)
spriteDefinitions[].material                 → Assets/Material/atlas0 material_NN.mat
_MainTex                                     → Assets/Texture2D/atlas0_NN.png
```

`sourceTextureGUID` points at the *original* texture GUID and does not resolve in the export;
it is informational for tk2d and is not used for rendering. All 196 material references in
`Assets/Material/*.mat` resolve, and all tk2d collection → material references resolve.

### 1.5 One dangling GUID: a UGUI script **[verified]**

Of 237,872 GUID references across scenes, prefabs, assets and materials, only one non-builtin
GUID fails to resolve:

```text
f5f67c52d1564df4a8936ccd202a3bd8  →  MainScene.unity, EventSystem (m_FirstSelected/m_DragThreshold)
```

It is a **UnityEngine.UI (UGUI) package script**. Unity supplies UGUI from the editor in
2018.2 (`com.unity.ugui` is not in `Packages/manifest.json`), and package script GUIDs differ
between editor versions, so a 2018.4 GUID cannot exist in a 2018.2 project. This is a
known-shaped problem with a known fix (re-point the component, or add the matching UGUI
package). It affects `MainScene`, **not** `MainMenu`, so it does not block the title-screen
POC.

### 1.6 Shaders **[verified]**

| Shader | Exported as | Notes |
|---|---|---|
| `16bitMonsters/BlendVertexColor` | `Assets/Shader/16bitMonsters_BlendVertexColor.shader` | custom, 17 materials |
| `16bitMonsters/AdditiveVertexColor` | `Assets/Shader/16bitMonsters_AdditiveVertexColor.shader` | custom, 2 materials |
| `tk2d/BlendVertexColor` | `Assets/Resources/blendvertexcolor.shader` | tk2d |
| `Legacy Shaders/Particles/*` (3) | `Assets/Shader/…` | engine shaders, exported |
| `Sprites/Default` | not exported | engine builtin |
| `Particles/Standard Unlit` | not exported | engine builtin |

All dummy bodies are ~400 bytes of YAML stub. They must be replaced (see §3).

---

## 2. Script binding: the assembly file name is load-bearing **[verified]**

This was the one finding that decided whether the downgrade is viable at all.

**Symptom.** After import, Unity 2018.2 opened `MainMenu` with `missingScripts=196` — every
single MonoBehaviour in the scene was null — even though:

* `Assembly-CSharp.dll` was in `Assets/Plugins` and its `m_Script` GUIDs resolved;
* `AppDomain` contained the assembly and `Type.GetType("tk2dSprite, Assembly-CSharp")` worked;
* `Assembly.Load(...).GetTypes()` enumerated all 1,452 types without a single loader exception;
* `AssetDatabase.TryGetGUIDAndLocalFileIdentifier` returned exactly the file IDs the scene
  referenced (196/196 matched).

**Cause.** Unity 2018 derives a plugin's *script assembly name* from the **file name** of the
plugin, not from the assembly's internal name. A plugin called `Assembly-CSharp.dll` collides
with the `Assembly-CSharp` assembly Unity generates itself, so `MonoScript.GetClass()` returns
`null` for every class in it and every `MonoBehaviour` deserialises as a missing script.

Isolation evidence:

| Assembly | MonoScripts | Bound (`GetClass() != null`) |
|---|---:|---:|
| `Assets/Plugins/Assembly-CSharp.dll` | 842 | **0** |
| `Assets/Plugins/Rewired_Core.dll` | 45 | 45 |

**Fix.** Rename the assembly *and* the file to the same non-reserved name, keeping the exported
`.meta` (and therefore the GUID) so every scene/prefab reference survives:

| Exported | In the generated project |
|---|---|
| `Assembly-CSharp.dll` | `MS.Vita.Game.dll` (assembly `MS.Vita.Game`) |
| `Assembly-CSharp-firstpass.dll` | `MS.Vita.Firstpass.dll` (assembly `MS.Vita.Firstpass`) |

Cross-references between the two are updated by the rewriter, so `MS.Vita.Game`'s reference to
the firstpass assembly still resolves.

**Result after the fix:** `missingScripts=0`, 23 distinct MonoBehaviour types bound in
`MainMenu` (`MainMenu`, `MenuList`, `MenuListItem`, `ButtonView`, `SaveGameMenu`, `Localizer`,
`ParallaxBackground`, `MouseEventHandler`, `JumpingMonster`, `RandomizerMonsterReplacer`,
`Credits`, `CreditsEntry`, …).

The same shape of bug appears when *any* dependency is unresolvable: a version of this test
that renamed the assembly but not the `AssemblyRef` to the firstpass assembly put the binding
back to 0/842. Class binding is all-or-nothing per assembly, so a single broken reference
silently disables every script in it. `code.py` therefore updates references and records a
manifest of input/output hashes.

---

## 3. Unity 2018.2 import behaviour

* Unity runs its **API Updater** (`AssemblyUpdater.exe` under `MonoBleedingEdge/bin/mono.exe`)
  on every plugin DLL at first import. Under Wine each large assembly takes minutes of CPU.
  This is startup cost only, and it is why the first open of the project is slow — not a hang.
* `-accept-apiupdate` is required in batchmode so any required update is applied instead of
  the editor waiting.
* Unity writes `Library/CrashedAssetImports.txt` for assets its importer cannot load; check it
  after every import.

### 3.0 Log volume throttles the build **[verified]**

While packing 524 scenes, Unity 2018.2 emits `Do not use ReadObjectThreaded on scene objects!`
with a full stack trace **for every object it reads**. On this project that produced a **1.3 GB
editor log** and consumed enough wall time to dominate the build. `BuildPSP2.cs` therefore sets
`Application.SetStackTraceLogType(..., StackTraceLogType.None)` for Log/Warning/Assert and
`ScriptOnly` for Error before building. The messages are kept; the stack traces are not.

### 3.1 `Unity.TextMeshPro.dll` cannot load in 2018.2 **[verified]**

The game ships `Unity.TextMeshPro.dll` and `UnityEngine.TextCoreModule.dll` built against
2018.4. TMPro references `UnityEngine.ExecuteAlways` in `UnityEngine.CoreModule`, a type that
does not exist in 2018.2, so the assembly fails to load:

```text
TypeLoadException: Could not resolve type with token 01000052
  (class/assembly UnityEngine.ExecuteAlways, UnityEngine.CoreModule)
```

Nothing in `Assembly-CSharp` or `Assembly-CSharp-firstpass` references a TMPro type (confirmed
from the metadata in Phase 0), so the correct fix is to **remove the 2018.4 TMPro and TextCore
module DLLs from the generated project**, not to shim them. While present they also produce
thousands of stack traces during asset preview generation, inflating the editor log to 46 MB.

### 3.2 One texture fails to import **[verified]**

`Assets/Texture2D/MoiRaiLogo.png` is listed in `Library/CrashedAssetImports.txt`. It is a
splash-screen logo sprite and is not used by `MainMenu`; it is recorded here so the failure is
not mistaken for a systemic texture problem.

---

## 4. Open questions

1. **Custom shaders — decided: hand-author, do not decompile.** The game data gives the whole
   contract (one `_MainTex`, one pass, Transparent queue, `Cull Off`, `Lighting Off`,
   `ZTest LEqual`; alpha-blend vs additive is the only difference), so each is ~40 lines.
   See `../shaders/README.md` for the extracted facts.
2. **Texture budget** — 206 MB uncompressed RGBA32 before compression; measure the title
   scene's resident set before deciding atlas policy.
3. **MainMenu script coverage** — 196 MonoBehaviour components, all resolving to
   `MS.Vita.Game.dll`, spanning tk2d sprite/text/UI plus game UI types.
4. **Backend** — one assembly each: IL2CPP dies on Rewired's obfuscated `Rewired_Core.dll`
   after 7.3 h (VTable collision); Mono AOT dies because `mono-xcompiler.exe` crashes under
   Wine on `Assembly-CSharp` + `firstpass`. See §5.

---

## 5. Investigation log — what was tried and ruled out

Recorded so a later session does not repeat any of it.

### 5.1 Script binding (solved, §2)

| Hypothesis | Result |
|---|---|
| Scene file IDs wrong | **No** — `TryGetGUIDAndLocalFileIdentifier` matched all 196 scene refs |
| Assembly not loaded | **No** — `AppDomain` had it, `Type.GetType` + `AddComponent` worked |
| Plugin not enabled for Editor | **No** — flipping `Editor: enabled: 1` in the `.meta` changed nothing |
| Import race / stale cache | **No** — reproduced on a warm import and after deleting `Library/metadata/<guid>` |
| Reserved assembly *name* only | **No** — renaming the internal name alone still gave 0/842 |
| **Plugin *file* name** | **Yes** — file name must equal the internal name (control: `Rewired_Core` 45/45) |

### 5.2 Mono AOT crash (`mono-xcompiler.exe`, open)

| Hypothesis | Result |
|---|---|
| Caused by AssetRipper's rewrite | **No** — the **pristine** `Managed/*.dll` crash identically |
| Caused by the `MS.Vita.*` renaming | **No** — pre-rename exports crash too |
| Missing BCL references | **No** — supplying `MONO_PATH` to `Tools/MonoPSP2` and a full staging copy still crashes |
| Missing 2018.4-only types | **No** — those assemblies (`MemoryProfiler`, `Analytics`, `Rewired_Windows`) are removed/stubbed, crash persists |
| Modern Roslyn metadata (`IsReadOnly`, `IsByRefLike`) | **No** — no such typerefs in any of the three assemblies |
| Compiler broken under Wine generally | **No** — it emits 57 MB of asm for `Rewired_Core` and succeeds on the BCL + engine modules |
| Assembly size | **No** — `firstpass` is 283 KB and crashes too |

Still open: whether this is a 32-bit `wow64` bug, a specific IL construct, or a Wine/PE loader
interaction. The next cheap experiments are listed in `../../docs/handoff.md` §9.2.

### 5.3 IL2CPP (open, one defect)

`UnityLinker` succeeds; `il2cpp.exe` fails creating a VTable for an obfuscated Rewired type whose
base method is implemented twice (method + property getter). Bounded fix: remove the redundant
member with Cecil. Cost is a 7.3-hour rebuild (first run), which is why Mono AOT is attempted
first.
