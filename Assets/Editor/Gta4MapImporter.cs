using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IVUnity.ECS;
using RageLib.Common;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

public static class Gta4MapImporter
{
    private static readonly HashSet<string> MapEntryTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wdr", ".wdd", ".wft", ".wtd", ".wpl", ".wbn", ".wbd"
    };

    private const string SourcePreference = "GTA4Unity.MapImport.LastSource";

    internal static bool IsImporting { get; private set; }

    [MenuItem("Tools/GTA IV/Import Map Resources")]
    internal static async void ChooseSource()
    {
        string previous = EditorPrefs.GetString(SourcePreference);
        string source = EditorUtility.OpenFolderPanel("Select the folder containing GTAIV.exe",
            Directory.Exists(previous) ? previous : "", "");
        if (string.IsNullOrEmpty(source)) return;
        EditorPrefs.SetString(SourcePreference, source);
        await RunImport(source, false);
    }

    [MenuItem("Tools/GTA IV/Import Map Resources", true)]
    private static bool CanImport() => !EditorApplication.isPlayingOrWillChangePlaymode && !IsImporting;

    public static async void ImportFromCommandLine()
    {
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, "-gta4Source");
        if (i < 0 || i + 1 >= args.Length)
        {
            Debug.LogError("Supply -gta4Source <folder containing GTAIV.exe>.");
            EditorApplication.Exit(1);
            return;
        }
        await RunImport(args[i + 1], Application.isBatchMode);
    }

    private static async Task RunImport(string source, bool exitWhenDone)
    {
        if (!CanImport()) return;
        IsImporting = true;
        EditorApplication.LockReloadAssemblies();
        int exitCode = 0;
        try
        {
            source = Path.GetFullPath(source);
            if (!File.Exists(Path.Combine(source, "GTAIV.exe")) &&
                File.Exists(Path.Combine(source, "GTAIV", "GTAIV.exe")))
                source = Path.Combine(source, "GTAIV");
            if (!File.Exists(Path.Combine(source, "GTAIV.exe")))
                throw new FileNotFoundException("Select a GTA IV installation folder containing GTAIV.exe.");

            string assets = Application.dataPath;
            string project = Path.GetDirectoryName(assets);
            string target = Path.Combine(assets, "StreamingAssets", MapResourcePack.Folder);
            string staging = Path.Combine(project, "Library", "Gta4MapImport-" + Guid.NewGuid().ToString("N"));
            var loader = new GTADatLoader(source, null);
            var key = new KeyUtilGTAIV().FindKey(source);
            if (key == null) throw new InvalidDataException("The selected folder is not a supported GTA IV installation.");
            KeyStore.SetKeyLoader(() => key);
            Debug.Log("[Gta4MapImporter] Indexing GTA IV archives...");
            try
            {
                await loader.IndexGameArchives();
                await Task.Run(() => WritePack(source, staging, loader));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                string backup = target + ".previous";
                if (Directory.Exists(backup))
                    throw new IOException("Previous import backup already exists: " + backup);
                if (Directory.Exists(target)) Directory.Move(target, backup);
                try
                {
                    Directory.Move(staging, target);
                }
                catch
                {
                    if (Directory.Exists(backup)) Directory.Move(backup, target);
                    throw;
                }
                if (Directory.Exists(backup))
                    Directory.Move(backup, Path.Combine(project, "Library", "Gta4MapPrevious-" + Guid.NewGuid().ToString("N")));
            }
            finally { loader.CloseGameArchives(); }
            AssetDatabase.Refresh();
            Debug.Log("[Gta4MapImporter] Import complete: " + target);
        }
        catch (Exception e)
        {
            exitCode = 1;
            Debug.LogException(e);
        }
        finally
        {
            IsImporting = false;
            EditorApplication.UnlockReloadAssemblies();
            if (exitWhenDone) EditorApplication.Exit(exitCode);
        }
    }

    private static void WritePack(string source, string staging, GTADatLoader loader)
    {
        Directory.CreateDirectory(staging);
        var entries = loader.gameFiles
            .Where(pair => MapEntryTypes.Contains(Path.GetExtension(pair.Key)))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        if (entries.Length == 0) throw new InvalidDataException("No map entries were found.");

        using (var index = new BinaryWriter(File.Create(Path.Combine(staging, MapResourcePack.IndexName))))
        {
            index.Write(MapResourcePack.Format);
            index.Write(entries.Length);
            int chunkId = -1;
            FileStream chunk = null;
            try
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    byte[] bytes = entry.Value.GetData();
                    if (chunk == null || chunk.Position + bytes.Length > MapResourcePack.ChunkLimit)
                    {
                        chunk?.Dispose();
                        chunk = File.Create(Path.Combine(staging, MapResourcePack.ChunkName(++chunkId)));
                    }
                    index.Write(entry.Key);
                    index.Write(chunkId);
                    index.Write(chunk.Position);
                    index.Write(bytes.Length);
                    index.Write(loader.baseGameWpls.Contains(entry.Key));
                    chunk.Write(bytes, 0, bytes.Length);
                    if ((i + 1) % 5000 == 0)
                        Debug.Log($"[Gta4MapImporter] Extracted {i + 1}/{entries.Length} entries");
                }
            }
            finally { chunk?.Dispose(); }
        }

        CopyLoose(source, staging, "common/data/gta.dat", required: true);
        CopyLoose(source, staging, "pc/textures/water.wtd");
        CopyLoose(source, staging, "pc/textures/loadingscreens.wtd");
        var definitions = new DatFileReader(source, "common/data/gta.dat");
        foreach (var entry in definitions.GetEntries("WATER"))
            foreach (var path in entry.Args) CopyLoose(source, staging, path);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string ext = Path.GetExtension(file);
            if (ext.Equals(".ide", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".wpl", StringComparison.OrdinalIgnoreCase))
                CopyLoose(source, staging, Path.GetRelativePath(source, file).Replace('\\', '/'));
        }

        var files = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
            .Select(path => new MapResourcePack.PackFile {
                path = Path.GetRelativePath(staging, path).Replace('\\', '/'),
                size = new FileInfo(path).Length
            })
            .OrderBy(file => file.path, StringComparer.Ordinal)
            .ToArray();
        var manifest = new MapResourcePack.Manifest {
            format = MapResourcePack.Format,
            id = Guid.NewGuid().ToString("N"),
            files = files
        };
        File.WriteAllText(Path.Combine(staging, MapResourcePack.ManifestName), JsonUtility.ToJson(manifest, true));
        Debug.Log($"[Gta4MapImporter] Packed {entries.Length} map resources, {files.Sum(f => f.size) / (1024.0 * 1024 * 1024):F2} GiB");
    }

    private static void CopyLoose(string source, string staging, string relative, bool required = false)
    {
        string input = MapResourcePack.LocalPath(source, relative);
        if (!File.Exists(input))
        {
            if (required) throw new FileNotFoundException("Required map file is missing.", input);
            return;
        }
        string output = MapResourcePack.LocalPath(staging, relative.ToLowerInvariant());
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        File.Copy(input, output, overwrite: true);
    }
}

public sealed class Gta4MapBuildCheck : IPreprocessBuildWithReport
{
    public int callbackOrder => 0;

    public void OnPreprocessBuild(BuildReport report)
    {
        if (report.summary.platform == BuildTarget.Android)
        {
            if (!Gta4AndroidBuild.InProgress)
                throw new BuildFailedException("Use Tools > GTA IV > Build Android APK to keep the map data separate.");
            return;
        }
        if (report.summary.platform == BuildTarget.iOS)
        {
            if (Directory.Exists(Path.Combine(Application.streamingAssetsPath, MapResourcePack.Folder)))
                throw new BuildFailedException("Use Tools > GTA IV > Export iOS Xcode Project to keep the map data separate.");
            return;
        }
        string manifest = Path.Combine(Application.streamingAssetsPath, MapResourcePack.Folder, MapResourcePack.ManifestName);
        if (!File.Exists(manifest))
            throw new BuildFailedException("Import the GTA IV map first using Tools > GTA IV > Import Map Resources.");
    }
}
