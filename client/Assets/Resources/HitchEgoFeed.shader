Shader "Hidden/HITCH/EgoFeed"
{
    Properties
    {
        [PerRendererData] _MainTex("Feed", 2D) = "black" {}
        _Focus("Focus", Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Overlay" "RenderType"="Transparent" }
        Cull Off
        ZWrite Off
        ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma multi_compile_instancing
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _Focus;

            struct V
            {
                UNITY_VERTEX_OUTPUT_STEREO
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            V vert(appdata_base i)
            {
                V o;
                UNITY_SETUP_INSTANCE_ID(i);
                UNITY_INITIALIZE_OUTPUT(V, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(i.vertex);
                o.uv = i.texcoord;
                return o;
            }

            float4 frag(V i) : SV_Target
            {
                float2 edge = min(i.uv, 1.0 - i.uv) * float2(640.0, 400.0);
                if (min(edge.x, edge.y) < (_Focus > 0.5 ? 5.0 : 2.0))
                {
                    return _Focus > 1.5
                        ? float4(1.0, 0.58, 0.08, 1.0)
                        : (_Focus > 0.5 ? float4(0.05, 1.0, 0.55, 1.0) : float4(0.06, 0.11, 0.16, 1.0));
                }
                return float4(tex2D(_MainTex, i.uv).rgb, 1.0);
            }
            ENDCG
        }
    }
}
