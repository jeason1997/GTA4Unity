using System;
using System.Collections.Generic;
using UnityEngine;

namespace IVUnity.Resolver
{
    /// <summary>
    /// Material construction with content-keyed deduplication and per-shader resolution.
    ///
    /// Cache key: actual <see cref="Texture2D"/> reference tuple + shader name.
    /// Same texture instances → same Material → shared BatchMaterialID.
    /// Different texture resolutions (e.g. different TXD chains) → different Materials.
    ///
    /// Shader resolution: RAGE shader name (e.g. "gta_normal_spec") → "GTA IV/gta_normal_spec".
    /// Missing shaders are logged once and fall back to gta_default.
    /// </summary>
    public static class MaterialResolver
    {
        public static bool     IsActive { get; private set; }
        public static TxdStore TxdStore { get; private set; }

        private static readonly Dictionary<MaterialKey, Material> cache =
            new Dictionary<MaterialKey, Material>(MaterialKey.Comparer);
        private static readonly object cacheLock = new object();
        private static readonly Dictionary<Material, (Color Emission, bool StreetLamp, bool AlphaEmission)> nightMaterials = new();
        private static readonly Dictionary<Material, (Color Emission, bool AlphaEmission)> emissiveMaterials = new();
        private static bool nightEmissionEnabled;
        private static bool realtimeRayTracing;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private static readonly Dictionary<Material, float> pavementMaterials = new();
        private static RemixAutoPbr remixAutoPbr;
        private static float roadWetness;
        private static float roadPuddles;
        private static float roadNormalStrength;
        private static float roadSmoothness;
        private static Texture2D puddleCoverage;
        private static Texture2D pavementDetailNormals;
        private static Material emissionMaskBlit;
        private static readonly Dictionary<Texture2D, RenderTexture> maskedEmission = new();
        private static readonly Dictionary<Material, Texture2D> alphaEmitters = new();
#endif
        public static bool HasRemixAutoPbr =>
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            UsesHardwareMaterials && (remixAutoPbr ??= new RemixAutoPbr()).Available;
#else
            false;
#endif

        public static bool SetRemixAutoPbr(bool enabled)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            return HasRemixAutoPbr && remixAutoPbr.SetEnabled(enabled, pavementMaterials, roadPuddles);
#else
            return false;
#endif
        }

        public static void SetWetSurfaces(float wetness, float puddles, float normalStrength, float smoothness)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (roadWetness == wetness && roadPuddles == puddles &&
                roadNormalStrength == normalStrength && roadSmoothness == smoothness) return;
            roadWetness = wetness;
            roadPuddles = puddles;
            roadNormalStrength = normalStrength;
            roadSmoothness = smoothness;
            foreach (var entry in pavementMaterials)
                if (entry.Key != null)
                {
                    ApplyPavementWetness(entry.Key, entry.Value);
                    remixAutoPbr?.Apply(entry.Key, roadPuddles > 0);
                }
#endif
        }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private static void ApplyPavementWetness(Material material, float drySmoothness)
        {
            float pavement = Mathf.Lerp(drySmoothness, roadSmoothness, roadWetness);
            material.SetFloat("_Smoothness", pavement);
            if (roadPuddles > 0f)
            {
                if (puddleCoverage == null) puddleCoverage = CreatePuddleCoverage();
                material.SetTexture("_MaskMap", puddleCoverage);
                material.SetFloat("_SmoothnessRemapMin", pavement);
                material.SetFloat("_SmoothnessRemapMax", Mathf.Lerp(pavement, .96f, roadPuddles));
                material.EnableKeyword("_MASKMAP");
            }
            else
            {
                material.SetTexture("_MaskMap", null);
                material.SetFloat("_SmoothnessRemapMin", 0f);
                material.SetFloat("_SmoothnessRemapMax", 1f);
                material.DisableKeyword("_MASKMAP");
            }
            bool wet = roadWetness > 0f && roadNormalStrength > 0f;
            if (wet && pavementDetailNormals == null) pavementDetailNormals = CreatePavementDetailNormals();
            material.SetTexture("_DetailMap", wet ? pavementDetailNormals : null);
            material.SetTextureScale("_DetailMap", Vector2.one * 3f);
            material.SetFloat("_DetailNormalScale", roadWetness * roadNormalStrength * .48f);
            material.SetFloat("_DetailAlbedoScale", 0f);
            material.SetFloat("_DetailSmoothnessScale", 0f);
            UnityEngine.Rendering.CoreUtils.SetKeyword(material, "_DETAIL_MAP", wet);
            UnityEngine.Rendering.CoreUtils.SetKeyword(material, "_NORMALMAP",
                wet || material.GetTexture("_NormalMap") != Texture2D.normalTexture);
            float tint = Mathf.Lerp(1f, .72f, Mathf.Max(roadWetness, roadPuddles * .3f));
            material.SetColor("_BaseColor", new Color(tint, tint, tint, 1f));
        }

        private static Texture2D CreatePavementDetailNormals()
        {
            const int size = 64;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, true, true)
            {
                name = "Wet pavement aggregate detail normals",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 8
            };
            var heights = new float[size * size];
            var random = new System.Random(4171);
            for (int i = 0; i < heights.Length; i++) heights[i] = (float)random.NextDouble();

            var pixels = new Color32[heights.Length];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = Height(x - 1, y) - Height(x + 1, y);
                float dy = Height(x, y - 1) - Height(x, y + 1);
                var normal = new Vector3(dx * .53f, dy * .53f, 1f).normalized;
                // HDRP detail maps store tangent-space normal XY in alpha and green.
                pixels[y * size + x] = new Color(.5f, normal.y * .5f + .5f, .5f, normal.x * .5f + .5f);
            }
            texture.SetPixels32(pixels);
            texture.Apply(true, true);
            return texture;

            float Height(int x, int y) => heights[((y + size) % size) * size + (x + size) % size];
        }

        private static Texture2D CreatePuddleCoverage()
        {
            const int size = 128;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, true, true)
            {
                name = "Pavement puddle coverage",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear
            };
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = x / (float)size;
                float v = y / (float)size;
                float px = u * 4f + 13.2f;
                float py = v * 4f + 27.1f;
                float first = Mathf.Lerp(Mathf.PerlinNoise(px, py), Mathf.PerlinNoise(px - 4f, py), u);
                float second = Mathf.Lerp(Mathf.PerlinNoise(px, py - 4f), Mathf.PerlinNoise(px - 4f, py - 4f), u);
                float pool = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(.59f, .68f, Mathf.Lerp(first, second, v)));
                pixels[y * size + x] = new Color32(0, 255, 255, (byte)Mathf.RoundToInt(pool * 255f));
            }
            texture.SetPixels32(pixels);
            texture.Apply(true, true);
            return texture;
        }

        private static void BindAlphaEmission(Material material, Texture2D source)
        {
            // Raster blending applies opacity to emission. HDRP's Lit path hit
            // adds emission before sampling transmission, so mask it explicitly.
            if (realtimeRayTracing)
            {
                material.SetTexture("_EmissiveColorMap", source);
                return;
            }
            if (!maskedEmission.TryGetValue(source, out var masked) || masked == null)
            {
                if (emissionMaskBlit == null)
                    emissionMaskBlit = new Material(Shader.Find("Hidden/GTA IV/MaskEmission"));
                masked = new RenderTexture(source.width, source.height, 0, RenderTextureFormat.ARGB32,
                    RenderTextureReadWrite.Linear)
                {
                    name = source.name + " (masked emission)",
                    wrapMode = source.wrapMode,
                    filterMode = source.filterMode,
                    useMipMap = source.mipmapCount > 1,
                    autoGenerateMips = false
                };
                var active = RenderTexture.active;
                try
                {
                    Graphics.Blit(source, masked, emissionMaskBlit);
                    if (masked.useMipMap) masked.GenerateMips();
                }
                finally { RenderTexture.active = active; }
                maskedEmission[source] = masked;
            }
            material.SetTexture("_EmissiveColorMap", masked);
        }

        private static void ClearAlphaEmission()
        {
            alphaEmitters.Clear();
            foreach (var texture in maskedEmission.Values)
                if (texture != null) UnityEngine.Object.Destroy(texture);
            maskedEmission.Clear();
            if (emissionMaskBlit != null) UnityEngine.Object.Destroy(emissionMaskBlit);
            emissionMaskBlit = null;
        }

#endif
        internal static bool IsPavementTexture(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return IsRoadTexture(name)
                || name.Contains("sidewalk", StringComparison.OrdinalIgnoreCase)
                || name.Contains("pavement", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRoadTexture(string name) =>
            name != null && (name.Contains("road", StringComparison.OrdinalIgnoreCase)
                || name.Contains("asphalt", StringComparison.OrdinalIgnoreCase)
                || name.Contains("tarmac", StringComparison.OrdinalIgnoreCase));

        public static void SetNightEmission(bool enabled, bool realtime)
        {
            if (nightEmissionEnabled == enabled && realtimeRayTracing == realtime) return;
            nightEmissionEnabled = enabled;
            realtimeRayTracing = realtime;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            foreach (var entry in alphaEmitters)
                if (entry.Key != null) BindAlphaEmission(entry.Key, entry.Value);
#endif
            foreach (var entry in nightMaterials)
                if (entry.Key != null) ApplyNightEmission(entry.Key, entry.Value.Emission, entry.Value.StreetLamp, entry.Value.AlphaEmission);
            foreach (var entry in emissiveMaterials)
                if (entry.Key != null) entry.Key.SetColor("_EmissiveColor", EmissiveColorForTime(entry.Value.Emission, entry.Value.AlphaEmission));
        }

        private static Color EmissiveColorForTime(Color authored, bool alphaEmission)
        {
            float nightScale = nightEmissionEnabled ? (authored.maxColorComponent > 1f ? 1.55f : 2.4f) : 1f;
            // HDRP composites these partially transparent emitters into the realtime camera buffer.
            float transparencyScale = alphaEmission && realtimeRayTracing ? 4f : 1f;
            return authored * (nightScale * transparencyScale);
        }

        private static void ApplyNightEmission(Material material, Color emission, bool streetLamp, bool alphaEmission)
        {
            if (material.HasProperty("_NightFixtureEmission"))
            {
                material.SetFloat("_NightFixtureEmission", nightEmissionEnabled ? (streetLamp ? 6f : 1f) : 0f);
                return;
            }
            material.SetColor("_EmissiveColor", nightEmissionEnabled
                ? (streetLamp ? emission * 14f : EmissiveColorForTime(emission, alphaEmission))
                : Color.black);
            material.SetColor("_BaseColor", nightEmissionEnabled ? new Color(0f, 0f, 0f, 1f) : Color.white);
        }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private static readonly Unity.Profiling.ProfilerMarker CreateHardwareMaterial = new("GTA4.CreateMapHdrpMaterial");
        private static readonly Unity.Profiling.ProfilerMarker CloneHardwareMaterial = new("GTA4.CloneMapHdrpMaterial");
        private static readonly Unity.Profiling.ProfilerMarker BindHardwareTextures = new("GTA4.BindMapHdrpTextures");
        private static Material hardwareTemplate;
        private enum HardwareSurface { Opaque, AlphaTest, DoubleSidedAlphaTest, Transparent }
        private enum HardwareEmission { None, SelfLit, Strong, Lit }
        private static readonly Dictionary<(HardwareSurface Surface, int SortPriority, bool NormalMap, HardwareEmission Emission, bool Glass, bool SpecularMap), Material>
            hardwareVariants = new();

        private static HardwareEmission GetHardwareEmission(string shaderName) => shaderName switch
        {
            "GTA IV/gta_emissive" or "GTA IV/gta_emissivenight" or
            "GTA IV/gta_glass_emissive" or "GTA IV/gta_glass_emissivenight" => HardwareEmission.SelfLit,
            "GTA IV/gta_emissivestrong" => HardwareEmission.Strong,
            "GTA IV/gta_normal_spec_reflect_emissive" or
            "GTA IV/gta_normal_spec_reflect_emissivenight" => HardwareEmission.Lit,
            _ => HardwareEmission.None
        };
#endif

        private static readonly HashSet<string> loggedMissing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static void Configure(GTADatLoader dataLoader)
        {
            if (dataLoader == null) throw new ArgumentNullException(nameof(dataLoader));
            var txdParents = dataLoader.ideLoader?.txdParents;
            TxdStore = new TxdStore(dataLoader.gameFiles, txdParents);
            IsActive = true;
            lock (cacheLock)
            {
                cache.Clear();
                nightMaterials.Clear();
                emissiveMaterials.Clear();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                pavementMaterials.Clear();
                ClearAlphaEmission();
                remixAutoPbr?.Dispose();
                remixAutoPbr = null;
#endif
            }
        }

        public static void Reset()
        {
            IsActive = false;
            TxdStore = null;
            lock (cacheLock)
            {
                cache.Clear();
                nightMaterials.Clear();
                emissiveMaterials.Clear();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                pavementMaterials.Clear();
                ClearAlphaEmission();
                remixAutoPbr?.Dispose();
                remixAutoPbr = null;
#endif
            }
            loggedMissing.Clear();
        }

        public static Material Build(string shaderName, Texture2D mainTex, Texture2D normalTex, Texture2D specularTex,
            bool nightFixture = false, bool authoredVisibility = false, bool streetLamp = false,
            bool alphaEmission = false, float emissiveMultiplier = 0f, bool upwardSurface = false)
        {
            nightFixture = !authoredVisibility && (nightFixture ||
                shaderName == "gta_emissivenight" || shaderName == "GTA IV/gta_emissivenight");
            string materialName = nightFixture ? shaderName + (streetLamp ? ":street-lamp" : ":night-fixture") : shaderName;
            // Normalize the authored strength to the existing Unity emission scale.
            float authoredEmission = alphaEmission && emissiveMultiplier > 0f && emissiveMultiplier <= 128f
                ? emissiveMultiplier / 16f : 1f;
            var key = new MaterialKey(alphaEmission ? materialName + ":alpha-emission" : materialName,
                mainTex, normalTex, specularTex, strength: authoredEmission, upwardSurface: upwardSurface);

            lock (cacheLock)
            {
                if (cache.TryGetValue(key, out var existing) && existing != null) return existing;

                var shader = ResolveShader(shaderName);
                var mat = BuildHardwareMaterial(shader, mainTex, normalTex, specularTex, alphaEmission, upwardSurface);
                if (mat != null && authoredEmission != 1f)
                    mat.SetColor("_EmissiveColor", mat.GetColor("_EmissiveColor") * authoredEmission);
                if (mat == null)
                {
                    mat = new Material(shader) { enableInstancing = true };
                    if (mainTex     != null) mat.SetTexture("_MainTex", mainTex);
                    if (normalTex   != null) mat.SetTexture("_BumpMap", normalTex);
                    if (specularTex != null) mat.SetTexture("_SpecTex", specularTex);
                    if (alphaEmission && mat.HasProperty("_GtaEmissionAlpha"))
                    {
                        mat.SetFloat("_GtaEmissionAlpha", 1f);
                        mat.SetFloat("_GtaEmissionStrength", authoredEmission);
                        if (mat.HasProperty("_GtaEmissionSrcBlend"))
                        {
                            mat.SetFloat("_GtaEmissionSrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                            mat.SetFloat("_GtaEmissionDstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                            mat.SetFloat("_GtaEmissionZWrite", 0f);
                        }
                        mat.SetOverrideTag("RenderType", "Transparent");
                        mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
                        mat.SetShaderPassEnabled("ShadowCaster", false);
                    }
                }
                if (nightFixture && (mat.HasProperty("_NightFixtureEmission") || mat.HasProperty("_EmissiveColor")))
                {
                    var emission = mat.HasProperty("_EmissiveColor") ? mat.GetColor("_EmissiveColor") : Color.black;
                    nightMaterials.Add(mat, (emission, streetLamp, alphaEmission));
                    ApplyNightEmission(mat, emission, streetLamp, alphaEmission);
                }
                else if (mat.HasProperty("_EmissiveColor"))
                {
                    var emission = mat.GetColor("_EmissiveColor");
                    if (emission.maxColorComponent > 0f)
                    {
                        emissiveMaterials.Add(mat, (emission, alphaEmission));
                        mat.SetColor("_EmissiveColor", EmissiveColorForTime(emission, alphaEmission));
                    }
                }
                cache[key] = mat;
                return mat;
            }
        }

        public static Material BuildTerrain(string shaderName, Texture2D[] layers)
        {
            var key = new MaterialKey(
                shaderName,
                layers != null && layers.Length > 0 ? layers[0] : null,
                layers != null && layers.Length > 1 ? layers[1] : null,
                layers != null && layers.Length > 2 ? layers[2] : null,
                layers != null && layers.Length > 3 ? layers[3] : null);

            lock (cacheLock)
            {
                if (cache.TryGetValue(key, out var existing) && existing != null) return existing;

                var shader = ResolveShader(shaderName);
                var mat = BuildHardwareTerrain(shaderName, layers);
                if (mat != null)
                {
                    cache[key] = mat;
                    return mat;
                }
                mat = new Material(shader);
                mat.enableInstancing = true;
                if (layers != null)
                {
                    if (layers.Length > 0 && layers[0] != null) mat.SetTexture("_Layer0Tex", layers[0]);
                    if (layers.Length > 1 && layers[1] != null) mat.SetTexture("_Layer1Tex", layers[1]);
                    if (layers.Length > 2 && layers[2] != null) mat.SetTexture("_Layer2Tex", layers[2]);
                    if (layers.Length > 3 && layers[3] != null) mat.SetTexture("_Layer3Tex", layers[3]);
                }
                cache[key] = mat;
                return mat;
            }
        }

        private static Material BuildHardwareTerrain(string shaderName, Texture2D[] layers)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (!UsesHardwareMaterials || layers is not { Length: >= 2 }) return null;
            var shader = Shader.Find("HDRP/LayeredLit");
            if (shader == null) throw new InvalidOperationException("The HDRP layered terrain shader is missing.");
            var material = new Material(shader) { name = shaderName, enableInstancing = true };
            int count = Mathf.Min(layers.Length, 4);
            material.SetFloat("_LayerCount", count);
            material.SetFloat("_VertexColorMode", 1f);
            material.SetTexture("_LayerMaskMap", Texture2D.whiteTexture);
            for (int i = 0; i < count; i++)
            {
                material.SetTexture("_BaseColorMap" + i, layers[i] ?? Texture2D.whiteTexture);
                material.SetFloat("_Smoothness" + i, 0f);
            }
            UnityEngine.Rendering.HighDefinition.HDMaterial.ValidateMaterial(material);
            return material;
#else
            return null;
#endif
        }

        public static int CachedMaterialCount { get { lock (cacheLock) return cache.Count; } }

        public static bool UsesHardwareMaterials =>
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline is
                UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset;
#else
            false;
#endif

        private static Material BuildHardwareMaterial(Shader source, Texture2D albedo, Texture2D normal, Texture2D specular, bool alphaEmission, bool upwardSurface)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (!UsesHardwareMaterials) return null;
            using var sample = CreateHardwareMaterial.Auto();
            if (hardwareTemplate == null)
                hardwareTemplate = Resources.Load<Material>("PcLighting/MapLit");
            if (hardwareTemplate == null)
                throw new InvalidOperationException("The map HDRP material is missing.");
            int queue = source.renderQueue;
            var surface = alphaEmission || queue > (int)UnityEngine.Rendering.RenderQueue.GeometryLast
                ? HardwareSurface.Transparent
                : queue == (int)UnityEngine.Rendering.RenderQueue.AlphaTest
                    ? HardwareSurface.DoubleSidedAlphaTest
                    : source.name is "GTA IV/gta_default" or "GTA IV/gta_emissive" or
                        "GTA IV/gta_emissivenight" or "GTA IV/gta_emissivestrong"
                        ? HardwareSurface.AlphaTest : HardwareSurface.Opaque;
            int sortPriority = surface == HardwareSurface.Transparent && !alphaEmission
                ? queue - (int)UnityEngine.Rendering.RenderQueue.Transparent
                : 0;
            var emission = GetHardwareEmission(source.name);
            bool glass = source.name == "GTA IV/gta_glass" ||
                source.name.StartsWith("GTA IV/gta_glass_", StringComparison.Ordinal);
            bool specularMap = specular != null && !glass && emission == HardwareEmission.None;
            var key = (surface, sortPriority, normal != null, emission, glass, specularMap);
            if (!hardwareVariants.TryGetValue(key, out var variant) || variant == null)
            {
                variant = new Material(hardwareTemplate) { enableInstancing = true };
                if (surface == HardwareSurface.Transparent)
                {
                    variant.SetFloat("_SurfaceType", 1);
                    variant.SetFloat("_TransparentSortPriority", sortPriority);
                }
                else if (surface is HardwareSurface.AlphaTest or HardwareSurface.DoubleSidedAlphaTest)
                {
                    variant.SetFloat("_AlphaCutoffEnable", 1);
                    if (surface == HardwareSurface.DoubleSidedAlphaTest) variant.SetFloat("_DoubleSidedEnable", 1);
                }
                // HDRP's Lit validation selects the normal-map variant by texture
                // presence. The placeholder keeps the cache independent of streamed textures.
                variant.SetTexture("_NormalMap", normal != null ? Texture2D.normalTexture : null);
                if (glass)
                {
                    variant.SetFloat("_Smoothness", .96f);
                    variant.SetFloat("_EnableBlendModePreserveSpecularLighting", 1f);
                    variant.SetFloat("_ReceivesSSRTransparent", 1f);
                    variant.SetFloat("_TransparentDepthPrepassEnable", 1f);
                }
                if (specularMap)
                {
                    variant.SetFloat("_MaterialID", 4f); // HDRP Lit specular color workflow.
                    variant.SetColor("_SpecularColor", new Color(.28f, .28f, .28f, 1f));
                    variant.SetTexture("_SpecularColorMap", Texture2D.whiteTexture);
                    variant.SetFloat("_Smoothness", .55f);
                }
                if (emission != HardwareEmission.None)
                {
                    variant.SetTexture("_EmissiveColorMap", Texture2D.whiteTexture);
                    variant.SetColor("_EmissiveColor", Color.white * (emission == HardwareEmission.Strong ? 2f : 1f));
                    if (emission is HardwareEmission.SelfLit or HardwareEmission.Strong)
                        variant.SetColor("_BaseColor", new Color(0f, 0f, 0f, 1f));
                }
                UnityEngine.Rendering.HighDefinition.HDMaterial.ValidateMaterial(variant);
                hardwareVariants[key] = variant;
            }

            Material material;
            using (CloneHardwareMaterial.Auto())
            {
                material = new Material(variant.shader) { name = source.name };
                material.CopyPropertiesFromMaterial(variant);
            }
            using (BindHardwareTextures.Auto())
            {
                material.SetTexture("_BaseColorMap", albedo);
                material.SetTexture("_NormalMap", normal);
                if (specularMap)
                    material.SetTexture("_SpecularColorMap", specular);
                if (emission != HardwareEmission.None)
                {
                    if (alphaEmission && albedo != null)
                    {
                        alphaEmitters.Add(material, albedo);
                        BindAlphaEmission(material, albedo);
                    }
                    else
                        material.SetTexture("_EmissiveColorMap", albedo != null ? albedo : Texture2D.whiteTexture);
                }
            }
            string textureName = albedo != null ? albedo.name : null;
            bool pavement = surface != HardwareSurface.Transparent && emission == HardwareEmission.None && !glass &&
                (upwardSurface || IsPavementTexture(textureName));
            if (pavement && normal == null) material.SetTexture("_NormalMap", Texture2D.normalTexture);
            if (HasRemixAutoPbr) remixAutoPbr.Register(material, source.name, albedo, normal, specular);
            if (pavement)
            {
                float drySmoothness = material.GetFloat("_Smoothness");
                if (upwardSurface && IsRoadTexture(textureName))
                    drySmoothness = Mathf.Min(drySmoothness, .42f);
                pavementMaterials.Add(material, drySmoothness);
                ApplyPavementWetness(material, drySmoothness);
                remixAutoPbr?.Apply(material, roadPuddles > 0);
            }
            return material;
#else
            return null;
#endif
        }


        private static readonly Dictionary<string, Shader> shaderCache = new Dictionary<string, Shader>();
        private static Shader fallbackShader;

        public static Shader ResolveShader(string rageShaderName)
        {
            if (string.IsNullOrEmpty(rageShaderName))
                rageShaderName = "gta_default";

            if (shaderCache.TryGetValue(rageShaderName, out var cached))
                return cached;

            var shader = Shader.Find("GTA IV/" + rageShaderName);
            if (shader == null)
                shader = Shader.Find(rageShaderName);

            if (shader != null)
            {
                shaderCache[rageShaderName] = shader;
                return shader;
            }

            if (loggedMissing.Add(rageShaderName))
                Debug.LogWarning($"[MaterialResolver] Missing shader: '{rageShaderName}' — falling back to gta_default");

            if (fallbackShader == null)
                fallbackShader = Shader.Find("GTA IV/gta_default");
            shaderCache[rageShaderName] = fallbackShader;
            return fallbackShader;
        }

        private readonly struct MaterialKey : IEquatable<MaterialKey>
        {
            public readonly string Shader;
            public readonly Texture2D Slot0;
            public readonly Texture2D Slot1;
            public readonly Texture2D Slot2;
            public readonly Texture2D Slot3;
            private readonly float strength;
            private readonly bool upwardSurface;

            public MaterialKey(string shader, Texture2D s0, Texture2D s1, Texture2D s2, Texture2D s3 = null, float strength = 0f, bool upwardSurface = false)
            { Shader = shader ?? string.Empty; Slot0 = s0; Slot1 = s1; Slot2 = s2; Slot3 = s3; this.strength = strength; this.upwardSurface = upwardSurface; }

            public bool Equals(MaterialKey other) =>
                string.Equals(Shader, other.Shader, StringComparison.Ordinal) &&
                ReferenceEquals(Slot0, other.Slot0) &&
                ReferenceEquals(Slot1, other.Slot1) &&
                ReferenceEquals(Slot2, other.Slot2) &&
                ReferenceEquals(Slot3, other.Slot3) && strength == other.strength && upwardSurface == other.upwardSurface;

            public override bool Equals(object obj) => obj is MaterialKey k && Equals(k);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Shader.GetHashCode();
                    h = (h * 397) ^ (Slot0 != null ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Slot0) : 0);
                    h = (h * 397) ^ (Slot1 != null ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Slot1) : 0);
                    h = (h * 397) ^ (Slot2 != null ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Slot2) : 0);
                    h = (h * 397) ^ (Slot3 != null ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Slot3) : 0);
                    h = (h * 397) ^ strength.GetHashCode();
                    return (h * 397) ^ upwardSurface.GetHashCode();
                }
            }

            public static readonly IEqualityComparer<MaterialKey> Comparer = EqualityComparer<MaterialKey>.Default;
        }
    }
}
