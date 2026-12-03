using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using IVUnity.ECS;
using Object = UnityEngine.Object;

internal static class Gta4DxrCheck
{
    private static Bounds FunlandBakeBounds(Camera camera) =>
        new(camera.transform.position + camera.transform.forward * 16, new Vector3(80, 32, 66));

    public static void Run()
    {
        bool bakeHdrp = Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4FunlandHdrpBake") >= 0;
        Debug.Log($"GTA4_DXR device={SystemInfo.graphicsDeviceType} gpu={SystemInfo.graphicsDeviceName} supported={SystemInfo.supportsRayTracing}");
        if (!SystemInfo.supportsRayTracing || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12)
            throw new InvalidOperationException("DX12 hardware ray tracing is required.");

        EditorSceneManager.OpenScene("Assets/Scenes/ECSMain.unity");
        var sourceSun = Array.Find(Object.FindObjectsByType<Light>(FindObjectsSortMode.None),
            light => light.enabled && light.type == LightType.Directional);
        var sunRotation = sourceSun.transform.rotation;
        var sunColor = sourceSun.color;
        var sunIntensity = sourceSun.intensity;
        var originalSky = RenderSettings.skybox;

        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
        var sourceSky = new Material(originalSky);
        Vector3 sunDirection = sunRotation * Vector3.back;
        sourceSky.SetVector("_BakedSunDirection", new Vector4(sunDirection.x, sunDirection.y, sunDirection.z, 1));
        sourceSky.SetFloat("_BakeSkyRadiance", 1);

        var eye = new Vector3(-1037.875f, 16.77074f, 566.04767f);
        var camera = new GameObject("Funland validation camera").AddComponent<Camera>();
        camera.transform.SetPositionAndRotation(eye, Quaternion.Euler(-6.7f, -24.7f, 0));
        camera.fieldOfView = 60;
        camera.farClipPlane = 120;
        var environment = new GameObject("Map sun").AddComponent<Light>();
        environment.type = LightType.Directional;
        environment.color = sunColor;
        environment.intensity = sunIntensity;
        environment.shadows = LightShadows.Soft;
        environment.transform.rotation = sunRotation;
        RenderSettings.sun = environment;
        RenderSettings.skybox = sourceSky;

        var entries = Resources.Load<FunlandLightmaps>(FunlandLightmaps.Resource).entries;
        var atlases = new HashSet<Texture>();
        var renderers = new List<MeshRenderer>(entries.Length);
        foreach (var entry in entries)
        {
            var atlas = entry.material.GetTexture("_FunlandColor");
            if (atlas == null || !entry.mesh.HasVertexAttribute(VertexAttribute.TexCoord1))
                throw new InvalidDataException($"Missing atlas or lightmap UVs for {entry.mesh.name}.");
            atlases.Add(atlas);
            var obj = new GameObject(entry.mesh.name);
            obj.transform.SetPositionAndRotation(entry.position, entry.rotation);
            obj.transform.localScale = entry.scale;
            obj.AddComponent<MeshFilter>().sharedMesh = entry.mesh;
            var renderer = obj.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = entry.material;
            var properties = new MaterialPropertyBlock();
            properties.SetVector("_FunlandLightmapST", entry.lightmapST);
            renderer.SetPropertyBlock(properties);
            renderers.Add(renderer);
        }
        foreach (var atlas in atlases)
            Debug.Log($"FUNLAND_LIGHTMAP {atlas.name} {atlas.graphicsFormat} {atlas.width}x{atlas.height}");
        Debug.Log($"GTA4_DXR mapRenderers={renderers.Count} sky={sourceSky?.name} sun={sunIntensity}");

        var target = new RenderTexture(1280, 800, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        camera.targetTexture = target;
        sourceSky.SetFloat("_BakeSkyRadiance", 0);
        if (!bakeHdrp) Capture(camera, "URP-Offline", 2);
        sourceSky.SetFloat("_BakeSkyRadiance", 1);
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4FunlandDaylightBake") >= 0)
        {
            BakeDaylight(camera, environment, renderers);
            return;
        }

        var sky = new Cubemap(512, GraphicsFormat.R16G16B16A16_SFloat, TextureCreationFlags.None);
        var displaySky = new Cubemap(512, GraphicsFormat.R8G8B8A8_SRGB, TextureCreationFlags.None);
        camera.targetTexture = null;
        camera.transform.position = new Vector3(0, 10000, 0);
        camera.cullingMask = 0;
        camera.clearFlags = CameraClearFlags.Skybox;
        if (!camera.RenderToCubemap(sky)) throw new InvalidOperationException("Could not capture the original map sky.");
        sourceSky.SetFloat("_BakeSkyRadiance", 0);
        if (!camera.RenderToCubemap(displaySky)) throw new InvalidOperationException("Could not capture the display sky.");
        sourceSky.SetFloat("_BakeSkyRadiance", 1);
        camera.transform.position = eye;
        camera.cullingMask = -1;
        camera.targetTexture = target;

        var asset = ScriptableObject.CreateInstance<HDRenderPipelineAsset>();
        var settings = asset.currentPlatformRenderPipelineSettings;
        settings.supportRayTracing = true;
        settings.supportSSGI = true;
        settings.supportSSAO = true;
        settings.hdShadowInitParams.supportScreenSpaceShadows = true;
        settings.supportedRayTracingMode = RenderPipelineSettings.SupportedRayTracingMode.Quality;
        const int skyLightingLayer = 30;
        settings.lightLoopSettings.skyLightingOverrideLayerMask = 1 << skyLightingLayer;
        asset.currentPlatformRenderPipelineSettings = settings;
        var previousPipeline = QualitySettings.renderPipeline;
        try
        {
            QualitySettings.renderPipeline = asset;
            var sunData = environment.gameObject.AddComponent<HDAdditionalLightData>();
            sunData.useScreenSpaceShadows = true;
            environment.lightUnit = LightUnit.Lux;
            environment.intensity = sunIntensity * Mathf.PI;
            environment.shadows = LightShadows.Soft;
            var hdCamera = camera.gameObject.AddComponent<HDAdditionalCameraData>();
            hdCamera.volumeLayerMask = 1;
            hdCamera.customRenderingSettings = true;
            foreach (var field in new[] { FrameSettingsField.RayTracing, FrameSettingsField.SSGI,
                FrameSettingsField.Postprocess, FrameSettingsField.ExposureControl, FrameSettingsField.ShadowMaps,
                FrameSettingsField.SSAO, FrameSettingsField.ScreenSpaceShadows })
            {
                hdCamera.renderingPathCustomFrameSettings.SetEnabled(field, true);
                hdCamera.renderingPathCustomFrameSettingsOverrideMask.mask[(uint)field] = true;
            }
            var volume = new GameObject("Locked map lighting").AddComponent<Volume>();
            volume.isGlobal = true;
            var profile = volume.profile;
            var exposure = profile.Add<Exposure>();
            exposure.mode.Override(ExposureMode.Fixed);
            exposure.fixedExposure.Override(0);
            exposure.compensation.Override(0);
            profile.Add<Tonemapping>().mode.Override(TonemappingMode.None);
            profile.Add<VisualEnvironment>().skyType.Override((int)SkyType.HDRI);
            var hdriSky = profile.Add<HDRISky>();
            hdriSky.hdriSky.Override(displaySky);
            // Match the displayed procedural sky at the locked URP reference camera.
            // This exposure affects only the camera background. The radiance cube supplies GI.
            hdriSky.exposure.Override(bakeHdrp ? 0.563f : Mathf.Log(1.2f, 2) + 0.30f);
            profile.Add<Fog>().enabled.Override(false);
            var bloom = profile.Add<Bloom>();
            bloom.intensity.Override(0);
            // The original sky shader applies a display curve only when drawing the backdrop.
            // Keep separate HDRP volumes for the backdrop and lighting from the same sky.
            var skyLighting = new GameObject("Map sky lighting");
            skyLighting.layer = skyLightingLayer;
            var skyVolume = skyLighting.AddComponent<Volume>();
            skyVolume.isGlobal = true;
            skyVolume.profile.Add<VisualEnvironment>().skyType.Override((int)SkyType.HDRI);
            var lightingSky = skyVolume.profile.Add<HDRISky>();
            lightingSky.hdriSky.Override(sky);
            lightingSky.exposure.Override(0.8f);
            var gi = profile.Add<GlobalIllumination>();
            var rayTracingSettings = profile.Add<RayTracingSettings>();
            rayTracingSettings.buildMode.Override(RTASBuildMode.Automatic);
            gi.tracing.Override(RayCastingMode.RayTracing);
            gi.bounceCount.Override(3);
            var occlusion = profile.Add<ScreenSpaceAmbientOcclusion>();
            occlusion.rayTracing.Override(true);
            occlusion.intensity.Override(0);
            var path = profile.Add<PathTracing>();
            path.maximumSamples.Override(64);
            path.seedMode.Override(SeedMode.Repeating);
            path.enable.Override(false);

            var materials = new Dictionary<Material, Material>();
            var mapLit = bakeHdrp ? Resources.Load<Material>("PcLighting/MapLit") : null;
            foreach (var renderer in renderers)
            {
                var original = renderer.sharedMaterial;
                if (!materials.TryGetValue(original, out var lit))
                {
                    lit = mapLit != null ? new Material(mapLit) : new Material(Shader.Find("HDRP/Lit"));
                    lit.SetTexture("_BaseColorMap", original.GetTexture("_BaseMap"));
                    lit.SetFloat("_Smoothness", 0);
                    if (original.IsKeywordEnabled("_ALPHATEST_ON"))
                    {
                        lit.SetFloat("_AlphaCutoffEnable", 1);
                        lit.SetFloat("_AlphaCutoff", original.GetFloat("_Cutoff"));
                    }
                    HDMaterial.ValidateMaterial(lit);
                    materials.Add(original, lit);
                }
                renderer.sharedMaterial = lit;
                renderer.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.Static;
            }

            gi.enable.Override(false);
            RenderPipeline.SubmitRenderRequest(camera, new RenderPipeline.StandardRequest { destination = target });
            var activeExposure = GetCaptureCamera(camera).volumeStack.GetComponent<Exposure>();
            if (activeExposure.mode.value != ExposureMode.Fixed)
                throw new InvalidOperationException("The comparison camera must use fixed exposure.");
            Debug.Log($"GTA4_DXR hdrpSun={environment.intensity} visibleSkyEV={hdriSky.exposure.value} lightingSkyEV={lightingSky.exposure.value} exposure={activeExposure.fixedExposure.value}");
            if (bakeHdrp)
            {
                profile.TryGet<VisualEnvironment>(out var visualEnvironment);
                visualEnvironment.skyAmbientMode.Override(SkyAmbientMode.Static);
                BakeHdrpFunland(camera, target, environment, lightingSky, entries, renderers, materials);
                return;
            }
            Capture(camera, "HDRP-RTGI-Off", 4);
            if (RenderPipelineManager.currentPipeline is not HDRenderPipeline pipeline || !pipeline.rayTracingSupported)
                throw new InvalidOperationException("HDRP did not initialize hardware ray tracing.");
            gi.enable.Override(true);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4BloomAudit") >= 0)
            {
                bloom.intensity.Override(0.2f);
                Capture(camera, "HDRP-Default-Bloom", 16);
                bloom.intensity.Override(0);
                Capture(camera, "HDRP-No-Bloom", 16);
            }
            occlusion.intensity.Override(1);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4CabinetShadowAudit") >= 0)
                Capture(camera, "HDRP-Cabinet-ShadowMap", 16);
            sunData.useRayTracedShadows = true;
            sunData.sunLightConeAngle = 0.53f;
            Capture(camera, "HDRP-RTGI-On", 16);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4SunAudit") >= 0)
            {
                environment.enabled = false;
                Capture(camera, "HDRP-RTGI-Sky-Only", 16);
                environment.enabled = true;
                for (int frame = 0; frame < 16; frame++)
                    RenderPipeline.SubmitRenderRequest(camera, new RenderPipeline.StandardRequest { destination = target });
            }
            var requestRtas = typeof(HDRenderPipeline).GetMethod("RequestAccelerationStructure",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var rtas = (RayTracingAccelerationStructure)requestRtas.Invoke(pipeline, new object[] { GetCaptureCamera(camera) });
            if (rtas == null || rtas.GetInstanceCount() == 0)
                throw new InvalidOperationException("HDRP did not populate the acceleration structure with the Funland geometry.");
            Debug.Log($"GTA4_DXR mapInstancesInRtas={rtas.GetInstanceCount()}");
            gi.enable.Override(false);
            path.enable.Override(true);
            Capture(camera, "HDRP-Path-Tracing", 64, pipeline);

            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4EcsAudit") >= 0)
            {
                path.enable.Override(false);
                gi.enable.Override(true);
                AuditEntities(camera, renderers, pipeline, requestRtas, rayTracingSettings, gi, path);
            }
        }
        finally
        {
            QualitySettings.renderPipeline = previousPipeline;
        }
    }

    private static void BakeDaylight(Camera camera, Light sun, List<MeshRenderer> renderers)
    {
        const string folder = "Assets/GTA4FunlandLightingScratch";
        if (AssetDatabase.IsValidFolder(folder))
            throw new InvalidOperationException($"The scratch folder already exists: {folder}");
        AssetDatabase.CreateFolder("Assets", "GTA4FunlandLightingScratch");
        try
        {
            var urpLit = Shader.Find("Universal Render Pipeline/Lit");
            var materials = new Dictionary<(Texture texture, float cutoff), Material>();
            var originals = new Material[renderers.Count];
            var properties = new MaterialPropertyBlock();
            var receivingArea = FunlandBakeBounds(camera);
            var receivesLightmap = new bool[renderers.Count];
            for (int i = 0; i < renderers.Count; i++)
            {
                var renderer = renderers[i];
                var original = originals[i] = renderer.sharedMaterial;
                var texture = original.GetTexture("_BaseMap");
                float cutoff = original.IsKeywordEnabled("_ALPHATEST_ON") ? original.GetFloat("_Cutoff") : -1;
                var key = (texture, cutoff);
                if (!materials.TryGetValue(key, out var lit))
                {
                    lit = new Material(urpLit);
                    lit.SetTexture("_BaseMap", texture);
                    lit.SetFloat("_Smoothness", 0);
                    if (cutoff >= 0)
                    {
                        lit.SetFloat("_AlphaClip", 1);
                        lit.SetFloat("_Cutoff", cutoff);
                        lit.EnableKeyword("_ALPHATEST_ON");
                        lit.renderQueue = (int)RenderQueue.AlphaTest;
                    }
                    AssetDatabase.CreateAsset(lit, $"{folder}/Surface-{materials.Count}.mat");
                    materials.Add(key, lit);
                }
                renderer.sharedMaterial = lit;
                renderer.SetPropertyBlock(null);
                renderer.receiveGI = ReceiveGI.Lightmaps;
                receivesLightmap[i] = receivingArea.Intersects(renderer.bounds);
                if (!receivesLightmap[i]) renderer.scaleInLightmap = 0;
                GameObjectUtility.SetStaticEditorFlags(renderer.gameObject, StaticEditorFlags.ContributeGI);
            }

            var settings = new LightingSettings
            {
                bakedGI = true, realtimeGI = false,
                lightmapper = LightingSettings.Lightmapper.ProgressiveCPU,
                lightmapMaxSize = 2048, lightmapResolution = 9,
                maxBounces = 3, directSampleCount = 64, indirectSampleCount = 128, environmentSampleCount = 128,
                directionalityMode = LightmapsMode.CombinedDirectional,
                ao = true, aoMaxDistance = 0.5f, aoExponentIndirect = 1, aoExponentDirect = 0
            };
            var serializedSettings = new SerializedObject(settings);
            serializedSettings.FindProperty("m_RealtimeEnvironmentLighting").boolValue = false;
            serializedSettings.ApplyModifiedPropertiesWithoutUndo();
            RenderSettings.ambientMode = AmbientMode.Skybox;
            sun.lightmapBakeType = LightmapBakeType.Baked;
            AssetDatabase.CreateAsset(settings, folder + "/Lighting.asset");
            AssetDatabase.CreateAsset(RenderSettings.skybox, folder + "/Sky.asset");
            Lightmapping.lightingSettings = settings;
            EditorSceneManager.SaveScene(camera.gameObject.scene, folder + "/Funland.unity");
            if (!Lightmapping.Bake())
                throw new InvalidOperationException("Progressive CPU Lightmapper did not complete.");
            var atlases = LightmapSettings.lightmaps;
            int bound = 0;
            for (int i = 0; i < renderers.Count; i++)
            {
                var renderer = renderers[i];
                if (!receivesLightmap[i])
                {
                    renderer.enabled = false;
                    continue;
                }
                int atlasIndex = renderer.lightmapIndex;
                if (atlasIndex < 0 || atlasIndex >= atlases.Length)
                    throw new InvalidDataException($"No baked lightmap index for {renderer.name}.");
                var atlas = atlases[atlasIndex];
                renderer.sharedMaterial = originals[i];
                properties.SetTexture("_FunlandColor", atlas.lightmapColor);
                properties.SetTexture("_FunlandDirection", atlas.lightmapDir);
                properties.SetVector("_FunlandLightmapST", renderer.lightmapScaleOffset);
                renderer.SetPropertyBlock(properties);
                bound++;
            }
            Debug.Log($"FUNLAND_DAYLIGHT bound={bound} atlases={atlases.Length} lights=1 environment={RenderSettings.ambientMode}");
            Capture(camera, "URP-Progressive-Daylight", 2);
        }
        finally
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
            AssetDatabase.DeleteAsset(folder);
        }
    }

    private static void BakeHdrpFunland(Camera camera, RenderTexture target, Light sun, HDRISky lightingSky,
        FunlandLightmaps.Entry[] sourceEntries, List<MeshRenderer> renderers, Dictionary<Material, Material> bakeMaterials)
    {
        const string scratch = "Assets/GTA4HdrpFunlandBakeScratch";
        const string destination = "Assets/Resources/HdrpFunlandLightmaps";
        if (AssetDatabase.IsValidFolder(scratch) || AssetDatabase.IsValidFolder(destination))
            throw new InvalidOperationException("HDRP Funland bake requires an unused output and scratch directory.");
        AssetDatabase.CreateFolder("Assets", "GTA4HdrpFunlandBakeScratch");
        string output = scratch + "/Output";
        AssetDatabase.CreateFolder(scratch, "Output");
        try
        {
            int index = 0;
            foreach (var material in bakeMaterials.Values)
                AssetDatabase.CreateAsset(material, $"{scratch}/BakeSurface-{index++}.mat");
            AssetDatabase.CreateAsset(lightingSky.hdriSky.value, scratch + "/Radiance.asset");
            var skyProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            AssetDatabase.CreateAsset(skyProfile, scratch + "/StaticSky.asset");
            var staticSky = skyProfile.Add<HDRISky>();
            staticSky.hdriSky.Override(lightingSky.hdriSky.value);
            staticSky.exposure.Override(lightingSky.exposure.value);
            AssetDatabase.AddObjectToAsset(staticSky, skyProfile);
            EditorUtility.SetDirty(skyProfile);
            var sky = new GameObject("HDRP baked sky").AddComponent<StaticLightingSky>();
            sky.profile = skyProfile;
            sky.staticLightingSkyUniqueID = SkySettings.GetUniqueID<HDRISky>();

            var receivingArea = FunlandBakeBounds(camera);
            var receivers = new List<int>();
            for (int i = 0; i < renderers.Count; i++)
            {
                var renderer = renderers[i];
                renderer.SetPropertyBlock(null);
                renderer.receiveGI = ReceiveGI.Lightmaps;
                GameObjectUtility.SetStaticEditorFlags(renderer.gameObject, StaticEditorFlags.ContributeGI);
                if (receivingArea.Intersects(renderer.bounds)) receivers.Add(i);
                else renderer.scaleInLightmap = 0;
            }
            if (receivers.Count == 0) throw new InvalidOperationException("No HDRP lightmap receivers in the local bounds.");
            var bake = new LightingSettings
            {
                bakedGI = true, realtimeGI = false, lightmapper = LightingSettings.Lightmapper.ProgressiveCPU,
                lightmapMaxSize = 2048, lightmapResolution = 9, maxBounces = 3, directSampleCount = 64,
                indirectSampleCount = 128, environmentSampleCount = 128, directionalityMode = LightmapsMode.CombinedDirectional,
                mixedBakeMode = MixedLightingMode.IndirectOnly,
                ao = true, aoMaxDistance = 0.5f, aoExponentIndirect = 1, aoExponentDirect = 0
            };
            sun.lightmapBakeType = LightmapBakeType.Mixed;
            RenderSettings.ambientMode = AmbientMode.Skybox;
            AssetDatabase.CreateAsset(bake, scratch + "/Lighting.asset");
            Lightmapping.lightingSettings = bake;
            AssetDatabase.SaveAssets();
            EditorSceneManager.SaveScene(camera.gameObject.scene, scratch + "/Funland.unity");
            // HDRP prepares its static cubemap during camera rendering, after registering the static sky.
            RenderPipeline.SubmitRenderRequest(camera, new RenderPipeline.StandardRequest { destination = target });
            bool hasBakedSky = false;
            void CheckBakedSky()
            {
                var skybox = RenderSettings.skybox;
                var texture = skybox != null && skybox.HasProperty("_Tex") ? skybox.GetTexture("_Tex") : null;
                hasBakedSky = texture is RenderTexture { dimension: TextureDimension.Cube, width: > 1 };
                Debug.Log($"FUNLAND_HDRP_BAKE_SKY valid={hasBakedSky} size={texture?.width}");
            }
            Lightmapping.bakeStarted += CheckBakedSky;
            try
            {
                if (!Lightmapping.Bake()) throw new InvalidOperationException("HDRP Progressive CPU Lightmapper did not complete.");
                if (!hasBakedSky) throw new InvalidOperationException("HDRP did not provide the static sky cubemap to the lightmapper.");
            }
            finally
            {
                Lightmapping.bakeStarted -= CheckBakedSky;
            }

            var atlases = LightmapSettings.lightmaps;
            var copiedAtlases = new Dictionary<int, (Texture2D Color, Texture2D Direction)>();
            var runtimeMaterials = new Dictionary<(Material Original, int Atlas), Material>();
            var entries = new List<FunlandLightmaps.Entry>(receivers.Count);
            foreach (int receiver in receivers)
            {
                var renderer = renderers[receiver];
                int atlasId = renderer.lightmapIndex;
                if (atlasId < 0 || atlasId >= atlases.Length)
                    throw new InvalidDataException($"No HDRP lightmap index for {renderer.name}.");
                if (!copiedAtlases.TryGetValue(atlasId, out var copied))
                {
                    copied = (CopyAtlas(atlases[atlasId].lightmapColor, $"Color-{atlasId}"),
                        CopyAtlas(atlases[atlasId].lightmapDir, $"Direction-{atlasId}"));
                    copiedAtlases.Add(atlasId, copied);
                }
                var entry = sourceEntries[receiver];
                var key = (entry.material, atlasId);
                if (!runtimeMaterials.TryGetValue(key, out var material))
                {
                    material = new Material(entry.material) { enableInstancing = true };
                    material.SetTexture("_FunlandColor", copied.Color);
                    material.SetTexture("_FunlandDirection", copied.Direction);
                    AssetDatabase.CreateAsset(material, $"{output}/Surface-{runtimeMaterials.Count}.mat");
                    runtimeMaterials.Add(key, material);
                }
                entry.material = material;
                entry.lightmapST = renderer.lightmapScaleOffset;
                entries.Add(entry);
            }
            var catalog = ScriptableObject.CreateInstance<FunlandLightmaps>();
            catalog.entries = entries.ToArray();
            catalog.indirectOnly = true;
            AssetDatabase.CreateAsset(catalog, output + "/Funland.asset");
            File.WriteAllText(output + "/FunlandIndex.txt", entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            AssetDatabase.ImportAsset(output + "/FunlandIndex.txt");
            AssetDatabase.SaveAssets();
            string error = AssetDatabase.MoveAsset(output, destination);
            if (!string.IsNullOrEmpty(error)) throw new IOException(error);
            Debug.Log($"FUNLAND_HDRP_BAKE bound={entries.Count} atlases={copiedAtlases.Count} sunLux={sun.intensity} skyEV={staticSky.exposure.value}");

            Texture2D CopyAtlas(Texture2D texture, string name)
            {
                if (texture == null) throw new InvalidDataException($"Missing HDRP atlas {name}.");
                string source = AssetDatabase.GetAssetPath(texture);
                string path = $"{output}/{name}{Path.GetExtension(source)}";
                if (!AssetDatabase.CopyAsset(source, path)) throw new IOException($"Could not export {source}.");
                return AssetDatabase.LoadAssetAtPath<Texture2D>(path) ??
                    throw new InvalidDataException($"Could not import {path}.");
            }
        }
        finally
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
            AssetDatabase.DeleteAsset(scratch);
        }
    }

    private static void AuditEntities(Camera camera, List<MeshRenderer> renderers, HDRenderPipeline pipeline,
        MethodInfo requestRtas, RayTracingSettings rayTracingSettings, GlobalIllumination gi, PathTracing path)
    {
        using var world = new World("Funland Entities Graphics audit", WorldFlags.Game);
        using var manualRtas = new RayTracingAccelerationStructure();
        var graphics = world.GetOrCreateSystemManaged<EntitiesGraphicsSystem>();
        var entityManager = world.EntityManager;
        var description = new RenderMeshDescription(shadowCastingMode: ShadowCastingMode.On, receiveShadows: true);
        var meshes = new Dictionary<Mesh, BatchMeshID>();
        var materials = new Dictionary<Material, BatchMaterialID>();
        foreach (var renderer in renderers)
        {
            var mesh = renderer.GetComponent<MeshFilter>().sharedMesh;
            var material = renderer.sharedMaterial;
            if (!meshes.TryGetValue(mesh, out var meshId))
                meshes.Add(mesh, meshId = graphics.RegisterMesh(mesh));
            if (!materials.TryGetValue(material, out var materialId))
                materials.Add(material, materialId = graphics.RegisterMaterial(material));
            var entity = entityManager.CreateEntity();
            RenderMeshUtility.AddComponents(entity, entityManager, description, new MaterialMeshInfo(materialId, meshId, 0));
            entityManager.AddComponentData(entity, new LocalToWorld { Value = (float4x4)renderer.localToWorldMatrix });
            var instance = new RayTracingMeshInstanceConfig
            {
                mesh = mesh,
                subMeshIndex = 0,
                material = material,
                subMeshFlags = RayTracingSubMeshFlags.Enabled |
                    (material.IsKeywordEnabled("_ALPHATEST_ON") ? RayTracingSubMeshFlags.UniqueAnyHitCalls : RayTracingSubMeshFlags.ClosestHitOnly),
                enableTriangleCulling = true,
                // HDRP 17.3 mask for opaque, opaque shadow, AO, GI and path-tracing rays.
                mask = 0x01 | 0x04 | 0x08 | 0x20 | 0x80,
            };
            manualRtas.AddInstance(instance, renderer.localToWorldMatrix);
            renderer.enabled = false;
        }
        var graphicsAssembly = typeof(EntitiesGraphicsSystem).Assembly;
        foreach (string systemName in new[] { "AddWorldAndChunkRenderBounds", "RenderBoundsUpdateSystem", "RegisterMaterialsAndMeshesSystem" })
        {
            var system = world.GetOrCreateSystemManaged(graphicsAssembly.GetType("Unity.Rendering." + systemName, true));
            system.Update();
        }
        graphics.Update();
        entityManager.CompleteAllTrackedJobs();
        Capture(camera, "HDRP-Entities-RTGI", 8);
        var rtas = (RayTracingAccelerationStructure)requestRtas.Invoke(pipeline, new object[] { GetCaptureCamera(camera) });
        Debug.Log($"GTA4_DXR entities={renderers.Count} entitiesInRtas={rtas?.GetInstanceCount() ?? 0}");
        var hdCamera = GetCaptureCamera(camera);
        manualRtas.Build(camera.transform.position);
        rayTracingSettings.buildMode.Override(RTASBuildMode.Manual);
        hdCamera.rayTracingAccelerationStructure = manualRtas;
        try
        {
            Capture(camera, "HDRP-Entities-Manual-RTGI", 16);
            var active = (RayTracingAccelerationStructure)requestRtas.Invoke(pipeline, new object[] { hdCamera });
            Debug.Log($"GTA4_DXR submitted={manualRtas.GetInstanceCount()} active={active?.GetInstanceCount() ?? 0} activeMode={hdCamera.volumeStack.GetComponent<RayTracingSettings>().buildMode.value} attached={hdCamera.rayTracingAccelerationStructure == manualRtas}");
            if (active != manualRtas || active.GetInstanceCount() != renderers.Count)
                throw new InvalidOperationException("HDRP did not use the explicitly submitted ECS mesh instances.");
            Debug.Log($"GTA4_DXR entitiesInManualRtas={active.GetInstanceCount()}");
            gi.enable.Override(false);
            path.enable.Override(true);
            Capture(camera, "HDRP-Entities-Manual-Path-Tracing", 64, pipeline);
        }
        finally
        {
            hdCamera.rayTracingAccelerationStructure = null;
            rayTracingSettings.buildMode.Override(RTASBuildMode.Automatic);
        }
    }

    // StandardRequest uses a separate camera history from the normal game render loop.
    private static HDCamera GetCaptureCamera(Camera camera)
    {
        var channel = typeof(HDCamera).GetNestedType("HistoryChannel", BindingFlags.NonPublic | BindingFlags.Public);
        var getCamera = typeof(HDCamera).GetMethod("GetOrCreate", BindingFlags.Static | BindingFlags.NonPublic,
            null, new[] { typeof(Camera), typeof(int), channel }, null);
        return (HDCamera)getCamera.Invoke(null, new[] { (object)camera, 0, Enum.Parse(channel, "CustomUserHistory0") });
    }

    private static void Capture(Camera camera, string name, int frames, HDRenderPipeline accumulation = null)
    {
        var request = new RenderPipeline.StandardRequest { destination = camera.targetTexture };
        accumulation?.BeginRecording(frames, 0);
        try
        {
            for (int frame = 0; frame < frames; frame++)
            {
                accumulation?.PrepareNewSubFrame();
                RenderPipeline.SubmitRenderRequest(camera, request);
            }
            if (accumulation != null && !accumulation.IsFrameCompleted(GetCaptureCamera(camera)))
                throw new InvalidOperationException("HDRP did not complete the path tracing accumulation.");
        }
        finally
        {
            accumulation?.EndRecording();
        }
        var previous = RenderTexture.active;
        RenderTexture.active = camera.targetTexture;
        var image = new Texture2D(camera.targetTexture.width, camera.targetTexture.height, TextureFormat.RGB24, false);
        image.ReadPixels(new Rect(0, 0, image.width, image.height), 0, 0);
        File.WriteAllBytes(Path.Combine("Library", "GTA4-Funland-" + name + ".png"), image.EncodeToPNG());
        RenderTexture.active = previous;
        Object.DestroyImmediate(image);
        Debug.Log($"GTA4_DXR captured={name}");
    }
}
