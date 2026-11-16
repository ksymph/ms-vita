// 16bitMonsters/BlendVertexColor — hand-authored replacement for the shipped shader.
//
// The original was not exported by AssetRipper Free (dummy bodies only) and is not worth
// decompiling: the shipped asset pins the whole contract.
//   * one property, _MainTex ("Base (RGB) Trans (A)")
//   * one subshader, one pass
//   * IgnoreProjector=true, Queue=Transparent (materials carry m_CustomRenderQueue: 3000)
//   * Cull Off, Lighting Off, ZTest LEqual
//   * vertex colour multiplied into the texture
// The only difference from AdditiveVertexColor is the blend mode.
//
// Kept SGX543-safe: no lighting, no fog, no keywords, fixed-precision arithmetic.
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
                o.color = fixed4(pow(v.color.rgb, 1.0 / 2.2), v.color.a);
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
