#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace IVUnity.ECS.GameMode
{
    internal sealed class PcLighting : IDisposable
    {
        private const string QualityName = "PC DXR";
        private readonly RenderPipelineAsset previousPipeline;
        private readonly HDRenderPipelineAsset pipeline;
        private readonly StreamedMapRayTracing geometry;
        private readonly Cubemap sky;
        private readonly Cubemap displayedSky;
        private Cubemap weatherSky;
        private Cubemap displayedWeatherSky;
        private static readonly (Vector3 Forward, Vector3 Right, Vector3 Up)[] CubeFaces =
        {
            (Vector3.right, Vector3.back, Vector3.up),
            (Vector3.left, Vector3.forward, Vector3.up),
            (Vector3.up, Vector3.right, Vector3.back),
            (Vector3.down, Vector3.right, Vector3.forward),
            (Vector3.forward, Vector3.right, Vector3.up),
            (Vector3.back, Vector3.left, Vector3.up),
        };
        private readonly Camera camera;
        private readonly HDAdditionalCameraData cameraData;
        private readonly bool previousDynamicResolution;
        private readonly bool previousHdrpDynamicResolution;
        private PathTracingOutput pathOutput;
        private int appliedRenderPercent = -1;
        private bool appliedFsr;
        private readonly Light sun;
        private readonly HDAdditionalLightData sunData;
        private readonly float previousIntensity;
        private readonly LightUnit previousUnit;
        private readonly bool previousScreenSpaceShadows;
        private readonly bool previousRayTracedShadows;
        private readonly float previousSunConeAngle;

        public static bool Available => GameSettings.HardwareLightingPlatform &&
            SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12 &&
            SystemInfo.supportsRayTracing && FindPipeline() != null;

        private static HDRenderPipelineAsset FindPipeline()
        {
            int index = Array.IndexOf(QualitySettings.names, QualityName);
            return index < 0 ? null : QualitySettings.GetRenderPipelineAssetAt(index) as HDRenderPipelineAsset;
        }

        public PcLighting(Camera camera)
        {
            if (!Available) throw new InvalidOperationException("The saved lighting mode requires Windows DX12, DXR and the map HDRP asset.");
            previousPipeline = QualitySettings.renderPipeline;
            this.camera = camera;
            pipeline = UnityEngine.Object.Instantiate(FindPipeline());
            var settings = pipeline.currentPlatformRenderPipelineSettings;
            settings.lightLoopSettings.skyLightingOverrideLayerMask = 1 << 30;
            pipeline.currentPlatformRenderPipelineSettings = settings;
            sun = RenderSettings.sun;
            sky = CaptureSky(sun, true);
            displayedSky = CaptureSky(sun, false);
            if (sun != null)
            {
                previousIntensity = sun.intensity;
                previousUnit = sun.lightUnit;
                sunData = sun.GetComponent<HDAdditionalLightData>() ?? sun.gameObject.AddComponent<HDAdditionalLightData>();
                previousScreenSpaceShadows = sunData.useScreenSpaceShadows;
                previousRayTracedShadows = sunData.useRayTracedShadows;
                previousSunConeAngle = sunData.sunLightConeAngle;
                sun.lightUnit = LightUnit.Lux;
                sun.intensity = previousIntensity * Mathf.PI;
            }
            camera.allowMSAA = false;
            QualitySettings.renderPipeline = pipeline;
            geometry = new StreamedMapRayTracing(camera);
            cameraData = camera.GetComponent<HDAdditionalCameraData>();
            previousDynamicResolution = camera.allowDynamicResolution;
            previousHdrpDynamicResolution = cameraData.allowDynamicResolution;
            geometry.SetSky(sky, displayedSky);
            RenderPipelineManager.beginContextRendering += PrepareLensFlareOcclusion;
#if UNITY_EDITOR
            RenderPipelineManager.endContextRendering += PreserveSharedEditorTextures;
#endif
        }

        private static void PrepareLensFlareOcclusion(ScriptableRenderContext context,
            System.Collections.Generic.List<Camera> cameras)
        {
            if (RenderPipelineManager.currentPipeline is not HDRenderPipeline) return;

            // URP configures the shared SRP flare buffer for a single raster sample.
            // HDRP's temporal merge writes to it as a UAV and needs the full sample history.
            const int historySamples = 8;
            LensFlareCommonSRP.mergeNeeded = 1;
            LensFlareCommonSRP.maxLensFlareWithOcclusionTemporalSample = historySamples;
            if (!LensFlareCommonSRP.IsOcclusionRTCompatible()) return;
            var texture = LensFlareCommonSRP.occlusionRT?.rt;
            if (texture != null && texture.enableRandomWrite && texture.height == historySamples + 1) return;

            LensFlareCommonSRP.Dispose();
            LensFlareCommonSRP.Initialize();
        }

#if UNITY_EDITOR
        private void PreserveSharedEditorTextures(ScriptableRenderContext context, System.Collections.Generic.List<Camera> cameras)
        {
            if (RenderPipelineManager.currentPipeline is not HDRenderPipeline || !cameras.Contains(camera)) return;
            var clear = TextureXR.GetClearTexture()?.externalTexture;
            if (clear == null) return;
            RenderPipelineManager.endContextRendering -= PreserveSharedEditorTextures;

            // Core RP shares these handles across HDRP and URP. Their textures must
            // survive unloading the play-mode scene when the editor returns to URP.
            foreach (var handle in new[] { TextureXR.GetClearTexture(), TextureXR.GetMagentaTexture(),
                TextureXR.GetBlackTexture(), TextureXR.GetBlackTextureArray(), TextureXR.GetBlackUIntTexture(),
                TextureXR.GetBlackTexture3D(), TextureXR.GetWhiteTexture() })
            {
                Texture texture = handle?.rt;
                if (texture == null) texture = handle?.externalTexture;
                if (texture != null) texture.hideFlags |= HideFlags.DontSaveInEditor | HideFlags.DontUnloadUnusedAsset;
            }
        }
#endif

        public void Apply(int mode, DisplayOptions display)
        {
            if (sunData != null)
            {
                bool realtimeRayTracing = mode == GameSettings.RealtimeRayTracing;
                sunData.useScreenSpaceShadows = realtimeRayTracing || previousScreenSpaceShadows;
                sunData.useRayTracedShadows = realtimeRayTracing || previousRayTracedShadows;
                sunData.sunLightConeAngle = realtimeRayTracing ? 0.53f : previousSunConeAngle;
            }
            geometry.SetMode(mode);
            if (Resolver.MaterialResolver.SetRemixAutoPbr(display.remixAutoPbr) &&
                mode == GameSettings.PathTracing && RenderPipelineManager.currentPipeline is HDRenderPipeline renderer)
                renderer.ResetPathTracing(HDCamera.GetOrCreate(camera));
            int pathPercent = mode == GameSettings.PathTracing ? display.renderPercent : 100;
            if (pathPercent < 100)
            {
                pathOutput ??= new PathTracingOutput(camera);
                pathOutput.Update(pathPercent, display.fsr && FSRUtils.IsSupported());
            }
            else if (pathOutput != null)
            {
                pathOutput.Dispose();
                pathOutput = null;
            }
            int renderPercent = mode == GameSettings.PathTracing ? 100 : display.renderPercent;
            bool useFsr = renderPercent < 100 && display.fsr && FSRUtils.IsSupported();
            if (appliedRenderPercent == renderPercent && appliedFsr == useFsr) return;
            appliedRenderPercent = renderPercent;
            appliedFsr = useFsr;
            var settings = pipeline.currentPlatformRenderPipelineSettings;
            var dynamicResolution = settings.dynamicResolutionSettings;
            dynamicResolution.enabled = renderPercent < 100;
            dynamicResolution.dynResType = DynamicResolutionType.Software;
            dynamicResolution.forceResolution = dynamicResolution.enabled;
            dynamicResolution.forcedPercentage = renderPercent;
            dynamicResolution.upsampleFilter = useFsr ? DynamicResUpscaleFilter.EdgeAdaptiveScalingUpres :
                DynamicResUpscaleFilter.CatmullRom;
            settings.dynamicResolutionSettings = dynamicResolution;
            pipeline.currentPlatformRenderPipelineSettings = settings;
            camera.allowDynamicResolution = dynamicResolution.enabled;
            cameraData.allowDynamicResolution = dynamicResolution.enabled;
        }

        public void UpdateOutput() => pathOutput?.Update();

        public void UpdateEnvironment(MapEnvironment environment)
        {
            Cubemap radiance = null;
            Cubemap background = null;
            try
            {
                if (!environment.IsDefault && RenderSettings.skybox != null)
                {
                    radiance = CaptureWeatherSky(RenderSettings.skybox, true);
                    background = CaptureWeatherSky(RenderSettings.skybox, false);
                }
                geometry.UpdateEnvironment(radiance ?? sky, background ?? displayedSky, environment);
            }
            catch
            {
                UnityEngine.Object.Destroy(radiance);
                UnityEngine.Object.Destroy(background);
                throw;
            }
            UnityEngine.Object.Destroy(weatherSky);
            UnityEngine.Object.Destroy(displayedWeatherSky);
            weatherSky = radiance;
            displayedWeatherSky = background;
            if (RenderPipelineManager.currentPipeline is HDRenderPipeline renderer)
            {
                renderer.RequestSkyEnvironmentUpdate();
                renderer.ResetPathTracing(HDCamera.GetOrCreate(camera));
            }
        }

        private static Cubemap CaptureWeatherSky(Material material, bool radiance)
        {
            // Draw the same procedural sky into cubemap faces without switching the active pipeline.
            int size = radiance ? 256 : 512;
            var format = radiance ? GraphicsFormat.R16G16B16A16_SFloat : GraphicsFormat.R8G8B8A8_SRGB;
            var cube = new Cubemap(size, format, TextureCreationFlags.None);
            var face = RenderTexture.GetTemporary(new RenderTextureDescriptor(size, size, format, 0));
            try
            {
                using var commands = new CommandBuffer { name = "Map weather sky" };
                var properties = new MaterialPropertyBlock();
                properties.SetFloat("_SkyCapture", 1f);
                properties.SetFloat("_BakeSkyRadiance", radiance ? 1f : 0f);
                for (int i = 0; i < CubeFaces.Length; i++)
                {
                    var basis = CubeFaces[i];
                    properties.SetVector("_SkyFaceForward", basis.Forward);
                    properties.SetVector("_SkyFaceRight", basis.Right);
                    properties.SetVector("_SkyFaceUp", basis.Up);
                    commands.SetRenderTarget(face);
                    commands.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 3, 1, properties);
                    commands.CopyTexture(face, 0, 0, cube, i, 0);
                }
                Graphics.ExecuteCommandBuffer(commands);
                return cube;
            }
            catch
            {
                UnityEngine.Object.Destroy(cube);
                throw;
            }
            finally
            {
                RenderTexture.ReleaseTemporary(face);
            }
        }

        private static Cubemap CaptureSky(Light sun, bool radiance)
        {
            var cube = new Cubemap(512, radiance ? GraphicsFormat.R16G16B16A16_SFloat : GraphicsFormat.R8G8B8A8_SRGB,
                TextureCreationFlags.None);
            var previousSky = RenderSettings.skybox;
            if (previousSky == null) return cube;
            var material = new Material(previousSky);
            var capture = new GameObject("Map sky capture").AddComponent<Camera>();
            try
            {
                if (sun != null)
                {
                    var direction = -sun.transform.forward;
                    material.SetVector("_BakedSunDirection", new Vector4(direction.x, direction.y, direction.z, 1));
                }
                material.SetFloat("_BakeSkyRadiance", radiance ? 1 : 0);
                RenderSettings.skybox = material;
                capture.enabled = false;
                capture.cullingMask = 0;
                capture.clearFlags = CameraClearFlags.Skybox;
                if (!capture.RenderToCubemap(cube))
                    throw new InvalidOperationException("HDRP could not capture the map sky.");
                return cube;
            }
            catch
            {
                UnityEngine.Object.Destroy(cube);
                throw;
            }
            finally
            {
                RenderSettings.skybox = previousSky;
                UnityEngine.Object.Destroy(capture.gameObject);
                UnityEngine.Object.Destroy(material);
            }
        }

        public void Dispose()
        {
            RenderPipelineManager.beginContextRendering -= PrepareLensFlareOcclusion;
#if UNITY_EDITOR
            RenderPipelineManager.endContextRendering -= PreserveSharedEditorTextures;
#endif
            pathOutput?.Dispose();
            geometry.Dispose();
            if (camera != null) camera.allowDynamicResolution = previousDynamicResolution;
            if (cameraData != null) cameraData.allowDynamicResolution = previousHdrpDynamicResolution;
            if (QualitySettings.renderPipeline == pipeline) QualitySettings.renderPipeline = previousPipeline;
            UnityEngine.Object.Destroy(pipeline);
            if (sun != null)
            {
                sunData.useScreenSpaceShadows = previousScreenSpaceShadows;
                sunData.useRayTracedShadows = previousRayTracedShadows;
                sunData.sunLightConeAngle = previousSunConeAngle;
                sun.lightUnit = previousUnit;
                sun.intensity = previousIntensity;
            }
            UnityEngine.Object.Destroy(sky);
            UnityEngine.Object.Destroy(displayedSky);
            UnityEngine.Object.Destroy(weatherSky);
            UnityEngine.Object.Destroy(displayedWeatherSky);
        }
    }
}
#endif
