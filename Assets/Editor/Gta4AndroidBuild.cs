using System;
using System.IO;
using System.Linq;
using IVUnity.ECS;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Rendering;

public static class Gta4AndroidBuild
{
    internal static bool InProgress { get; private set; }

    [MenuItem("Tools/GTA IV/Build Android APK")]
    private static void ChooseOutput()
    {
        string output = EditorUtility.SaveFilePanel("Build APK (map data is deployed separately)", "", "GTA4Unity", "apk");
        if (!string.IsNullOrEmpty(output)) Build(output);
    }

    [MenuItem("Tools/GTA IV/Build Android APK", true)]
    private static bool CanBuild() => !EditorApplication.isPlayingOrWillChangePlaymode && !Gta4MapImporter.IsImporting;

    public static void BuildFromCommandLine()
    {
        string[] args = Environment.GetCommandLineArgs();
        int argument = Array.IndexOf(args, "-gta4Apk");
        if (argument < 0 || argument + 1 >= args.Length)
            throw new ArgumentException("Supply -gta4Apk <output.apk>.");
        Build(args[argument + 1]);
    }

    private static void Build(string output)
    {
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android)
            throw new BuildFailedException("Switch the active Build Profile to Android first.");

        string map = Path.Combine(Application.streamingAssetsPath, MapResourcePack.Folder);
        if (!File.Exists(Path.Combine(map, MapResourcePack.ManifestName)))
            throw new BuildFailedException("Import the GTA IV map first using Tools > GTA IV > Import Map Resources.");

        string project = Path.GetDirectoryName(Application.dataPath);
        string staged = Path.Combine(project, "Library", "Gta4AndroidBuildMap");
        if (Directory.Exists(staged))
            throw new BuildFailedException("Restore the previous build's map folder from " + staged);
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        bool oldAutoGraphics = PlayerSettings.GetUseDefaultGraphicsAPIs(BuildTarget.Android);
        var oldGraphics = PlayerSettings.GetGraphicsAPIs(BuildTarget.Android);
        var oldArchitecture = PlayerSettings.Android.targetArchitectures;
        var namedTarget = NamedBuildTarget.Android;
        var oldBackend = PlayerSettings.GetScriptingBackend(namedTarget);
        bool oldBundle = EditorUserBuildSettings.buildAppBundle;
        bool oldExpansion = PlayerSettings.Android.splitApplicationBinary;
        string mapMeta = map + ".meta";
        string stagedMeta = staged + ".meta";
        Directory.Move(map, staged);
        try
        {
            if (File.Exists(mapMeta)) File.Move(mapMeta, stagedMeta);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            InProgress = true;
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { GraphicsDeviceType.Vulkan, GraphicsDeviceType.OpenGLES3 });
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            PlayerSettings.SetScriptingBackend(namedTarget, ScriptingImplementation.IL2CPP);
            EditorUserBuildSettings.buildAppBundle = false;
            PlayerSettings.Android.splitApplicationBinary = false;
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = EditorBuildSettings.scenes.Where(scene => scene.enabled).Select(scene => scene.path).ToArray(),
                target = BuildTarget.Android,
                locationPathName = output
            });
            if (report.summary.result != BuildResult.Succeeded)
                throw new BuildFailedException("Android build result: " + report.summary.result);
            Debug.Log("GTA4_ANDROID_BUILD_SUCCESS: " + output);
        }
        finally
        {
            InProgress = false;
            PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, oldGraphics);
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, oldAutoGraphics);
            PlayerSettings.Android.targetArchitectures = oldArchitecture;
            PlayerSettings.SetScriptingBackend(namedTarget, oldBackend);
            EditorUserBuildSettings.buildAppBundle = oldBundle;
            PlayerSettings.Android.splitApplicationBinary = oldExpansion;
            if (Directory.Exists(map)) Directory.Delete(map);
            Directory.Move(staged, map);
            if (File.Exists(stagedMeta))
            {
                File.Copy(stagedMeta, mapMeta, overwrite: true);
                File.Delete(stagedMeta);
            }
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }

        Debug.Log("Deploy the project GTAIVMap folder to Android/data/" +
                  PlayerSettings.GetApplicationIdentifier(namedTarget) + "/files/GTAIVMap");
    }
}
