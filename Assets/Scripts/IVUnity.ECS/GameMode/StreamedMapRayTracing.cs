#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
#if UNITY_64
using UnityEngine.Rendering.Denoising;
#endif

namespace IVUnity.ECS.GameMode
{
    internal sealed class StreamedMapRayTracing : IDisposable
    {
        // HDRP 17.3 RayTracingRendererFlag values for opaque hit, shadow, AO, GI and path tracing.
        private const uint OpaqueMapEffects = 0x01 | 0x04 | 0x08 | 0x20 | 0x80;
        private readonly Camera camera;
        private readonly RayTracingAccelerationStructure accelerationStructure;
        private readonly HDAdditionalCameraData cameraData;
        private readonly LayerMask previousVolumeMask;
        private readonly VolumeProfile rayTracingProfile;
        private readonly GameObject rayTracingVolume;
        private readonly VolumeProfile lightingSkyProfile;
        private World world;
        private EntityQuery mapGeometry;
        private HDCamera attachedCamera;
        private readonly List<MaterialMeshInfo> lastBindings = new();
        private readonly List<LocalToWorld> lastTransforms = new();
        private Vector3 lastOrigin;
        private bool hasBuilt;

        public StreamedMapRayTracing(Camera camera)
        {
            this.camera = camera;
            accelerationStructure = new RayTracingAccelerationStructure();
            const int rayTracingVolumeLayer = 29;
            cameraData = camera.GetComponent<HDAdditionalCameraData>();
            if (cameraData == null) cameraData = camera.gameObject.AddComponent<HDAdditionalCameraData>();
            previousVolumeMask = cameraData.volumeLayerMask;
            cameraData.volumeLayerMask |= 1 << rayTracingVolumeLayer;
            rayTracingVolume = new GameObject("Streamed map ray tracing");
            rayTracingVolume.layer = rayTracingVolumeLayer;
            rayTracingVolume.transform.SetParent(camera.transform, false);
            var volume = rayTracingVolume.AddComponent<Volume>();
            volume.isGlobal = true;
            volume.priority = 1000;
            rayTracingProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            rayTracingProfile.Add<RayTracingSettings>().buildMode.Override(RTASBuildMode.Manual);
            volume.sharedProfile = rayTracingProfile;
            var skyVolumeObject = new GameObject("Map lighting sky");
            skyVolumeObject.layer = 30;
            skyVolumeObject.transform.SetParent(rayTracingVolume.transform, false);
            var skyVolume = skyVolumeObject.AddComponent<Volume>();
            skyVolume.isGlobal = true;
            lightingSkyProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            skyVolume.sharedProfile = lightingSkyProfile;
            RenderPipelineManager.beginCameraRendering += BuildForCamera;
        }

        public void SetSky(Cubemap sky, Cubemap displayedSky)
        {
            rayTracingProfile.Add<VisualEnvironment>().skyType.Override((int)SkyType.HDRI);
            var background = rayTracingProfile.Add<HDRISky>();
            background.hdriSky.Override(displayedSky);
            background.exposure.Override(0.563f);
            lightingSkyProfile.Add<VisualEnvironment>().skyType.Override((int)SkyType.HDRI);
            var lighting = lightingSkyProfile.Add<HDRISky>();
            lighting.hdriSky.Override(sky);
            lighting.exposure.Override(0.8f);
            var exposure = rayTracingProfile.Add<Exposure>();
            exposure.mode.Override(ExposureMode.Fixed);
            exposure.fixedExposure.Override(0);
            exposure.compensation.Override(0);
            rayTracingProfile.Add<Tonemapping>().mode.Override(TonemappingMode.None);
            rayTracingProfile.Add<Bloom>().intensity.Override(0);
            rayTracingProfile.Add<Fog>().enabled.Override(false);
            var ao = rayTracingProfile.Add<ScreenSpaceAmbientOcclusion>(true);
            ao.intensity.Override(1.65f);
            ao.rayTracing.Override(true);
            ao.quality.Override(ScalableSettingLevelParameter.LevelCount);
            ao.rayLength = 0.85f;
            ao.sampleCount = 8;
            ao.denoise = true;
            ao.denoiserRadius = 0.2f;
            ao.directLightingStrength.Override(0.2f);
            var gi = rayTracingProfile.Add<GlobalIllumination>();
            gi.tracing.Override(RayCastingMode.RayTracing);
            gi.textureLodBias.Override(3);
            gi.ambientProbeDimmer.Override(0.2f);
            gi.bounceCount.Override(3);
            rayTracingProfile.Add<IndirectLightingController>();
            var path = rayTracingProfile.Add<PathTracing>();
            path.maximumSamples.Override(64);
#if UNITY_64
            if (Denoiser.IsDenoiserTypeSupported(DenoiserType.Optix))
                path.denoising.Override(HDDenoiserType.Optix);
            else if (Denoiser.IsDenoiserTypeSupported(DenoiserType.OpenImageDenoise))
                path.denoising.Override(HDDenoiserType.OpenImageDenoise);
#endif
            cameraData.customRenderingSettings = true;
            foreach (var field in new[] { FrameSettingsField.RayTracing, FrameSettingsField.SSGI, FrameSettingsField.SSAO,
                FrameSettingsField.Postprocess, FrameSettingsField.ExposureControl, FrameSettingsField.ShadowMaps })
            {
                cameraData.renderingPathCustomFrameSettings.SetEnabled(field, true);
                cameraData.renderingPathCustomFrameSettingsOverrideMask.mask[(uint)field] = true;
            }
        }

        public void SetMode(int mode)
        {
            rayTracingProfile.TryGet<GlobalIllumination>(out var gi);
            rayTracingProfile.TryGet<PathTracing>(out var path);
            rayTracingProfile.TryGet<IndirectLightingController>(out var indirect);
            bool realtime = mode == GameSettings.RealtimeRayTracing;
            gi.enable.Override(realtime);
            path.enable.Override(mode == GameSettings.PathTracing);
            indirect.indirectDiffuseLightingMultiplier.overrideState = realtime;
            indirect.indirectDiffuseLightingMultiplier.value = realtime ? 1.3f : 1f;
        }

        private void BuildForCamera(ScriptableRenderContext context, Camera renderingCamera)
        {
            if (renderingCamera != camera || RenderPipelineManager.currentPipeline is not HDRenderPipeline pipeline ||
                !pipeline.rayTracingSupported)
                return;

            var currentWorld = World.DefaultGameObjectInjectionWorld;
            if (currentWorld == null || !currentWorld.IsCreated) return;
            if (currentWorld != world)
            {
                if (world != null && world.IsCreated) mapGeometry.Dispose();
                world = currentWorld;
                hasBuilt = false;
                mapGeometry = world.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<SubMeshTag>(),
                    ComponentType.ReadOnly<MaterialMeshInfo>(),
                    ComponentType.ReadOnly<LocalToWorld>());
            }

            var graphics = world.GetExistingSystemManaged<EntitiesGraphicsSystem>();
            if (graphics == null) return;

            // The enabled render entities are the source of truth, including stream-out and LOD changes.
            // Build after transform updates and relative to the camera, as HDRP does for its automatic structure.
            using var bindings = mapGeometry.ToComponentDataArray<MaterialMeshInfo>(Allocator.Temp);
            using var transforms = mapGeometry.ToComponentDataArray<LocalToWorld>(Allocator.Temp);
            var origin = camera.transform.position;
            bool sameGeometry = hasBuilt && lastBindings.Count == bindings.Length;
            for (int index = 0; sameGeometry && index < bindings.Length; index++)
            {
                var binding = bindings[index];
                var previous = lastBindings[index];
                sameGeometry = previous.Mesh == binding.Mesh && previous.Material == binding.Material &&
                    previous.SubMesh == binding.SubMesh &&
                    previous.HasMaterialMeshIndexRange == binding.HasMaterialMeshIndexRange &&
                    lastTransforms[index].Value.Equals(transforms[index].Value);
            }
            attachedCamera = HDCamera.GetOrCreate(camera);
            attachedCamera.rayTracingAccelerationStructure = accelerationStructure;
            if (sameGeometry && lastOrigin.Equals(origin)) return;

            accelerationStructure.ClearInstances();
            lastBindings.Clear();
            lastTransforms.Clear();
            for (int index = 0; index < bindings.Length; index++)
            {
                var binding = bindings[index];
                lastBindings.Add(binding);
                lastTransforms.Add(transforms[index]);
                if (binding.HasMaterialMeshIndexRange || binding.Mesh <= 0 || binding.Material <= 0) continue;
                var mesh = graphics.GetMesh(binding.MeshID);
                var material = graphics.GetMaterial(binding.MaterialID);
                if (mesh == null || material == null ||
                    material.GetTag("RenderPipeline", false) != "HDRenderPipeline" ||
                    material.IsKeywordEnabled("_SURFACE_TYPE_TRANSPARENT"))
                    continue;

                bool cutout = material.IsKeywordEnabled("_ALPHATEST_ON");
                var instance = new RayTracingMeshInstanceConfig
                {
                    mesh = mesh,
                    material = material,
                    subMeshIndex = binding.SubMesh,
                    subMeshFlags = RayTracingSubMeshFlags.Enabled |
                        (cutout ? RayTracingSubMeshFlags.UniqueAnyHitCalls : RayTracingSubMeshFlags.ClosestHitOnly),
                    enableTriangleCulling = !material.IsKeywordEnabled("_DOUBLESIDED_ON"),
                    mask = OpaqueMapEffects
                };
                accelerationStructure.AddInstance(instance, (Matrix4x4)transforms[index].Value);
            }

            accelerationStructure.Build(origin);
            if (!sameGeometry) pipeline.ResetPathTracing(attachedCamera);
            lastOrigin = origin;
            hasBuilt = true;
        }

        public void Dispose()
        {
            RenderPipelineManager.beginCameraRendering -= BuildForCamera;
            if (attachedCamera != null && attachedCamera.rayTracingAccelerationStructure == accelerationStructure)
                attachedCamera.rayTracingAccelerationStructure = null;
            if (world != null && world.IsCreated) mapGeometry.Dispose();
            if (cameraData != null) cameraData.volumeLayerMask = previousVolumeMask;
            if (rayTracingVolume != null) UnityEngine.Object.Destroy(rayTracingVolume);
            UnityEngine.Object.Destroy(rayTracingProfile);
            UnityEngine.Object.Destroy(lightingSkyProfile);
            accelerationStructure.Dispose();
        }
    }
}
#endif
