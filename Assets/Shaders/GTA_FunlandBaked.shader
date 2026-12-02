Shader "GTA IV/Funland Baked"
{
    Properties
    {
        _BaseMap("Base Map", 2D) = "white" {}
        _FunlandColor("Baked Irradiance", 2D) = "white" {}
        _FunlandDirection("Baked Direction", 2D) = "gray" {}
        _FunlandLightmapST("Lightmap Transform", Vector) = (1,1,0,0)
        _Cutoff("Alpha Cutoff", Float) = 0.5
        [HideInInspector] _BaseColor("Base Color", Color) = (1,1,1,1)
        [HideInInspector] _Cull("Cull", Float) = 2
        [HideInInspector] _StippleAlpha("Stipple Alpha", Float) = 1
    }
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Opaque" }
        HLSLINCLUDE
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/EntityLighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
            #include "Include/GTA_Stipple.hlsl"

            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
            TEXTURE2D(_FunlandColor); SAMPLER(sampler_FunlandColor);
            TEXTURE2D(_FunlandDirection); SAMPLER(sampler_FunlandDirection);
            CBUFFER_START(UnityPerMaterial)
                float4 _FunlandLightmapST;
                float _Cutoff;
                float _StippleAlpha;
            CBUFFER_END
            #ifdef UNITY_DOTS_INSTANCING_ENABLED
                UNITY_DOTS_INSTANCING_START(UserPropertyMetadata)
                    UNITY_DOTS_INSTANCED_PROP(float4, _FunlandLightmapST)
                    UNITY_DOTS_INSTANCED_PROP(float, _StippleAlpha)
                UNITY_DOTS_INSTANCING_END(UserPropertyMetadata)
                #define _FunlandLightmapST UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float4, _FunlandLightmapST)
                #define _StippleAlpha UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(float, _StippleAlpha)
            #endif

            struct Attributes
            {
                float3 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
                float2 lightmapUV : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float2 lightmapUV : TEXCOORD1;
                float3 normalWS : TEXCOORD2;
                half fog : TEXCOORD3;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            Varyings Vert(Attributes v)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_TRANSFER_INSTANCE_ID(v, o);
                o.positionCS = TransformObjectToHClip(v.positionOS);
                o.normalWS = TransformObjectToWorldNormal(v.normalOS);
                o.uv = v.uv;
                o.lightmapUV = v.lightmapUV * _FunlandLightmapST.xy + _FunlandLightmapST.zw;
                o.fog = ComputeFogFactor(o.positionCS.z);
                return o;
            }
            half3 FunlandIrradiance(Varyings i)
            {
                half4 encoded = SAMPLE_TEXTURE2D(_FunlandColor, sampler_FunlandColor, i.lightmapUV);
                half3 light = DecodeLightmap(encoded, half4(LIGHTMAP_HDR_MULTIPLIER, LIGHTMAP_HDR_EXPONENT, 0, 0));
                half4 direction = SAMPLE_TEXTURE2D(_FunlandDirection, sampler_FunlandDirection, i.lightmapUV);
                half normalFactor = (dot(normalize(i.normalWS), direction.xyz - 0.5h) + 0.5h) / max(1e-4h, direction.w);
                return light * normalFactor;
            }
            half4 FunlandAlbedo(Varyings i)
            {
                UNITY_SETUP_INSTANCE_ID(i);
                GTA_StippleClip(i.positionCS.xy, _StippleAlpha);
                half4 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv);
                #if defined(_ALPHATEST_ON)
                    clip(albedo.a - _Cutoff);
                #endif
                return albedo;
            }
            half4 Frag(Varyings i) : SV_Target
            {
                return half4(MixFog(FunlandAlbedo(i).rgb * FunlandIrradiance(i), i.fog), 1);
            }
            half4 FragDecalIrradiance(Varyings i) : SV_Target
            {
                FunlandAlbedo(i);
                return half4(FunlandIrradiance(i), 1);
            }
            float3 _LightDirection;
            float3 _LightPosition;

            Varyings VertShadow(Attributes v)
            {
                Varyings o = Vert(v);
                float3 world = TransformObjectToWorld(v.positionOS);
                float3 lightDirection = _LightDirection;
                #if defined(_CASTING_PUNCTUAL_LIGHT_SHADOW)
                    lightDirection = normalize(_LightPosition - world);
                #endif
                o.positionCS = TransformWorldToHClip(ApplyShadowBias(world, o.normalWS, lightDirection));
                #if UNITY_REVERSED_Z
                    o.positionCS.z = min(o.positionCS.z, o.positionCS.w * UNITY_NEAR_CLIP_VALUE);
                #else
                    o.positionCS.z = max(o.positionCS.z, o.positionCS.w * UNITY_NEAR_CLIP_VALUE);
                #endif
                return o;
            }

            half4 FragDepth(Varyings i) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(i);
                GTA_StippleClip(i.positionCS.xy, _StippleAlpha);
                #if defined(_ALPHATEST_ON)
                    clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv).a - _Cutoff);
                #endif
                return 0;
            }
        ENDHLSL
        Pass
        {
            Tags { "LightMode" = "UniversalForward" }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma shader_feature_local_fragment _ALPHATEST_ON
            #pragma multi_compile_fog
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            ENDHLSL
        }
        Pass
        {
            Tags { "LightMode" = "FunlandDecalIrradiance" }
            ZWrite Off
            ZTest Equal
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDecalIrradiance
            #pragma shader_feature_local_fragment _ALPHATEST_ON
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            ENDHLSL
        }
        Pass
        {
            Tags { "LightMode" = "ShadowCaster" }
            ColorMask 0
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VertShadow
            #pragma fragment FragDepth
            #pragma shader_feature_local_fragment _ALPHATEST_ON
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            ENDHLSL
        }
        Pass
        {
            Tags { "LightMode" = "DepthOnly" }
            ColorMask 0
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDepth
            #pragma shader_feature_local_fragment _ALPHATEST_ON
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"
            ENDHLSL
        }
    }
}
