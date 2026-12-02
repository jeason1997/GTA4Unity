Shader "GTA IV/gta_decal_amb_only"
{
    Properties
    {
        [HideInInspector] _StippleAlpha ("Stipple Alpha", Float) = 1
        _MainTex ("Diffuse", 2D) = "white" {}
    }
    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent-1"
        }

        Pass
        {
            Name "GTA Forward"
            Tags { "LightMode" = "UniversalForward" }
            Cull Back
            ZWrite Off
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"

            #include "Include/GTA_Common.hlsl"
            #include "Include/GTA_Stipple.hlsl"

            TEXTURE2D(_MainTex); SAMPLER(sampler_MainTex);

            CBUFFER_START(UnityPerMaterial)
            float _StippleAlpha;
            CBUFFER_END

            #ifdef UNITY_DOTS_INSTANCING_ENABLED
                UNITY_DOTS_INSTANCING_START(UserPropertyMetadata)
                    UNITY_DOTS_INSTANCED_PROP(float, _StippleAlpha)
                #define _StippleAlpha UNITY_ACCESS_DOTS_INSTANCED_PROP(float, _StippleAlpha)
                UNITY_DOTS_INSTANCING_END(UserPropertyMetadata)
            #endif

            GTA_Varyings vert(GTA_Attributes v) { return GTA_VertexSimple(v); }

            half4 frag(GTA_Varyings i) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(i);
                GTA_StippleClip(i.positionCS.xy, _StippleAlpha);
                half4 tex = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, i.uv);
                half4 diffuse = half4(tex.rgb * i.color.rgb, tex.a * i.color.a);
                UNITY_BRANCH if (_GTA_FunlandOnly > 0.5) return half4(GTA_ApplyFog(diffuse.rgb, i.fogFactor), diffuse.a);
                float3 normalWS = normalize(i.normalWS);
                Light sun = GetMainLight();
                half4 baked = GTA_BakedLight(i.positionWS,normalWS,sun.direction);
                half3 sky = SampleSH(normalWS);
                half3 ambient = GTA_BakedAmbient(sky,sky,sun.color,baked);
                half3 direct = 0;
                GTA_ApplyRayGi(i.positionWS,normalWS,baked,ambient,direct);
                ambient *= diffuse.rgb;
                half3 color = GTA_ApplyFog(ambient, i.fogFactor);
                return half4(color, diffuse.a);
            }
            ENDHLSL
        }

    }
}
