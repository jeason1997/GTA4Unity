#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace IVUnity.ECS.GameMode
{
    internal sealed class PcLighting : IDisposable
    {
        private const string QualityName = "PC DXR";
        private static readonly List<string> DlssUpscalers = new() { "DLSS" };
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
        private readonly bool previousAllowDlss;
        private readonly List<string> previousUpscalers;
        private enum DlssBackend { None, Hdrp, Direct }
        private DlssBackend appliedDlssBackend;
        private DlssSuperResolution appliedDlss;
        private Vector2Int appliedDlssOutput;
        private PathTracingOutput pathOutput;
        private RealtimePathDenoising realtimePathDenoising;
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        private readonly PcFrameGeneration frameGeneration;
#endif
        private bool pathDlssFailed;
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

        private static PcLighting active;

        internal static bool DlssAvailable => SupportedDlssModes().Length != 0;

        internal static DlssSuperResolution[] SupportedDlssModes()
        {
            var backend = GetDlssBackend(GameSettings.ActiveLightingMode);
            return active != null && backend != DlssBackend.None
                ? DlssRenderScale.SupportedModes(active.DlssOutputSize, backend == DlssBackend.Direct)
                : Array.Empty<DlssSuperResolution>();
        }

        private static DlssBackend GetDlssBackend(int mode)
        {
            if (active == null || GraphicsSettings.currentRenderPipeline is not HDRenderPipelineAsset)
                return DlssBackend.None;
            if (mode == GameSettings.RealtimeRayTracing && HDDynamicResolutionPlatformCapabilities.DLSSDetected)
                return DlssBackend.Hdrp;
            return GameSettings.IsDxrMode(mode) && active.DirectDlssSupported
                ? DlssBackend.Direct : DlssBackend.None;
        }

        private bool DirectDlssSupported =>
            !pathDlssFailed && PathTracingDlss.Supported && pathOutput?.DlssFailed != true;

        internal static DlssSuperResolution EffectiveDlss(DisplayOptions display)
        {
            var backend = GetDlssBackend(GameSettings.ActiveLightingMode);
            return active != null && backend != DlssBackend.None
                ? DlssRenderScale.Resolve(active.DlssOutputSize, backend == DlssBackend.Direct, display.dlssSuperResolution)
                : DlssSuperResolution.Off;
        }

        private Vector2Int DlssOutputSize => pathOutput?.OutputSize ??
            new Vector2Int(camera.pixelWidth, camera.pixelHeight);

        internal static bool TryGetDlssInput(DisplayOptions display, out Vector2Int input)
        {
            input = default;
            return active != null && DlssRenderScale.TryGetInput(active.DlssOutputSize,
                GetDlssBackend(GameSettings.ActiveLightingMode) == DlssBackend.Direct, EffectiveDlss(display), out input);
        }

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
            previousUpscalers = settings.dynamicResolutionSettings.advancedUpscalerNames;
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
            previousAllowDlss = cameraData.allowDeepLearningSuperSampling;
            active = this;
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
            frameGeneration = new PcFrameGeneration(camera,
                () => camera.targetTexture == null || pathOutput?.PresentsToScreen == true);
#endif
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
            if (geometry.SetMode(mode, display))
                realtimePathDenoising?.Invalidate();
            if (mode == GameSettings.RealtimePathTracing)
                realtimePathDenoising ??= new RealtimePathDenoising(camera);
            else if (realtimePathDenoising != null)
            {
                realtimePathDenoising.Dispose();
                realtimePathDenoising = null;
            }
            if (Resolver.MaterialResolver.SetRemixAutoPbr(display.remixAutoPbr))
            {
                realtimePathDenoising?.Invalidate();
                if (mode == GameSettings.PathTracing && RenderPipelineManager.currentPipeline is HDRenderPipeline renderer)
                    renderer.ResetPathTracing(HDCamera.GetOrCreate(camera));
            }
            appliedDlssBackend = GetDlssBackend(mode);
            var selectedDlss = appliedDlssBackend == DlssBackend.None ? DlssSuperResolution.Off
                : DlssRenderScale.Resolve(DlssOutputSize, appliedDlssBackend == DlssBackend.Direct, display.dlssSuperResolution);
            var directDlss = appliedDlssBackend == DlssBackend.Direct ? selectedDlss : DlssSuperResolution.Off;
            bool useDirectDlss = directDlss != DlssSuperResolution.Off;
            if (useDirectDlss || (GameSettings.IsPathLighting(mode) && display.renderPercent < 100))
            {
                pathOutput ??= new PathTracingOutput(camera);
                pathOutput.Update(display.renderPercent, display.fsr && FSRUtils.IsSupported(), directDlss);
            }
            else if (pathOutput != null)
            {
                pathOutput.Dispose();
                pathOutput = null;
            }
            var dlss = appliedDlssBackend == DlssBackend.Hdrp ? selectedDlss : DlssSuperResolution.Off;
            bool useDlss = dlss != DlssSuperResolution.Off;
            appliedDlssOutput = DlssOutputSize;
            int renderPercent = GameSettings.IsPathLighting(mode) || useDirectDlss || useDlss ? 100 : display.renderPercent;
            bool useFsr = renderPercent < 100 && display.fsr && FSRUtils.IsSupported();
            if (appliedRenderPercent == renderPercent && appliedFsr == useFsr && appliedDlss == dlss) return;
            appliedDlss = dlss;
            appliedRenderPercent = renderPercent;
            appliedFsr = useFsr;
            var settings = pipeline.currentPlatformRenderPipelineSettings;
            var dynamicResolution = settings.dynamicResolutionSettings;
            dynamicResolution.enabled = useDlss || renderPercent < 100;
            dynamicResolution.dynResType = DynamicResolutionType.Software;
            dynamicResolution.forceResolution = !useDlss && dynamicResolution.enabled;
            dynamicResolution.advancedUpscalerNames = useDlss ? DlssUpscalers : previousUpscalers;
            dynamicResolution.DLSSUseOptimalSettings = true;
            dynamicResolution.DLSSPerfQualitySetting = (uint)DlssRenderScale.NativeQuality(dlss);
            dynamicResolution.forcedPercentage = renderPercent;
            dynamicResolution.upsampleFilter = useFsr ? DynamicResUpscaleFilter.EdgeAdaptiveScalingUpres :
                DynamicResUpscaleFilter.CatmullRom;
            settings.dynamicResolutionSettings = dynamicResolution;
            pipeline.currentPlatformRenderPipelineSettings = settings;
            camera.allowDynamicResolution = dynamicResolution.enabled;
            cameraData.allowDynamicResolution = dynamicResolution.enabled;
            cameraData.allowDeepLearningSuperSampling = useDlss;
        }

        public void UpdateOutput()
        {
            pathDlssFailed |= pathOutput?.DlssFailed == true;
            int mode = GameSettings.ActiveLightingMode;
            if (GetDlssBackend(mode) != appliedDlssBackend ||
                (GameSettings.Current.dlssSuperResolution != DlssSuperResolution.Off &&
                 appliedDlssOutput != DlssOutputSize))
                Apply(mode, GameSettings.Current);
            pathOutput?.Update();
        }

        public void UpdateEnvironment(MapEnvironment environment)
        {
            realtimePathDenoising?.Invalidate();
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
#if GTA4_WINDOWS_HDRP_ONLY
                var hdrpSky = CaptureWeatherSky(material, radiance);
                UnityEngine.Object.Destroy(cube);
                return hdrpSky;
#else
                RenderSettings.skybox = material;
                capture.enabled = false;
                capture.cullingMask = 0;
                capture.clearFlags = CameraClearFlags.Skybox;
                if (!capture.RenderToCubemap(cube))
                    throw new InvalidOperationException("HDRP could not capture the map sky.");
                return cube;
#endif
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
            if (active == this) active = null;
            RenderPipelineManager.beginContextRendering -= PrepareLensFlareOcclusion;
#if UNITY_EDITOR
            RenderPipelineManager.endContextRendering -= PreserveSharedEditorTextures;
#endif
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
            frameGeneration.Unregister();
#endif
            pathOutput?.Dispose();
            realtimePathDenoising?.Dispose();
            geometry.Dispose();
            if (camera != null) camera.allowDynamicResolution = previousDynamicResolution;
            if (cameraData != null)
            {
                cameraData.allowDynamicResolution = previousHdrpDynamicResolution;
                cameraData.allowDeepLearningSuperSampling = previousAllowDlss;
            }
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
