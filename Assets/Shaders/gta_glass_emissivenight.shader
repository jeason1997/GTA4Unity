Shader "GTA IV/gta_glass_emissivenight"
{
    Properties
    {
        [HideInInspector] _StippleAlpha ("Stipple Alpha", Float) = 1
        [HideInInspector] _GtaEmissionAlpha ("Emissive Alpha", Float) = 0
        [HideInInspector] _GtaEmissionStrength ("Emissive Strength", Float) = 1
        _MainTex ("Diffuse", 2D) = "white" {}
    }
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Transparent" "Queue" = "Transparent" }

        Pass
        {
            Name "GTA Forward"
            Tags { "LightMode" = "UniversalForward" }
            Cull Back
            ZWrite Off
            Blend One OneMinusSrcAlpha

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
            float _GtaEmissionAlpha;
            float _GtaEmissionStrength;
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
                UNITY_BRANCH if (_GTA_FunlandOnly > 0.5) return half4(GTA_ApplyFog(tex.rgb, i.fogFactor) * tex.a, tex.a);

                float3 N = normalize(i.normalWS);
                float3 V = GetWorldSpaceNormalizeViewDir(i.positionWS);
                float NdotV = saturate(dot(N, V));
                half reflectance = 0.06 + 0.94 * pow(1.0 - NdotV, 4.0);
                reflectance *= _GtaEmissionAlpha > 0.5 ? tex.a : 1.0;
                half alpha = tex.a * (1.0h - reflectance) + reflectance;

                // Emissive base — self-lit, no shadow dependency
                half3 color = tex.rgb * ((1.0 + _GTA_NightEmissionBoost) * _GtaEmissionStrength);

                // Fresnel reflection on top of emissive
                float3 reflDir = reflect(-V, N);
                half3 envColor = GTA_MapEnvironmentReflection(reflDir, i.positionWS, 0.0);

                // Subtle gloss specular from sun
                Light mainLight = GetMainLight();
                float3 H = normalize(mainLight.direction + V);
                half4 baked = GTA_BakedLight(i.positionWS,N,mainLight.direction);
                color += pow(saturate(dot(N, H)), 512.0) * 0.8 * mainLight.color * baked.z * GTA_RealtimeSunWeight(baked);

                color = GTA_ApplyFog(color, i.fogFactor) * tex.a * (1.0h - reflectance)
                    + GTA_ApplyFog(envColor, i.fogFactor) * reflectance;
                return half4(color, alpha);
            }
            ENDHLSL
        }
    }
}
