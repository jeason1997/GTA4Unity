#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using UnityEngine;
using UnityEngine.Rendering;
using IVUnity.ECS;
using UnityEngine.Rendering.HighDefinition;

namespace IVUnity
{
    internal sealed class HdrpWaterSurface : MonoBehaviour
    {
        internal static HdrpWaterSurface Active { get; private set; }
        internal Mesh Mesh { get; private set; }
        internal Material Material => material;
        internal (float Depth, Material Material)[] DepthLayers { get; private set; }

        private Material material;
        private Texture2D swellNormals;
        private Texture2D rippleNormals;
        private MeshRenderer[] rasterDepthRenderers;
        private bool rasterDepthEnabled;

        public void Initialize(MeshRenderer surface)
        {
            material = new Material(Resources.Load<Material>("PcLighting/MapLit")) { name = "Map water HDRP" };
            swellNormals = CreateWaveNormals(false);
            rippleNormals = CreateWaveNormals(true);
            material.SetColor("_BaseColor", new Color(.09f, .20f, .24f, .88f));
            material.SetFloat("_SurfaceType", 1);
            material.SetFloat("_TransparentSortPriority", -1);
            material.SetFloat("_Smoothness", .88f);
            material.SetFloat("_NormalScale", .66f);
            material.SetTexture("_NormalMap", swellNormals);
            material.SetTextureScale("_BaseColorMap", new Vector2(.13f, .18f));
            material.SetTexture("_DetailMap", rippleNormals);
            material.SetTextureScale("_DetailMap", new Vector2(6.73f, 5.41f));
            material.SetFloat("_DetailNormalScale", .52f);
            material.SetFloat("_DetailAlbedoScale", 0f);
            material.SetFloat("_DetailSmoothnessScale", 0f);
            material.SetFloat("_ReceivesSSRTransparent", 1f);
            material.SetFloat("_TransparentDepthPrepassEnable", 1f);
            HDMaterial.ValidateMaterial(material);
            surface.sharedMaterial = material;
            Mesh = surface.GetComponent<MeshFilter>().sharedMesh;
            var depthShader = Shader.Find("HDRP/Unlit");
            if (depthShader != null)
            {
                // Successive layers approximate extinction with depth. The last one
                // terminates refracted rays if the authored sea bed has ended.
                DepthLayers = new[]
                {
                    (.65f, CreateDepthMaterial(depthShader, .54f, -2)),
                    (1.85f, CreateDepthMaterial(depthShader, .80f, -3)),
                    (4.0f, CreateDepthMaterial(depthShader, 1f, -4))
                };
                rasterDepthRenderers = new MeshRenderer[DepthLayers.Length];
                for (int i = 0; i < DepthLayers.Length; i++)
                {
                    var (depth, layerMaterial) = DepthLayers[i];
                    var layer = new GameObject("Water depth " + i) { layer = gameObject.layer };
                    layer.transform.SetParent(transform, false);
                    layer.transform.localPosition = Vector3.down * depth;
                    layer.AddComponent<MeshFilter>().sharedMesh = Mesh;
                    var renderer = layer.AddComponent<MeshRenderer>();
                    renderer.sharedMaterial = layerMaterial;
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                    renderer.enabled = false;
                    rasterDepthRenderers[i] = renderer;
                }
                UpdateRasterDepth();
            }
            Active = this;
        }

        private static Material CreateDepthMaterial(Shader shader, float opacity, int sortPriority)
        {
            var depthMaterial = new Material(shader) { name = "Deep water extinction layer" };
            depthMaterial.SetColor("_UnlitColor", new Color(.075f, .155f, .19f, opacity));
            depthMaterial.SetFloat("_SurfaceType", opacity < 1f ? 1f : 0f);
            depthMaterial.SetFloat("_TransparentSortPriority", sortPriority);
            HDMaterial.ValidateMaterial(depthMaterial);
            return depthMaterial;
        }

        private static Texture2D CreateWaveNormals(bool detail)
        {
            const int size = 256;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, true, true)
            {
                name = detail ? "Water ripple detail normals" : "Water swell normals",
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Repeat,
                anisoLevel = 8
            };
            var heights = new float[size * size];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = x / (float)size;
                float v = y / (float)size;
                heights[y * size + x] = detail
                    ? TileNoise(u, v, 5f, 8f, 48.1f) * .7f + TileNoise(u, v, 13f, 17f, 70.9f) * .3f
                    : TileNoise(u, v, 7f, 13f, 12.4f) * .62f
                        + TileNoise(u, v, 16f, 21f, 35.6f) * .27f
                        + TileNoise(u, v, 29f, 33f, 51.2f) * .11f;
            }
            var pixels = new Color32[heights.Length];
            float gain = detail ? 1.25f : 1.9f;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = (Height(x - 1, y) - Height(x + 1, y)) * gain;
                float dy = (Height(x, y - 1) - Height(x, y + 1)) * gain;
                Vector3 normal = new Vector3(dx, dy, 1f).normalized;
                float nx = normal.x * .5f + .5f;
                float ny = normal.y * .5f + .5f;
                // HDRP uses RG for the base normal and AG for the detail normal.
                pixels[y * size + x] = detail ? new Color(.5f, ny, .5f, nx)
                    : new Color(nx, ny, normal.z * .5f + .5f, 1f);
            }
            texture.SetPixels32(pixels);
            texture.Apply(true, true);
            return texture;

            float Height(int x, int y) => heights[((y + size) % size) * size + (x + size) % size];
        }

        private static float TileNoise(float u, float v, float repeatX, float repeatY, float seed)
        {
            float x = u * repeatX + seed;
            float y = v * repeatY + seed * .63f;
            float blendX = Mathf.SmoothStep(0f, 1f, u);
            float blendY = Mathf.SmoothStep(0f, 1f, v);
            float first = Mathf.Lerp(Mathf.PerlinNoise(x, y), Mathf.PerlinNoise(x - repeatX, y), blendX);
            float second = Mathf.Lerp(Mathf.PerlinNoise(x, y - repeatY),
                Mathf.PerlinNoise(x - repeatX, y - repeatY), blendX);
            return Mathf.Lerp(first, second, blendY);
        }

        private void UpdateRasterDepth()
        {
            if (rasterDepthRenderers == null) return;
            bool enabledInMode = GameSettings.ActiveLightingMode == GameSettings.RealtimeRayTracing;
            if (rasterDepthEnabled == enabledInMode) return;
            rasterDepthEnabled = enabledInMode;
            foreach (var renderer in rasterDepthRenderers) renderer.enabled = enabledInMode;
        }

        private void Update()
        {
            UpdateRasterDepth();
            // Keep progressive captures static while they accumulate.
            if (material == null || GameSettings.IsPathLighting(GameSettings.ActiveLightingMode)) return;
            float phase = Time.time * .035f;
            var offset = new Vector2(phase % 1f, phase * .6f % 1f);
            material.SetTextureOffset("_BaseColorMap", offset);
            material.SetTextureOffset("_DetailMap", new Vector2(-phase * 1.6f % 1f, phase * 2.2f % 1f));
        }

        private void OnDestroy()
        {
            if (Active == this) Active = null;
            Destroy(material);
            Destroy(swellNormals);
            Destroy(rippleNormals);
            if (DepthLayers != null)
                foreach (var layer in DepthLayers) Destroy(layer.Material);
        }
    }
}
#endif
