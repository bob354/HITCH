// Stereo-safe translucent 3D gaze cone for HitchVR.
// Fades out near the viewer's eyes to prevent stereo discomfort and softens along depth.
Shader "HITCH/Gaze Cone"
{
    Properties
    {
        _Color ("Cone Color", Color) = (0.15, 0.85, 1.0, 0.16)
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Off
        ZWrite Off
        ZTest LEqual
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma multi_compile_instancing
            #pragma fragment frag
            #include "UnityCG.cginc"

            fixed4 _Color;

            struct AppData
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                UNITY_VERTEX_OUTPUT_STEREO
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 worldNormal : TEXCOORD1;
                float3 worldPos : TEXCOORD2;
            };

            Varyings vert(AppData input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_OUTPUT(Varyings, output);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.position = UnityObjectToClipPos(input.vertex);
                output.uv = input.uv;
                output.worldNormal = UnityObjectToWorldNormal(input.normal);
                output.worldPos = mul(unity_ObjectToWorld, input.vertex).xyz;
                return output;
            }

            fixed4 frag(Varyings input) : SV_Target
            {
                // Keep immediate space in front of the face clear, then soften with depth.
                float nearFade = smoothstep(0.08, 0.28, input.uv.y);
                float farFade = 1.0 - 0.55 * input.uv.y;

                float3 viewDir = normalize(_WorldSpaceCameraPos - input.worldPos);
                float3 n = normalize(input.worldNormal);
                float rim = pow(saturate(1.0 - abs(dot(viewDir, n))), 1.35);

                float alpha = _Color.a * nearFade * farFade * (0.35 + 0.95 * rim);
                return fixed4(_Color.rgb, saturate(alpha));
            }
            ENDCG
        }
    }
}
