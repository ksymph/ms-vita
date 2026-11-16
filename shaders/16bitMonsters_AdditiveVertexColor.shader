// 16bitMonsters/AdditiveVertexColor — recovered from the PC build.
//
// The vertex and fragment programs are identical to
// 16bitMonsters/BlendVertexColor; only the blend state differs:
// One OneMinusSrcColor. The fragment writes premultiplied colour with the
// same 0.5 base / 0.5 highlight curve, so additive effects keep the PC
// response.
//
// SGX543-safe: unlit, no keywords, no fog, fixed-precision arithmetic.
Shader "16bitMonsters/AdditiveVertexColor"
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

        Blend One OneMinusSrcColor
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
