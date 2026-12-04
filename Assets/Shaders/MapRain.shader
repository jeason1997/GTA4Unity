Shader "GTA IV/MapRain"
{
    SubShader
    {
        Tags { "Queue" = "Transparent+100" "RenderType" = "Transparent" }
        Pass
        {
            Tags { "LightMode" = "SRPDefaultUnlit" }
            Cull Off
            ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                half4 color : COLOR;
                float2 uv : TEXCOORD0;
                float eyeDepth : TEXCOORD1;
            };

            Varyings Vert(float4 positionOS : POSITION, half4 color : COLOR, float2 uv : TEXCOORD0)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(positionOS.xyz);
                output.eyeDepth = -TransformWorldToView(TransformObjectToWorld(positionOS.xyz)).z;
                output.color = color;
                output.uv = uv;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                half across = saturate(1.0h - abs(input.uv.y * 2.0h - 1.0h));
                half along = smoothstep(0.0h, .2h, input.uv.x) * (1.0h - input.uv.x);
                half visibility = smoothstep(1.8, 4.5, input.eyeDepth) * (1.0h - smoothstep(15.0, 28.0, input.eyeDepth));
                return half4(input.color.rgb, input.color.a * across * along * visibility);
            }
            ENDHLSL
        }
    }
}
