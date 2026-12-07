#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Rendering;

namespace IVUnity.Resolver
{
    internal sealed class RemixAutoPbr : IDisposable
    {
        [Serializable] private sealed class Catalog { public Entry[] associations; }
        [Serializable] private sealed class Entry
        {
            public string colormap_hash, colormap_name, normal_name, specular_name, shader_name;
        }

        private sealed class Maps { public string Normal, Roughness; }
        private sealed class Binding
        {
            public Texture OriginalNormal, OriginalMask;
            public bool OriginalNormalKeyword, OriginalMaskKeyword, OriginalTangentKeyword;
            public Maps Replacement;
        }

        private static readonly Regex Includes = new(@"subLayers\s*=\s*\[([^\]]*)\]");
        private static readonly Regex Asset = new(@"@([^@]*)@");
        private static readonly Regex MaterialHeader = new(@"(?m)^\s*(?:over|def\s+Material)\s+""mat_([a-fA-F0-9]+)""");
        private static readonly Regex Assignment = new(@"asset\s+inputs:(normalmap_texture|reflectionroughness_texture)\s*=\s*@([^@]*)@");

        private readonly string root;
        private readonly Dictionary<string, List<Entry>> byAlbedo = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Maps> byHash = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Texture2D> textures = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, RenderTexture> masks = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Material, Binding> bindings = new();
        private Material converter;

        public bool Available => byAlbedo.Count > 0;
        public bool Enabled { get; private set; }

        public RemixAutoPbr()
        {
            string location = Environment.GetEnvironmentVariable("GTA4UNITY_AUTOPBR");
            if (string.IsNullOrWhiteSpace(location))
                location = Path.Combine(Application.streamingAssetsPath, "z_gta4rtx_autopbr");
            root = Path.GetFullPath(location).TrimEnd(Path.DirectorySeparatorChar);
            string catalog = Path.Combine(root, "associations.json");
            string layer = Path.Combine(root, "mod.usda");
            if (!File.Exists(catalog) || !File.Exists(layer)) return;
            try
            {
                ReadLayer(layer, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                foreach (var entry in JsonUtility.FromJson<Catalog>(File.ReadAllText(catalog))?.associations ?? Array.Empty<Entry>())
                {
                    if (string.IsNullOrEmpty(entry.colormap_name) || string.IsNullOrEmpty(entry.colormap_hash) ||
                        !byHash.ContainsKey(entry.colormap_hash)) continue;
                    if (!byAlbedo.TryGetValue(entry.colormap_name, out var entries))
                        byAlbedo[entry.colormap_name] = entries = new List<Entry>();
                    entries.Add(entry);
                }
                Debug.Log($"[AutoPBR] Opened {byAlbedo.Count} texture associations from {root}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                byAlbedo.Clear();
                Debug.LogWarning($"[AutoPBR] {exception.Message}");
            }
        }

        private string Resolve(string parent, string relative)
        {
            if (string.IsNullOrEmpty(relative)) return null;
            string path = Path.GetFullPath(Path.Combine(parent, relative));
            return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? path : null;
        }

        private void ReadLayer(string path, HashSet<string> ancestry)
        {
            if (path == null || !File.Exists(path) || !ancestry.Add(path)) return;
            string source = File.ReadAllText(path);
            string parent = Path.GetDirectoryName(path);
            var layers = Asset.Matches(Includes.Match(source).Groups[1].Value);
            for (int i = layers.Count - 1; i >= 0; i--)
                ReadLayer(Resolve(parent, layers[i].Groups[1].Value), ancestry);
            var materials = MaterialHeader.Matches(source);
            for (int i = 0; i < materials.Count; i++)
            {
                var header = materials[i];
                int start = header.Index + header.Length;
                int end = i + 1 < materials.Count ? materials[i + 1].Index : source.Length;
                foreach (Match assignment in Assignment.Matches(source.Substring(start, end - start)))
                {
                    string hash = header.Groups[1].Value;
                    if (!byHash.TryGetValue(hash, out var maps)) byHash[hash] = maps = new Maps();
                    string asset = Resolve(parent, assignment.Groups[2].Value);
                    if (assignment.Groups[1].Value == "normalmap_texture") maps.Normal = asset;
                    else maps.Roughness = asset;
                }
            }
            ancestry.Remove(path);
        }

        internal static string OriginalName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            int suffix = name.LastIndexOf('@');
            if (suffix >= 0 && Enum.TryParse<RageLib.Textures.TextureType>(name.Substring(suffix + 1), out _))
                name = name.Substring(0, suffix);
            name = name.Substring(name.LastIndexOf('/') + 1);
            return name.EndsWith(".dds", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;
        }

        public void Register(Material material, string shaderName, Texture2D albedo, Texture2D normal, Texture2D specular)
        {
            if (!byAlbedo.TryGetValue(OriginalName(albedo?.name), out var candidates)) return;
            string normalName = OriginalName(normal?.name);
            string specularName = OriginalName(specular?.name);
            string shader = shaderName.Substring(shaderName.LastIndexOf('/') + 1) + ".fxc";
            int best = -1;
            Maps selected = null;
            foreach (var candidate in candidates)
            {
                int score = (normalName.Length != 0 && Same(normalName, candidate.normal_name) ? 4 : 0) +
                    (specularName.Length != 0 && Same(specularName, candidate.specular_name) ? 8 : 0) +
                    (candidate.shader_name?.EndsWith("/" + shader, StringComparison.OrdinalIgnoreCase) == true ? 2 : 0);
                var maps = byHash[candidate.colormap_hash];
                if (score > best) { best = score; selected = maps; }
                else if (score == best && selected != null &&
                    (selected.Normal != maps.Normal || selected.Roughness != maps.Roughness)) selected = null;
            }
            if (selected == null) return;
            bindings.Add(material, new Binding
            {
                OriginalNormal = material.GetTexture("_NormalMap"),
                OriginalMask = material.GetTexture("_MaskMap"),
                OriginalMaskKeyword = material.IsKeywordEnabled("_MASKMAP"),
                OriginalNormalKeyword = material.IsKeywordEnabled("_NORMALMAP"),
                OriginalTangentKeyword = material.IsKeywordEnabled("_NORMALMAP_TANGENT_SPACE"),
                Replacement = selected
            });
            if (Enabled) Apply(material, false);
        }

        private static bool Same(string a, string b) => string.Equals(a, OriginalName(b), StringComparison.OrdinalIgnoreCase);

        public bool SetEnabled(bool enabled, IReadOnlyDictionary<Material, float> pavement, float puddles)
        {
            if (Enabled == enabled || !Available) return false;
            Enabled = enabled;
            foreach (var material in bindings.Keys)
                if (material != null) Apply(material, puddles > 0 && pavement.ContainsKey(material));
            return true;
        }

        public void Apply(Material material, bool puddleMaskActive)
        {
            if (!bindings.TryGetValue(material, out var binding)) return;
            var normal = Enabled ? Load(binding.Replacement.Normal, true) : null;
            material.SetTexture("_NormalMap", normal != null ? normal : binding.OriginalNormal);
            CoreUtils.SetKeyword(material, "_NORMALMAP", normal != null || binding.OriginalNormalKeyword ||
                material.IsKeywordEnabled("_DETAIL_MAP"));
            CoreUtils.SetKeyword(material, "_NORMALMAP_TANGENT_SPACE", normal != null || binding.OriginalTangentKeyword);
            if (puddleMaskActive) return;
            var mask = Enabled ? GetMask(binding.Replacement.Roughness) : null;
            material.SetTexture("_MaskMap", mask != null ? mask : binding.OriginalMask);
            CoreUtils.SetKeyword(material, "_MASKMAP", mask != null || binding.OriginalMaskKeyword);
        }

        private RenderTexture GetMask(string path)
        {
            if (path == null) return null;
            if (masks.TryGetValue(path, out var mask)) return mask;
            var roughness = Load(path, false);
            if (roughness == null) return null;
            if (converter == null)
            {
                var shader = Resources.Load<Shader>("PcLighting/RemixAutoPbrMask");
                if (shader == null) return null;
                converter = new Material(shader);
            }
            mask = new RenderTexture(roughness.width, roughness.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
            {
                name = roughness.name + " (HDRP mask)", useMipMap = true,
                autoGenerateMips = false, filterMode = FilterMode.Trilinear, anisoLevel = 8
            };
            var previous = RenderTexture.active;
            try
            {
                Graphics.Blit(roughness, mask, converter);
                mask.GenerateMips();
            }
            finally { RenderTexture.active = previous; }
            masks.Add(path, mask);
            return mask;
        }

        private Texture2D Load(string path, bool normal)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (textures.TryGetValue(path, out var texture)) return texture;
            try { if (File.Exists(path)) texture = ReadDds(path, normal); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or UnityException)
            { Debug.LogWarning($"[AutoPBR] {Path.GetFileName(path)}: {exception.Message}"); }
            textures.Add(path, texture);
            return texture;
        }

        public void Dispose()
        {
            foreach (var mask in masks.Values) UnityEngine.Object.Destroy(mask);
            foreach (var texture in textures.Values)
                if (texture != null) UnityEngine.Object.Destroy(texture);
            if (converter != null) UnityEngine.Object.Destroy(converter);
        }
        private static Texture2D ReadDds(string path, bool normal)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length < 128 || BitConverter.ToUInt32(bytes, 0) != 0x20534444) return null;
            uint format = BitConverter.ToUInt32(bytes, 84);
            int offset = 128;
            if (format == 0x30315844 && bytes.Length >= 148)
            {
                if (BitConverter.ToUInt32(bytes, 128) != (normal ? 83u : 80u)) return null;
                offset = 148;
            }
            else if (format != (normal ? 0x55354342u : 0x55344342u)) return null;
            int w = BitConverter.ToInt32(bytes, 16), h = BitConverter.ToInt32(bytes, 12);
            int mips = Mathf.Max(1, BitConverter.ToInt32(bytes, 28));
            if (w < 1 || h < 1 || w > SystemInfo.maxTextureSize || h > SystemInfo.maxTextureSize || mips > 15) return null;
            int length = 0;
            for (int i = 0; i < mips; i++)
                length += ((Mathf.Max(1, w >> i) + 3) / 4) * ((Mathf.Max(1, h >> i) + 3) / 4) * (normal ? 16 : 8);
            if (length != bytes.Length - offset) return null;
            var texture = new Texture2D(w, h, normal ? TextureFormat.BC5 : TextureFormat.BC4, mips, true)
            { name = Path.GetFileName(path), filterMode = FilterMode.Trilinear, anisoLevel = 8 };
            var payload = new byte[length];
            Buffer.BlockCopy(bytes, offset, payload, 0, length);
            texture.LoadRawTextureData(payload);
            texture.Apply(false, true);
            return texture;
        }

    }
}
#endif
