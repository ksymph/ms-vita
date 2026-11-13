# Shaders — hand-authored, not decompiled

**Decision (2026-11-13):** recreate the three custom shaders from scratch. Do **not** attempt
to decompile them. AssetRipper Free exports dummy bodies and decompilation is a Premium
feature, but there is nothing here worth decompiling: the game data pins the entire contract,
and each shader is one texture, one pass, vertex-coloured.

## Facts extracted from the shipped build (UnityPy)

| Shader | Properties | Subshaders / passes | Tags |
|---|---|---|---|
| `16bitMonsters/BlendVertexColor` | `_MainTex ("Base (RGB) Trans (A)")` | 1 / 1 | `IgnoreProjector=true`, `Queue=Transparent` |
| `16bitMonsters/AdditiveVertexColor` | `_MainTex ("Base (RGB) Trans (A)")` | 1 / 1 | `IgnoreProjector=true`, `Queue=Transparent` |
| `tk2d/BlendVertexColor` | `_MainTex ("Base (RGB) Trans (A)")` | 1 / 1 | `IgnoreProjector=true`, `Queue=Transparent` |

All three: `Cull Off`, `Lighting Off`, `ZTest LEqual`, no fog, no keywords, no properties other
than `_MainTex`. Materials using them carry `m_CustomRenderQueue: 3000` (Transparent).

Usage in `MainMenu`: `16bitMonsters/BlendVertexColor` ×112 renderers,
`tk2d/BlendVertexColor` ×9, `Legacy Shaders/Particles/Alpha Blended` ×1.

The only difference between the two `16bitMonsters` variants is the blend:

| Shader | Blend |
|---|---|
| `BlendVertexColor` | `SrcAlpha OneMinusSrcAlpha` |
| `AdditiveVertexColor` | `SrcAlpha One` |

`tk2d/BlendVertexColor` is tk2d's stock sprite shader and has the same shape (alpha blended,
vertex colour multiplied).

The property *description* `"Base (RGB) Trans (A)"` is Unity's own wording for
`Legacy Shaders/Transparent/Diffuse`, which confirms the intended semantics: unlit, tinted,
alpha-blended sprite drawing.

## What to write

One file per shader in this directory, SGX543-safe:

- no lighting, no fog, no `#pragma multi_compile`, no `#pragma target` beyond `2.0`
- `fixed4`/`fixed` arithmetic, one `sampler2D`, one `appdata`/`v2f` pair
- multiply vertex colour and `_MainTex` (tk2d encodes tint in vertex colours)
- alpha blend / additive as above, `ZWrite Off`, `Cull Off`, `Lighting Off`

## Engine shaders: delete the stubs, do not rewrite them

`Legacy Shaders/Particles/{Additive,Alpha Blended,Alpha Blended Premultiply}`,
`Sprites/Default` and `Particles/Standard Unlit` are Unity built-ins. AssetRipper replaced the
three legacy ones with dummy `.shader` stubs; the fix is to **delete those stub files** (or
re-point the few materials that use them), so the engine's real shaders apply. Only the three
custom shaders are ours to write.

Also outstanding: 5 materials in `MainMenu` have no shader at all after the rip.
