Shader "GTA IV/gta_glass"
{
    Properties
    {
        [HideInInspector] _StippleAlpha ("Stipple Alpha", Float) = 1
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
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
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
                UNITY_BRANCH if (_GTA_FunlandOnly > 0.5) return half4(GTA_ApplyFog(tex.rgb, i.fogFactor) * tex.a, tex.a);

                float3 N = normalize(i.normalWS);
                float3 V = GetWorldSpaceNormalizeViewDir(i.positionWS);
                float NdotV = saturate(dot(N, V));

                // Schlick fresnel (F0 = 0.04, glass IOR ~1.5)
                float fresnel = 0.04 + 0.96 * pow(1.0 - NdotV, 5.0);

                // Shadow-aware split lighting
                float4 shadowCoord = TransformWorldToShadowCoord(i.positionWS);
                Light mainLight = GetMainLight(shadowCoord);
                half4 baked = GTA_BakedLight(i.positionWS,N,mainLight.direction,mainLight.shadowAttenuation);
                half shadow = baked.z;

                // Ambient: SH sky, persists in shadow
                half3 sky = max(SampleSH(N), 0.03);
                half3 ambient = GTA_BakedAmbient(sky*lerp(0.5h,1.0h,shadow),sky,mainLight.color,baked);

                // Direct: squared wrap, killed by shadow
                half NdotL = dot(N, mainLight.direction) * 0.5 + 0.5;
                half3 direct = mainLight.color * (NdotL * NdotL) * shadow;
                GTA_ApplyRayGi(i.positionWS,N,baked,ambient,direct);

                half3 glassTint = tex.rgb;
                half3 lit = glassTint * (ambient + direct);

                // Environment reflection
                float3 reflDir = reflect(-V, N);
                half3 envColor = GTA_MapEnvironmentReflection(reflDir, i.positionWS, 0.0);
                envColor *= lerp(0.6, 1.0, shadow);

                // Blend glass → reflection via fresnel
                half reflectance = fresnel;
                half alpha = tex.a * (1.0h - reflectance) + reflectance;
                half3 color = GTA_ApplyFog(lit, i.fogFactor) * tex.a * (1.0h - reflectance)
                    + GTA_ApplyFog(envColor, i.fogFactor) * reflectance;

                // Sun specular — sharp and bright for smooth glass
                float3 H = normalize(mainLight.direction + V);
                float NdotH = saturate(dot(N, H));
                color += pow(NdotH, 512.0) * 2.0 * mainLight.color * shadow * GTA_RealtimeSunWeight(baked);

                // Additional lights: specular sparkle + subtle diffuse
                #ifdef _ADDITIONAL_LIGHTS
                    uint count = GetAdditionalLightsCount();
                    for (uint j = 0u; j < count; j++)
                    {
                        Light addLight = GetAdditionalLight(j, i.positionWS);
                        float addAtten = addLight.distanceAttenuation * addLight.shadowAttenuation;
                        float3 addH = normalize(addLight.direction + V);
                        color += pow(saturate(dot(N, addH)), 256.0) * 1.5 * addLight.color * addAtten;
                        color += glassTint * (tex.a * (1.0 - reflectance)) * saturate(dot(N, addLight.direction) * 0.4 + 0.6) * addLight.color * addAtten * 0.3;
                    }
                #endif

                return half4(color, alpha);
            }
            ENDHLSL
        }
    }
}
