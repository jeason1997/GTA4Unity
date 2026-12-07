using System;
using System.IO;
using System.Linq;
using IVUnity.ECS;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
#if UNITY_IOS
using UnityEditor.iOS.Xcode;
#endif
using UnityEngine;

public static class Gta4IosBuild
{
    [MenuItem("Tools/GTA IV/Export iOS Xcode Project")]
    private static void ChooseOutput()
    {
        string output = EditorUtility.SaveFolderPanel("Export iOS Xcode Project", "", "GTA4Unity-iOS");
        if (!string.IsNullOrEmpty(output)) Export(output);
    }

    [MenuItem("Tools/GTA IV/Export iOS Xcode Project", true)]
    private static bool CanExport() => !EditorApplication.isPlayingOrWillChangePlaymode && !Gta4MapImporter.IsImporting;

    public static void ExportFromCommandLine()
    {
        var args = Environment.GetCommandLineArgs();
        int option = Array.IndexOf(args, "-gta4Xcode");
        if (option < 0 || option + 1 >= args.Length)
            throw new ArgumentException("Supply -gta4Xcode <output directory>.");
        Export(args[option + 1]);
    }

    private static void Export(string output)
    {
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.iOS)
            throw new BuildFailedException("Switch the active Build Profile to iOS first.");

        string projectLibrary = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Library");
        var localPacks = new[]
        {
            (Source: Path.Combine(Application.streamingAssetsPath, MapResourcePack.Folder),
                Staging: Path.Combine(projectLibrary, "Gta4IosExportMap")),
            (Source: Path.Combine(Application.streamingAssetsPath, "z_gta4rtx_autopbr"),
                Staging: Path.Combine(projectLibrary, "Gta4IosExportAutoPbr"))
        };
        foreach (var pack in localPacks)
            if (Directory.Exists(pack.Staging) || File.Exists(pack.Staging + ".meta"))
                throw new BuildFailedException("Restore the previous export's asset folder from " + pack.Staging);

        output = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        try
        {
            bool refresh = false;
            foreach (var pack in localPacks)
            {
                if (!Directory.Exists(pack.Source)) continue;
                Directory.Move(pack.Source, pack.Staging);
                if (File.Exists(pack.Source + ".meta")) File.Move(pack.Source + ".meta", pack.Staging + ".meta");
                refresh = true;
            }
            if (refresh) AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                target = BuildTarget.iOS,
                locationPathName = output,
                scenes = EditorBuildSettings.scenes.Where(scene => scene.enabled).Select(scene => scene.path).ToArray()
            });
            if (report.summary.result != BuildResult.Succeeded)
                throw new BuildFailedException("iOS export result: " + report.summary.result);
            Debug.Log("GTA4_IOS_EXPORT_SUCCESS: " + output);
        }
        finally
        {
            bool refresh = false;
            foreach (var pack in localPacks)
            {
                if (!Directory.Exists(pack.Staging)) continue;
                if (Directory.Exists(pack.Source)) Directory.Delete(pack.Source);
                Directory.Move(pack.Staging, pack.Source);
                if (File.Exists(pack.Staging + ".meta"))
                {
                    File.Copy(pack.Staging + ".meta", pack.Source + ".meta", overwrite: true);
                    File.Delete(pack.Staging + ".meta");
                }
                refresh = true;
            }
            if (refresh) AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }
    }
}

#if UNITY_IOS
public sealed class Gta4IosFileSharing : IPostprocessBuildWithReport
{
    public int callbackOrder => 100;

    public void OnPostprocessBuild(BuildReport report)
    {
        if (report.summary.platform != BuildTarget.iOS) return;
        string path = Path.Combine(report.summary.outputPath, "Info.plist");
        var plist = new PlistDocument();
        plist.ReadFromFile(path);
        plist.root.SetBoolean("UIFileSharingEnabled", true);
        plist.root.SetBoolean("LSSupportsOpeningDocumentsInPlace", true);
        plist.WriteToFile(path);
    }
}
#endif
