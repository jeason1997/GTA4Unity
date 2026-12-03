using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;

namespace IVUnity.ECS
{
    // Apply only to matching streamed map renderers. Collision, LOD and entity lifetimes
    // remain under the normal map streaming systems.
    internal sealed class FunlandLightingBindings
    {
        public static bool Available => Resources.Load<TextAsset>(FunlandLightmaps.Resource + "Index") != null;
        public static bool HdrpAvailable => Resources.Load<TextAsset>(FunlandLightmaps.HdrpResource + "Index") != null;

        private readonly Dictionary<Vector3Int, List<FunlandLightmaps.Entry>> placements = new();
        private readonly Dictionary<Mesh, BatchMeshID> meshes = new();
        private readonly Dictionary<Material, BatchMaterialID> materials = new();
        private readonly Dictionary<Texture2D, (Texture2DArray Colors, Texture2DArray Directions)> hdrpAtlases = new();
        private readonly Dictionary<(Material Surface, Texture2D Atlas), Material> hdrpMaterials = new();
        private FunlandLightmaps catalog;
        private int boundMode;
        private bool UsesDirectionalAtlas => boundMode == GameSettings.HdrpBakedLighting;

        public bool Active { get; private set; }

        public void UpdateMode(EntityManager manager, EntitiesGraphicsSystem graphics, EntityQuery children)
        {
            int mode = GameSettings.ActiveLightingMode;
            int requested = mode is 2 or GameSettings.HdrpBakedLighting ? mode : 0;
            if (requested == boundMode || graphics == null) return;
            using var entities = children.ToEntityArray(Allocator.Temp);
            if (Active)
            {
                foreach (var child in entities)
                {
                    if (!manager.HasComponent<OriginalFunlandMesh>(child)) continue;
                    manager.SetComponentData(child, manager.GetComponentData<OriginalFunlandMesh>(child).Value);
                    manager.RemoveComponent<OriginalFunlandMesh>(child);
                    manager.RemoveComponent<FunlandLightmapST>(child);
                    if (UsesDirectionalAtlas)
                    {
                        manager.RemoveComponent<FunlandHdrpLightmapST>(child);
                        manager.RemoveComponent<FunlandHdrpLightmapIndex>(child);
                    }
                }
                Release(graphics);
            }
            boundMode = requested;
            Active = requested != 0;
            if (Active)
            {
                string resource = UsesDirectionalAtlas
                    ? FunlandLightmaps.HdrpResource : FunlandLightmaps.Resource;
                catalog = Resources.Load<FunlandLightmaps>(resource);
                if (catalog == null || catalog.entries == null || (UsesDirectionalAtlas && !catalog.indirectOnly)) return;
                foreach (var entry in catalog.entries)
                {
                    var cell = Cell(entry.position);
                    if (!placements.TryGetValue(cell, out var candidates))
                        placements.Add(cell, candidates = new());
                    candidates.Add(entry);
                }
                foreach (var child in entities)
                    Apply(manager, graphics, child);
            }
        }

        public void Apply(EntityManager manager, EntitiesGraphicsSystem graphics, Entity child)
        {
            if (placements.Count == 0 || manager.HasComponent<OriginalFunlandMesh>(child)) return;
            var world = manager.GetComponentData<LocalToWorld>(child).Value;
            var position = (Vector3)world.c3.xyz;
            if (!placements.TryGetValue(Cell(position), out var candidates)) return;
            var root = manager.GetComponentData<Parent>(child).Value;
            if (manager.HasComponent<LodLevel>(root) &&
                manager.GetComponentData<LodLevel>(root).Value is LodType.LOD or LodType.SLOD)
                return;
            var matrix = (Matrix4x4)world;
            var info = manager.GetComponentData<MaterialMeshInfo>(child);
            var mesh = graphics.GetMesh(info.MeshID);
            if (mesh == null || mesh.subMeshCount != 1) return;
            Bounds bounds = mesh.bounds;
            int indexCount = (int)mesh.GetIndexCount(0);
            FunlandLightmaps.Entry match = default;
            foreach (var entry in candidates)
            {
                if ((entry.position - position).sqrMagnitude > .000001f ||
                    (entry.scale - matrix.lossyScale).sqrMagnitude > .000001f ||
                    Mathf.Abs(Quaternion.Dot(entry.rotation, matrix.rotation)) < .999999f ||
                    (entry.mesh.bounds.center - bounds.center).sqrMagnitude > .000001f ||
                    (entry.mesh.bounds.extents - bounds.extents).sqrMagnitude > .000001f ||
                    entry.mesh.GetIndexCount(0) != indexCount)
                    continue;
                if (match.mesh != null) return; // An ambiguous source placement keeps its normal renderer.
                match = entry;
            }
            if (match.mesh == null) return;
            var material = UsesDirectionalAtlas ? GetDirectionalMaterial(graphics.GetMaterial(info.MaterialID), match.material) : match.material;
            if (material == null) return;

            if (!meshes.TryGetValue(match.mesh, out var meshId))
                meshes.Add(match.mesh, meshId = graphics.RegisterMesh(match.mesh));
            if (!materials.TryGetValue(material, out var materialId))
                materials.Add(material, materialId = graphics.RegisterMaterial(material));
            manager.AddComponentData(child, new OriginalFunlandMesh { Value = info });
            manager.AddComponentData(child, new FunlandLightmapST { Value = match.lightmapST });
            if (UsesDirectionalAtlas)
            {
                manager.AddComponentData(child, new FunlandHdrpLightmapST { Value = match.lightmapST });
                manager.AddComponentData(child, new FunlandHdrpLightmapIndex { Value = float4.zero });
            }
            manager.SetComponentData(child, new MaterialMeshInfo(materialId, meshId, 0));
        }

        private Material GetDirectionalMaterial(Material surface, Material binding)
        {
            if (surface == null || binding == null) return null;
            var color = binding.GetTexture("_FunlandColor") as Texture2D;
            var direction = binding.GetTexture("_FunlandDirection") as Texture2D;
            if (color == null || direction == null) return null;
            var key = (surface, color);
            if (hdrpMaterials.TryGetValue(key, out var result)) return result;
            if (!hdrpAtlases.TryGetValue(color, out var maps))
            {
                if (SystemInfo.IsFormatSupported(color.graphicsFormat, UnityEngine.Experimental.Rendering.GraphicsFormatUsage.Sample) &&
                    SystemInfo.IsFormatSupported(direction.graphicsFormat, UnityEngine.Experimental.Rendering.GraphicsFormatUsage.Sample))
                {
                    var lightmaps = LightMaps.ConstructLightMaps(new List<Texture2D> { color }, new List<Texture2D> { direction }, null);
                    maps = (lightmaps.colors, lightmaps.directions);
                }
                else
                {
                    // A desktop editor targeting iOS may sample Unity's decompressed ASTC texture,
                    // but cannot copy the compressed source into an array of the same format.
                    maps = (CreateUncompressedAtlas(color), CreateUncompressedAtlas(direction));
                }
                hdrpAtlases.Add(color, maps);
            }
            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) return null;
            result = new Material(shader);
            result.SetTexture("_BaseMap", binding.GetTexture("_BaseMap"));
            result.SetFloat("_Smoothness", 0);
            result.SetFloat("_Cull", binding.GetFloat("_Cull"));
            if (surface.HasProperty("_BumpMap") && surface.GetTexture("_BumpMap") is Texture normalMap)
            {
                result.SetTexture("_BumpMap", normalMap);
                result.EnableKeyword("_NORMALMAP");
            }
            if (binding.IsKeywordEnabled("_ALPHATEST_ON"))
            {
                result.SetFloat("_AlphaClip", 1);
                result.SetFloat("_Cutoff", binding.GetFloat("_Cutoff"));
                result.EnableKeyword("_ALPHATEST_ON");
                result.renderQueue = (int)RenderQueue.AlphaTest;
            }
            result.enableInstancing = true;
            result.EnableKeyword("LIGHTMAP_ON");
            result.EnableKeyword("DIRLIGHTMAP_COMBINED");
            result.SetTexture("unity_Lightmaps", maps.Colors);
            result.SetTexture("unity_LightmapsInd", maps.Directions);
            hdrpMaterials.Add(key, result);
            return result;
        }

        private static Texture2DArray CreateUncompressedAtlas(Texture2D source)
        {
            var format = UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_SFloat;
            var atlas = new Texture2DArray(source.width, source.height, 1, format,
                UnityEngine.Experimental.Rendering.TextureCreationFlags.None) { wrapMode = TextureWrapMode.Clamp };
            var temporary = RenderTexture.GetTemporary(source.width, source.height, 0, format);
            var previous = RenderTexture.active;
            try
            {
                Graphics.Blit(source, temporary);
                Graphics.CopyTexture(temporary, 0, 0, atlas, 0, 0);
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(temporary);
            }
            return atlas;
        }

        public void Release(EntitiesGraphicsSystem graphics)
        {
            if (graphics != null)
            {
                foreach (var id in meshes.Values) graphics.UnregisterMesh(id);
                foreach (var id in materials.Values) graphics.UnregisterMaterial(id);
            }
            placements.Clear();
            meshes.Clear();
            materials.Clear();
            foreach (var material in hdrpMaterials.Values) Object.Destroy(material);
            foreach (var maps in hdrpAtlases.Values)
            {
                Object.Destroy(maps.Colors);
                Object.Destroy(maps.Directions);
            }
            hdrpMaterials.Clear();
            hdrpAtlases.Clear();
            catalog = null;
        }

        private static Vector3Int Cell(Vector3 position) => Vector3Int.RoundToInt(position * 2);

        private struct OriginalFunlandMesh : IComponentData
        {
            public MaterialMeshInfo Value;
        }
    }
}
