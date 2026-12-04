using System;
using System.Collections.Generic;
using System.IO;
using RageLib.FileSystem;
using RageLib.Textures;
using UnityEngine;
using UnityEngine.Rendering;
using Directory = RageLib.FileSystem.Common.Directory;
using File = RageLib.FileSystem.Common.File;

namespace IVUnity
{
    public static class WaterBuilder
    {
        private const float UvScale = 0.05f;

        public static GameObject Build(List<Water> waterPlanes, RealFileSystem fs, Transform parent)
        {
            var waterModel = new GameObject("Water");
            waterModel.transform.SetParent(parent, false);
            var renderer = waterModel.AddComponent<MeshRenderer>();
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            var filter = waterModel.AddComponent<MeshFilter>();

            // The source consists of flat rectangles. Partition them at every authored
            // edge so adjacent surfaces share boundaries and coplanar overlaps draw once.
            var areas = new List<(int Left, int Right, int Near, int Far, float Height)>();
            var xEdges = new SortedSet<int>();
            var zEdges = new SortedSet<int>();
            foreach (var water in waterPlanes)
            foreach (var plane in water.planes)
            {
                // Convert GTA coordinates to Unity and merge sub-millimeter edge noise.
                Vector3 a = plane.points[0].coord;
                Vector3 d = plane.points[3].coord;
                int x0 = Mathf.RoundToInt(-a.x * 1000f);
                int x1 = Mathf.RoundToInt(-d.x * 1000f);
                int z0 = Mathf.RoundToInt(-a.y * 1000f);
                int z1 = Mathf.RoundToInt(-d.y * 1000f);
                if (x0 == x1 || z0 == z1) continue;
                var area = (Left: Math.Min(x0, x1), Right: Math.Max(x0, x1),
                    Near: Math.Min(z0, z1), Far: Math.Max(z0, z1), Height: a.z);
                areas.Add(area);
                xEdges.Add(area.Left);
                xEdges.Add(area.Right);
                zEdges.Add(area.Near);
                zEdges.Add(area.Far);
            }

            var xs = new List<int>(xEdges);
            var zs = new List<int>(zEdges);
            var cells = new HashSet<(int X, int Z, int Height)>();
            var vertices = new List<Vector3>();
            var uvs = new List<Vector2>();
            var triangles = new List<int>();
            var vertexIndices = new Dictionary<(int X, int Z, int Height), int>();

            foreach (var area in areas)
            {
                // Authored ocean heights differ by tiny offsets around sea level.
                int height = Mathf.RoundToInt(area.Height * 100f);
                int endX = xs.BinarySearch(area.Right);
                int endZ = zs.BinarySearch(area.Far);
                for (int z = zs.BinarySearch(area.Near); z < endZ; z++)
                for (int x = xs.BinarySearch(area.Left); x < endX; x++)
                {
                    if (!cells.Add((x, z, height))) continue;
                    int a = Vertex(x, z, height);
                    int b = Vertex(x + 1, z, height);
                    int c = Vertex(x, z + 1, height);
                    int d = Vertex(x + 1, z + 1, height);
                    triangles.Add(a); triangles.Add(c); triangles.Add(b);
                    triangles.Add(b); triangles.Add(c); triangles.Add(d);
                }
            }

            var mesh = new Mesh { name = "GTA IV water coverage", indexFormat = IndexFormat.UInt32 };
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            filter.sharedMesh = mesh;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (Resolver.MaterialResolver.UsesHardwareMaterials)
            {
                waterModel.AddComponent<HdrpWaterSurface>().Initialize(renderer);
                return waterModel;
            }
#endif
            ApplyWaterMaterial(renderer, fs);
            return waterModel;

            int Vertex(int x, int z, int height)
            {
                var key = (x, z, height);
                if (vertexIndices.TryGetValue(key, out int index)) return index;
                index = vertices.Count;
                vertexIndices.Add(key, index);
                var position = new Vector3(xs[x] * .001f, height * .01f, zs[z] * .001f);
                vertices.Add(position);
                uvs.Add(new Vector2(position.x, position.z) * UvScale);
                return index;
            }
        }

        private static void ApplyWaterMaterial(MeshRenderer renderer, RealFileSystem fs)
        {
            Debug.Log("Loading Water Textures...");

            try
            {
                Directory pcDirectory = (Directory)fs.RootDirectory.FindByName("pc");
                Directory texturesDirectory = (Directory)pcDirectory.FindByName("textures");
                File waterTextureIndex = (File)texturesDirectory.FindByName("water.wtd");

                byte[] waterTextureData = waterTextureIndex.GetData();
                using MemoryStream waterTextureStream = new MemoryStream(waterTextureData);
                TextureFile waterTexture = new TextureFile();
                waterTexture.Open(waterTextureStream);
                var waterImage = waterTexture.Textures[0].Decode();

                var unityMaterial = new Material(Shader.Find("GTA IV/water"));
                unityMaterial.SetTexture("_MainTex", waterImage.GetUnityTexture());
                renderer.material = unityMaterial;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Water] Texture load failed, using shader-default material: {ex.Message}");
                var fallback = Shader.Find("GTA IV/water");
                if (fallback != null) renderer.material = new Material(fallback);
            }
        }
    }
}
