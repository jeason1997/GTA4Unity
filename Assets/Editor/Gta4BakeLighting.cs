using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using IVUnity.ECS;
using IVUnity.Resolver;
using RageLib.Collision;
using Unity.Collections;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using RageFile = RageLib.FileSystem.Common.File;
using Object = UnityEngine.Object;

public static class Gta4BakeLighting
{
    private const string MapScene = "Assets/Scenes/ECSMain.unity";
    private const float ProbeReach = 88f;
    private const int SkyRays = 16, GroundRays = 8;
    private static readonly QueryParameters Queries = new QueryParameters(1 << 31, false, QueryTriggerInteraction.Ignore, true);

    [MenuItem("Tools/GTA IV/Bake Map Lighting")]
    public static void Bake() => RunBake(false);

    [MenuItem("Tools/GTA IV/Bake Ray-Traced GI")]
    public static void BakeRayTracedGi() => RunBake(true);

    private static async void RunBake(bool rayTracedGi)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode) throw new InvalidOperationException("Bake map lighting in Edit Mode.");
        EditorApplication.LockReloadAssemblies();
        int exitCode = 0;
        try
        {
            GameSettings.Initialize();
            string root = Path.Combine(Application.streamingAssetsPath, MapResourcePack.Folder);
            var fs = new RageLib.FileSystem.RealFileSystem();
            fs.Open(root);
            var loader = new GTADatLoader(root, fs);
            await loader.LoadGameFiles(() => {}, packed: true);
            MaterialResolver.Configure(loader);
            if (rayTracedGi) Gta4RayTracedGiBake.Bake(loader, ReadSun(out var color), color);
            else BakeMap(loader);
        }
        catch (Exception e) { Debug.LogException(e); exitCode = 1; }
        finally
        {
            MaterialResolver.Reset();
            EditorApplication.UnlockReloadAssemblies();
            if (Application.isBatchMode) EditorApplication.Exit(exitCode);
        }
    }

    private static void BakeMap(GTADatLoader loader)
    {
        Vector3 sun = ReadSun(out _);
        string library = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Library");
        string staging = Directory.CreateDirectory(Path.Combine(library, "MapLighting-" + Guid.NewGuid().ToString("N"))).FullName;
        var scene = EditorSceneManager.NewPreviewScene();
        var meshes = new List<Mesh>();
        try
        {
            using var visual = new Gta4VisualShadowBake(sun);
            visual.Rasterize(loader);
            var heights = new Dictionary<Vector2Int, float>();
            int triangles = 0;
            foreach (var entry in loader.gameFiles.Where(p => p.Key.EndsWith(".wbn", StringComparison.OrdinalIgnoreCase)))
                triangles += AddGeometry(entry.Value, scene, sun, meshes, heights);
            if (triangles == 0) throw new InvalidDataException("The imported map contains no static world surfaces.");
            UnityEngine.Physics.SyncTransforms();
            var physics = scene.GetPhysicsScene();
            Debug.Log($"[BakedLighting] Tracing indirect light against {triangles:N0} collision triangles, sun {sun:F4}.");
            var tiles = new List<Vector2Int>();
            using var batch = new Rays(physics);
            int visited = 0, maxPatterns = 0;
            var covered = visual.Tiles.OrderBy(t => t.y).ThenBy(t => t.x).ToArray();
            foreach (var tile in covered)
            {
                if (!Application.isBatchMode && EditorUtility.DisplayCancelableProgressBar("Bake map lighting", $"Tile {tile}", (float)visited / covered.Length))
                    throw new OperationCanceledException("Map lighting bake cancelled.");
                var pixels = new byte[LightingBake.ShadowBytes + LightingBake.ProbeBytes];
                visual.CopyTile(tile, pixels);
                // Include buildings in adjacent tiles when deciding how high skylight can be occluded.
                float ceiling = heights.TryGetValue(tile, out var top) ? top : LightingBake.DepthMax;
                for (int dz = -1; dz <= 1; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                        if (heights.TryGetValue(tile + new Vector2Int(dx,dz), out var y)) ceiling = Mathf.Max(ceiling, y);
                BakeProbes(tile, sun, ceiling, batch, pixels, visual);
                using var file = File.Create(Path.Combine(staging, LightingBake.TileName(tile) + ".bytes"));
                using var output = new DeflateStream(file, System.IO.Compression.CompressionLevel.Optimal);
                output.Write(pixels, 0, pixels.Length);
                byte[] detail = visual.DetailData(tile, out int patterns);
                output.Write(detail,0,detail.Length);
                maxPatterns = Mathf.Max(maxPatterns, patterns);
                tiles.Add(tile);
                if (++visited % 50 == 0) Debug.Log($"[BakedLighting] {visited}/{covered.Length} tiles traced.");
            }
            if (tiles.Count == 0) throw new InvalidDataException("No visible geometry cast a shadow.");
            File.WriteAllText(Path.Combine(staging, "index.json"), JsonUtility.ToJson(new LightingBake
            { version = LightingBake.Version, maxPatterns = maxPatterns, sun = sun, tiles = tiles.ToArray() }));
            string target = Path.Combine(Application.dataPath, "Resources", LightingBake.Folder);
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
            Debug.Log($"[BakedLighting] BAKE COMPLETE: {tiles.Count} tiles, {triangles} indirect triangles, at most {maxPatterns} fine patterns per tile.");
        }
        finally
        {
            EditorUtility.ClearProgressBar();
            EditorSceneManager.ClosePreviewScene(scene);
            foreach (var mesh in meshes) Object.DestroyImmediate(mesh);
        }
    }

    private static Vector3 ReadSun(out Color color)
    {
        Scene map = SceneManager.GetSceneByPath(MapScene);
        bool opened = !map.isLoaded;
        if (opened) map = EditorSceneManager.OpenScene(MapScene, OpenSceneMode.Additive);
        try
        {
            var light = map.GetRootGameObjects().SelectMany(o => o.GetComponentsInChildren<Light>())
                .First(l => l.type == LightType.Directional && l.enabled);
            color = (QualitySettings.activeColorSpace == ColorSpace.Linear ? light.color.linear : light.color) * light.intensity;
            Vector3 sun = -light.transform.forward;
            if (sun.y < 0.1f) throw new InvalidDataException("Map lighting needs a directional light above the horizon.");
            return sun;
        }
        finally { if (opened) EditorSceneManager.CloseScene(map, true); }
    }

    private static int AddGeometry(RageFile file, Scene scene, Vector3 sun, List<Mesh> meshes, Dictionary<Vector2Int,float> heights)
    {
        var source = new CollisionFile();
        using (var input = new MemoryStream(file.GetData())) source.Open(input);
        int count = 0;
        foreach (var part in source.Geometries)
        {
            var verts = part.Vertices;
            if (verts == null || verts.Length < 3 || part.Polygons == null) continue;
            var indices = new List<int>(part.Polygons.Length * 3);
            foreach (var polygon in part.Polygons)
            {
                int a = polygon.GetVertexIndex(0), b = polygon.GetVertexIndex(1), c = polygon.GetVertexIndex(2);
                if (a >= verts.Length || b >= verts.Length || c >= verts.Length || a == b || a == c || b == c) continue;
                indices.Add(a); indices.Add(c); indices.Add(b);
                if (!polygon.IsQuad) continue;
                int d = polygon.GetVertexIndex(3);
                if (d >= verts.Length || d == a || d == b || d == c) continue;
                indices.Add(a); indices.Add(d); indices.Add(c);
            }
            if (indices.Count == 0) continue;
            var mesh = new Mesh { indexFormat = IndexFormat.UInt32 };
            meshes.Add(mesh);
            mesh.vertices = verts;
            mesh.SetTriangles(indices, 0);
            var obj = new GameObject(file.Name) { layer = 31 };
            SceneManager.MoveGameObjectToScene(obj, scene);
            obj.AddComponent<MeshCollider>().sharedMesh = mesh;
            count += indices.Count / 3;
            var bounds = mesh.bounds;
            var lo = new Vector2(float.MaxValue, float.MaxValue);
            var hi = new Vector2(float.MinValue, float.MinValue);
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3((i&1)==0 ? bounds.min.x : bounds.max.x, (i&2)==0 ? bounds.min.y : bounds.max.y,
                    (i&4)==0 ? bounds.min.z : bounds.max.z);
                Vector2 q = LightingBake.Project(corner, sun) / LightingBake.TileSize;
                lo = Vector2.Min(lo, q); hi = Vector2.Max(hi, q);
            }
            var first = Vector2Int.FloorToInt(lo);
            var last = Vector2Int.FloorToInt(hi);
            for (int z = first.y; z <= last.y; z++)
                for (int x = first.x; x <= last.x; x++)
                {
                    var key = new Vector2Int(x,z);
                    if (!heights.TryGetValue(key, out var old) || old < bounds.max.y) heights[key] = bounds.max.y;
                }
        }
        return count;
    }

    // Batch queries run in native worker jobs. Keep the same allocation for every tile.
    private sealed class Rays : IDisposable
    {
        private NativeArray<RaycastCommand> commands;
        internal NativeArray<RaycastHit> hits;
        private readonly PhysicsScene scene;
        public Rays(PhysicsScene scene)
        {
            this.scene = scene;
            int n = LightingBake.ProbeWidth * LightingBake.ProbeWidth * (SkyRays + GroundRays);
            commands = new NativeArray<RaycastCommand>(n, Allocator.Persistent);
            hits = new NativeArray<RaycastHit>(n, Allocator.Persistent);
        }
        public void Set(int i, Vector3 start, Vector3 dir, float distance) =>
            commands[i] = new RaycastCommand(scene, start, dir, Queries, distance);
        public void Trace(int n)
        {
            if (n != 0) RaycastCommand.ScheduleBatch(commands.GetSubArray(0,n), hits.GetSubArray(0,n), 64, 1, default).Complete();
        }
        public void Dispose() { commands.Dispose(); hits.Dispose(); }
    }

    private static Vector3 At(Vector2Int tile, float x, float z, float y, Vector3 sun) =>
        new Vector3(tile.x * LightingBake.TileSize + x + y * sun.x / sun.y, y, tile.y * LightingBake.TileSize + z + y * sun.z / sun.y);

    private static Vector3[] Directions()
    {
        var dirs = new Vector3[SkyRays+GroundRays];
        for (int i = 0; i < dirs.Length; i++)
        {
            float y = i < SkyRays ? (i+.5f)/SkyRays : -(i-SkyRays+.5f)/GroundRays;
            float angle = i * 2.39996323f;
            float radius = Mathf.Sqrt(1-y*y);
            dirs[i] = new Vector3(radius*Mathf.Cos(angle), y, radius*Mathf.Sin(angle));
        }
        return dirs;
    }

    private static void BakeProbes(Vector2Int tile, Vector3 sun, float ceiling, Rays batch, byte[] pixels, Gta4VisualShadowBake visual)
    {
        const int width = LightingBake.ProbeWidth, count = width*width;
        const float step = (float)LightingBake.TileSize / LightingBake.ProbeCells;
        var dirs = Directions();
        var weights = new float[count*dirs.Length];
        var probeIndices = new int[weights.Length];
        var sky = new float[count];
        var bounce = new float[count];
        for (int layer = 0; layer < LightingBake.Layers; layer++)
        {
            float h = LightingBake.ProbeHeight(layer);
            bool openSky = h > ceiling + ProbeReach;
            if (!openSky)
            {
                Array.Clear(sky,0,count); Array.Clear(bounce,0,count);
                for (int i = 0; i < count; i++)
                {
                    var p = At(tile,(i%width)*step,(i/width)*step,h,sun);
                    for (int d = 0; d < dirs.Length; d++) batch.Set(i*dirs.Length+d, p, dirs[d], ProbeReach);
                }
                batch.Trace(count*dirs.Length);
                int secondary = 0;
                for (int i = 0; i < count*dirs.Length; i++)
                {
                    var hit = batch.hits[i];
                    int d = i % dirs.Length, probe = i / dirs.Length;
                    if (hit.colliderInstanceID == 0)
                    {
                        if (d < SkyRays) sky[probe] += 1f/SkyRays;
                        continue;
                    }
                    Vector3 normal = hit.normal;
                    if (Vector3.Dot(normal,dirs[d]) > 0) normal = -normal;
                    float reflectance = .32f * .5f / (d < SkyRays ? SkyRays : GroundRays);
                    Vector3 surface = hit.point + normal*.14f;
                    float incident = Mathf.Max(0, Vector3.Dot(normal, sun));
                    if (incident > 0 && visual.ReachesSun(surface)) bounce[probe] += reflectance*incident;
                    // A cosine-weighted sample on the hit surface accounts for reflected skylight
                    // even when both the receiver and hit surface are in direct sun shadow.
                    Vector3 tangent = Vector3.Cross(Mathf.Abs(normal.y) < .9f ? Vector3.up : Vector3.right, normal).normalized;
                    float r = Mathf.Sqrt((d+.5f)/dirs.Length), phi = 2.39996323f*(d+layer);
                    Vector3 outgoing = normal*Mathf.Sqrt(1-r*r) + r*(tangent*Mathf.Cos(phi)+Vector3.Cross(normal,tangent)*Mathf.Sin(phi));
                    if (outgoing.y <= 0) continue;
                    weights[secondary] = reflectance;
                    probeIndices[secondary] = probe;
                    batch.Set(secondary++, surface, outgoing, ProbeReach);
                }
                batch.Trace(secondary);
                for (int i = 0; i < secondary; i++)
                    if (batch.hits[i].colliderInstanceID == 0) sky[probeIndices[i]] += weights[i];
            }
            for (int i = 0; i < count; i++)
            {
                int pixel = LightingBake.ShadowBytes + (layer*count+i)*2;
                pixels[pixel] = openSky ? (byte)255 : (byte)Mathf.RoundToInt(Mathf.Clamp01(sky[i])*255f);
                pixels[pixel+1] = openSky ? (byte)0 : (byte)Mathf.RoundToInt(Mathf.Clamp01(bounce[i])*255f);
            }
        }
    }
}
