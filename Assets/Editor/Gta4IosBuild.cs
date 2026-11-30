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

        string map = Path.Combine(Application.streamingAssetsPath, MapResourcePack.Folder);
        string staged = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Library", "Gta4IosExportMap");
        if (Directory.Exists(staged) || File.Exists(staged + ".meta"))
            throw new BuildFailedException("Restore the previous export's map folder from " + staged);

        output = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        bool hasMap = Directory.Exists(map);
        if (hasMap) Directory.Move(map, staged);
        try
        {
            if (hasMap)
            {
                if (File.Exists(map + ".meta")) File.Move(map + ".meta", staged + ".meta");
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            }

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
            if (hasMap)
            {
                if (Directory.Exists(map)) Directory.Delete(map);
                Directory.Move(staged, map);
                if (File.Exists(staged + ".meta"))
                {
                    File.Copy(staged + ".meta", map + ".meta", overwrite: true);
                    File.Delete(staged + ".meta");
                }
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            }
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
