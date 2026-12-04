#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace IVUnity
{
    internal sealed class HdrpWaterSurface : MonoBehaviour
    {
        private Material material;
        private Texture2D ripples;

        public void Initialize(MeshRenderer surface)
        {
            material = new Material(Resources.Load<Material>("PcLighting/MapLit")) { name = "Map water HDRP" };
            ripples = CreateRipples();
            material.SetColor("_BaseColor", new Color(.09f, .20f, .24f, .88f));
            material.SetFloat("_SurfaceType", 1);
            material.SetFloat("_TransparentSortPriority", -1);
            material.SetFloat("_Smoothness", .88f);
            material.SetFloat("_NormalScale", .55f);
            material.SetTexture("_NormalMap", ripples);
            material.SetFloat("_ReceivesSSRTransparent", 1f);
            material.SetFloat("_TransparentDepthPrepassEnable", 1f);
            HDMaterial.ValidateMaterial(material);
            surface.sharedMaterial = material;
        }

        private static Texture2D CreateRipples()
        {
            const int size = 128;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, true, true)
            {
                name = "Water ripple normals",
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Repeat
            };
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = x * (2f * Mathf.PI / size);
                float v = y * (2f * Mathf.PI / size);
                float a = .11f * Mathf.Cos(u + 3f * v + .65f * Mathf.Sin(2f * u - v));
                float b = .07f * Mathf.Cos(4f * u - 2f * v + Mathf.Sin(u + v));
                float c = .05f * Mathf.Cos(9f * u + 5f * v);
                float d = .06f * Mathf.Cos(6f * u - 7f * v + 1.4f * Mathf.Sin(u + 2f * v));
                float e = .04f * Mathf.Cos(3f * u + 11f * v + 2f);
                Vector3 normal = new Vector3(a + b - c + d + e, .8f * a - b + c + d - e, 1f).normalized;
                pixels[y * size + x] = new Color(normal.x * .5f + .5f, normal.y * .5f + .5f, 1f, 1f);
            }
            texture.SetPixels32(pixels);
            texture.Apply(true, true);
            return texture;
        }

        private void Update()
        {
            // Keep progressive captures static while they accumulate.
            if (material == null || IVUnity.ECS.GameSettings.ActiveLightingMode == IVUnity.ECS.GameSettings.PathTracing) return;
            float phase = Time.time * .035f;
            var offset = new Vector2(phase % 1f, phase * .6f % 1f);
            material.SetTextureOffset("_BaseColorMap", offset);
        }

        private void OnDestroy()
        {
            Destroy(material);
            Destroy(ripples);
        }
    }
}
#endif
