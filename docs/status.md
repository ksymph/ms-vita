# Status — Monster Sanctuary → PS Vita

**Last updated:** 2026-11-13

**Current phase:** Phase 0 (Wine host) PASS · Phase 1 (rip + script binding) **PASS** ·
Phase 2 pipeline **PASS** (`doctor` 22/22, VPK verified) · first game player **BLOCKED** — one
assembly per backend, see "Backend status" below.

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

---

## Build findings (Phase 2)

### Backend status: one assembly each

**IL2CPP** — `il2cpp.exe` fails in **~75 s** (the 7.3 h was the whole build), so each
experiment is 4–5 minutes. The `code` stage runs four Cecil repair passes on
`Rewired_Core.dll`, each of which removed exactly one obfuscator artefact:

| pass | error removed |
|---|---|
| `normalize-overrides` | `Error while creating VTable … jlQWW…` |
| `seal-abstract` | `Invalid method 'null' … TiltControl` |
| `iface-fix` | `IControllerTemplateElement::get_exists` not implemented |
| `retarget-facade` | `ISerializationCallbackReceiver` not implemented on `ControllerSetSelector` |

Current failure: `Invalid method 'null' found in vtable for
Rewired.Controller/Axis/…/LUREtyDBubYiJUMyTsYzDiMztmsw`.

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

- **First game player** — IL2CPP gets further every pass; see the table above.
- **Shaders — DONE.** `shader_rules` installs the three hand-authored shaders, deletes the three
  legacy particle stubs and re-points 57 materials; a real build emits zero `Shader error` lines.
  The "5 materials with no shader" never existed — they reference built-in `Sprites/Default`
  and `Particles/Standard Unlit`.
- UGUI `EventSystem` GUID repair for `MainScene`.
- Steamworks / `Team17.Online` stubs and the `Compat.Pad` input shim.
- VPK of the game on hardware; `ux0:data/…/log.txt`.

## Build tooling

| File | Purpose |
|---|---|
| `tools/run-build.sh` | The build itself; must run on the host |
| `tools/build-host.sh` | Starts `run-build.sh` detached so it survives the agent shell |
| `tools/unity/BuildPSP2.cs` | Editor entry point (C# 4: no `=>`, no `BuildReport`, no `PlayerSettings.PSP2`) |
| `tools/unity/SpikeInspect.cs` | Opens `MainMenu`, reports missing scripts / shaders / `Shader.Find` |
| `tools/unity/SpikeProbe.cs` | Dumps the MonoScript file IDs Unity assigns to a plugin |
| `tools/rewriter/` | Cecil `info` / `rename` / `stub` |
