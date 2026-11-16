# Shaders — hand-authored, not decompiled

**Decision (2026-11-13):** recreate the three custom shaders from scratch. Do **not** attempt
to decompile them. AssetRipper Free exports dummy bodies and decompilation is a Premium
feature, but there is nothing here worth decompiling: the game data pins the entire contract,
and each shader is one texture, one pass, vertex-coloured.

**Status (2026-11-13): implemented and verified.** The sources in this directory are installed
by `tools/ms/shader_rules.py` from the `project` stage, and a real PSP2 build now reports
**zero** `Shader error` lines.

## Facts extracted from the shipped build (UnityPy)

| Shader | Properties | Subshaders / passes | Tags |
|---|---|---|---|
| `16bitMonsters/BlendVertexColor` | `_MainTex ("Base (RGB) Trans (A)")` | 1 / 1 | `IgnoreProjector=true`, `Queue=Transparent` |
| `16bitMonsters/AdditiveVertexColor` | `_MainTex ("Base (RGB) Trans (A)")` | 1 / 1 | `IgnoreProjector=true`, `Queue=Transparent` |
| `tk2d/BlendVertexColor` | `_MainTex ("Base (RGB) Trans (A)")` | 1 / 1 | `IgnoreProjector=true`, `Queue=Transparent` |

All three: `Cull Off`, `Lighting Off`, `ZTest LEqual`, no fog, no keywords, only `_MainTex`
(plus the optional `_Color` tint). Materials using them carry `m_CustomRenderQueue: 3000`
(Transparent).

The shipped blend state is **premultiplied**:

| Shader | Blend |
|---|---|
| `16bitMonsters/BlendVertexColor` | `One OneMinusSrcAlpha` |
| `tk2d/BlendVertexColor` | `One OneMinusSrcAlpha` |
| `16bitMonsters/AdditiveVertexColor` | `One OneMinusSrcColor` |

The sources originally used `SrcAlpha OneMinusSrcAlpha` / `SrcAlpha One`; that double-multiplied
atlas alpha on semi-transparent pixels. The current sources match the shipped `Shader` state and
premultiply the fragment (`c.rgb * c.a`) so transparent texels do not leak RGB as coloured
squares. The remaining dimness was separate: AssetRipper wrote a 0.5 grey `_color` default on
12,970 tk2d sprites; `tools/ms/sprite_color_rules.py` repairs only that default to white.

Usage in `MainMenu`: `16bitMonsters/BlendVertexColor` ×112 renderers,
`tk2d/BlendVertexColor` ×9, `Legacy Shaders/Particles/Alpha Blended` ×1.

The only difference between the two `16bitMonsters` variants is the blend:

| Shader | Blend |
|---|---|
| `BlendVertexColor` | `One OneMinusSrcAlpha` |
| `AdditiveVertexColor` | `One OneMinusSrcColor` |

`tk2d/BlendVertexColor` is tk2d's stock sprite shader and has the same shape (alpha blended,
vertex colour multiplied). The only runtime `Shader.Find` in the game's managed code is
`tk2d/BlendVertexColor` (verified by scanning the assemblies for shader-name strings).

## The sources

| File | Installed over |
|---|---|
| `16bitMonsters_BlendVertexColor.shader` | `Assets/Shader/16bitMonsters_BlendVertexColor.shader` |
| `16bitMonsters_AdditiveVertexColor.shader` | `Assets/Shader/16bitMonsters_AdditiveVertexColor.shader` |
| `tk2d_BlendVertexColor.shader` | `Assets/Resources/blendvertexcolor.shader` |

Each is ~70 lines: one `_MainTex`, one `CGPROGRAM` pass, `fixed` arithmetic,
`UnityObjectToClipPos` + `TRANSFORM_TEX`, output `tex2D(_MainTex, uv) * vertexColour`,
`Fallback Off`. SGX543-safe: no lighting, no fog, no `multi_compile`, no keywords.

## Engine shaders: the stubs are deleted, not rewritten

`Legacy Shaders/Particles/{Additive,Alpha Blended,Alpha Blended Premultiply}`, `Sprites/Default`
and `Particles/Standard Unlit` are Unity built-ins. AssetRipper shadowed the three legacy ones
with dummy `.shader` files, and in 2018.2 the engine names them `Particles/*` (no
`Legacy Shaders/` prefix). `shader_rules` therefore:

- deletes the three stub `.shader` + `.meta` files, and
- re-points the 57 materials that referenced them at the built-in fileIDs from
  `Editor/Data/Resources/unity_builtin_extra`:
  `Particles/Alpha Blended` = 203 (55 materials), `Particles/Additive` = 200 (1),
  `Particles/Alpha Blended Premultiply` = 207 (1).

The stage fails rather than proceeding if any `DummyShaderTextExporter` body or dangling shader
reference survives.

## Verification

There is no API for shader compile errors in Unity 2018.2 (`ShaderUtil.ShaderHasError` and
`ShaderMessage` are 2019+). Validate with a real build and grep:

```bash
MS_SCRIPTING_BACKEND=Mono2x MS_LOG_FILE=$PWD/artifacts/shader-check.log \
  bash ms-vita/tools/run-build.sh
grep -c "Shader error" artifacts/shader-check.log     # must be 0
```
