using System.Collections.Generic;
using IVUnity.Resolver; // MaterialResolver
using IVUnity.ECS.UI;
using Stopwatch = System.Diagnostics.Stopwatch;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using Unity.Profiling;
using Unity.Rendering;           // EntitiesGraphicsSystem
using UnityEngine;
using UnityEngine.Rendering;     // BatchMeshID, BatchMaterialID

namespace IVUnity.ECS
{
    /// <summary>
    /// Main-thread-only: pulls parsed ModelLoadResult payloads, builds Unity.Mesh and Material
    /// objects, registers them with EntitiesGraphicsSystem. Bounded by MaxUploadsPerFrame.
    /// Re-entry-safe — state per model is owned by MeshCache.
    /// </summary>
    [UpdateInGroup(typeof(WorldAssetSystemGroup))]
    public partial class MainThreadMeshUploadSystem : SystemBase
    {
        private static readonly long RealtimePathUploadTicks = Stopwatch.Frequency / 400;
        private static readonly ProfilerMarker UploadMeshes = new("GTA4.UploadStreamedMeshes");
        private static readonly ProfilerMarker CreateStreamedMesh = new("GTA4.CreateStreamedMesh");
        private static readonly ProfilerMarker RegisterStreamedResources = new("GTA4.RegisterStreamedResources");
        private ModelLoader loader;
        private MeshCache   cache;
        private Mesh trafficLensMesh;
        private readonly Dictionary<Color32, Texture2D> trafficLensTextures = new();
        private EntitiesGraphicsSystem graphics;
        private readonly List<FlatSubMesh> flatBuffer = new List<FlatSubMesh>(32);
        // Throttle the noisy upload-failure logs: log full stack trace for the first N
        // distinct hashes; after that just bump the FailureCount so the user can still
        // see counts via the eviction log without drowning the console.
        private const int FailureLogBudget = 25;
        private static readonly System.Collections.Generic.HashSet<uint> failureLogged = new System.Collections.Generic.HashSet<uint>();
        private static int failureLogCount;

        public void Configure(ModelLoader loader, MeshCache cache)
        {
            this.loader = loader;
            this.cache = cache;
        }

        protected override void OnCreate()
        {
            RequireForUpdate<StreamingConfig>();
        }

        protected override void OnUpdate()
        {
            using var sample = UploadMeshes.Auto();
            if (loader == null || cache == null) return;

            if (graphics == null)
            {
                graphics = World.GetExistingSystemManaged<EntitiesGraphicsSystem>();
                if (graphics == null) return;
            }

            var cfg = SystemAPI.GetSingleton<StreamingConfig>();
            int budget = cfg.MaxUploadsPerFrame;
            bool hardwareMaterials = MaterialResolver.UsesHardwareMaterials;

            FlushMissingTextureReport();

            // Long uploads cannot be interrupted. Start at least one result, but leave the
            // remainder queued once this frame has spent its streaming budget.
            long uploadDeadline = GameSettings.ActiveLightingMode == GameSettings.RealtimePathTracing && LoadingState.Finished
                ? Stopwatch.GetTimestamp() + RealtimePathUploadTicks
                : long.MaxValue;
            while (budget > 0 && (budget == cfg.MaxUploadsPerFrame || Stopwatch.GetTimestamp() < uploadDeadline) &&
                loader.TryTakeResult(out var result))
            {
                budget--;
                var entry = cache.GetOrCreate(result.Hash);

                if (result.Failed)
                {
                    entry.State = ModelLoadState.Failed;
                    entry.FailureCount++;
                    // The worker may have acquired a TXD chain before failing on the model
                    // parse — release it here so the slots don't leak refs.
                    ReleaseLeaf(result.TxdLeaf);
                    LogFailure(result.Hash, "worker", result.FailureReason, null);
                    continue;
                }

                try
                {
                    var prepared = result.PreparedSubMeshes;
                    if (prepared == null)
                    {
                        flatBuffer.Clear();
                        var modelNode = result.ModelFile.GetModel(ModelLoader.GetTextures(result));
                        ModelFlatten.Flatten(modelNode, flatBuffer);
                        prepared = flatBuffer;
                    }

                    entry.LightRole = result.LightRole;
                    entry.Lights = ModelLoader.GetLights(result.ModelFile);
                    // Many IDE effects mirror the drawable. Use them only when the drawable has no usable light.
                    if ((entry.LightRole == MapLightRole.TrafficSignal && result.IdeLights is { Length: > 0 }) ||
                        entry.Lights == null || !System.Array.Exists(entry.Lights,
                            light => light.Type is 1 or 2 && (StreamedLight.HasIllumination(light) || StreamedLight.HasCorona(light))))
                        entry.Lights = ModelLoader.ResolveIdeLights(result.ModelFile, result.IdeLights);
                    if (entry.LightRole == MapLightRole.Standard)
                        entry.StripLights = StreamedLight.FindStrips(prepared, ref entry.Lights);
                    else
                        entry.Lights = StreamedLight.DeduplicateFixtureLights(entry.Lights);
                    bool[] nightEmission = null;
                    if (entry.StripLights is { Length: > 0 })
                    {
                        nightEmission = new bool[prepared.Count];
                        foreach (var strip in entry.StripLights)
                            if (strip.NightOnly) nightEmission[strip.SubMesh] = true;
                        foreach (var strip in entry.StripLights)
                            if (!strip.NightOnly) nightEmission[strip.SubMesh] = false;
                    }

                    var subs = new SubMeshRef[prepared.Count];
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        var f = prepared[i];
                        bool upwardSurface = hardwareMaterials && IsMostlyUpward(f.Geometry.normals);
                        bool pavement = upwardSurface || (hardwareMaterials &&
                            MaterialResolver.IsPavementTexture(f.Material?.textureName));
                        Mesh mesh;
                        using (CreateStreamedMesh.Auto())
                            mesh = hardwareMaterials
                                ? f.Geometry.GetUnityMesh(pavement || HasRealPixels(f.Material?.normalTex), f.Material?.layerTextures?.Length ?? 0)
                                : f.Geometry.GetUnityMesh();

                        Material mat = null;
                        if (f.Material == null)
                        {
                            // No shader/material at all on the submesh. BRG with default material
                            // id (0) renders this whitish. Catch it explicitly — V1 vs V2 makes
                            // no difference here, but the count tells us if this is a real cause.
                            LogMissingTexture(result.Hash, "(null Material)", "no-material");
                        }
                        else
                        {
                            // mainTex is never null here — ModelGenerator initialises it to a
                            // 1×1 placeholder RageUnityTexture before lookup. The real signal
                            // is whether Decode() actually populated `pixels`. A placeholder
                            // (lookup failed or shader has no texture param) leaves pixels=null,
                            // which renders as the GPU default (white) once GetUnityTexture runs.
                            bool diffuseResolved  = HasRealPixels(f.Material.mainTex);

                            bool normalResolved   = HasRealPixels(f.Material.normalTex);
                            bool specularResolved = HasRealPixels(f.Material.specularTex);

                            if (!diffuseResolved)
                            {
                                string label = string.IsNullOrEmpty(f.Material.textureName)
                                    ? "(no-name|shader=" + (f.Material.shaderName ?? "?") + ")"
                                    : f.Material.textureName;
                                LogMissingTexture(result.Hash, label, "diffuse");
                            }
                            if (!normalResolved && !string.IsNullOrEmpty(f.Material.normalTextureName))
                                LogMissingTexture(result.Hash, f.Material.normalTextureName, "normal");
                            if (!specularResolved && !string.IsNullOrEmpty(f.Material.specularTextureName))
                                LogMissingTexture(result.Hash, f.Material.specularTextureName, "specular");

                            if (f.Material.layerTextures != null && f.Material.layerTextures.Length > 1)
                            {
                                var layers = new Texture2D[f.Material.layerTextures.Length];
                                for (int li = 0; li < layers.Length; li++)
                                {
                                    var lt = f.Material.layerTextures[li];
                                    layers[li] = HasRealPixels(lt) ? lt.GetUnityTexture() : null;
                                }
                                mat = MaterialResolver.BuildTerrain(f.Material.shaderName, layers);
                            }
                            else
                            {
                                var embedded = diffuseResolved ? f.Material.mainTex.GetUnityTexture() : null;
                                var normal = normalResolved ? f.Material.normalTex.GetUnityTexture() : null;
                                var specular = specularResolved ? f.Material.specularTex.GetUnityTexture() : null;
                                bool streetLampEmission = entry.LightRole == MapLightRole.StreetLamp &&
                                    (f.Material.shaderName is "gta_emissive" or "gta_emissivenight" or "gta_emissivestrong");
                                mat = MaterialResolver.Build(f.Material.shaderName, embedded, normal, specular,
                                    nightEmission?[i] == true || streetLampEmission, result.IsTimedObject, streetLampEmission,
                                    f.Material.alphaEmission, f.Material.emissiveMultiplier,
                                    upwardSurface: upwardSurface);
                            }
                        }

                        BatchMeshID meshId;
                        BatchMaterialID matId;
                        using (RegisterStreamedResources.Auto())
                        {
                            meshId = graphics.RegisterMesh(mesh);
                            matId = mat != null ? graphics.RegisterMaterial(mat) : default;
                        }

                        subs[i] = new SubMeshRef
                        {
                            MeshId = meshId,
                            MaterialId = matId,
                            LocalTransform = f.LocalTransform,
                            Bounds = new AABB
                            {
                                Center  = mesh.bounds.center,
                                Extents = mesh.bounds.extents,
                            },
                            #if UNITY_EDITOR
                            ShaderName = f.Material?.shaderName ?? "unknown",
                            #endif
                        };
                    }

                    if (entry.LightRole == MapLightRole.TrafficSignal && entry.Lights is { Length: > 0 })
                    {
                        var withSignals = new List<SubMeshRef>(subs);
                        foreach (var light in entry.Lights)
                        {
                            byte color = StreamedLight.GetSignalColor(light.Color);
                            if (color != 0 && light.Direction.sqrMagnitude > .01f)
                                withSignals.Add(RegisterTrafficLens(light, color));
                        }
                        subs = withSignals.ToArray();
                    }
                    entry.SubMeshes = subs;
                    // Hand the acquired chain to the cache entry so eviction releases it.
                    // Capturing here (not earlier) means a thrown upload still routes through
                    // the catch path and the leaf gets released without a cache leak.
                    entry.TxdChain = result.TxdLeaf?.ChainSlots();
                    entry.State = ModelLoadState.Loaded;
                    entry.LastUsedTime = UnityEngine.Time.realtimeSinceStartup;
                }
                catch (System.Exception ex)
                {
                    entry.State = ModelLoadState.Failed;
                    entry.FailureCount++;
                    ReleaseLeaf(result.TxdLeaf);
                    LogFailure(result.Hash, "upload", ex.Message, ex);
                }
            }
        }

        private SubMeshRef RegisterTrafficLens(RageLib.Models.Resource.DrawableLight light, byte color)
        {
            if (trafficLensMesh == null)
            {
                const int sides = 16;
                var points = new Vector3[sides + 1];
                var uvs = new Vector2[sides + 1];
                var normals = new Vector3[sides + 1];
                var indices = new int[sides * 3];
                normals[0] = Vector3.forward;
                for (int i = 0; i < sides; i++)
                {
                    float angle = (i * 2f * Mathf.PI) / sides;
                    points[i + 1] = new Vector3(Mathf.Cos(angle), Mathf.Sin(angle), 0f) * .108f;
                    normals[i + 1] = Vector3.forward;
                    indices[i * 3] = 0;
                    indices[i * 3 + 1] = i + 1;
                    indices[i * 3 + 2] = (i + 1) % sides + 1;
                }
                trafficLensMesh = new Mesh { name = "Traffic signal lens" };
                trafficLensMesh.vertices = points;
                trafficLensMesh.uv = uvs;
                trafficLensMesh.normals = normals;
                trafficLensMesh.triangles = indices;
            }

            if (!trafficLensTextures.TryGetValue(light.Color, out var texture))
            {
                texture = new Texture2D(1, 1, TextureFormat.RGBA32, false) { name = "Traffic signal color" };
                texture.SetPixel(0, 0, light.Color);
                texture.Apply(false, true);
                trafficLensTextures.Add(light.Color, texture);
            }

            Vector3 normal = RageCoordinates.Position(light.Direction).normalized;
            Vector3 position = RageCoordinates.Position(light.Position) + .065f * normal;
            var material = MaterialResolver.Build("gta_emissivestrong", texture, null, null);
            return new SubMeshRef
            {
                MeshId = graphics.RegisterMesh(trafficLensMesh),
                MaterialId = graphics.RegisterMaterial(material),
                LocalTransform = LocalTransform.FromPositionRotation(position, Quaternion.LookRotation(normal)),
                Bounds = new AABB { Center = trafficLensMesh.bounds.center, Extents = trafficLensMesh.bounds.extents },
                SignalColor = color,
#if UNITY_EDITOR
                ShaderName = "Traffic signal lens",
#endif
            };
        }

        protected override void OnDestroy()
        {
            if (trafficLensMesh != null) Object.Destroy(trafficLensMesh);
            foreach (var texture in trafficLensTextures.Values) Object.Destroy(texture);
        }

        private static bool IsMostlyUpward(Vector3[] normals)
        {
            if (normals is not { Length: > 0 }) return false;
            int upward = 0;
            foreach (Vector3 normal in normals)
                if (normal.y > .75f) upward++;
            return upward >= normals.Length * .75f;
        }

        private static bool HasRealPixels(global::RageUnityTexture rut)
        {
            return rut?.HasPixelData == true;
        }

        // Diagnostic: collect (texture-name, slot) misses with per-key occurrence counts so
        // a single wide-spread case (e.g. many shaders without standard texture parameters
        // collapsing to "(no-name)") doesn't look like one isolated incident. Periodic flush
        // every 5s prints the counters; final report on first quiet tick.
        private const int MissingLogBudget = 80;
        private static readonly System.Collections.Generic.Dictionary<string, int> missingCounts =
            new System.Collections.Generic.Dictionary<string, int>();
        private static readonly System.Collections.Generic.Dictionary<string, uint> missingFirstHash =
            new System.Collections.Generic.Dictionary<string, uint>();
        private static float lastMissingFlush;

        private static void LogMissingTexture(uint hash, string textureName, string slot)
        {
            string key = textureName + "|" + slot;
            if (missingCounts.TryGetValue(key, out int prev))
            {
                missingCounts[key] = prev + 1;
            }
            else
            {
                missingCounts[key] = 1;
                missingFirstHash[key] = hash;
            }
        }

        private static void FlushMissingTextureReport()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now - lastMissingFlush < 5f) return;
            lastMissingFlush = now;
            if (missingCounts.Count == 0) return;

            int printed = 0;
            var report = new System.Text.StringBuilder();
            foreach (var kv in missingCounts)
            {
                if (printed++ >= MissingLogBudget) break;
                int sep = kv.Key.LastIndexOf('|');
                string name = kv.Key.Substring(0, sep);
                string slot = kv.Key.Substring(sep + 1);
                uint exampleHash = missingFirstHash[kv.Key];
                report.AppendLine($"[MissingTex] {slot}='{name}' x{kv.Value} (e.g. model 0x{exampleHash:X8})");
            }
            if (missingCounts.Count > MissingLogBudget)
                report.AppendLine($"[MissingTex] {missingCounts.Count - MissingLogBudget} more unique entries suppressed.");
            Debug.LogWarning(report.ToString());
            missingCounts.Clear();
            missingFirstHash.Clear();
        }

        private static void ReleaseLeaf(IVUnity.Resolver.TxdSlot leaf)
        {
            if (leaf == null) return;
            var store = MaterialResolver.TxdStore;
            if (store != null) store.Release(leaf.ChainSlots());
        }

        private static void LogFailure(uint hash, string phase, string message, System.Exception ex)
        {
            if (failureLogged.Add(hash) && failureLogCount < FailureLogBudget)
            {
                failureLogCount++;
                if (ex != null)
                    Debug.LogWarning($"[Upload:{phase}] hash {hash:X8} — {ex.GetType().Name}: {message}\n{ex}");
                else
                    Debug.LogWarning($"[Upload:{phase}] hash {hash:X8} — {message}");

                if (failureLogCount == FailureLogBudget)
                    Debug.LogWarning($"[Upload] Suppressing further per-hash failure traces (budget {FailureLogBudget} hit). Eviction log still reports counts.");
            }
        }
    }
}
