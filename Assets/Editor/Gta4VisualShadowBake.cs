using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using IVUnity.ECS;
using IVUnity.Resolver;
using RageLib.Models;
using RageLib.Textures;
using RageLib.Textures.Decoder;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEditor;
using UnityEngine;
using Hash128 = UnityEngine.Hash128;

// Sun-space raster of the same HD placements, submesh transforms, and cutouts used by the renderer.
internal sealed class Gta4VisualShadowBake : IDisposable
{
    private const int Cells = LightingBake.ShadowCells, Samples = LightingBake.ShadowSamples;
    private const int Size = Cells * Samples, Plane = Cells * Cells * 4;
    private readonly Dictionary<Vector2Int, NativeArray<ushort>> pages = new();
    private readonly Dictionary<Vector2Int, byte[]> packed = new();
    private readonly Dictionary<Vector2Int, DetailTile> details = new();
    private readonly Dictionary<Vector2Int, List<DrawCall>> draws = new();
    private readonly FileStream geometry;
    private readonly Dictionary<RageUnityTexture, long> alphaOffsets = new();
    private readonly Dictionary<string, (bool casts, float clip)> shaders = new();
    private readonly Dictionary<RageUnityTexture, Alpha> masks = new();
    // Identical textures from two drawables can share the first drawable's CPU pixels.
    // Keep that owner alive until every user of the current batch's shared cache is done.
    private readonly List<IModelFile> textureOwners = new();
    private readonly NativeArray<byte> opaque = new(1, Allocator.Persistent);
    private readonly float2 sunSlope;
    private int maskedTextures;
    private long triangles;
    public IEnumerable<Vector2Int> Tiles => packed.Keys;
    private struct Alpha { public NativeArray<byte> pixels; public int2 size; }

    private const int Fine = LightingBake.FineSamples, PatternBytes = Fine * Fine / 8;
    private struct DrawCall { public SubMesh mesh; public float4x4 world; }
    private sealed class SubMesh
    {
        public long offset, alphaOffset;
        public int vertices, indices, uvs;
        public int2 alphaSize;
        public float cutoff;
    }
    private sealed class DetailTile { public ushort[] ids; public byte[] masks; }

    public Gta4VisualShadowBake(Vector3 sun)
    {
        sunSlope = new float2(sun.x, sun.z) / sun.y;
        string path = Path.Combine(Application.dataPath, "..", "Library", $"ShadowGeometry-{Guid.NewGuid():N}.tmp");
        geometry = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
    }

    public void Rasterize(GTADatLoader loader, Action<FlatSubMesh, List<float4x4>, float> collectGi = null,
        Bounds? placementBounds = null)
    {
        var catalog = new ModelCatalog();
        var placements = new Dictionary<uint, List<float4x4>>();
        using (var world = new World("Lighting bake placements"))
        {
            var em = world.EntityManager;
            WorldEntityBaker.Bake(em, loader, catalog, StreamingConfig.FromSettings());
            using var query = em.CreateEntityQuery(typeof(WorldInstanceTag), typeof(LocalTransform), typeof(ModelRef), typeof(LodLevel));
            using var entities = query.ToEntityArray(Allocator.Temp);
            foreach (var e in entities)
            {
                var lod = em.GetComponentData<LodLevel>(e).Value;
                if (lod != LodType.HD && lod != LodType.OrphanHD) continue;
                uint hash = em.GetComponentData<ModelRef>(e).ModelHash;
                var matrix = em.GetComponentData<LocalTransform>(e).ToMatrix();
                if (em.HasComponent<PostTransformMatrix>(e)) matrix = math.mul(matrix, em.GetComponentData<PostTransformMatrix>(e).Value);
                if (placementBounds.HasValue && !placementBounds.Value.Contains((Vector3)matrix.c3.xyz)) continue;
                if (!placements.TryGetValue(hash, out var instances)) placements.Add(hash, instances = new());
                instances.Add(matrix);
            }
        }

        var parts = new List<FlatSubMesh>();
        int models = 0, missing = 0;
        foreach (var group in placements.OrderBy(p => catalog.TryGet(p.Key, out var e) ? e.Definition?.textureName : "").ThenBy(p => p.Key))
        {
            if (!catalog.TryGet(group.Key, out var entry)) { missing++; continue; }
            var model = ModelLoader.ReadModel(group.Key, entry);
            if (model.ModelFile != null) textureOwners.Add(model.ModelFile);
            try
            {
                if (model.Failed) { if (++missing <= 6) Debug.LogWarning($"[VisualShadow] {entry.ModelFileName}: {model.FailureReason}"); continue; }
                parts.Clear();
                ModelFlatten.Flatten(model.ModelFile.GetModel(ModelLoader.GetTextures(model)), parts);
                foreach (var part in parts) Draw(part, group.Value, collectGi);
            }
            finally
            {
                if (model.TxdLeaf != null) MaterialResolver.TxdStore.Release(model.TxdLeaf.ChainSlots());
            }
            if (++models % 64 == 0) ClearTextures();
            if (!Application.isBatchMode && models % 128 == 0 &&
                EditorUtility.DisplayCancelableProgressBar("Bake map lighting", $"Shadow meshes: {models}/{placements.Count}", (float)models / placements.Count))
                throw new OperationCanceledException("Map lighting bake cancelled.");
            if (models % 2000 == 0) Debug.Log(collectGi == null
                ? $"[VisualShadow] {models} models, {pages.Count} tiles."
                : $"[RayGi] Collected {models} visible models.");
        }
        ClearTextures();
        if (collectGi != null) return;
        if (triangles == 0 || maskedTextures == 0) throw new InvalidDataException($"Empty optical bake: {triangles} triangles, {maskedTextures} alpha masks");
        Debug.Log($"[VisualShadow] {models} HD models, {missing} unresolved models, {triangles:N0} placed shadow triangles, {maskedTextures} alpha masks.");
        foreach (var key in pages.Keys.ToArray())
        {
            using var output = new NativeArray<byte>(Plane * 3, Allocator.TempJob);
            var page = pages[key];
            new PackJob { depth = page, dst = output }.Schedule(Cells * Cells, 128).Complete();
            page.Dispose();
            pages.Remove(key);
            // Projected rectangular bounds can touch tiles without covering any sample.
            var bytes = output.ToArray();
            if (Array.FindIndex(bytes, 0, Plane, b => b != 0) >= 0) packed.Add(key, bytes);
        }
        BakeDetail();
    }

    private void Draw(FlatSubMesh part, List<float4x4> instances, Action<FlatSubMesh, List<float4x4>, float> collectGi)
    {
        var mesh = part.Geometry;
        if (mesh?.positions == null || mesh.positions.Length == 0 || mesh.triangleIndices == null || mesh.triangleIndices.Length < 3 || part.Material == null) return;
        string name = part.Material.shaderName ?? "";
        if (!shaders.TryGetValue(name, out var state))
        {
            var material = new Material(MaterialResolver.ResolveShader(name));
            bool cutout = bool.TryParse(material.GetTag("GtaShadowAlpha", false), out var enabled) && enabled;
            state = (material.FindPass("ShadowCaster") >= 0, cutout
                ? (material.HasProperty("_Cutoff") ? material.GetFloat("_Cutoff") : 0.5f) : 0);
            UnityEngine.Object.DestroyImmediate(material);
            shaders.Add(name, state);
        }
        if (!state.casts) return;
        if (collectGi != null)
        {
            collectGi(part, instances, state.clip);
            return;
        }
        var alpha = state.clip > 0 ? ReadAlpha(part.Material.mainTex) : default;
        using var vertices = new NativeArray<Vector3>(mesh.positions, Allocator.TempJob);
        using var uv = mesh.textureCoordinates?.Length == mesh.positions.Length && alpha.size.x > 0
            ? new NativeArray<Vector2>(mesh.textureCoordinates, Allocator.TempJob) : new NativeArray<Vector2>(1, Allocator.TempJob);
        using var indices = new NativeArray<int>(mesh.triangleIndices, Allocator.TempJob);
        using var projected = new NativeArray<float3>(vertices.Length, Allocator.TempJob);
        using var bounds = new NativeArray<float4>(1, Allocator.TempJob);
        var stored = new SubMesh
        {
            offset = geometry.Position,
            vertices = vertices.Length,
            indices = indices.Length,
            uvs = uv.Length,
            alphaSize = alpha.size,
            cutoff = state.clip * 255
        };
        Write(vertices); Write(indices); Write(uv);
        if (alpha.size.x > 0)
        {
            if (!alphaOffsets.TryGetValue(part.Material.mainTex, out stored.alphaOffset))
            {
                stored.alphaOffset = geometry.Position;
                alphaOffsets.Add(part.Material.mainTex, stored.alphaOffset);
                Write(alpha.pixels);
            }
        }
        foreach (var matrix in instances)
        {
            var world = math.mul(matrix, part.LocalTransform.ToMatrix());
            new ProjectJob { vertices = vertices, world = world, slope = sunSlope, density = Samples, result = projected, bounds = bounds }.Run();
            var rect = bounds[0];
            int2 first = (int2)math.floor(rect.xy / Size), last = (int2)math.floor(rect.zw / Size);
            for (int z = first.y; z <= last.y; z++)
                for (int x = first.x; x <= last.x; x++)
                {
                    var key = new Vector2Int(x, z);
                    if (!draws.TryGetValue(key, out var list)) draws.Add(key, list = new());
                    list.Add(new DrawCall { mesh = stored, world = world });
                    if (!pages.TryGetValue(key, out var page)) pages.Add(key, page = new NativeArray<ushort>(Size * Size, Allocator.Persistent));
                    new RasterJob
                    {
                        projected = projected,
                        indices = indices,
                        uv = uv,
                        alpha = alpha.pixels.IsCreated ? alpha.pixels : opaque,
                        textureSize = alpha.size,
                        cutoff = state.clip * 255,
                        origin = new int2(x, z) * Size,
                        width = Size,
                        depth = page
                    }.Run();
                }
            triangles += indices.Length / 3;
        }
    }

    private Alpha ReadAlpha(RageUnityTexture texture)
    {
        if (texture?.textureFile == null) return default;
        if (masks.TryGetValue(texture, out var mask)) return mask;
        var file = texture.textureFile;
        if (file.TextureType != TextureType.L8)
        {
            int w = (int)file.GetWidth(0), h = (int)file.GetHeight(0);
            using var data = file.GetTextureDataNative(0, Allocator.TempJob);
            byte[] pixels = new byte[w * h];
            if (file.TextureType == TextureType.A8R8G8B8)
                for (int i = 0; i < pixels.Length; i++) pixels[i] = data[4 * i + 3];
            else
            {
                var colors = TextureDecoder.DecodeBlocks(data, w, h, file.TextureType);
                for (int i = 0; i < pixels.Length; i++) pixels[i] = colors[i].a;
            }
            if (Array.Exists(pixels, a => a < 255))
            {
                mask = new Alpha { pixels = new NativeArray<byte>(pixels, Allocator.Persistent), size = new int2(w, h) };
                maskedTextures++;
            }
        }
        masks.Add(texture, mask);
        return mask;
    }

    private void ClearTextures()
    {
        foreach (var mask in masks.Values) if (mask.pixels.IsCreated) mask.pixels.Dispose();
        masks.Clear();
        alphaOffsets.Clear();
        RageLib.Textures.Texture.ClearSharedModelTextures();
        MaterialResolver.TxdStore?.Evict(float.MaxValue, 0);
        foreach (var owner in textureOwners) owner.Dispose();
        textureOwners.Clear();
    }

    public void CopyTile(Vector2Int tile, byte[] target)
    {
        const int width = LightingBake.ShadowWidth;
        for (int z = 0; z < width; z++)
        {
            int dz = z == 0 ? -1 : z == width - 1 ? 1 : 0;
            int row = (z - 1 + Cells) % Cells;
            for (int dx = -1; dx <= 1; dx++)
            {
                if (!packed.TryGetValue(tile + new Vector2Int(dx, dz), out var src)) continue;
                int sx = dx < 0 ? Cells - 1 : 0, tx = dx < 0 ? 0 : dx > 0 ? width - 1 : 1;
                int length = dx == 0 ? Cells * 4 : 4;
                for (int plane = 0; plane < 3; plane++)
                    Buffer.BlockCopy(src, plane * Plane + 4 * (row * Cells + sx), target, plane * LightingBake.HeightBytes + 4 * (z * width + tx), length);
            }
        }
    }

    public bool ReachesSun(Vector3 position)
    {
        float2 q = (new float2(position.x, position.z) - position.y * sunSlope) * Samples;
        int2 key = (int2)math.floor(q / Size);
        if (!packed.TryGetValue(new Vector2Int(key.x, key.y), out var src)) return true;
        int2 pixel = (int2)math.floor(q) - key * Size, cell = pixel / Samples, sub = pixel % Samples;
        int offset = (cell.y * Cells + cell.x) * 4;
        bool high = (src[(1 + sub.y / 4) * Plane + offset + sub.y % 4] & (1 << sub.x)) != 0;
        int i = offset + (high ? 2 : 0);
        return LightingBake.DepthMin + (src[i] + 256 * src[i + 1]) * ((LightingBake.DepthMax - LightingBake.DepthMin) / 65535f) <= position.y + .16f;
    }

    public void Dispose()
    {
        ClearTextures();
        opaque.Dispose();
        geometry.Dispose();
        foreach (var page in pages.Values) page.Dispose();
        packed.Clear();
    }

    private void Write<T>(NativeArray<T> data) where T : unmanaged =>
        geometry.Write(MemoryMarshal.AsBytes(data.AsReadOnlySpan()));

    private void Read<T>(NativeArray<T> data) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(data.AsSpan());
        while (!bytes.IsEmpty)
        {
            int n = geometry.Read(bytes);
            if (n == 0) throw new EndOfStreamException("Incomplete shadow geometry cache");
            bytes = bytes.Slice(n);
        }
    }

    private void BakeDetail()
    {
        // Replay each tile's placements from the shared geometry file. Only one 8192-square
        // depth buffer is resident, regardless of the size of the imported map.
        const int width = Cells * Fine;
        int done = 0;
        foreach (var tile in packed.Keys.ToArray())
        {
            if (!Application.isBatchMode && EditorUtility.DisplayCancelableProgressBar("Bake shadow detail", $"Tile {tile}", (float)done / packed.Count))
                throw new OperationCanceledException("Map lighting bake cancelled.");
            using var depth = new NativeArray<ushort>(width * width, Allocator.Persistent);
            var list = draws[tile];
            for (int i = 0; i < list.Count;)
            {
                var src = list[i].mesh;
                using var v = new NativeArray<Vector3>(src.vertices, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
                using var idx = new NativeArray<int>(src.indices, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
                using var uv = new NativeArray<Vector2>(src.uvs, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
                using var alpha = new NativeArray<byte>(math.max(1, src.alphaSize.x * src.alphaSize.y), Allocator.TempJob);
                geometry.Position = src.offset;
                Read(v); Read(idx); Read(uv);
                if (src.alphaSize.x > 0) { geometry.Position = src.alphaOffset; Read(alpha); }
                using var projected = new NativeArray<float3>(src.vertices, Allocator.TempJob);
                using var bounds = new NativeArray<float4>(1, Allocator.TempJob);
                do
                {
                    new ProjectJob { vertices = v, world = list[i].world, slope = sunSlope, density = Fine, result = projected, bounds = bounds }.Run();
                    new RasterJob
                    {
                        projected = projected,
                        indices = idx,
                        uv = uv,
                        alpha = alpha,
                        textureSize = src.alphaSize,
                        cutoff = src.cutoff,
                        origin = new int2(tile.x, tile.y) * width,
                        width = width,
                        depth = depth
                    }.Run();
                } while (++i < list.Count && list[i].mesh == src);
            }
            draws.Remove(tile);
            using var coarse = new NativeArray<byte>(packed[tile], Allocator.TempJob);
            using var masks = new NativeArray<byte>(Cells * Cells * PatternBytes, Allocator.TempJob);
            using var enabled = new NativeArray<byte>(Cells * Cells, Allocator.TempJob);
            new DetailJob { depth = depth, coarse = coarse, masks = masks, enabled = enabled }.Schedule(Cells * Cells, 64).Complete();
            coarse.CopyTo(packed[tile]);
            var ids = new ushort[Cells * Cells];
            var dictionary = new Dictionary<Hash128, ushort>();
            using var unique = new MemoryStream();
            var scratch = new byte[PatternBytes];
            for (int i = 0; i < ids.Length; i++)
            {
                if (enabled[i] == 0) continue;
                NativeArray<byte>.Copy(masks, i * PatternBytes, scratch, 0, PatternBytes);
                var hash = Hash128.Compute(scratch);
                if (!dictionary.TryGetValue(hash, out ushort id))
                {
                    id = checked((ushort)(dictionary.Count + 1)); dictionary.Add(hash, id);
                    unique.Write(scratch, 0, PatternBytes);
                }
                ids[i] = id;
            }
            details.Add(tile, new DetailTile { ids = ids, masks = unique.ToArray() });
            if (++done % 32 == 0) Debug.Log($"[VisualShadow] Fine visibility {done}/{packed.Count} tiles.");
        }
    }

    public byte[] DetailData(Vector2Int tile, out int count)
    {
        // Pattern IDs are local to a tile. Bring each referenced neighbour pattern into this
        // tile's dictionary before copying its ID to the gutter.
        const int width = LightingBake.ShadowWidth;
        var ids = new byte[width * width * 2];
        var remap = new Dictionary<(Vector2Int, ushort), ushort>();
        using var payload = new MemoryStream();
        payload.Write(details[tile].masks, 0, details[tile].masks.Length);
        for (int z = 0; z < width; z++)
            for (int x = 0; x < width; x++)
            {
                var offset = new Vector2Int(x == 0 ? -1 : x == width - 1 ? 1 : 0, z == 0 ? -1 : z == width - 1 ? 1 : 0);
                var key = tile + offset;
                if (!details.TryGetValue(key, out var data)) continue;
                ushort id = data.ids[((z - 1 + Cells) % Cells) * Cells + (x - 1 + Cells) % Cells];
                if (id != 0 && offset != Vector2Int.zero)
                {
                    if (!remap.TryGetValue((key, id), out var local))
                    {
                        local = checked((ushort)(1 + payload.Length / PatternBytes));
                        remap.Add((key, id), local); payload.Write(data.masks, (id - 1) * PatternBytes, PatternBytes);
                    }
                    id = local;
                }
                int p = 2 * (z * width + x); ids[p] = (byte)id; ids[p + 1] = (byte)(id >> 8);
            }
        count = (int)payload.Length / PatternBytes;
        using var result = new MemoryStream();
        result.Write(ids, 0, ids.Length); payload.Position = 0; payload.CopyTo(result);
        return result.ToArray();
    }

    [BurstCompile(CompileSynchronously = true)]
    private struct ProjectJob : IJob
    {
        [ReadOnly] public NativeArray<Vector3> vertices;
        public float4x4 world;
        public float2 slope;
        public int density;
        public NativeArray<float3> result;
        public NativeArray<float4> bounds;
        public void Execute()
        {
            float2 lo = float.MaxValue, hi = float.MinValue;
            for (int i = 0; i < vertices.Length; i++)
            {
                float3 p = math.transform(world, (float3)vertices[i]);
                float2 q = (p.xz - p.y * slope) * density;
                result[i] = new float3(q, p.y);
                lo = math.min(lo, q); hi = math.max(hi, q);
            }
            bounds[0] = new float4(lo, hi);
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    private struct RasterJob : IJob
    {
        [ReadOnly] public NativeArray<float3> projected;
        [ReadOnly] public NativeArray<int> indices;
        [ReadOnly] public NativeArray<Vector2> uv;
        [ReadOnly] public NativeArray<byte> alpha;
        public int2 origin, textureSize;
        public int width;
        public float cutoff;
        public NativeArray<ushort> depth;
        private static float Cross(float2 a, float2 b) => a.x * b.y - a.y * b.x;
        private float SampleAlpha(float2 coord)
        {
            float2 p = math.frac(coord) * textureSize - .5f;
            int2 ij = (int2)math.floor(p);
            int2 a = (ij + textureSize) % textureSize, b = (a + 1) % textureSize;
            float2 f = math.frac(p);
            return math.lerp(math.lerp(alpha[a.y * textureSize.x + a.x], alpha[a.y * textureSize.x + b.x], f.x),
                math.lerp(alpha[b.y * textureSize.x + a.x], alpha[b.y * textureSize.x + b.x], f.x), f.y);
        }
        public void Execute()
        {
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                int ia = indices[t], ib = indices[t + 1], ic = indices[t + 2];
                var a = projected[ia]; var e = projected[ib] - a; var g = projected[ic] - a;
                float area = Cross(e.xy, g.xy);
                if (math.abs(area) < .00001f) continue;
                int2 lo = math.max(0, (int2)math.ceil(a.xy + math.min(0, math.min(e.xy, g.xy)) - .5f) - origin);
                int2 hi = math.min(width - 1, (int2)math.floor(a.xy + math.max(0, math.max(e.xy, g.xy)) - .5f) - origin);
                if (math.any(lo > hi)) continue;
                float2 ua = 0, ue = 0, ug = 0;
                if (textureSize.x > 0 && uv.Length > 1) { ua = uv[ia]; ue = (float2)uv[ib] - ua; ug = (float2)uv[ic] - ua; }
                float inv = 1f / area;
                for (int y = lo.y; y <= hi.y; y++)
                    for (int x = lo.x; x <= hi.x; x++)
                    {
                        float2 d = (float2)(new int2(x, y) + origin) + .5f - a.xy;
                        float w1 = Cross(d, g.xy) * inv, w2 = Cross(e.xy, d) * inv;
                        if (w1 < 0 || w2 < 0 || w1 + w2 > 1) continue;
                        float h = a.z + w1 * e.z + w2 * g.z;
                        ushort code = (ushort)math.clamp(math.round((h - LightingBake.DepthMin) * (65535f / (LightingBake.DepthMax - LightingBake.DepthMin))), 1, 65535);
                        int i = y * width + x;
                        if (code <= depth[i] || (textureSize.x > 0 && SampleAlpha(ua + w1 * ue + w2 * ug) < cutoff)) continue;
                        depth[i] = code;
                    }
            }
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    private struct DetailJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<ushort> depth;
        [NativeDisableParallelForRestriction] public NativeArray<byte> coarse, masks;
        public NativeArray<byte> enabled;
        public void Execute(int index)
        {
            const int width = Cells * Fine;
            int origin = (index / Cells * width + index % Cells) * Fine;
            int lo = 65535, hi = 0;
            for (int z = 0; z < Fine; z++)
                for (int x = 0; x < Fine; x++)
                {
                    int h = depth[origin + z * width + x];
                    lo = math.min(lo, h); hi = math.max(hi, h);
                }
            if (hi - lo < 40) return;
            int split = (lo + hi) / 2, upper = hi, transitions = 0, different = 0;
            uint last = 0;
            for (int z = 0; z < Fine; z++)
            {
                uint bits = 0;
                int previousMask = coarse[(1 + z / 16) * Plane + index * 4 + (z / 4) % 4];
                for (int x = 0; x < Fine; x++)
                {
                    int h = depth[origin + z * width + x];
                    int high = h > split ? 1 : 0;
                    if (high != 0) { bits |= 1u << x; upper = math.min(upper, h); }
                    different += high ^ ((previousMask >> (x / 4)) & 1);
                }
                transitions += math.countbits((bits ^ (bits >> 1)) & 0x7fffffffu);
                if (z > 0) transitions += math.countbits(bits ^ last);
                last = bits;
                int row = index * PatternBytes + z * 4;
                masks[row] = (byte)bits; masks[row + 1] = (byte)(bits >> 8);
                masks[row + 2] = (byte)(bits >> 16); masks[row + 3] = (byte)(bits >> 24);
            }
            // A single smooth edge is already represented by the regular atlas. Keep the fine
            // visibility for silhouettes and openings whose location or frequency it cannot resolve.
            if (transitions < 56 && different < 144) return;
            enabled[index] = 1;
            int o = index * 4;
            coarse[o] = (byte)lo; coarse[o + 1] = (byte)(lo >> 8);
            coarse[o + 2] = (byte)upper; coarse[o + 3] = (byte)(upper >> 8);
            for (int z = 0; z < Samples; z++)
            {
                int row = 0;
                for (int x = 0; x < Samples; x++)
                {
                    int high = 0;
                    for (int dy = 0; dy < 4; dy++)
                        for (int dx = 0; dx < 4; dx++)
                            high += depth[origin + (4 * z + dy) * width + 4 * x + dx] > split ? 1 : 0;
                    if (high >= 8) row |= 1 << x;
                }
                coarse[(1 + z / 4) * Plane + o + z % 4] = (byte)row;
            }
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    private struct PackJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<ushort> depth;
        [NativeDisableParallelForRestriction] public NativeArray<byte> dst;
        public void Execute(int index)
        {
            int origin = (index / Cells * Size + index % Cells) * Samples;
            int lo = 65535, hi = 0;
            for (int z = 0; z < Samples; z++)
                for (int x = 0; x < Samples; x++)
                {
                    int h = depth[origin + z * Size + x]; lo = math.min(lo, h); hi = math.max(hi, h);
                }
            int o = index * 4;
            // Represent continuous surfaces conservatively, without making slopes shadow themselves.
            int upper = lo;
            if (hi - lo > 12)
            {
                int midpoint = (lo + hi) / 2;
                upper = hi;
                for (int z = 0; z < Samples; z++)
                {
                    int bits = 0;
                    for (int x = 0; x < Samples; x++)
                    {
                        int h = depth[origin + z * Size + x];
                        if (h <= midpoint) continue;
                        bits |= 1 << x; upper = math.min(upper, h);
                    }
                    dst[(1 + z / 4) * Plane + o + z % 4] = (byte)bits;
                }
            }
            dst[o] = (byte)lo; dst[o + 1] = (byte)(lo >> 8);
            dst[o + 2] = (byte)upper; dst[o + 3] = (byte)(upper >> 8);
        }
    }
}
