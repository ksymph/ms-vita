# Shaders — recovered from the PC build

**Status (2026-11-16):** the three custom shaders are no longer approximations. Their compiled
DXBC was recovered from the PC `sharedassets0.assets` with AssetRipper 1.3.5 (the last build
that exposes the compressed shader blob) and disassembled with 3Dmigoto's
`cmd_Decompiler.exe -d`. The sources in this directory implement the exact vertex/fragment
programs.

## Recovered programs

`16bitMonsters/BlendVertexColor` and `16bitMonsters/AdditiveVertexColor` share the same
vertex and fragment code; only the blend state differs.

```hlsl
// vertex
o.color = v.color;

// fragment
base      = 2 * min(vertex.rgb, 0.5) * tex.rgb;
highlight = 2 * max(vertex.rgb - 0.5, 0);
rgb       = base + highlight * (1 - base);
alpha     = tex.a * vertex.a;
out       = (rgb * alpha, alpha);
```

This is the important part: the 2x transfer applies only below 0.5. At 0.5 the output is the
texture; at 0.75 it is `0.5 + 0.5*tex`, so a dark button texture brightens while a white font
glyph stays white. A plain 2x clamps both endpoints to white and removes the hover pulse.

`tk2d/BlendVertexColor` is simpler:

```hlsl
// vertex
o.color = v.color;

// fragment
c   = tex * vertex;
out = (c.rgb * c.a, c.a);
```

There is no 2x transfer and no 0.5/highlight curve in tk2d.

## Facts extracted from the shipped build

| Shader | Properties | Subshaders / passes | Tags |
|---|---|---|---|
| `16bitMonsters/BlendVertexColor` | `_MainTex ("Base (RGB) Trans (A)")` | 1 / 1 | `IgnoreProjector=true`, `Queue=Transparent` |
| `16bitMonsters/AdditiveVertexColor` | `_MainTex ("Base (RGB) Trans (A)")` | 1 / 1 | `IgnoreProjector=true`, `Queue=Transparent` |
| `tk2d/BlendVertexColor` | `_MainTex ("Base (RGB) Trans (A)")` | 1 / 1 | `IgnoreProjector=true`, `Queue=Transparent` |

All three: `Cull Off`, `Lighting Off`, `ZTest LEqual`, no fog, no keywords, only `_MainTex`
(plus our optional `_Color` tint). Materials using them carry `m_CustomRenderQueue: 3000`
(Transparent).

The shipped blend state is **premultiplied**:

| Shader | Blend |
|---|---|
| `16bitMonsters/BlendVertexColor` | `One OneMinusSrcAlpha` |
| `tk2d/BlendVertexColor` | `One OneMinusSrcAlpha` |
| `16bitMonsters/AdditiveVertexColor` | `One OneMinusSrcColor` |

The recovered fragments premultiply before that blend. Without it, transparent texels leak
their RGB as coloured squares.

`_Color ("Tint", Color) = (1,1,1,1)` is a **Vita-only** extension for material fades: the PC
shader has only `_MainTex`, but the game logs the missing `_Color` property otherwise. White is
the default, so the recovered PC result is unchanged.

Usage in `MainMenu`: `16bitMonsters/BlendVertexColor` ×112 renderers,
`tk2d/BlendVertexColor` ×9, `Legacy Shaders/Particles/Alpha Blended` ×1.

## The sources

| File | Installed over |
|---|---|
| `16bitMonsters_BlendVertexColor.shader` | `Assets/Shader/16bitMonsters_BlendVertexColor.shader` |
| `16bitMonsters_AdditiveVertexColor.shader` | `Assets/Shader/16bitMonsters_AdditiveVertexColor.shader` |
| `tk2d_BlendVertexColor.shader` | `Assets/Resources/blendvertexcolor.shader` |

Each is one `_MainTex`, one `CGPROGRAM` pass, `fixed` arithmetic,
`UnityObjectToClipPos` + `TRANSFORM_TEX`, and `Fallback Off`. SGX543-safe: no lighting, no fog,
no `multi_compile`, no keywords.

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
