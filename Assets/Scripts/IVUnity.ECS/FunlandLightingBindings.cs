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

        private readonly Dictionary<Vector3Int, List<FunlandLightmaps.Entry>> placements = new();
        private readonly Dictionary<Mesh, BatchMeshID> meshes = new();
        private readonly Dictionary<Material, BatchMaterialID> materials = new();
        private FunlandLightmaps catalog;

        public bool Active { get; private set; }

        public void UpdateMode(EntityManager manager, EntitiesGraphicsSystem graphics, EntityQuery children)
        {
            var camera = Camera.main;
            bool requested = GameSettings.ActiveLightingMode == 2 && camera != null &&
                (camera.transform.position - new Vector3(-1048, 20, 591)).sqrMagnitude < (Active ? 280 * 280 : 240 * 240);
            if (requested == Active || graphics == null) return;
            Active = requested;
            using var entities = children.ToEntityArray(Allocator.Temp);
            if (Active)
            {
                catalog = Resources.Load<FunlandLightmaps>(FunlandLightmaps.Resource);
                if (catalog == null || catalog.entries == null) return;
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
            else
            {
                foreach (var child in entities)
                {
                    if (!manager.HasComponent<OriginalFunlandMesh>(child)) continue;
                    manager.SetComponentData(child, manager.GetComponentData<OriginalFunlandMesh>(child).Value);
                    manager.RemoveComponent<OriginalFunlandMesh>(child);
                    manager.RemoveComponent<FunlandLightmapST>(child);
                }
                Release(graphics);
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

            if (!meshes.TryGetValue(match.mesh, out var meshId))
                meshes.Add(match.mesh, meshId = graphics.RegisterMesh(match.mesh));
            if (!materials.TryGetValue(match.material, out var materialId))
                materials.Add(match.material, materialId = graphics.RegisterMaterial(match.material));
            manager.AddComponentData(child, new OriginalFunlandMesh { Value = info });
            manager.AddComponentData(child, new FunlandLightmapST { Value = match.lightmapST });
            manager.SetComponentData(child, new MaterialMeshInfo(materialId, meshId, 0));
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
            catalog = null;
        }

        private static Vector3Int Cell(Vector3 position) => Vector3Int.RoundToInt(position * 2);

        private struct OriginalFunlandMesh : IComponentData
        {
            public MaterialMeshInfo Value;
        }
    }
}
