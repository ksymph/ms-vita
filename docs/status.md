# Status — Monster Sanctuary → PS Vita

**Last updated:** 2026-11-13

**Current phase:** Phase 0 (Wine host) PASS · Phase 1 (rip + script binding) **PASS** ·
Phase 2 (first player build) **in progress**.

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

---

## Build findings (Phase 2)

### Backend status: one assembly each

**IL2CPP** — after **7.3 hours** `il2cpp.exe` failed with
`Error while creating VTable for <obfuscated type>` inside Rewired's obfuscated
`Rewired_Core.dll` (a base method and a property getter collide).

**Mono AOT** — three assemblies that cannot be AOT-compiled at all (2018.4 profiling/analytics
modules, `Rewired_Windows`) are now dropped or stubbed, but `mono-xcompiler.exe` then **crashes
under Wine** on `Assembly-CSharp.dll` and `Assembly-CSharp-firstpass.dll`:

```text
Unhandled page fault on read access to 00000014 at address 100165C6 (wow64 32-bit code)
```

Reproduced outside Unity in the captured staging folder against the **pristine** game DLLs, so
neither AssetRipper nor the `MS.Vita.*` renaming is responsible. The same compiler emits 57 MB
of assembly for `Rewired_Core` and succeeds on `mscorlib`, `System`, `System.Xml`,
`System.Core` and every `UnityEngine.*` module — it is specific to these two assemblies.

### Mono AOT does not work for this project (yet)

The PSP2 Mono path failed at `CrossCompileAOT`:

| Assembly | Failure |
|---|---|
| `Unity.MemoryProfiler` | `UnityEngine.Profiling.Memory.Experimental.MetaData` does not exist in 2018.2 |
| `Unity.Analytics.DataPrivacy` | same class of 2018.4-only dependency |
| `Rewired_Windows` | Windows backend, cannot AOT |
| `MS.Vita.Firstpass` | `System.InvalidOperationException: Process must exit before requested information can be determined` in `MonoProcessUtility.RunMonoProcess` — the AOT job pool's process handling under Wine, not an assembly problem |

The two 2018.4 modules are now dropped and `Rewired_Windows` is stubbed, which removes three
of the four. The fourth looks like a Wine/`Process` race in Unity's parallel AOT driver.

### IL2CPP is the current path

IL2CPP passed in Phase 0, so the build now defaults to it (`MS_SCRIPTING_BACKEND=IL2CPP`).
On the real project: `UnityLinker.exe` succeeded (5.4 s), then `il2cpp` began converting and
compiling C++ — **55+ minutes and still running** under Wine for the game's 1,453 types.

### Shader errors are expected and block nothing yet

All six exported shaders are AssetRipper dummy bodies, so PSP2 shader compilation fails
(`expected type specifier, but found 'identifier'`, `undeclared identifier '_MainTex'`). The
build continues; the player would render those materials with the error shader. **The
`shader_rules` stage is required before the title screen can look correct.**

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

- Finish the IL2CPP player (or diagnose the Mono AOT process race under Wine).
- `shader_rules`: real bodies for `16bitMonsters/*`, `tk2d/BlendVertexColor`, and the 5
  materials with no shader; map the legacy particle shaders.
- UGUI `EventSystem` GUID repair for `MainScene`.
- Steamworks / `Team17.Online` stubs and the `Compat.Pad` input shim.
- VPK on hardware; `ux0:data/…/log.txt`.
