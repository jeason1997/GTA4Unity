using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RageLib.Collision;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using IVUnity.ECS;
using Unity.Transforms;
using UnityEngine;
using RageFile = RageLib.FileSystem.Common.File;

namespace IVUnity
{
    public sealed class CollisionBuilder : IDisposable
    {
        private sealed class Tile
        {
            public RageFile File;
            public Bounds Bounds;
            public Entity Entity;
            public bool Failed;
        }

        private struct ParsedWbn
        {
            public float3[] Vertices;
            public int3[] Triangles;
            public int4[] Quads;
        }

        private readonly List<RageFile> files = new List<RageFile>();
        private readonly World world;
        private CancellationTokenSource cancellation;
        private Task<List<Tile>> indexTask;
        private Task<ParsedWbn> meshTask;
        private List<Tile> tiles;
        private Tile pending;
        private Entity readyTag;
        public bool IsLoading { get; private set; }

        public CollisionBuilder(World world, GTADatLoader loader)
        {
            this.world = world;
            foreach (var file in loader.gameFiles)
                if (file.Key.EndsWith(".wbn", StringComparison.OrdinalIgnoreCase)) files.Add(file.Value);
        }

        public void SetEnabled(bool enabled)
        {
            if (enabled == (cancellation != null)) return;
            if (enabled)
            {
                cancellation = new CancellationTokenSource();
                var token = cancellation.Token;
                if (tiles == null) indexTask = Task.Run(() => IndexBounds(files, token), token);
                IsLoading = true;
                return;
            }

            cancellation.Cancel();
            cancellation.Dispose();
            cancellation = null;
            indexTask = null;
            meshTask = null;
            pending = null;
            IsLoading = false;
            if (!world.IsCreated) return;
            if (tiles != null)
                foreach (var tile in tiles) Unload(tile);
            if (readyTag != Entity.Null) world.EntityManager.DestroyEntity(readyTag);
            readyTag = Entity.Null;
        }

        private static List<Tile> IndexBounds(List<RageFile> files, CancellationToken token)
        {
            var result = new List<Tile>(files.Count);
            var scratch = new byte[16384];
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var stream = new MemoryStream(file.GetData());
                    result.Add(new Tile { File = file, Bounds = CollisionFile.ReadWorldBounds(stream, scratch) });
                }
                catch (Exception ex) { Debug.LogWarning($"[Collision] Cannot index {file.Name}: {ex.Message}"); }
            }
            return result;
        }

        public void Update(Vector3 focus, int radius)
        {
            if (cancellation == null) return;
            if (indexTask != null)
            {
                if (!indexTask.IsCompleted) return;
                tiles = indexTask.GetAwaiter().GetResult();
                indexTask = null;
            }

            // The extra unload distance prevents rebuilding the same boundary tile while hovering.
            float keepDistanceSq = (radius + 50f) * (radius + 50f);
            if (meshTask != null && meshTask.IsCompleted)
            {
                try
                {
                    var mesh = meshTask.GetAwaiter().GetResult();
                    if (mesh.Vertices == null) pending.Failed = true;
                    else if (pending.Bounds.SqrDistance(focus) <= keepDistanceSq)
                    {
                        pending.Entity = CreateEntity(mesh);
                        pending.Failed = pending.Entity == Entity.Null;
                    }
                }
                catch (Exception ex)
                {
                    pending.Failed = true;
                    Debug.LogWarning($"[Collision] Cannot load {pending.File.Name}: {ex.Message}");
                }
                meshTask = null;
                pending = null;
            }

            Tile nearest = null;
            float best = radius * radius;
            foreach (var tile in tiles)
            {
                float distance = tile.Bounds.SqrDistance(focus);
                if (tile.Entity != Entity.Null)
                {
                    if (distance > keepDistanceSq) Unload(tile);
                }
                else if (!tile.Failed && distance <= best)
                {
                    nearest = tile;
                    best = distance;
                }
            }

            if (meshTask != null) return;
            IsLoading = nearest != null;
            if (nearest != null)
            {
                pending = nearest;
                var file = nearest.File;
                meshTask = Task.Run(() => Parse(file), cancellation.Token);
            }
            else if (readyTag == Entity.Null)
            {
                readyTag = world.EntityManager.CreateEntity(typeof(CollisionReadyTag));
            }
        }

        private Entity CreateEntity(ParsedWbn mesh)
        {
            using var verts = new NativeArray<float3>(mesh.Vertices, Allocator.Temp);
            using var tris = new NativeArray<int3>(mesh.Triangles, Allocator.Temp);
            using var quads = new NativeArray<int4>(mesh.Quads, Allocator.Temp);
            var blob = Physics.RageMeshCollider.Create(verts, tris, quads, PhysicsLayers.EnvironmentFilter);
            if (!blob.IsCreated) return Entity.Null;

            var em = world.EntityManager;
            var entity = em.CreateEntity(typeof(LocalTransform), typeof(LocalToWorld), typeof(PhysicsCollider), typeof(PhysicsWorldIndex));
            em.SetComponentData(entity, LocalTransform.FromPosition(float3.zero));
            Physics.RageMeshCollider.AttachOwned(em, entity, blob);
            return entity;
        }

        private void Unload(Tile tile)
        {
            if (tile.Entity == Entity.Null) return;
            world.EntityManager.DestroyEntity(tile.Entity);
            tile.Entity = Entity.Null;
        }

        public void Dispose() => SetEnabled(false);

        private static ParsedWbn Parse(RageFile file)
        {
            byte[] data = file.GetData();
            var collisionFile = new CollisionFile();
            using (var stream = new MemoryStream(data))
                collisionFile.Open(stream);

            if (collisionFile.Geometries == null || collisionFile.Geometries.Length == 0)
                return default;

            // Merge all geometries per .wbn, separating tris and quads
            int totalVerts = 0, totalTris = 0, totalQuads = 0;
            foreach (var geom in collisionFile.Geometries)
            {
                if (geom.Vertices == null || geom.Polygons == null) continue;
                totalVerts += geom.Vertices.Length;
                for (int i = 0; i < geom.Polygons.Length; i++)
                {
                    if (geom.Polygons[i].IsQuad) totalQuads++;
                    else totalTris++;
                }
            }

            if (totalVerts == 0) return default;

            var vertices = new float3[totalVerts];
            var triangles = new int3[totalTris];
            var quads = new int4[totalQuads];
            int vi = 0, ti = 0, qi = 0;

            foreach (var geom in collisionFile.Geometries)
            {
                if (geom.Vertices == null || geom.Polygons == null) continue;
                int baseVert = vi;

                for (int i = 0; i < geom.Vertices.Length; i++)
                    vertices[vi++] = new float3(geom.Vertices[i].x, geom.Vertices[i].y, geom.Vertices[i].z);

                for (int i = 0; i < geom.Polygons.Length; i++)
                {
                    var poly = geom.Polygons[i];
                    int v0 = baseVert + poly.GetVertexIndex(0);
                    int v1 = baseVert + poly.GetVertexIndex(1);
                    int v2 = baseVert + poly.GetVertexIndex(2);

                    if (v0 >= totalVerts || v1 >= totalVerts || v2 >= totalVerts) continue;

                    if (poly.IsQuad)
                    {
                        int v3 = baseVert + poly.GetVertexIndex(3);
                        if (v3 >= totalVerts) continue;
                        // Winding: v0, v2, v1, v3 for RH->LH
                        quads[qi++] = new int4(v0, v2, v1, v3);
                    }
                    else
                    {
                        // Winding: v0, v2, v1 for RH->LH
                        triangles[ti++] = new int3(v0, v2, v1);
                    }
                }
            }

            if (ti < totalTris) System.Array.Resize(ref triangles, ti);
            if (qi < totalQuads) System.Array.Resize(ref quads, qi);

            return new ParsedWbn { Vertices = vertices, Triangles = triangles, Quads = quads };
        }
    }
}
