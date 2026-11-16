// tk2d/BlendVertexColor — recovered from the PC build.
//
// Source: PC `sharedassets0.assets`, shader `tk2d/BlendVertexColor` (exported
// asset name `blendvertexcolor`). The recovered DXBC is deliberately simpler
// than the 16bitMonsters shaders:
//
//   vs_4_0: o.color = v.color;
//   ps_4_0: c = tex * tint; out = (c.rgb * c.a, c.a);
//
// There is no 2x transfer and no 0.5/highlight curve here. The 2x is specific
// to 16bitMonsters, which is what the menu text/background and selection
// arrows use; applying it to tk2d sprites was an over-correction.
//
// SGX543-safe: unlit, no keywords, no fog, fixed-precision arithmetic.
Shader "tk2d/BlendVertexColor"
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
                fixed4 c = tex2D(_MainTex, i.texcoord) * i.color * _Color;
                return fixed4(c.rgb * c.a, c.a);
            }
            ENDCG
        }
    }

    Fallback Off
}
