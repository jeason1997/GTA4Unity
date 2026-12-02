using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using UnityEngine;

namespace IVUnity.ECS
{
    // Tiles are aligned to the sun projection, so every storey can receive its own shadow.
    [Serializable]
    public sealed class LightingBake
    {
        // Tile payload: two heights, 8 x 8 visibility, probes, pattern IDs, then a
        // variable number of 32 x 32 masks. ID zero uses the regular visibility grid.
        public const string Folder = "GTAIVLighting";
        public const int Version = 3, TileSize = 256, ShadowCells = 256, ShadowSamples = 8, FineSamples = 32, ProbeCells = 32, Layers = 25;
        public const int ShadowWidth = ShadowCells + 2, ProbeWidth = ProbeCells + 1;
        public const int HeightBytes = ShadowWidth * ShadowWidth * 4;
        public const int ShadowBytes = HeightBytes * 3, ProbeBytes = ProbeWidth * ProbeWidth * Layers * 2;
        public const int IdBytes = ShadowWidth * ShadowWidth * 2, PatternBytes = FineSamples * FineSamples / 8;
        public const int PatternsPerRow = 32;
        public const float DepthMin = -128, DepthMax = 896;
        public int version;
        public int maxPatterns;
        public Vector3 sun;
        public Vector2Int[] tiles;

        public static float ProbeHeight(int layer)
        {
            int k = Mathf.Max(0, layer - 16);
            return layer <= 16 ? -16 + 4 * layer : 48 + 6 * k * (k + 1);
        }

        public static string TileName(Vector2Int tile) => $"t{tile.x}_{tile.y}";
        public static Vector2 Project(Vector3 p, Vector3 sun) =>
            new Vector2(p.x - p.y * sun.x / sun.y, p.z - p.y * sun.z / sun.y);
    }

    public sealed class MapBakedLighting : IDisposable
    {
        private const int Slots = 9;
        private static readonly int EnabledId = Shader.PropertyToID("_GTA_BakeEnabled");
        private static readonly int SunId = Shader.PropertyToID("_GTA_BakeSun");
        private static readonly int FocusId = Shader.PropertyToID("_GTA_BakeFocus");
        private static readonly int TilesId = Shader.PropertyToID("_GTA_BakeTiles");
        private static readonly int DepthId = Shader.PropertyToID("_GTA_BakeDepth");
        private static readonly int MaskId = Shader.PropertyToID("_GTA_BakeMask");
        private static readonly int IdsId = Shader.PropertyToID("_GTA_BakeIds");
        private static readonly int FineId = Shader.PropertyToID("_GTA_BakeFine");
        private static readonly int GiEnabledId = Shader.PropertyToID("_GTA_RayGiEnabled");
        private static readonly int GiProbesId = Shader.PropertyToID("_GTA_RayGiProbes");
        private static readonly int GiSunColorId = Shader.PropertyToID("_GTA_RayGiSunColor");
        private static readonly int ProbesId = Shader.PropertyToID("_GTA_BakeProbes");
        private static readonly Vector2Int[] Neighbours = { Vector2Int.zero, Vector2Int.left, Vector2Int.right,
            Vector2Int.down, Vector2Int.up, new(-1,-1), new(1,-1), new(-1,1), new(1,1) };
        private static LightingBake manifest;
        private static HashSet<Vector2Int> coverage;
        private static bool checkedManifest, checkedGiManifest;
        private static RayTracedGiBake giManifest;
        private bool rayGi;
        private Texture2DArray giProbes;
        private byte[] giPixels;
        private readonly Vector4[] slots = new Vector4[Slots];
        private readonly HashSet<Vector2Int> failed = new HashSet<Vector2Int>();
        private Texture2DArray depth, mask, probes, ids, fine, fineUpload;
        private byte[] pixels, patterns;
        private ResourceRequest pending;
        private Vector2Int requested;

        public static bool Available
        {
            get
            {
                if (checkedManifest) return manifest != null;
                checkedManifest = true;
                if (!SystemInfo.supports2DArrayTextures || !SystemInfo.SupportsTextureFormat(TextureFormat.RG16)) return false;
                var asset = Resources.Load<TextAsset>(LightingBake.Folder + "/index");
                if (asset == null) return false;
                var data = JsonUtility.FromJson<LightingBake>(asset.text);
                Resources.UnloadAsset(asset);
                if (data == null || data.version != LightingBake.Version || data.maxPatterns < 0 || data.maxPatterns > ushort.MaxValue ||
                    data.sun.y < 0.1f || data.tiles == null || data.tiles.Length == 0) return false;
                coverage = new HashSet<Vector2Int>(data.tiles);
                manifest = data;
                return true;
            }
        }

        public static bool RayGiAvailable
        {
            get
            {
                if (checkedGiManifest) return giManifest != null;
                checkedGiManifest = true;
                if (!Available || SystemInfo.maxTextureSize < RayTracedGiBake.Height) return false;
                var asset = Resources.Load<TextAsset>(RayTracedGiBake.Folder + "/index");
                if (asset == null) return false;
                var data = JsonUtility.FromJson<RayTracedGiBake>(asset.text);
                Resources.UnloadAsset(asset);
                if (data == null || !data.Matches(manifest)) return false;
                giManifest = data;
                return true;
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            checkedManifest = checkedGiManifest = false;
            giManifest = null;
            Shader.SetGlobalFloat(GiEnabledId, 0);
            manifest = null;
            coverage = null;
            Shader.SetGlobalFloat(EnabledId, 0);
        }

        public void SetMode(int mode)
        {
            bool useGi = mode == 2;
            bool enabled = useGi ? RayGiAvailable : mode == 1 && Available;
            if (depth != null && enabled && rayGi == useGi) return;
            if (depth != null) Dispose();
            if (!enabled) return;
            rayGi = useGi;
            if (rayGi)
            {
                giProbes = MakeArray(RayTracedGiBake.Width, RayTracedGiBake.Height, TextureFormat.RGBA32, FilterMode.Bilinear);
                giPixels = new byte[RayTracedGiBake.TileBytes];
                Shader.SetGlobalTexture(GiProbesId, giProbes);
                var c = giManifest.sunColor;
                Shader.SetGlobalVector(GiSunColorId, new Vector4(c.r, c.g, c.b, 0));
                Shader.SetGlobalFloat(GiEnabledId, 1);
            }
            depth = MakeArray(LightingBake.ShadowWidth, LightingBake.ShadowWidth, TextureFormat.RGBA32, FilterMode.Point);
            mask = MakeArray(LightingBake.ShadowWidth, LightingBake.ShadowWidth * 2, TextureFormat.RGBA32, FilterMode.Point);
            probes = MakeArray(LightingBake.ProbeWidth, LightingBake.ProbeWidth * LightingBake.Layers, TextureFormat.RG16, FilterMode.Bilinear);
            ids = MakeArray(LightingBake.ShadowWidth, LightingBake.ShadowWidth, TextureFormat.RG16, FilterMode.Point);
            int rows = Mathf.Max(1,(manifest.maxPatterns+LightingBake.PatternsPerRow-1)/LightingBake.PatternsPerRow);
            int width = LightingBake.FineSamples*LightingBake.PatternsPerRow;
            fine = MakeArray(width,rows,TextureFormat.RGBA32,FilterMode.Point);
            if ((SystemInfo.copyTextureSupport & UnityEngine.Rendering.CopyTextureSupport.Basic) != 0)
            {
                fine.Apply(false,true);
                fineUpload = MakeArray(width,rows,TextureFormat.RGBA32,FilterMode.Point,1);
            }
            pixels = new byte[LightingBake.ShadowBytes + LightingBake.ProbeBytes + LightingBake.IdBytes];
            patterns = new byte[rows*width*4];
            Shader.SetGlobalTexture(DepthId, depth);
            Shader.SetGlobalTexture(MaskId, mask);
            Shader.SetGlobalTexture(IdsId, ids);
            Shader.SetGlobalTexture(FineId, fine);
            Shader.SetGlobalTexture(ProbesId, probes);
            Shader.SetGlobalVector(SunId, manifest.sun);
            Shader.SetGlobalVectorArray(TilesId, slots);
            Shader.SetGlobalFloat(EnabledId, 1);
        }

        private static Texture2DArray MakeArray(int width, int height, TextureFormat format, FilterMode filter, int slices = Slots) =>
            new Texture2DArray(width, height, slices, format, false, true)
            { filterMode = filter, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };

        private static int Slot(Vector2Int t) => (t.x % 3 + 3) % 3 + 3 * ((t.y % 3 + 3) % 3);

        public void Update(Vector3 position)
        {
            if (depth == null) return;
            Vector2 focus = LightingBake.Project(position, manifest.sun);
            Shader.SetGlobalVector(FocusId, new Vector4(focus.x, focus.y, 0, 0));
            var centre = Vector2Int.FloorToInt(focus / LightingBake.TileSize);
            if (pending != null)
            {
                if (!pending.isDone) return;
                var tile = pending.asset as TextAsset;
                pending = null;
                try
                {
                    if (tile == null) throw new InvalidDataException("Missing lighting tile");
                    if (Mathf.Abs(requested.x - centre.x) <= 1 && Mathf.Abs(requested.y - centre.y) <= 1)
                        Upload(requested, tile);
                }
                catch (Exception e)
                {
                    failed.Add(requested);
                    Debug.LogWarning($"[BakedLighting] Tile {requested}: {e.Message}");
                }
                finally { if (tile != null) Resources.UnloadAsset(tile); }
            }
            foreach (var offset in Neighbours)
            {
                var target = centre + offset;
                var current = slots[Slot(target)];
                if (current.z > 0 && current.x == target.x && current.y == target.y) continue;
                if (!coverage.Contains(target) || failed.Contains(target)) continue;
                requested = target;
                pending = Resources.LoadAsync<TextAsset>(LightingBake.Folder + "/" + LightingBake.TileName(target));
                pending.completed += ReleaseIfDisabled;
                return;
            }
        }

        private void Upload(Vector2Int tile, TextAsset asset)
        {
            using var input = new DeflateStream(new MemoryStream(asset.bytes, false), CompressionMode.Decompress);
            for (int offset = 0; offset < pixels.Length;)
            {
                int n = input.Read(pixels, offset, pixels.Length - offset);
                if (n == 0) throw new EndOfStreamException();
                offset += n;
            }
            int size = 0;
            while (size < patterns.Length)
            {
                int n = input.Read(patterns,size,patterns.Length-size);
                if (n == 0) break;
                size += n;
            }
            if (size % LightingBake.PatternBytes != 0 || size/LightingBake.PatternBytes > manifest.maxPatterns || input.ReadByte() != -1)
                throw new InvalidDataException("Invalid fine shadow atlas");
            int count = size / LightingBake.PatternBytes;
            for (int i = LightingBake.ShadowBytes+LightingBake.ProbeBytes; i < pixels.Length; i += 2)
                if (pixels[i]+256*pixels[i+1] > count) throw new InvalidDataException("Missing fine shadow pattern");
            int slot = Slot(tile);
            if (rayGi) UploadGi(tile, slot);
            depth.SetPixelData(pixels, 0, slot);
            mask.SetPixelData(pixels, 0, slot, LightingBake.HeightBytes);
            probes.SetPixelData(pixels, 0, slot, LightingBake.ShadowBytes);
            ids.SetPixelData(pixels,0,slot,LightingBake.ShadowBytes+LightingBake.ProbeBytes);
            if (size > 0)
            {
                if (fineUpload != null)
                {
                    fineUpload.SetPixelData(patterns,0,0);
                    fineUpload.Apply(false,false);
                    int rows = (size+fine.width*4-1)/(fine.width*4);
                    Graphics.CopyTexture(fineUpload,0,0,0,0,fine.width,rows,fine,slot,0,0,0);
                }
                else
                {
                    fine.SetPixelData(patterns,0,slot);
                    fine.Apply(false,false);
                }
            }
            depth.Apply(false, false);
            mask.Apply(false, false);
            probes.Apply(false, false);
            ids.Apply(false,false);
            slots[slot] = new Vector4(tile.x, tile.y, 1, 0);
            Shader.SetGlobalVectorArray(TilesId, slots);
        }

        private void UploadGi(Vector2Int tile, int slot)
        {
            var asset = Resources.Load<TextAsset>(RayTracedGiBake.Folder + "/" + LightingBake.TileName(tile));
            if (asset == null) throw new InvalidDataException("Missing ray-traced GI tile");
            try
            {
                using var input = new DeflateStream(new MemoryStream(asset.bytes, false), CompressionMode.Decompress);
                for (int offset = 0; offset < giPixels.Length;)
                {
                    int n = input.Read(giPixels, offset, giPixels.Length - offset);
                    if (n == 0) throw new EndOfStreamException();
                    offset += n;
                }
                if (input.ReadByte() != -1) throw new InvalidDataException("Invalid ray-traced GI tile length");
                giProbes.SetPixelData(giPixels, 0, slot);
                giProbes.Apply(false, false);
            }
            finally { Resources.UnloadAsset(asset); }
        }

        private void ReleaseIfDisabled(AsyncOperation request)
        {
            if (depth != null || pending != request) return;
            if (pending.asset != null) Resources.UnloadAsset(pending.asset);
            pending = null;
        }

        public void Dispose()
        {
            Shader.SetGlobalFloat(GiEnabledId, 0);
            Shader.SetGlobalTexture(GiProbesId, null);
            UnityEngine.Object.Destroy(giProbes);
            giProbes = null;
            giPixels = null;
            rayGi = false;
            Shader.SetGlobalFloat(EnabledId, 0);
            Shader.SetGlobalTexture(DepthId, null);
            Shader.SetGlobalTexture(MaskId, null);
            Shader.SetGlobalTexture(IdsId, null);
            Shader.SetGlobalTexture(FineId, null);
            Shader.SetGlobalTexture(ProbesId, null);
            UnityEngine.Object.Destroy(depth);
            UnityEngine.Object.Destroy(mask);
            UnityEngine.Object.Destroy(ids);
            UnityEngine.Object.Destroy(fine);
            UnityEngine.Object.Destroy(fineUpload);
            UnityEngine.Object.Destroy(probes);
            depth = mask = probes = ids = fine = fineUpload = null;
            pixels = patterns = null;
            Array.Clear(slots, 0, slots.Length);
            failed.Clear();
            if (pending != null && pending.isDone) ReleaseIfDisabled(pending);
        }
    }
}
