using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using IVUnity.ECS;
using IVUnity.Resolver;
using RageLib.Textures;
using RageLib.Textures.Decoder;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

internal sealed class Gta4RayTracedGiBake : IDisposable
{
    // The six directional lobes share one sphere sample set at each probe.
    private const int Samples = 16, Width = RayTracedGiBake.Width;
    private const int LayerRays = Width * Width * Samples;
    private const float Reach = 150, Bias = 0.025f;
    private static readonly Vector3[] Axes = { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
    private static readonly QueryParameters Query = new(1 << 31, false, QueryTriggerInteraction.Ignore, true);
    private readonly Dictionary<Vector2Int, Geometry> chunks = new();
    private readonly Dictionary<int, Geometry> colliders = new();
    private readonly List<Surface> surfaces = new();
    private readonly ConditionalWeakTable<RageUnityTexture, Texels> decoded = new();
    private readonly Dictionary<(string name, uint hash), Texels> textures = new();
    private readonly FileStream geometryStream;
    private readonly BinaryReader geometryReader;
    private readonly BinaryWriter geometryWriter;
    private int bufferedVertices;
    private long triangleCount;
    private NativeArray<RaycastCommand> commands = new(LayerRays, Allocator.Persistent);
    private readonly NativeArray<RaycastHit> hits = new(LayerRays, Allocator.Persistent);
    private readonly RaycastHit[] resolved = new RaycastHit[LayerRays];
    private readonly int[] indices = new int[LayerRays];
    private readonly float[] remaining = new float[LayerRays];
    private readonly Vector3[] origins = new Vector3[LayerRays], directions = new Vector3[LayerRays];
    private readonly PathState[] paths = new PathState[LayerRays];
    private readonly int[] active = new int[LayerRays];
    private readonly Scene scene = EditorSceneManager.NewPreviewScene();
    private readonly Vector3 sun, sunRgb;
    private readonly double[] energy = new double[RayTracedGiBake.BounceCount + 1];
    private bool auditTile;

    private sealed class Geometry
    {
        public readonly List<long> Segments = new();
        public Vector2 Min = new(float.PositiveInfinity, float.PositiveInfinity);
        public Vector2 Max = new(float.NegativeInfinity, float.NegativeInfinity);
        public List<SampleVertex> Buffered;
        public List<int> BufferedIndices, BufferedSurfaces;
        public int VertexCount, IndexCount;
        public Mesh Mesh;
        public MeshCollider Collider;
        public SampleVertex[] Vertices;
        public int[] Triangles, Surfaces;
    }

    private struct SampleVertex
    {
        public Vector3 Position;
        public Vector2 UV;
        public Color32 Color;
    }

    private sealed class Texels
    {
        public int Width, Height;
        public Color32[] Pixels;

        public Color Sample(Vector2 uv)
        {
            // A wrapped UV just below zero can round up to 1 in single precision.
            int x = Mathf.Clamp((int)((uv.x - Mathf.Floor(uv.x)) * Width), 0, Width - 1);
            int y = Mathf.Clamp((int)((uv.y - Mathf.Floor(uv.y)) * Height), 0, Height - 1);
            return Pixels[y * Width + x];
        }
    }

    private sealed class Surface
    {
        public Texels[] Layers;
        public float Cutoff;
    }

    private struct PathState
    {
        public Vector3 First, Incoming, Throughput, Radiance;
        public Vector3 FirstBounce, NeutralRadiance;
        public float NeutralThroughput;
        public uint Random;
    }

    private Gta4RayTracedGiBake(Vector3 sun, Color color)
    {
        this.sun = sun;
        sunRgb = new Vector3(color.r, color.g, color.b);
        string path = Path.Combine(Application.dataPath, "..", "Library", $"RayGiGeometry-{Guid.NewGuid():N}.tmp");
        geometryStream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
        geometryReader = new BinaryReader(geometryStream, System.Text.Encoding.UTF8, true);
        geometryWriter = new BinaryWriter(geometryStream, System.Text.Encoding.UTF8, true);
    }

    public static void Bake(GTADatLoader loader, Vector3 sun, Color color)
    {
        // Reuse the optical atlas for direct sun visibility at the receiver.
        // Secondary paths query the same model placements through PhysX.
        string resources = Path.Combine(Application.dataPath, "Resources");
        var shadows = JsonUtility.FromJson<LightingBake>(File.ReadAllText(Path.Combine(resources, LightingBake.Folder, "index.json")));
        var manifest = new RayTracedGiBake { version = RayTracedGiBake.Version, bounces = RayTracedGiBake.BounceCount,
            sun = sun, sunColor = color, tiles = shadows.tiles };
        if (shadows.version != LightingBake.Version || !manifest.Matches(shadows))
            throw new InvalidDataException("Regenerate the static sunlight atlas for the current map sun before baking GI.");

        string library = Path.Combine(Application.dataPath, "..", "Library");
        string staging = Directory.CreateDirectory(Path.Combine(library, "RayGi-" + Guid.NewGuid().ToString("N"))).FullName;
        string audit = null;
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4GiAudit") >= 0)
        {
            audit = Directory.CreateDirectory(staging + "-audit").FullName;
            Debug.Log($"[RayGi] Diagnostic atlases: {audit}");
        }
        using var baker = new Gta4RayTracedGiBake(sun, color);
        try
        {
            using (var visual = new Gta4VisualShadowBake(sun))
                visual.Rasterize(loader, baker.Collect);
            baker.FlushGeometry();
            if (baker.triangleCount == 0 || baker.textures.Count == 0)
                throw new InvalidDataException("Map has no textured GI geometry.");
            Debug.Log($"[RayGi] {baker.triangleCount:N0} visible triangles in {baker.chunks.Count} chunks, {baker.textures.Count} diffuse textures.");
            for (int i = 0; i < manifest.tiles.Length; i++)
            {
                var tile = manifest.tiles[i];
                if (!Application.isBatchMode && EditorUtility.DisplayCancelableProgressBar("Bake ray-traced GI", $"Tile {tile}", (float)i / manifest.tiles.Length))
                    throw new OperationCanceledException();
                baker.LoadGeometry(tile);
                baker.BakeTile(tile, staging, audit != null && IsAuditTile(tile, sun) ? audit : null);
                if ((i + 1) % 8 == 0) Debug.Log($"[RayGi] {i + 1}/{manifest.tiles.Length} tiles.");
            }
            if (baker.energy[2] <= 0 || baker.energy[3] <= 0)
                throw new InvalidDataException("GI rays did not produce second- and third-bounce energy.");

            File.WriteAllText(Path.Combine(staging, "index.json"), JsonUtility.ToJson(manifest));
            string target = Path.Combine(resources, RayTracedGiBake.Folder);
            string backup = staging + "-previous";
            if (Directory.Exists(target))
            {
                foreach (string meta in Directory.EnumerateFiles(target, "*.meta"))
                    if (File.Exists(Path.Combine(staging, Path.GetFileNameWithoutExtension(meta))))
                        File.Copy(meta, Path.Combine(staging, Path.GetFileName(meta)));
                Directory.Move(target, backup);
            }
            try { Directory.Move(staging, target); }
            catch { if (Directory.Exists(backup)) Directory.Move(backup, target); throw; }
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            Debug.Log($"[RayGi] BAKE COMPLETE: {manifest.tiles.Length} tiles. Path energy, zero to three diffuse bounces: {string.Join(", ", baker.energy)}.");
        }
        finally { EditorUtility.ClearProgressBar(); }
    }

    private static bool IsAuditTile(Vector2Int tile, Vector3 sun)
    {
        // Near Funland's entrance and the slatted viaduct used for render checks.
        var entrance = Vector2Int.FloorToInt(LightingBake.Project(new Vector3(-1037.875f, 16.77074f, 566.04767f), sun) / LightingBake.TileSize);
        var viaduct = Vector2Int.FloorToInt(LightingBake.Project(new Vector3(-966.12f, 25.8f, 38.76f), sun) / LightingBake.TileSize);
        return Mathf.Abs(tile.x - entrance.x) <= 1 && Mathf.Abs(tile.y - entrance.y) <= 1 ||
               Mathf.Abs(tile.x - viaduct.x) <= 1 && Mathf.Abs(tile.y - viaduct.y) <= 1;
    }

    private static void WriteTile(string folder, string name, byte[] bytes)
    {
        using var output = new DeflateStream(File.Create(Path.Combine(folder, name + ".bytes")), System.IO.Compression.CompressionLevel.Fastest);
        output.Write(bytes, 0, bytes.Length);
    }

    private Texels ReadTexture(RageUnityTexture texture)
    {
        if (texture?.textureFile == null) return null;
        return decoded.GetValue(texture, source =>
        {
            var file = source.textureFile;
            int mip = 0;
            while (mip + 1 < file.Levels && Math.Max(file.GetWidth(mip), file.GetHeight(mip)) > 64 &&
                   Math.Min(file.GetWidth(mip + 1), file.GetHeight(mip + 1)) >= 4)
                mip++;
            int width = (int)file.GetWidth(mip), height = (int)file.GetHeight(mip);
            using var raw = file.GetTextureDataNative(mip, Allocator.Temp);
            uint hash = math.hash(new uint3((uint)width, (uint)height, (uint)file.TextureType));
            for (int i = 0; i < raw.Length; i++) hash = unchecked((hash ^ raw[i]) * 16777619u);
            var key = (source.name ?? "", hash);
            if (textures.TryGetValue(key, out var existing)) return existing;

            Color32[] pixels;
            if (file.TextureType is TextureType.A8R8G8B8 or TextureType.L8)
            {
                pixels = new Color32[width * height];
                for (int i = 0; i < pixels.Length; i++)
                    pixels[i] = file.TextureType == TextureType.L8 ? new Color32(raw[i], raw[i], raw[i], 255)
                        : new Color32(raw[4 * i + 2], raw[4 * i + 1], raw[4 * i], raw[4 * i + 3]);
            }
            else pixels = TextureDecoder.DecodeBlocks(raw, width, height, file.TextureType);
            var image = new Texels { Width = width, Height = height, Pixels = pixels };
            textures.Add(key, image);
            return image;
        });
    }

    private void Collect(FlatSubMesh part, List<float4x4> placements, float cutoff)
    {
        var material = part.Material;
        bool terrain = material.shaderName?.StartsWith("terrain_va_", StringComparison.OrdinalIgnoreCase) == true ||
                       material.shaderName?.StartsWith("gta_terrain_va_", StringComparison.OrdinalIgnoreCase) == true;
        var layers = terrain && material.layerTextures != null ? material.layerTextures : new[] { material.mainTex };
        var surface = new Surface { Layers = Array.ConvertAll(layers, ReadTexture), Cutoff = cutoff };
        if (surface.Layers.Length == 0) surface.Layers = new[] { ReadTexture(material.mainTex) };
        int surfaceId = surfaces.Count;
        surfaces.Add(surface);
        var mesh = part.Geometry;
        bool hasUv = mesh.textureCoordinates?.Length == mesh.positions.Length;
        bool hasColor = mesh.colors?.Length == mesh.positions.Length;
        var lo = mesh.positions[0];
        var hi = lo;
        foreach (var position in mesh.positions)
        {
            lo = Vector3.Min(lo, position);
            hi = Vector3.Max(hi, position);
        }
        Vector3 centre = (lo + hi) * 0.5f;
        foreach (var placement in placements)
        {
            float4x4 matrix = math.mul(placement, part.LocalTransform.ToMatrix());
            var projectedCentre = LightingBake.Project((Vector3)math.transform(matrix, (float3)centre), sun);
            var cell = Vector2Int.FloorToInt(projectedCentre / 128);
            if (!chunks.TryGetValue(cell, out var geometry)) chunks.Add(cell, geometry = new Geometry());
            geometry.Buffered ??= new List<SampleVertex>();
            geometry.BufferedIndices ??= new List<int>();
            geometry.BufferedSurfaces ??= new List<int>();
            int start = geometry.Buffered.Count;
            for (int i = 0; i < mesh.positions.Length; i++)
            {
                var position = (Vector3)math.transform(matrix, (float3)mesh.positions[i]);
                var projected = LightingBake.Project(position, sun);
                geometry.Min = Vector2.Min(geometry.Min, projected);
                geometry.Max = Vector2.Max(geometry.Max, projected);
                geometry.Buffered.Add(new SampleVertex
                {
                    Position = position,
                    UV = hasUv ? mesh.textureCoordinates[i] : Vector2.zero,
                    Color = hasColor ? mesh.colors[i] : new Color32(255, 255, 255, 255)
                });
            }
            var triangles = mesh.triangleIndices;
            for (int i = 0; i + 2 < triangles.Length; i += 3)
            {
                int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                if ((uint)a >= mesh.positions.Length || (uint)b >= mesh.positions.Length || (uint)c >= mesh.positions.Length) continue;
                if (a == b || b == c || a == c) continue;
                geometry.BufferedIndices.Add(start + a);
                geometry.BufferedIndices.Add(start + b);
                geometry.BufferedIndices.Add(start + c);
                geometry.BufferedSurfaces.Add(surfaceId);
            }
            bufferedVertices += mesh.positions.Length;
            if (bufferedVertices >= 500000) FlushGeometry();
        }
    }

    private void FlushGeometry()
    {
        foreach (var chunk in chunks.Values)
        {
            var vertices = chunk.Buffered;
            if (vertices == null) continue;
            if (chunk.BufferedIndices.Count > 0)
            {
                chunk.Segments.Add(geometryStream.Position);
                geometryWriter.Write(vertices.Count);
                geometryWriter.Write(chunk.BufferedIndices.Count);
                foreach (var vertex in vertices)
                {
                    geometryWriter.Write(vertex.Position.x);
                    geometryWriter.Write(vertex.Position.y);
                    geometryWriter.Write(vertex.Position.z);
                    geometryWriter.Write(vertex.UV.x);
                    geometryWriter.Write(vertex.UV.y);
                    geometryWriter.Write(vertex.Color.r);
                    geometryWriter.Write(vertex.Color.g);
                    geometryWriter.Write(vertex.Color.b);
                    geometryWriter.Write(vertex.Color.a);
                }
                foreach (int index in chunk.BufferedIndices) geometryWriter.Write(index);
                foreach (int surface in chunk.BufferedSurfaces) geometryWriter.Write(surface);
                chunk.VertexCount += vertices.Count;
                chunk.IndexCount += chunk.BufferedIndices.Count;
                triangleCount += chunk.BufferedSurfaces.Count;
            }
            chunk.Buffered = null;
            chunk.BufferedIndices = chunk.BufferedSurfaces = null;
        }
        geometryWriter.Flush();
        bufferedVertices = 0;
    }

    private void LoadGeometry(Vector2Int tile)
    {
        // Projection stretches a unit path by at most 1/sun.y. The sun ray stays
        // on the same projected coordinate, so no extra sunlight margin is needed.
        float margin = Reach * (RayTracedGiBake.BounceCount + 1) / sun.y + 1;
        var lo = (Vector2)tile * LightingBake.TileSize - Vector2.one * margin;
        var hi = lo + Vector2.one * (LightingBake.TileSize + 2 * margin);
        bool Nearby(Geometry chunk) => chunk.IndexCount > 0 && chunk.Min.x <= hi.x && chunk.Min.y <= hi.y &&
                                        chunk.Max.x >= lo.x && chunk.Max.y >= lo.y;
        foreach (var chunk in chunks.Values)
            if (chunk.Collider != null && !Nearby(chunk)) UnloadChunk(chunk);
        foreach (var chunk in chunks.Values)
            if (chunk.Collider == null && Nearby(chunk)) LoadChunk(chunk);
        UnityEngine.Physics.SyncTransforms();
    }

    private void LoadChunk(Geometry chunk)
    {
        chunk.Vertices = new SampleVertex[chunk.VertexCount];
        var positions = new Vector3[chunk.VertexCount];
        chunk.Triangles = new int[chunk.IndexCount];
        chunk.Surfaces = new int[chunk.IndexCount / 3];
        int vertexBase = 0, indexBase = 0;
        foreach (long segment in chunk.Segments)
        {
            geometryStream.Position = segment;
            int vertices = geometryReader.ReadInt32(), indices = geometryReader.ReadInt32();
            for (int i = 0; i < vertices; i++)
            {
                var position = new Vector3(geometryReader.ReadSingle(), geometryReader.ReadSingle(), geometryReader.ReadSingle());
                positions[vertexBase + i] = position;
                chunk.Vertices[vertexBase + i] = new SampleVertex
                {
                    UV = new Vector2(geometryReader.ReadSingle(), geometryReader.ReadSingle()),
                    Color = new Color32(geometryReader.ReadByte(), geometryReader.ReadByte(), geometryReader.ReadByte(), geometryReader.ReadByte())
                };
            }
            for (int i = 0; i < indices; i++) chunk.Triangles[indexBase + i] = vertexBase + geometryReader.ReadInt32();
            for (int i = 0; i < indices / 3; i++) chunk.Surfaces[indexBase / 3 + i] = geometryReader.ReadInt32();
            vertexBase += vertices;
            indexBase += indices;
        }
        var mesh = new Mesh { indexFormat = IndexFormat.UInt32 };
        chunk.Mesh = mesh;
        mesh.vertices = positions;
        mesh.SetTriangles(chunk.Triangles, 0);
        var obj = new GameObject("GI map geometry") { layer = 31 };
        SceneManager.MoveGameObjectToScene(obj, scene);
        var collider = obj.AddComponent<MeshCollider>();
        chunk.Collider = collider;
        collider.sharedMesh = mesh;
        mesh.UploadMeshData(true);
        colliders.Add(collider.GetInstanceID(), chunk);
    }

    private void UnloadChunk(Geometry chunk)
    {
        colliders.Remove(chunk.Collider.GetInstanceID());
        Object.DestroyImmediate(chunk.Collider.gameObject);
        Object.DestroyImmediate(chunk.Mesh);
        chunk.Collider = null;
        chunk.Mesh = null;
        chunk.Vertices = null;
        chunk.Triangles = chunk.Surfaces = null;
    }

    private Surface ReadHit(RaycastHit hit, out Vector2 uv, out Color vertex)
    {
        var chunk = colliders[hit.colliderInstanceID];
        int i = hit.triangleIndex * 3;
        var a = chunk.Vertices[chunk.Triangles[i]];
        var b = chunk.Vertices[chunk.Triangles[i + 1]];
        var c = chunk.Vertices[chunk.Triangles[i + 2]];
        Vector3 w = hit.barycentricCoordinate;
        uv = a.UV * w.x + b.UV * w.y + c.UV * w.z;
        vertex = (Color)a.Color * w.x + (Color)b.Color * w.y + (Color)c.Color * w.z;
        return surfaces[chunk.Surfaces[hit.triangleIndex]];
    }

    private static Vector3 Albedo(Surface surface, Vector2 uv, Color vertex)
    {
        Color rgb = surface.Layers[0]?.Sample(uv).linear ?? new Color(0.5f, 0.5f, 0.5f);
        for (int i = 1; i < Math.Min(surface.Layers.Length, 4); i++)
            rgb = Color.Lerp(rgb, surface.Layers[i]?.Sample(uv).linear ?? rgb, vertex[i - 1]);
        return new Vector3(Mathf.Min(0.95f, rgb.r), Mathf.Min(0.95f, rgb.g), Mathf.Min(0.95f, rgb.b));
    }

    private void Trace(int count, float reach)
    {
        Array.Clear(resolved, 0, count);
        var physics = scene.GetPhysicsScene();
        for (int i = 0; i < count; i++)
        {
            indices[i] = i;
            remaining[i] = reach;
            commands[i] = new RaycastCommand(physics, origins[i], directions[i], Query, reach);
        }
        int live = count;
        for (int pass = 0; live > 0; pass++)
        {
            RaycastCommand.ScheduleBatch(commands.GetSubArray(0, live), hits.GetSubArray(0, live), 64, 1, default).Complete();
            int next = 0;
            for (int i = 0; i < live; i++)
            {
                var hit = hits[i];
                if (hit.colliderInstanceID == 0) continue;
                int ray = indices[i];
                var surface = surfaces[colliders[hit.colliderInstanceID].Surfaces[hit.triangleIndex]];
                if (pass == 11 || surface.Cutoff <= 0 ||
                    (surface.Layers[0]?.Sample(HitUV(hit)).a ?? 1) >= surface.Cutoff)
                {
                    resolved[ray] = hit;
                    continue;
                }
                remaining[ray] -= hit.distance + Bias;
                if (remaining[ray] <= 0) continue;
                indices[next] = ray;
                commands[next++] = new RaycastCommand(physics, hit.point + directions[ray] * Bias, directions[ray], Query, remaining[ray]);
            }
            live = next;
        }
    }

    private Vector2 HitUV(RaycastHit hit)
    {
        ReadHit(hit, out var uv, out _);
        return uv;
    }

    private static float Uniform(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return (state >> 8) * (1f / 16777216f);
    }

    private static Vector3 CosineDirection(Vector3 n, ref uint state)
    {
        float r = Mathf.Sqrt(Uniform(ref state)), phi = 2 * Mathf.PI * Uniform(ref state);
        var u = Vector3.Cross(Mathf.Abs(n.y) < 0.99f ? Vector3.up : Vector3.right, n).normalized;
        return u * (r * Mathf.Cos(phi)) + Vector3.Cross(n, u) * (r * Mathf.Sin(phi)) + n * Mathf.Sqrt(1 - r * r);
    }

    private void BakeTile(Vector2Int tile, string folder, string audit)
    {
        auditTile = audit != null;
        var pixels = new byte[RayTracedGiBake.TileBytes];
        byte[] oneBounce = auditTile ? new byte[pixels.Length] : null;
        byte[] neutral = auditTile ? new byte[pixels.Length] : null;
        for (int layer = 0; layer < LightingBake.Layers; layer++)
        {
            float y = LightingBake.ProbeHeight(layer);
            // World lattice seeds keep probe values identical across duplicated tile edges.
            for (int p = 0; p < Width * Width; p++)
            {
                int x = tile.x * RayTracedGiBake.ProbeCells + p % Width;
                int z = tile.y * RayTracedGiBake.ProbeCells + p / Width;
                float step = LightingBake.TileSize / (float)RayTracedGiBake.ProbeCells;
                var origin = new Vector3(x * step + y * sun.x / sun.y, y, z * step + y * sun.z / sun.y);
                uint seed = math.hash(new int3(x, z, layer)) | 1u;
                float yaw = Uniform(ref seed) * 2 * Mathf.PI;
                for (int s = 0; s < Samples; s++)
                {
                    float h = (s + 0.5f) * (2f / Samples) - 1;
                    float angle = yaw + s * 2.39996323f, r = Mathf.Sqrt(1 - h * h);
                    var direction = new Vector3(r * Mathf.Cos(angle), h, r * Mathf.Sin(angle));
                    int i = p * Samples + s;
                    paths[i] = new PathState { First = direction, Incoming = direction, Throughput = Vector3.one,
                        NeutralThroughput = 1, Random = (uint)(seed + s * 2) | 1u };
                    origins[i] = origin;
                    directions[i] = direction;
                    active[i] = i;
                }
            }
            TraceLayer();
            EncodeLayer(layer, pixels, oneBounce, neutral);
        }
        string name = LightingBake.TileName(tile);
        WriteTile(folder, name, pixels);
        if (auditTile)
        {
            WriteTile(audit, name + "_one", oneBounce);
            WriteTile(audit, name + "_neutral", neutral);
        }
    }

    private void TraceLayer()
    {
        int count = LayerRays;
        for (int bounce = 0; bounce <= RayTracedGiBake.BounceCount && count > 0; bounce++)
        {
            Trace(count, Reach);
            int next = 0;
            for (int i = 0; i < count; i++)
            {
                var hit = resolved[i];
                int ray = active[i];
                ref var path = ref paths[ray];
                if (hit.colliderInstanceID == 0)
                {
                    if (path.Incoming.y > 0)
                    {
                        var sky = Vector3.Lerp(new Vector3(0.32f, 0.35f, 0.38f), new Vector3(0.24f, 0.34f, 0.48f), path.Incoming.y);
                        Accumulate(ref path, sky, bounce);
                    }
                    continue;
                }
                if (bounce == RayTracedGiBake.BounceCount) continue;
                var n = hit.normal;
                if (Vector3.Dot(n, path.Incoming) > 0) n = -n;
                var surface = ReadHit(hit, out var uv, out var vertex);
                var albedo = Albedo(surface, uv, vertex);
                path.Throughput = Vector3.Scale(path.Throughput, albedo);
                if (auditTile) path.NeutralThroughput *= Vector3.Dot(albedo, new Vector3(0.2126f, 0.7152f, 0.0722f));
                var origin = hit.point + n * Bias;
                path.Incoming = CosineDirection(n, ref path.Random);
                active[next] = ray;
                origins[next] = origin;
                directions[next] = n;
                next++;
            }

            // The next-event sun query reuses the bounce origins. Normals are saved
            // here while the shadow ray directions are temporarily set to the sun.
            int sunCount = 0;
            for (int i = 0; i < next; i++)
            {
                float cosine = Vector3.Dot(directions[i], sun);
                if (cosine <= 0) continue;
                sunPaths[sunCount] = active[i];
                sunWeights[sunCount] = cosine;
                sunOrigins[sunCount++] = origins[i];
            }
            Array.Copy(origins, bounceOrigins, next);
            Array.Copy(sunOrigins, origins, sunCount);
            for (int i = 0; i < sunCount; i++) directions[i] = sun;
            Trace(sunCount, 1600);
            for (int i = 0; i < sunCount; i++)
            {
                if (resolved[i].colliderInstanceID != 0) continue;
                ref var path = ref paths[sunPaths[i]];
                Accumulate(ref path, sunRgb * sunWeights[i], bounce + 1);
            }
            Array.Copy(bounceOrigins, origins, next);
            for (int i = 0; i < next; i++) directions[i] = paths[active[i]].Incoming;
            count = next;
        }
    }

    private readonly Vector3[] sunOrigins = new Vector3[LayerRays], bounceOrigins = new Vector3[LayerRays];
    private readonly int[] sunPaths = new int[LayerRays];
    private readonly float[] sunWeights = new float[LayerRays];

    private void Accumulate(ref PathState path, Vector3 incident, int bounce)
    {
        var value = Vector3.Scale(path.Throughput, incident);
        path.Radiance += value;
        if (auditTile)
        {
            if (bounce <= 1) path.FirstBounce += value;
            path.NeutralRadiance += incident * path.NeutralThroughput;
        }
        energy[bounce] += value.x + value.y + value.z;
    }

    private void EncodeLayer(int layer, byte[] pixels, byte[] oneBounce, byte[] neutral)
    {
        for (int p = 0; p < Width * Width; p++)
        for (int axis = 0; axis < Axes.Length; axis++)
        {
            Vector3 rgb = Vector3.zero;
            Vector3 first = Vector3.zero, gray = Vector3.zero;
            float weight = 0;
            for (int s = 0; s < Samples; s++)
            {
                var ray = paths[p * Samples + s];
                float w = Mathf.Max(0, Vector3.Dot(Axes[axis], ray.First));
                rgb += ray.Radiance * w;
                if (auditTile)
                {
                    first += ray.FirstBounce * w;
                    gray += ray.NeutralRadiance * w;
                }
                weight += w;
            }
            int i = ((axis * LightingBake.Layers + layer) * Width * Width + p) * 4;
            EncodeProbe(pixels, i, rgb / weight);
            if (auditTile)
            {
                EncodeProbe(oneBounce, i, first / weight);
                EncodeProbe(neutral, i, gray / weight);
            }
        }
    }

    private static void EncodeProbe(byte[] pixels, int i, Vector3 rgb)
    {
        pixels[i] = Encode(rgb.x);
        pixels[i + 1] = Encode(rgb.y);
        pixels[i + 2] = Encode(rgb.z);
        pixels[i + 3] = 255;
    }

    private static byte Encode(float value) => (byte)Mathf.RoundToInt(255 * Mathf.Clamp01(value * 0.5f));

    public void Dispose()
    {
        commands.Dispose();
        hits.Dispose();
        foreach (var chunk in chunks.Values)
        {
            if (chunk.Collider != null) UnloadChunk(chunk);
            else if (chunk.Mesh != null) Object.DestroyImmediate(chunk.Mesh);
        }
        EditorSceneManager.ClosePreviewScene(scene);
        geometryWriter.Dispose();
        geometryReader.Dispose();
        geometryStream.Dispose();
    }
}
