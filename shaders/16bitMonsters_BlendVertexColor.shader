// 16bitMonsters/BlendVertexColor — recovered from the PC build, not approximated.
//
// Source: PC Monster Sanctuary 2.2.2.1 `sharedassets0.assets`, shader
// `16bitMonsters/BlendVertexColor`. The shader asset was extracted with AssetRipper
// 1.3.5 (the last build with shader decompilation), its compressed shader blob was
// LZ4-decompressed, and the two DXBC programs were disassembled:
//
//   vs_4_0: o.color = v.color;
//   ps_4_0: base = 2 * min(tint, 0.5) * tex;
//           highlight = 2 * max(tint - 0.5, 0);
//           rgb = base + highlight * (1 - base);
//           alpha = tex.a * tint.a;
//           out = rgb * alpha, alpha
//
// The `max`/`min` pair is the whole reason the hover pulse exists: values <= 0.5
// are a normal 2x tint, while values > 0.5 use the upper 0.5 range to blend the
// texture toward white. A plain `vertex.rgb * 2` clamps both 0.5 and 0.75 to
// white, which is why the menu lost its pulse. This is the PC math, including
// its 8-bit clipping behaviour.
//
// SGX543-safe: unlit, no keywords, no fog, fixed-precision arithmetic.
Shader "16bitMonsters/BlendVertexColor"
{
    Properties
    {
        _MainTex ("Base (RGB) Trans (A)", 2D) = "white" {}
        _Color ("Tint", Color) = (1,1,1,1)
    }

    SubShader
    {
        Tags
        {
            "Queue" = "Transparent"
            "IgnoreProjector" = "True"
            "RenderType" = "Transparent"
        }

        Blend One OneMinusSrcAlpha
        Cull Off
        Lighting Off
        ZWrite Off
        ZTest LEqual
        Fog { Mode Off }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma fragmentoption ARB_precision_hint_fastest
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;

            struct appdata_t
            {
                float4 vertex : POSITION;
                float2 texcoord : TEXCOORD0;
                fixed4 color : COLOR;
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float2 texcoord : TEXCOORD0;
                fixed4 color : COLOR;
            };

            v2f vert (appdata_t v)
            {
                v2f o;
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.texcoord = TRANSFORM_TEX(v.texcoord, _MainTex);
                o.color = v.color;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                fixed4 c = tex2D(_MainTex, i.texcoord) * _Color;
                fixed3 tint = i.color.rgb;
                fixed3 low = min(tint, fixed3(0.5, 0.5, 0.5));
                fixed3 high = max(tint - fixed3(0.5, 0.5, 0.5), fixed3(0.0, 0.0, 0.0));
                fixed3 base = low * (2.0 * c.rgb);
                fixed3 rgb = base + high * (2.0 * (1.0 - base));
                fixed a = c.a * i.color.a;
                return fixed4(rgb * a, a);
            }
            ENDCG
        }
    }

    Fallback Off
}
