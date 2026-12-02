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
        private readonly Light sun;
        private readonly float previousIntensity;
        private readonly LightUnit previousUnit;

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
                if (!sun.TryGetComponent<HDAdditionalLightData>(out _))
                    sun.gameObject.AddComponent<HDAdditionalLightData>();
                sun.lightUnit = LightUnit.Lux;
                sun.intensity = previousIntensity * Mathf.PI;
            }
            camera.allowMSAA = false;
            QualitySettings.renderPipeline = pipeline;
            geometry = new StreamedMapRayTracing(camera);
            geometry.SetSky(sky, displayedSky);
        }

        public void Apply(int mode) => geometry.SetMode(mode);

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
            geometry.Dispose();
            if (QualitySettings.renderPipeline == pipeline) QualitySettings.renderPipeline = previousPipeline;
            UnityEngine.Object.Destroy(pipeline);
            if (sun != null)
            {
                sun.lightUnit = previousUnit;
                sun.intensity = previousIntensity;
            }
            UnityEngine.Object.Destroy(sky);
            UnityEngine.Object.Destroy(displayedSky);
        }
    }
}
#endif
