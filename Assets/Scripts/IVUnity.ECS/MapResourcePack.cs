using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;
using RageFile = RageLib.FileSystem.Common.File;

namespace IVUnity.ECS
{
    public static class MapResourcePack
    {
        public const string Folder = "GTAIVMap";
        public const string ManifestName = "manifest.json";
        public const string IndexName = "archive-index.bin";
        public const int Format = 1;
        public const long ChunkLimit = 128L * 1024 * 1024;

        [Serializable]
        public sealed class Manifest
        {
            public int format;
            public string id;
            public PackFile[] files;
        }

        [Serializable]
        public sealed class PackFile
        {
            public string path;
            public long size;
        }

        public static async Task<string> OpenAsync()
        {
            await Task.CompletedTask;
#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
            string root = Path.Combine(Application.persistentDataPath, Folder);
#else
            string root = Path.Combine(Application.streamingAssetsPath, Folder);
#endif
            string manifestPath = Path.Combine(root, ManifestName);
            if (!System.IO.File.Exists(manifestPath))
                throw new FileNotFoundException("Install the GTAIVMap data folder at " + root, manifestPath);

            var manifest = ParseManifest(System.IO.File.ReadAllText(manifestPath));
            foreach (var file in manifest.files)
            {
                var info = new FileInfo(LocalPath(root, file.path));
                if (!info.Exists || info.Length != file.size)
                    throw new InvalidDataException("Missing or incomplete map file: " + info.FullName);
            }
            return root;
        }

        private static Manifest ParseManifest(string json)
        {
            var manifest = JsonUtility.FromJson<Manifest>(json);
            if (manifest == null || manifest.format != Format || !Guid.TryParseExact(manifest.id, "N", out _) ||
                manifest.files == null || manifest.files.Length == 0)
                throw new InvalidDataException("Invalid or unsupported map resource pack.");
            return manifest;
        }

        public static string ChunkName(int index) => $"chunk-{index:D4}.bin";

        public static string LocalPath(string root, string relative)
        {
            if (string.IsNullOrEmpty(relative) || relative.Contains("\\") || relative.Contains(":"))
                throw new InvalidDataException("Invalid map resource path.");
            foreach (var part in relative.Split('/'))
                if (part == "" || part == "." || part == "..")
                    throw new InvalidDataException("Invalid map resource path: " + relative);
            return Path.Combine(root, relative);
        }

        internal static void LoadIndex(string root, Dictionary<string, RageFile> gameFiles, HashSet<string> baseGameWpls)
        {
            using var reader = new BinaryReader(System.IO.File.OpenRead(Path.Combine(root, IndexName)));
#if UNITY_IOS
            bool restorePlacements = IsOriginalIosIndex(reader.BaseStream);
#endif
            if (reader.ReadInt32() != Format)
                throw new InvalidDataException("Unsupported map index version.");
            int count = reader.ReadInt32();
            if (count < 1 || count > 1000000)
                throw new InvalidDataException("Invalid map index entry count.");
            var chunkSizes = new Dictionary<int, long>();
            for (int i = 0; i < count; i++)
            {
                string name = reader.ReadString();
                int chunk = reader.ReadInt32();
                long offset = reader.ReadInt64();
                int length = reader.ReadInt32();
                bool baseWpl = reader.ReadBoolean();
#if UNITY_IOS
                // This exact index contains one episode-only WPL. All other WPLs are base-game placements.
                if (restorePlacements)
                    baseWpl = name.EndsWith(".wpl", StringComparison.Ordinal) && name != "bronx_e_stream8.wpl";
#endif
                string chunkPath = Path.Combine(root, ChunkName(chunk));
                if (!chunkSizes.TryGetValue(chunk, out long chunkSize))
                    chunkSizes.Add(chunk, chunkSize = new FileInfo(chunkPath).Length);
                if (offset < 0 || length < 0 || offset > chunkSize - length)
                    throw new InvalidDataException("Invalid resource range: " + name);
                gameFiles.Add(name, new RageFile(() => ReadEntry(chunkPath, offset, length))
                {
                    Name = name,
                    Size = length,
                    CompressedSize = length
                });
                if (baseWpl) baseGameWpls.Add(name);
            }
            Debug.Log($"[MapResourcePack] Indexed {count} resources across {chunkSizes.Count} local chunks");
        }

#if UNITY_IOS
        // The first iPhone pack predates the importer fix. Its chunks match the corrected pack byte for byte.
        private static bool IsOriginalIosIndex(Stream index)
        {
            if (index.Length != 1055046) return false;
            using var sha256 = System.Security.Cryptography.SHA256.Create();
            byte[] digest = sha256.ComputeHash(index);
            index.Position = 0;
            return Convert.ToBase64String(digest) == "GiCFOat49t80d716ayCESrFHXfK3Y7GtgikLDMBlKa4=";
        }
#endif

        private static byte[] ReadEntry(string path, long offset, int length)
        {
            using var file = System.IO.File.OpenRead(path);
            file.Position = offset;
            using var reader = new BinaryReader(file);
            byte[] data = reader.ReadBytes(length);
            if (data.Length != length) throw new EndOfStreamException(path);
            return data;
        }
    }
}
