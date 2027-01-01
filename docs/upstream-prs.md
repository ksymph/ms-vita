# Upstream PR candidates (Radical)

These are the generic engine/tooling fixes developed while porting Monster Sanctuary
(Unity 2018.4.30f1, Linux x64). All live on the fork `ksymph/radical`
(`git@github.com:ksymph/radical.git`), branched from `xob0t/radical` `main`
(the branches are based on `375e5ad`; upstream has since moved to `884d2bb`,
whose changes are confined to `dn2cpp` and do not overlap, so a rebase is trivial).

Legend: **status** = ready / needs-cleanup / needs-discussion.

---

## 1. `tools/coverage: resolve GameAssembly.so on POSIX hosts`

- **Branch:** `tools/verified-assembly-platform` (but see note below)
- **Commit:** `4550b73` (`coverage: resolve GameAssembly.so on POSIX hosts`)
- **Files:** `tools/coverage/common.py` (+3/-1)
- **Status:** ready, small, low risk.

**Problem.** `verified_dn2cpp_assembly()` hard-codes `Path(package) / "GameAssembly.dll"`.
A Linux/macOS host build produces `GameAssembly.so`, so `port.py audit` etc. exit with
"Run port.py build first" even after a successful build.

**Fix.** Prefer `GameAssembly.so` and fall back to `GameAssembly.dll` (or select by `sys.platform`).

**Cleanup before opening.** The fork branch currently sits on top of the shader + mesh commits
so that our port shows a single consistent tree. For upstream, open it as a standalone branch off
`main` containing only the `tools/coverage/common.py` change:

```
git checkout -b coverage-posix-so origin/main
git cherry-pick 4550b73
```

**Testing.** `port.py build` + `port.py audit` on Linux x64; Windows path unchanged
(falls back to the `.dll`).

---

## 2. `render: load Unity 2018 shaders and RenderTexture formats`

- **Branch:** `render/unity-2018-shaders`
- **Commit:** `55ecf35` (`render: load Unity 2018 shaders and RenderTextures`)
- **Files:** `runtime/render/shader.cpp`, `runtime/render/texture.cpp` (+140/-7)
- **Status:** works for Monster Sanctuary; needs review of version guards and ideally tests.

**Problem.** A Unity 2018.4 game rendered pure black on DXVK. Four serialized-layout
differences from the 2019.3+ format the loaders target:

1. **Flat subprograms.** `m_SubPrograms` on each shader stage is a flat list (one tier, each entry
   with `m_KeywordIndices`) instead of nested `m_PlayerSubPrograms` tiers. `read_stage()` iterated
   tiers, found none, and every shader loaded with "nothing drawable".
2. **8-byte blob entries.** The decompressed entry table is `{offset, length}` pairs with no
   segment index, whereas `ShaderBlob::ensure_entries()` assumed `{offset, length, segment}` (12
   bytes). DXBC entries never resolved.
3. **Per-subprogram parameters.** Each `SerializedSubProgram` carries
   `m_ConstantBuffers`/`m_VectorParams`/`m_TextureParams`/`m_Samplers` (incl. `m_StructParams`,
   matrices, arrays); there is no `m_ParameterBlobIndices` / `m_CommonParameters`. Constant
   buffers and textures were empty, so every draw was black.
4. **Legacy RenderTexture format.** Before 2019.3 `RenderTexture.m_ColorFormat` is a
   `RenderTextureFormat` (ARGB32 = 0), not a `GraphicsFormat`. Reading it as a GraphicsFormat made
   camera targets colour-less (`None`). Convert via `from_render_texture_format()` when
   `m_GraphicsFormat` is absent.

**Review notes / open questions.**
- Guards currently key off serialized field presence (`m_PlayerSubPrograms`, `offsets.size()` >
  0, `m_GraphicsFormat` absent) — verify these match Unity 2018/2019 split and that existing
  2019.3+/2020+ games take the old paths unchanged.
- Parameter parsing duplicates parts of the existing blob-based path; consider factoring shared
  `CBLayout`/`CBParam` construction if reviewers prefer.
- No new tests yet; upstream may want a tiny serialized-shader fixture or unit test.

**Testing.** Monster Sanctuary `MainScene` + `MainMenu`: all game shaders
(`16bitMonsters/BlendVertexColor`, `AdditiveVertexColor`, `tk2d/BlendVertexColor`, `UI/Default`)
load with D3D11 programs; terrain, sprites and camera RenderTargets render correctly under
DXVK-native (screenshots in `work/probe/` and `work/menu/`). Regression-check another 2019+ title
if available.

---

## 3. `bindings: implement Unity 2018 legacy Mesh icalls`

- **Branch:** `render/unity-2018-shaders`
- **Commit:** `a2d05ae` (`bindings: implement Unity 2018's legacy Mesh icalls`)
- **Files:** `runtime/bindings/mesh.cpp` (+72/-0)
- **Status:** works; standalone commit that can be its own PR.

**Problem.** Unity 2018 managed `Mesh` wrappers call icalls that 2019+ split into differently
named ones:
- `SetArrayForChannelImpl(VertexAttribute, InternalVertexChannelType, ...)` — channel type
  (`Float` = 0, `Color` = 2) instead of `VertexAttributeFormat`; the managed wrapper infers format
  from the array element type (`Color32[]` -> UNorm8, `Color[]` -> Float32).
- `HasChannel(VertexAttribute)`, `GetAllocArrayFromChannelImpl(...)`.
- `RecalculateNormalsImpl()`.

All were stubbed, so `tk2dSprite`/`tk2dTextMesh` runtime-built meshes had no vertices/indices (the
title menu drew nothing while static terrain meshes rendered fine).

**Fix.** Implement the 2018 signatures (`RADICAL_DIRECT_CALL1`/`RADICAL_ICALL`) and forward to the
existing entry points, translating channel type -> `AttribFormat` and deriving the index format
from the array element type.

**Subtleties already fixed:**
- In the 2018 signature, `SetIndicesImpl`'s 4th argument is the element **count** (`arraySize`),
  not an offset into the array. Treating it as an offset (as in the newer icall) produced garbage
  triangle indices and a crash.
- `set_colors32`/`GetColors` pass `InternalVertexChannelType.Color` with `dim=1` (a `Color32` is
  one element to them), but the native side must expand that to four components. Storing `dim=1`
  kept only the red channel (alpha 0), so runtime-built tk2d menu panels, text and buttons all
  multiplied to black. The 2018 bindings force `dim=4` for the Color channel.

**Testing.** MS log shows 19,787 `SetArrayForChannelImpl` and 3,681 `SetIndicesImpl` calls
implemented; no "failed setting triangles" warnings, no crashes. The title menu renders fully
(`work/menu/shot-400-rt-SecondCam.png`) and a scripted route reaches New Game → save slot →
character visuals → name screen (`work/route/`).

---

## 4. `input: implement the IMGUI Event queue from the legacy input state`

- **Branch:** `input/imgui-events`
- **Commit:** `9846102` (`input: implement the IMGUI Event queue from the legacy input state`)
- **Files:** `runtime/bindings/event.cpp` (new), `runtime/input/input.{h,cpp}`, `runtime/input/input.cmake`
- **Status:** works for uGUI `InputField`; needs review of event ordering and IMGUI coverage.

**Problem.** `UnityEngine.Event`'s icalls were stubs: `Internal_Create` handed the managed `Event`
a placeholder, `PopEvent` always returned false, and every property read zero. A focused uGUI
`InputField` could call `OnUpdateSelected` but never saw a key, so text entry was dead.

**Fix.** Add a native Event record plus the create/destroy/copy and property icalls, and a
per-frame queue built from Radical's latched legacy input: this frame's `Input.inputString`
characters, `GetKeyDown`/`GetKeyUp` keys, and held modifiers. `Event.PopEvent` drains the queue, so
`InputField.KeyPressed` sees characters and control keys exactly as if a window message pump had
filled it.

**Review notes.**
- The queue is synthesized from input state, not a real OS message queue; event order within a
  frame is approximate (characters first, then key downs/ups). Fine for text fields, but IMGUI
  editors that depend on exact interleaving would need device-order tracking.
- `GetEventCount` reports the synthetic queue. `Internal_SetNativeEvent`/`Internal_Use` are no-ops.
- Add an input test that drives `Event.PopEvent` through the script (`text` + `tap`) before opening
  the PR.

**Testing.** Monster Sanctuary's character-name screen: Tab enters direct keyboard mode, scripted
`text "Vita"` + Return produce the "Name Vita?" dialog, and the route loads `MountainPath_Intro`
(see `docs/routes/title-to-intro.txt`, screenshots in `work/route/`).

---

## 5. `scene: implement Unity 2018's legacy UnloadSceneNameIndexInternal icall`

- **Branch:** `scene/unload-legacy-icall`
- **Commit:** `6a85ebb`
- **Files:** `runtime/bindings/resources.cpp` (+16)
- **Status:** ready, small.

**Problem.** Unity 2018/2019's `SceneManagerAPIInternal.UnloadSceneNameIndexInternal` takes a
managed string, unlike the newer `_Injected` overload. It was left to the logging stub, so
`SceneManager.UnloadScene` always reported failure and scenes stayed loaded. Monster Sanctuary's
intro scenes accumulated (`MountainPath_Intro`, `KeepersStronghold_Intro`), and a stale
`ProtagonistBig` from an earlier intro drew over the familiar-selection dialogue.

**Fix.** Implement the legacy signature with the same logic as the `_Injected` overload
(immediate `unload_scene_runtime` or `queue_unload_scene_async`, with `out_success`).

**Testing.** The intro run now logs `UnloadScene(3 'MainMenu')`, `UnloadScene(4
'MountainPath_Intro')`, `UnloadScene(5 'KeepersStronghold_Intro')`; the familiar dialog is clean
and the run ends with only `MainScene` + `MountainPath_North1` loaded.

---

## 6. `render: sort custom-projection cameras by projection-space depth`

- **Branch:** `render/custom-projection-sort`
- **Commit:** `265e2b7`
- **Files:** `runtime/render/scene_collect.cpp` (+9)
- **Status:** works for tk2dCamera/PixelCamera2D; needs broader testing.

**Problem.** `SceneCull::distance_of()` used the camera transform's position/forward. tk2dCamera
and PixelCamera2D set a custom projection and move their pixel cameras off-screen (`SecondCam` at
-99999,-99999), so the transform-based distance is meaningless for transparent sorting.

**Fix.** When the camera has a custom projection or world-to-camera matrix, compute depth from the
projection-space z (`vp_mat` row 2 / w); keep the transform path for ordinary cameras.

**Testing.** Monster Sanctuary's menu, intro and familiar-selection screens still render in order;
the change was made while chasing the dialogue overlap, which the scene-unload fix actually
resolved. Reviewers should check a title that uses custom camera matrices and transparent sprites.

---

## 7. `bindings: implement Unity 2018's 3-argument DebugLogHandler.Internal_Log`

- **Branch:** `bindings/debug-log-legacy-overload`
- **Commit:** `d297f18`
- **Files:** `runtime/bindings/application.cpp` (+6)
- **Status:** ready, tiny.

**Problem.** Unity 2018/2019's `Debug.Log` goes through
`DebugLogHandler.Internal_Log(LogType, string, Object)` — the overload without the `LogOption`
parameter. It was left to the logging stub, so every `Debug.Log` from the game and from port
shims was silently dropped. Monster Sanctuary lost ~4,000 messages on the title→first-map route
(including the Rewired shim's initialisation diagnostics and the
`SerializationException` behind the save failure).

**Fix.** Implement the legacy 3-argument overload via the existing `debug_message()` path
(`managed::send_log_callback` included), alongside the 4-argument one.

**Testing.** Monster Sanctuary's title→first-playable-area run now logs the game's Debug output
(combat, achievements, shim `[ReInput]` lines); before the fix `Internal_Log(LogType, string,
Object)` was the second-most-called stub (446 calls, all dropped).

---

## 8. `runtime: support BinaryFormatter surrogates and ISerializable in NRBF`

- **Branch:** `runtime/nrbf-surrogates`
- **Commit:** `ea57bd4`
- **Files:** `runtime/dn2cpp/dn2cpp_nrbf.cpp` (+765/−62), `runtime/dn2cpp/dn2cpp_radical.h` (+4),
  `tools/dn2cpp-radical/RadicalCallIntrinsics.cs` (+2/−2),
  `tools/dn2cpp-radical/EngineCalledMethods.cs` (+8),
  `tools/dn2cpp-radical/RadicalBackend.cs` (+26),
  `tests/dn2cpp/bridge_thread_test.cpp` (+2), `tests/dn2cpp/invoke_valuetype_test.cpp` (+2)
- **Status:** larger PR, works end-to-end for Monster Sanctuary; may be worth splitting surrogates
  from ISerializable if reviewers prefer.

**Problem.** Radical's clean-room MS-NRBF runtime intercepts
`BinaryFormatter.Serialize`/`Deserialize` without the formatter instance, so any binary save that
relies on `SurrogateSelector`/`ISerializationSurrogate` fails with "Type '...' is not marked as
serializable". Monster Sanctuary registers Vector2/Vector3 surrogates and a
`ReferenceableSerializationSurrogate` that writes only an object ID. After that, its save graph
also contains `Dictionary<string,int>` (`ISerializable`) and runtime-minted
`EqualityComparer<T>.Default` singletons, both of which the field-only writer rejected.

**Fix.**

- Add `dn2cpp_radical_bf_serialize_ex` / `_deserialize_ex` carrying the formatter; keep the old
  two-argument entry points as wrappers. Read `_surrogates`/`_context`, call the managed
  `SurrogateSelector.GetSurrogate`, and drive managed `SerializationInfo`/`FormatterConverter`
  through `GetObjectData` on write and `SetObjectData` on read (honouring the returned object).
- Implement `ISerializable` for reference types (`GetObjectData`, the
  `(SerializationInfo, StreamingContext)` constructor, `IDeserializationCallback.
  OnDeserialization`). Info-bearing objects are constructed after all records are parsed so
  forward references inside dictionary/comparer members resolve.
- Round-trip zero-field BCL reference types and recover `DefaultEqualityComparer<T>` singletons
  from the generic interface type on read.
- Root the BCL entry points (`SurrogateSelector.GetSurrogate`, `FormatterConverter..ctor`,
  `SerializationInfo..ctor/AddValue/GetValue`, and BCL `ISerializable`/`IDeserializationCallback`
  implementations present in the image) from the Radical backend.

**Testing.** Monster Sanctuary 2.2.2.1: title→first-map route's transition autosave and immediate
reload now succeed; independent `tools/coverage/nrbf.py` parsing shows the standard NRBF shape
(surrogate Vector3 records, `Dictionary<string,int>` with `Version/Comparer/HashSize/
KeyValuePairs`, `DefaultEqualityComparer<System.String>`). A fresh-process Continue → Save & Quit
→ Continue cycle preserves scene, gold, party (Blob/Wolf) and four `ProgressionInts` dictionary
entries. Not exercised: `ISerializable` on value types, converter coercions beyond exact declared
types, official PC saves with non-default comparers.

---

## 9. `build: add --dn2cpp-bcl to transpile against a target framework's CoreLib`

- **Branch:** `tools/dn2cpp-target-bcl`
- **Commit:** `669f33e`
- **Files:** `tools/recovered/build.py` (+21/−2)
- **Status:** ready, small, generic tooling.

**Problem.** Building `--arch armv7` on a Linux host links nothing: `--auto-ref` adds the host
(POSIX) `System.Private.CoreLib`, so the generated C++ calls `SystemNative_*`/`CryptoNative_*`
P/Invokes. The Vita runtime (`runtime/dn2cpp/dn2cpp_win32_vita_shim.cpp`) implements the Windows
CoreLib P/Invokes instead, so every `SystemNative_*`/`CryptoNative_*` is undefined
(`SystemNative_SetErrNo`, `CryptoNative_EvpSha256`, …). The documented flow assumes the transpile
runs on Windows.

**Fix.** Add `--dn2cpp-bcl DIR`: load `DIR/System.Private.CoreLib.dll` as an explicit reference
(which wins over `--auto-ref` in `AssemblyLoadSet.Resolve`) and let the transpiler pull the
reference closure from that directory; `--fx-version` still names the host runtime. Point it at a
Windows .NET 11 runtime pack (e.g. `Microsoft.NETCore.App.Runtime.win-x64`'s
`runtimes/win-x64/lib/net11.0`) and the generated C++ has 0 `SystemNative_*` references and uses
`CreateFileW`/`ReadFile`, which the Vita shim provides.

**Testing.** Monster Sanctuary 2.2.2.1 `--arch armv7` package on Linux x64: before, link failed
with ~100 undefined `SystemNative_*`/`CryptoNative_*`; after, the VPK links, boots in Vita3K 0.2.1
to the title screen (`MainScene`), and runs 300 frames to `RESULT exit 0`.

---

## 10. `render: resolve Unity 2018 shader keyword names through the pass name table`

- **Branch:** `render/unity-2018-shader-keywords` (stacked on `55ecf35`, PR #2's shader commit)
- **Commit:** `9888274` (`render: resolve Unity 2018 shader keyword names through the pass name table`)
- **Files:** `runtime/render/shader.cpp` (+30/−12), `tests/render/shader_params_test.cpp` (+56/−0)
- **Status:** ready; works for Monster Sanctuary; small unit test added.

**Problem.** Unity 2018.4 shaders have no `m_ParsedForm.m_KeywordNames`/`m_KeywordFlags`.
Subprogram `m_KeywordIndices` are indices into the pass's `m_NameIndices` map (the same table
subprogram parameter names come from), but `read_stage()` (flat 2018 path) and `read_stage_raw()`
stored the raw indices without resolving names. `ShaderData::keyword_names` therefore stayed
empty, `select_variant()` never enabled a material keyword, and variant selection/Cg manifest
matching picked the no-keyword/fewest-keyword variant for every draw. For Monster Sanctuary's
`Particles/Standard Unlit` pass 2, the log reported `(keywords: none)` even though the material
carries `_ALPHABLEND_ON`.

**Fix.** Factor the existing 2020 pass-keyword name interning into `intern_pass_keyword()` and
use it for flat `m_KeywordIndices` when `!data.has_keyword_space` (keeping shader-wide index
resolution for newer shaders). This populates `keyword_names`/`keyword_flags` and maps each
variant's keywords to the interned ids.

**Testing.** New unit test in `tests/render/shader_params_test.cpp` builds a flat Unity 2018
shader with no `m_KeywordNames`, a pass `m_NameIndices` map (`_MainTex`=19, `_ALPHABLEND_ON`=6)
and two subprograms per stage, then checks keyword-name interning and that selecting with
`_ALPHABLEND_ON` picks the keyword variant. `ctest --test-dir build-linux -R
"shader_params|cg_programs|shader_bindings" --output-on-failure` passes (3/3). Monster Sanctuary
PC run now logs `Particles/Standard Unlit pass 2 (keywords: _ALPHABLEND_ON)`; Vita3K run compiles
and uses that variant's Cg program.

---

## Cross-cutting notes

- Base all upstream branches on current `origin/main` (`884d2bb`) before opening PRs.
- Each PR should include the relevant line(s) in `docs/` if upstream expects docs/changelog entries.
- Monster Sanctuary itself is port-level (`ms-vita`), not part of these PRs except as a
  reproduction case.
