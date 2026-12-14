#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Burst;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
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
        // HDRP 17.3 RayTracingRendererFlag values for opaque hit, shadow, AO, reflection, GI and path tracing.
        private const uint PathTracingEffect = 0x80;
        private const uint OpaqueMapEffects = 0x01 | 0x04 | 0x08 | 0x10 | 0x20 | PathTracingEffect;
        private static readonly ProfilerMarker UpdateAcceleration = new("GTA4.UpdateRayTracingMap");
        private static readonly ProfilerMarker CompleteMapJobs = new("GTA4.CompleteRayTracingMapDependencies");
        private static readonly ProfilerMarker SyncMapInstances = new("GTA4.SyncRayTracingInstances");
        private static readonly ProfilerMarker GatherMapInstances = new("GTA4.GatherRayTracingCandidates");
        private static readonly ProfilerMarker SubmitMapBuild = new("GTA4.SubmitRayTracingMapBuild");
#if UNITY_EDITOR
        internal static readonly ProfilingSampler MapBuildGpu = new("GTA4.RayTracingAccelerationBuildGpu");
        private static readonly bool ProfileMapBuildGpu =
            Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4ProfileGpuPasses") >= 0;
#endif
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
        private struct Instance
        {
            public MaterialMeshInfo Binding;
            public LocalToWorld Transform;
            public int Handle;
        }

        private readonly Dictionary<Entity, Instance> instances = new();
        private sealed class SceneInstance
        {
            public int Handle;
            public Mesh Mesh;
            public int MaterialSignature;
            public Matrix4x4 Transform;
        }

        private readonly Dictionary<SceneRayTracingMesh, SceneInstance> sceneInstances = new();
        private readonly List<SceneRayTracingMesh> removedSceneMeshes = new();
        private readonly List<Material> sceneMaterials = new();
        private sealed class InstanceBatch
        {
            public MaterialMeshInfo Binding;
            public int Handle;
            public readonly Dictionary<Entity, Matrix4x4> Transforms = new();
        }
        private struct BatchedTransform
        {
            public Matrix4x4 objectToWorld;
        }
        private readonly Dictionary<(int Mesh, int Material, ushort SubMesh), InstanceBatch> batches = new();
        private readonly HashSet<(int Mesh, int Material, ushort SubMesh)> changedBatches = new();
        private readonly List<BatchedTransform> batchTransforms = new();
        private bool batchSubmissionFailed;
        private bool UsesInstanceBatches => (realtime || realtimePath) && !batchSubmissionFailed;
        private NativeParallelHashMap<Entity, Candidate> previousCandidates = new(1024, Allocator.Persistent);
        private NativeParallelHashMap<Entity, Candidate> currentCandidates = new(1024, Allocator.Persistent);
        private readonly List<Entity> removedInstances = new();
        private readonly Plane[] effectFrustum = new Plane[6];
        private bool realtime;
        private bool realtimePath;
#if UNITY_64
        private HDDenoiserType progressiveDenoiser;
#endif
        private HdrpWaterSurface pathWater;
        private int pathWaterHandle;
        private readonly List<int> pathWaterDepthHandles = new();
        private float effectReach;
        private Matrix4x4 lastCullingMatrix;
        private float lastReach;
        private bool lastLimited;
        private int lastEntityOrder;
        private uint lastWorldVersion;
        private Vector3 lastOrigin;
        private bool hasBuilt;
        private EntityQuery pendingMapGeometry;
        private Matrix4x4 lastPathViewProjection;
        private float pathSettleUntil;
        private const float PathSceneSettleSeconds = .35f;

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
            rayTracingProfile.Add<Tonemapping>();
            var bloom = rayTracingProfile.Add<Bloom>();
            bloom.threshold.Override(.92f);
            bloom.scatter.Override(.64f);
            UpdateNightPostProcessing();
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
            var reflections = rayTracingProfile.Add<ScreenSpaceReflection>(true);
            reflections.enabledTransparent.Override(true);
            reflections.tracing.Override(RayCastingMode.RayTracing);
            reflections.mode.Override(RayTracingMode.Quality);
            reflections.reflectSky.Override(true);
            reflections.rayMiss.Override(RayTracingFallbackHierachy.Sky);
            // Use sky on ray misses. At the recursion limit keep the hit surface lighting.
            reflections.lastBounceFallbackHierarchy.Override(RayTracingFallbackHierachy.None);
            reflections.ambientProbeDimmer.Override(0.5f);
            // Trace rough roads as well as polished surfaces so the bridge can occlude reflected sky.
            reflections.minSmoothness = 0f;
            reflections.smoothnessFadeStart = 0f;
            reflections.sampleCount.Override(2);
            reflections.bounceCount.Override(2);
            var path = rayTracingProfile.Add<PathTracing>();
            path.maximumSamples.Override(64);
#if UNITY_64
            if (Denoiser.IsDenoiserTypeSupported(DenoiserType.Optix))
                progressiveDenoiser = HDDenoiserType.Optix;
            else if (Denoiser.IsDenoiserTypeSupported(DenoiserType.OpenImageDenoise))
                progressiveDenoiser = HDDenoiserType.OpenImageDenoise;
#endif
            cameraData.customRenderingSettings = true;
            foreach (var field in new[] { FrameSettingsField.RayTracing, FrameSettingsField.SSGI, FrameSettingsField.SSAO,
                FrameSettingsField.Postprocess, FrameSettingsField.ExposureControl, FrameSettingsField.ShadowMaps,
                FrameSettingsField.LensFlareDataDriven, FrameSettingsField.Bloom, FrameSettingsField.TransparentSSR })
            {
                cameraData.renderingPathCustomFrameSettings.SetEnabled(field, true);
                cameraData.renderingPathCustomFrameSettingsOverrideMask.mask[(uint)field] = true;
            }
            cameraData.renderingPathCustomFrameSettingsOverrideMask.mask[(uint)FrameSettingsField.SSR] = true;
            cameraData.renderingPathCustomFrameSettingsOverrideMask.mask[(uint)FrameSettingsField.ScreenSpaceShadows] = true;
        }

        public bool SetMode(int mode, DisplayOptions display)
        {
            rayTracingProfile.TryGet<GlobalIllumination>(out var gi);
            rayTracingProfile.TryGet<PathTracing>(out var path);
            rayTracingProfile.TryGet<Exposure>(out var exposure);
            rayTracingProfile.TryGet<ScreenSpaceReflection>(out var reflections);
            bool requestedRealtime = mode == GameSettings.RealtimeRayTracing;
            bool requestedRealtimePath = mode == GameSettings.RealtimePathTracing;
            if (realtime != requestedRealtime || realtimePath != requestedRealtimePath)
            {
                realtime = requestedRealtime;
                realtimePath = requestedRealtimePath;
                ClearMapInstances();
            }
            var exposureMode = display.automaticExposure ? ExposureMode.AutomaticHistogram : ExposureMode.Fixed;
            bool exposureChanged = exposure.mode.value != exposureMode;
            exposure.mode.Override(exposureMode);
            exposure.targetMidGray.Override(TargetMidGray.Grey18);
            // HDRP exposes a discrete 18% gray preset. The EV offset makes
            // the metering target continuously adjustable around that preset.
            exposure.compensation.Override(Mathf.Log(display.exposureKeyPercent / 18f, 2f));
            float speed = display.exposureSpeedTenths / 10f;
            exposure.adaptationSpeedDarkToLight.Override(speed);
            exposure.adaptationSpeedLightToDark.Override(speed);
            // Higher linear exposure means lower EV100.
            exposure.limitMin.Override(ColorUtils.ConvertExposureToEV100(display.maximumExposure));
            exposure.limitMax.Override(ColorUtils.ConvertExposureToEV100(display.minimumExposureHundredths / 100f));
            gi.enable.Override(realtime);
            cameraData.renderingPathCustomFrameSettings.SetEnabled(FrameSettingsField.SSR, realtime);
            cameraData.renderingPathCustomFrameSettings.SetEnabled(FrameSettingsField.ScreenSpaceShadows, realtime);
            reflections.enabled.Override(realtime);
            path.enable.Override(GameSettings.IsPathLighting(mode));
            path.maximumSamples.Override(realtimePath ? 1 : 64);
            // Keep the full lighting path, including direct light after transmission and reflection.
#if UNITY_64
            path.denoising.Override(realtimePath ? HDDenoiserType.None : progressiveDenoiser);
#endif
            foreach (var field in new[] { FrameSettingsField.MotionVectors, FrameSettingsField.ObjectMotionVectors,
                FrameSettingsField.CustomPass })
            {
                cameraData.renderingPathCustomFrameSettings.SetEnabled(field, realtimePath);
                cameraData.renderingPathCustomFrameSettingsOverrideMask.mask[(uint)field] = realtimePath;
            }
            return exposureChanged;
        }

        public void UpdateEnvironment(Cubemap sky, Cubemap displayedSky, MapEnvironment environment)
        {
            rayTracingProfile.TryGet<HDRISky>(out var background);
            background.hdriSky.Override(displayedSky);
            lightingSkyProfile.TryGet<HDRISky>(out var lighting);
            lighting.hdriSky.Override(sky);
            rayTracingProfile.TryGet<Fog>(out var fog);
            fog.enabled.Override(environment.FogDistance > 0f);
            fog.colorMode.Override(FogColorMode.ConstantColor);
            fog.color.Override(environment.FogColor);
            fog.meanFreePath.Override(environment.FogDistance > 0f ? environment.FogDistance : 400f);
            fog.baseHeight.Override(60f);
            fog.maximumHeight.Override(130f);
            UpdateNightPostProcessing();
        }

        private void UpdateNightPostProcessing()
        {
            bool night = GameSettings.NightLightsEnabled;
            rayTracingProfile.TryGet<Bloom>(out var bloom);
            bloom.intensity.Override(night ? .5f : 0f);
            rayTracingProfile.TryGet<Tonemapping>(out var tonemapping);
            tonemapping.mode.Override(night ? TonemappingMode.Neutral : TonemappingMode.None);
        }

        private void BuildForCamera(ScriptableRenderContext context, Camera renderingCamera)
        {
            if (renderingCamera != camera || RenderPipelineManager.currentPipeline is not HDRenderPipeline pipeline ||
                !pipeline.rayTracingSupported)
                return;

            using var profile = UpdateAcceleration.Auto();
            var currentWorld = World.DefaultGameObjectInjectionWorld;
            if (currentWorld == null || !currentWorld.IsCreated) return;
            if (currentWorld != world)
            {
                if (world != null && world.IsCreated)
                {
                    mapGeometry.Dispose();
                    pendingMapGeometry.Dispose();
                }
                world = currentWorld;
                ClearMapInstances();
                mapGeometry = world.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<SubMeshTag>(),
                    ComponentType.ReadOnly<MaterialMeshInfo>(),
                    ComponentType.ReadOnly<LocalToWorld>(),
                    ComponentType.ReadOnly<WorldRenderBounds>());
                pendingMapGeometry = world.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<WorldInstanceTag>(), ComponentType.ReadOnly<StreamingState>());
                pendingMapGeometry.SetSharedComponentFilter(new StreamingState { Value = StreamingStateValue.Pending });
            }

            var graphics = world.GetExistingSystemManaged<EntitiesGraphicsSystem>();
            if (graphics == null) return;

            // The enabled render entities are the source of truth, including stream-out and LOD changes.
            // Build after transform updates and relative to the camera, as HDRP does for its automatic structure.
            var manager = world.EntityManager;
            if (realtime)
            {
                // Resolve scalable quality after HDRP is active. The primary ray
                // counts as depth one, with separate padding for bias and jitter.
                rayTracingProfile.TryGet<GlobalIllumination>(out var gi);
                rayTracingProfile.TryGet<ScreenSpaceAmbientOcclusion>(out var ao);
                rayTracingProfile.TryGet<ScreenSpaceReflection>(out var reflections);
                effectReach = Mathf.Max(ao.rayLength, Mathf.Max(gi.rayLength * gi.bounceCount.value,
                    reflections.rayLength * reflections.bounceCount.value)) + 2f;
            }
            else
                effectReach = 0;
            bool limitToEffectReach = realtime && !camera.stereoEnabled && float.IsFinite(effectReach);
            var cullingMatrix = limitToEffectReach ? camera.cullingMatrix : Matrix4x4.identity;
            using (CompleteMapJobs.Auto())
            {
                manager.CompleteDependencyBeforeRO<MaterialMeshInfo>();
                manager.CompleteDependencyBeforeRO<LocalToWorld>();
                manager.CompleteDependencyBeforeRO<WorldRenderBounds>();
            }
            using var chunks = mapGeometry.ToArchetypeChunkArray(Allocator.TempJob);
            var entityType = manager.GetEntityTypeHandle();
            var materialType = manager.GetComponentTypeHandle<MaterialMeshInfo>(true);
            var transformType = manager.GetComponentTypeHandle<LocalToWorld>(true);
            var boundsType = manager.GetComponentTypeHandle<WorldRenderBounds>(true);
            var origin = camera.transform.position;
            attachedCamera = HDCamera.GetOrCreate(camera);
            attachedCamera.rayTracingAccelerationStructure = accelerationStructure;
            int entityOrder = manager.EntityOrderVersion;
            if (realtimePath)
                pipeline.ResetPathTracing(attachedCamera);
            else if (!realtime)
            {
                // Keep showing a fresh preview while the camera and streamed scene settle.
                // Start progressive sampling once, on the final set of visible instances.
                var viewProjection = camera.nonJitteredProjectionMatrix * camera.worldToCameraMatrix;
                float now = Time.realtimeSinceStartup;
                if (!lastPathViewProjection.Equals(viewProjection) || !pendingMapGeometry.IsEmpty)
                {
                    lastPathViewProjection = viewProjection;
                    pathSettleUntil = now + PathSceneSettleSeconds;
                }
                if (now < pathSettleUntil) pipeline.ResetPathTracing(attachedCamera);
            }
            bool nonMapGeometryChanged = SyncPathWater();
            nonMapGeometryChanged |= SyncSceneMeshes();
            if (hasBuilt && entityOrder == lastEntityOrder &&
                lastLimited == limitToEffectReach && lastReach == effectReach && lastCullingMatrix.Equals(cullingMatrix))
            {
                bool dirty = false;
                foreach (var chunk in chunks)
                {
                    if (!chunk.DidChange(ref materialType, lastWorldVersion) &&
                        !chunk.DidChange(ref transformType, lastWorldVersion) &&
                        (!limitToEffectReach || !chunk.DidChange(ref boundsType, lastWorldVersion))) continue;
                    dirty = true;
                    break;
                }
                if (!dirty)
                {
                    if (nonMapGeometryChanged || !lastOrigin.Equals(origin)) SubmitBuild(context, origin);
                    if (nonMapGeometryChanged) ResetPathAfterGeometryChange(pipeline);
                    return;
                }
            }
            if (limitToEffectReach) GeometryUtility.CalculateFrustumPlanes(cullingMatrix, effectFrustum);
            lastEntityOrder = entityOrder;
            lastWorldVersion = manager.GlobalSystemVersion;
            lastLimited = limitToEffectReach;
            lastReach = effectReach;
            lastCullingMatrix = cullingMatrix;
            bool geometryChanged = !hasBuilt || nonMapGeometryChanged;
            currentCandidates.Clear();
            int capacity = 0;
            foreach (var chunk in chunks) capacity += chunk.Count;
            if (currentCandidates.Capacity < capacity) currentCandidates.Capacity = capacity;
            using var candidates = new NativeStream(Mathf.Max(1, chunks.Length), Allocator.TempJob);
            using (GatherMapInstances.Auto())
            {
                var planes = limitToEffectReach ? GetReachPlanes() : default;
                new GatherCandidatesJob
                {
                    Chunks = chunks,
                    Entities = entityType,
                    Bindings = materialType,
                    Transforms = transformType,
                    Bounds = boundsType,
                    Planes = planes,
                    Reach = effectReach,
                    Previous = previousCandidates.AsReadOnly(),
                    Current = currentCandidates.AsParallelWriter(),
                    Candidates = candidates.AsWriter()
                }.Schedule(chunks.Length, 1).Complete();
            }
            using (SyncMapInstances.Auto())
            {
                var reader = candidates.AsReader();
                for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
                {
                    int count = reader.BeginForEachIndex(chunkIndex);
                    for (int index = 0; index < count; index++)
                    {
                        var candidate = reader.Read<Candidate>();
                        if (UsesInstanceBatches)
                            CollectBatchedInstance(candidate);
                        else
                            geometryChanged |= SyncInstance(graphics, candidate.Entity, candidate.Binding, candidate.Transform);
                    }
                    reader.EndForEachIndex();
                }
                removedInstances.Clear();
                foreach (var entry in instances)
                {
                    if (currentCandidates.ContainsKey(entry.Key)) continue;
                    removedInstances.Add(entry.Key);
                    if (UsesInstanceBatches)
                    {
                        RemoveBatchedInstance(entry.Key, entry.Value.Binding);
                        continue;
                    }
                    if (entry.Value.Handle == 0)
                        continue;
                    accelerationStructure.RemoveInstance(entry.Value.Handle);
                    geometryChanged = true;
                }
                foreach (var entity in removedInstances) instances.Remove(entity);
                if (UsesInstanceBatches) geometryChanged |= ApplyInstanceBatches(graphics);
            }
            (previousCandidates, currentCandidates) = (currentCandidates, previousCandidates);

            if (!geometryChanged && lastOrigin.Equals(origin)) return;
            SubmitBuild(context, origin);
            if (geometryChanged) ResetPathAfterGeometryChange(pipeline);
        }

        private void ResetPathAfterGeometryChange(HDRenderPipeline pipeline)
        {
            if (realtime || realtimePath) return;
            pathSettleUntil = Time.realtimeSinceStartup + PathSceneSettleSeconds;
            pipeline.ResetPathTracing(attachedCamera);
        }

        private void SubmitBuild(ScriptableRenderContext context, Vector3 origin)
        {
            using var submit = SubmitMapBuild.Auto();
            var build = CommandBufferPool.Get("GTA IV streamed map acceleration structure");
#if UNITY_EDITOR
            using (new ProfilingScope(build, ProfileMapBuildGpu ? MapBuildGpu : null))
#endif
                build.BuildRayTracingAccelerationStructure(accelerationStructure, origin);
            context.ExecuteCommandBuffer(build);
            CommandBufferPool.Release(build);
            lastOrigin = origin;
            hasBuilt = true;
        }


        private bool SyncInstance(EntitiesGraphicsSystem graphics, Entity entity, MaterialMeshInfo binding,
            LocalToWorld transform)
        {
            bool removed = false;
            if (instances.TryGetValue(entity, out var instance))
            {
                if (SameBinding(instance.Binding, binding))
                {
                    bool moved = instance.Handle != 0 && !instance.Transform.Value.Equals(transform.Value);
                    if (moved) accelerationStructure.UpdateInstanceTransform(instance.Handle, (Matrix4x4)transform.Value);
                    instance.Transform = transform;
                    instances[entity] = instance;
                    return moved;
                }
                if (instance.Handle != 0)
                {
                    accelerationStructure.RemoveInstance(instance.Handle);
                    removed = true;
                }
            }
            int handle = AddInstance(graphics, binding, transform);
            instances[entity] = new Instance
            {
                Binding = binding, Transform = transform, Handle = handle
            };
            return removed || handle != 0;
        }

        private bool SyncSceneMeshes()
        {
            bool changed = false;
            removedSceneMeshes.Clear();
            foreach (var entry in sceneInstances)
            {
                var item = entry.Key;
                if (item != null && SceneRayTracingMesh.Active.Contains(item) && SceneMeshAvailable(item)) continue;
                accelerationStructure.RemoveInstance(entry.Value.Handle);
                removedSceneMeshes.Add(item);
                changed = true;
            }
            foreach (var item in removedSceneMeshes) sceneInstances.Remove(item);

            foreach (var item in SceneRayTracingMesh.Active)
            {
                if (item == null || !SceneMeshAvailable(item)) continue;
                var renderer = item.Renderer;
                var mesh = item.Filter.sharedMesh;
                renderer.GetSharedMaterials(sceneMaterials);
                var signature = new HashCode();
                signature.Add(renderer.shadowCastingMode);
                signature.Add(renderer.rayTracingMode);
                signature.Add(renderer.gameObject.layer);
                signature.Add(renderer.renderingLayerMask);
                signature.Add(mesh.subMeshCount);
                foreach (var material in sceneMaterials)
                {
                    signature.Add(material);
                    if (material != null) signature.Add(material.ComputeCRC());
                }
                int materialSignature = signature.ToHashCode();
                Matrix4x4 transform = renderer.localToWorldMatrix;

                if (sceneInstances.TryGetValue(item, out var instance))
                {
                    if (instance.Mesh == mesh && instance.MaterialSignature == materialSignature)
                    {
                        if (!instance.Transform.Equals(transform))
                        {
                            accelerationStructure.UpdateInstanceTransform(instance.Handle, transform);
                            instance.Transform = transform;
                            changed = true;
                        }
                        continue;
                    }
                    accelerationStructure.RemoveInstance(instance.Handle);
                    sceneInstances.Remove(item);
                    changed = true;
                }

                int handle = AddSceneMesh(renderer, mesh.subMeshCount);
                if (handle == 0) continue;
                sceneInstances.Add(item, new SceneInstance
                {
                    Handle = handle,
                    Mesh = mesh,
                    MaterialSignature = materialSignature,
                    Transform = transform
                });
                changed = true;
            }
            return changed;
        }

        private bool SceneMeshAvailable(SceneRayTracingMesh item)
        {
            var renderer = item.Renderer;
            return renderer != null && renderer.enabled && !renderer.forceRenderingOff &&
                renderer.rayTracingMode != UnityEngine.Experimental.Rendering.RayTracingMode.Off &&
                item.Filter != null && item.Filter.sharedMesh != null &&
                (camera.cullingMask & (1 << renderer.gameObject.layer)) != 0;
        }

        private int AddSceneMesh(MeshRenderer renderer, int subMeshCount)
        {
            var flags = new RayTracingSubMeshFlags[subMeshCount];
            uint mask = 0;
            bool doubleSided = false;
            for (int i = 0; i < subMeshCount && i < sceneMaterials.Count; i++)
            {
                var material = sceneMaterials[i];
                if (!TryGetMaterialEffects(material, out uint effects, out flags[i]))
                {
                    flags[i] = RayTracingSubMeshFlags.Disabled;
                    continue;
                }
                mask |= effects;
                doubleSided |= material.IsKeywordEnabled("_DOUBLESIDED_ON");
            }

            if (mask == 0) return 0;
            const uint opaqueShadowEffect = 0x04;
            if (renderer.shadowCastingMode == ShadowCastingMode.Off) mask &= ~opaqueShadowEffect;
            if (renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly) mask &= opaqueShadowEffect;
            return mask == 0 ? 0 : accelerationStructure.AddInstance(renderer, flags, !doubleSided, mask: mask);
        }

        private bool SyncPathWater()
        {
            var surface = HdrpWaterSurface.Active;
            if (realtime || surface == null || !surface.isActiveAndEnabled)
                surface = null;
            if (ReferenceEquals(pathWater, surface)) return false;

            bool changed = pathWaterHandle != 0;
            if (changed)
            {
                accelerationStructure.RemoveInstance(pathWaterHandle);
                pathWaterHandle = 0;
            }

            foreach (var handle in pathWaterDepthHandles)
                if (handle != 0) accelerationStructure.RemoveInstance(handle);
            pathWaterDepthHandles.Clear();
            pathWater = surface;
            if (surface == null || surface.Mesh == null || surface.Material == null) return changed;
            var config = new RayTracingMeshInstanceConfig
            {
                mesh = surface.Mesh,
                material = surface.Material,
                subMeshIndex = 0,
                subMeshFlags = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.UniqueAnyHitCalls,
                enableTriangleCulling = true,
                mask = PathTracingEffect
            };
            pathWaterHandle = accelerationStructure.AddInstance(config, surface.transform.localToWorldMatrix);
            if (surface.DepthLayers != null)
            {
                foreach (var layer in surface.DepthLayers)
                {
                    config.material = layer.Material;
                    Matrix4x4 transform = Matrix4x4.Translate(Vector3.down * layer.Depth) * surface.transform.localToWorldMatrix;
                    pathWaterDepthHandles.Add(accelerationStructure.AddInstance(config, transform));
                }
            }
            return changed || pathWaterHandle != 0 || pathWaterDepthHandles.Count > 0;
        }

        private void ClearMapInstances()
        {
            hasBuilt = false;
            pathSettleUntil = 0f;
            accelerationStructure.ClearInstances();
            pathWater = null;
            pathWaterHandle = 0;
            pathWaterDepthHandles.Clear();
            instances.Clear();
            sceneInstances.Clear();
            batches.Clear();
            changedBatches.Clear();
            previousCandidates.Clear();
            currentCandidates.Clear();
        }

        private static (int Mesh, int Material, ushort SubMesh) GetBatchKey(MaterialMeshInfo binding) =>
            (binding.Mesh, binding.Material, (ushort)binding.SubMesh);

        private void CollectBatchedInstance(Candidate candidate)
        {
            if (instances.TryGetValue(candidate.Entity, out var previous) &&
                !SameBinding(previous.Binding, candidate.Binding))
                RemoveBatchedInstance(candidate.Entity, previous.Binding);
            var key = GetBatchKey(candidate.Binding);
            if (!batches.TryGetValue(key, out var batch))
            {
                batch = new InstanceBatch { Binding = candidate.Binding };
                batches.Add(key, batch);
            }
            batch.Transforms[candidate.Entity] = (Matrix4x4)candidate.Transform.Value;
            instances[candidate.Entity] = new Instance { Binding = candidate.Binding, Transform = candidate.Transform };
            changedBatches.Add(key);
        }

        private void RemoveBatchedInstance(Entity entity, MaterialMeshInfo binding)
        {
            var key = GetBatchKey(binding);
            if (batches.TryGetValue(key, out var batch) && batch.Transforms.Remove(entity))
                changedBatches.Add(key);
        }

        private bool ApplyInstanceBatches(EntitiesGraphicsSystem graphics)
        {
            bool changed = false;
            foreach (var key in changedBatches)
            {
                var batch = batches[key];
                if (batch.Handle != 0)
                {
                    accelerationStructure.RemoveInstance(batch.Handle);
                    batch.Handle = 0;
                    changed = true;
                }
                if (batch.Transforms.Count == 0)
                {
                    batches.Remove(key);
                    continue;
                }
                if (!TryGetInstanceConfig(graphics, batch.Binding, out var config)) continue;
                batchTransforms.Clear();
                foreach (var transform in batch.Transforms.Values)
                    batchTransforms.Add(new BatchedTransform { objectToWorld = transform });
                if (batchTransforms.Count == 1)
                    batch.Handle = accelerationStructure.AddInstance(config, batchTransforms[0].objectToWorld);
                else
                {
                    try
                    {
                        batch.Handle = accelerationStructure.AddInstances(config, batchTransforms);
                    }
                    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException)
                    {
                        Debug.LogWarning($"DXR batch submission failed: {exception.Message}");
                    }
                    if (batch.Handle == 0) return RestoreIndividualInstances(graphics);
                }
                changed |= batch.Handle != 0;
            }
            changedBatches.Clear();
            return changed;
        }

        private bool RestoreIndividualInstances(EntitiesGraphicsSystem graphics)
        {
            batchSubmissionFailed = true;
            accelerationStructure.ClearInstances();
            instances.Clear();
            batches.Clear();
            changedBatches.Clear();
            pathWater = null;
            pathWaterHandle = 0;
            pathWaterDepthHandles.Clear();
            sceneInstances.Clear();
            SyncPathWater();
            SyncSceneMeshes();
            foreach (var item in currentCandidates)
                SyncInstance(graphics, item.Key, item.Value.Binding, item.Value.Transform);
            return true;
        }

        private FixedList512Bytes<float4> GetReachPlanes()
        {
            var planes = new FixedList512Bytes<float4>();
            foreach (var plane in effectFrustum)
                planes.Add(new float4((float3)plane.normal, plane.distance));

            // Unity orders the planes as left/right, bottom/top, near/far.
            // Positive sums still contain the frustum. Normalizing the sum
            // gives a tighter distance bound outside its edges and corners.
            for (int i = 0; i < 6; i++)
            for (int j = (i / 2 + 1) * 2; j < 6; j++)
            {
                float4 edge = planes[i] + planes[j];
                AddReachPlane(ref planes, edge);
                for (int k = (j / 2 + 1) * 2; k < 6; k++)
                    AddReachPlane(ref planes, edge + planes[k]);
            }
            return planes;
        }

        private static void AddReachPlane(ref FixedList512Bytes<float4> planes, float4 plane)
        {
            float length = math.length(plane.xyz);
            if (length > 0.01f) planes.Add(plane / length);
        }

        private struct Candidate
        {
            public Entity Entity;
            public MaterialMeshInfo Binding;
            public LocalToWorld Transform;
        }

        [BurstCompile]
        private struct GatherCandidatesJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<ArchetypeChunk> Chunks;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<MaterialMeshInfo> Bindings;
            [ReadOnly] public ComponentTypeHandle<LocalToWorld> Transforms;
            [ReadOnly] public ComponentTypeHandle<WorldRenderBounds> Bounds;
            public FixedList512Bytes<float4> Planes;
            public float Reach;
            [ReadOnly] public NativeParallelHashMap<Entity, Candidate>.ReadOnly Previous;
            public NativeParallelHashMap<Entity, Candidate>.ParallelWriter Current;
            public NativeStream.Writer Candidates;

            public void Execute(int chunkIndex)
            {
                var chunk = Chunks[chunkIndex];
                var entities = chunk.GetNativeArray(Entities);
                var bindings = chunk.GetNativeArray(ref Bindings);
                var transforms = chunk.GetNativeArray(ref Transforms);
                var bounds = Planes.Length > 0 ? chunk.GetNativeArray(ref Bounds) : default;
                Candidates.BeginForEachIndex(chunkIndex);
                for (int i = 0; i < chunk.Count; i++)
                {
                    if (!chunk.IsComponentEnabled(ref Bindings, i)) continue;
                    var binding = bindings[i];
                    if (binding.HasMaterialMeshIndexRange || binding.Mesh <= 0 || binding.Material <= 0) continue;
                    if (bounds.IsCreated && OutsideReach(bounds[i].Value)) continue;
                    var candidate = new Candidate { Entity = entities[i], Binding = binding, Transform = transforms[i] };
                    Current.TryAdd(candidate.Entity, candidate);
                    if (!Previous.TryGetValue(candidate.Entity, out var previous) ||
                        !SameBinding(previous.Binding, binding) || !previous.Transform.Value.Equals(candidate.Transform.Value))
                        Candidates.Write(candidate);
                }
                Candidates.EndForEachIndex();
            }

            private bool OutsideReach(AABB bounds)
            {
                if (!math.all(math.isfinite(bounds.Center)) || !math.all(bounds.Extents > 0)) return false;
                const int frustumPlaneCount = 6;
                bool centerInsideFrustum = true;
                for (int i = 0; i < frustumPlaneCount; i++)
                {
                    float4 plane = Planes[i];
                    float centerDistance = math.dot(plane.xyz, bounds.Center) + plane.w;
                    float support = centerDistance + math.dot(math.abs(plane.xyz), bounds.Extents);
                    if (support < -Reach) return true;
                    centerInsideFrustum &= centerDistance >= 0;
                }

                // A point inside the original frustum also satisfies all of its
                // edge and corner planes, which are positive sums of those faces.
                if (centerInsideFrustum) return false;
                for (int i = frustumPlaneCount; i < Planes.Length; i++)
                {
                    float4 plane = Planes[i];
                    float support = math.dot(plane.xyz, bounds.Center) + plane.w +
                                    math.dot(math.abs(plane.xyz), bounds.Extents);
                    if (support < -Reach) return true;
                }
                return false;
            }

        }

        private static bool SameBinding(MaterialMeshInfo a, MaterialMeshInfo b) =>
            a.Mesh == b.Mesh && a.Material == b.Material && a.SubMesh == b.SubMesh &&
            a.HasMaterialMeshIndexRange == b.HasMaterialMeshIndexRange;

        private int AddInstance(EntitiesGraphicsSystem graphics, MaterialMeshInfo binding, LocalToWorld transform)
        {
            return TryGetInstanceConfig(graphics, binding, out var config)
                ? accelerationStructure.AddInstance(config, (Matrix4x4)transform.Value)
                : 0;
        }

        private bool TryGetInstanceConfig(EntitiesGraphicsSystem graphics, MaterialMeshInfo binding,
            out RayTracingMeshInstanceConfig config)
        {
            config = default;
            if (binding.HasMaterialMeshIndexRange || binding.Mesh <= 0 || binding.Material <= 0) return false;
            var mesh = graphics.GetMesh(binding.MeshID);
            var material = graphics.GetMaterial(binding.MaterialID);
            if (mesh == null || !TryGetMaterialEffects(material, out uint mask, out var flags))
                return false;
            config = new RayTracingMeshInstanceConfig
            {
                mesh = mesh,
                material = material,
                subMeshIndex = binding.SubMesh,
                subMeshFlags = flags,
                enableTriangleCulling = !material.IsKeywordEnabled("_DOUBLESIDED_ON"),
                mask = mask
            };
            return true;
        }

        private bool TryGetMaterialEffects(Material material, out uint mask, out RayTracingSubMeshFlags flags)
        {
            mask = 0;
            flags = RayTracingSubMeshFlags.Disabled;
            if (material == null || material.GetTag("RenderPipeline", false) != "HDRenderPipeline")
                return false;
            bool transparent = material.IsKeywordEnabled("_SURFACE_TYPE_TRANSPARENT");
            if (transparent && realtime) return false;
            bool cutout = material.IsKeywordEnabled("_ALPHATEST_ON") && !HasConstantOpaqueAlpha(material);
            flags = RayTracingSubMeshFlags.Enabled |
                (transparent || cutout ? RayTracingSubMeshFlags.UniqueAnyHitCalls : RayTracingSubMeshFlags.ClosestHitOnly);
            mask = transparent ? PathTracingEffect : OpaqueMapEffects;
            return true;
        }

        private static bool HasConstantOpaqueAlpha(Material material)
        {
            if (material.shader.name != "HDRP/Lit" ||
                material.GetTexture("_BaseColorMap") is not Texture2D albedo ||
                !RageUnityTexture.IsVerifiedOpaque(albedo))
                return false;

            // Every texel at every uploaded mip has alpha one. The HDRP Lit
            // alpha remap is therefore independent of UVs and texture filtering.
            float alpha = Mathf.LerpUnclamped(material.GetFloat("_AlphaRemapMin"),
                material.GetFloat("_AlphaRemapMax"), material.GetColor("_BaseColor").a);
            float cutoff = Mathf.Max(material.GetFloat("_AlphaCutoff"), material.GetFloat("_AlphaCutoffShadow"));
            return alpha > cutoff + 0.001f;
        }

        public void Dispose()
        {
            RenderPipelineManager.beginCameraRendering -= BuildForCamera;
            if (attachedCamera != null && attachedCamera.rayTracingAccelerationStructure == accelerationStructure)
                attachedCamera.rayTracingAccelerationStructure = null;
            if (world != null && world.IsCreated)
                {
                mapGeometry.Dispose();
                pendingMapGeometry.Dispose();
            }
            if (cameraData != null) cameraData.volumeLayerMask = previousVolumeMask;
            if (rayTracingVolume != null) UnityEngine.Object.Destroy(rayTracingVolume);
            UnityEngine.Object.Destroy(rayTracingProfile);
            UnityEngine.Object.Destroy(lightingSkyProfile);
            accelerationStructure.Dispose();
            previousCandidates.Dispose();
            currentCandidates.Dispose();
        }
    }
}
#endif
