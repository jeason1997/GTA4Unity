using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

internal static class Gta4WindowsHdrpBuild
{
    private const string VariantFolder = "Assets/Resources/Gta4WindowsMapVariants";

    private static void IncludeMapMaterialVariants()
    {
        var template = AssetDatabase.LoadAssetAtPath<Material>("Assets/Resources/PcLighting/MapLit.mat");
        if (template == null) throw new BuildFailedException("Missing HDRP map material.");
        if (AssetDatabase.IsValidFolder(VariantFolder))
            throw new BuildFailedException($"Temporary build asset directory already exists: {VariantFolder}");
        AssetDatabase.CreateFolder("Assets/Resources", "Gta4WindowsMapVariants");
        var placeholder = new Texture2D(1, 1, TextureFormat.RGBA32, false, true);
        placeholder.SetPixel(0, 0, Color.white);
        placeholder.Apply();
        AssetDatabase.CreateAsset(placeholder, $"{VariantFolder}/MapVariantTexture.asset");
        // The material resolver assigns these keywords when the map streams in.
        // Serialize representative materials so the player compiler sees those combinations.
        for (int surface = 0; surface < 5; surface++)
        for (int normal = 0; normal < 2; normal++)
        for (int materialType = 0; materialType < 3; materialType++)
        {
            bool transparent = surface >= 3;
            bool glass = surface == 4;
            if (glass && materialType != 0) continue;
            var material = new Material(template)
            {
                name = $"MapLit-{surface}-{normal}-{materialType}",
                enableInstancing = true
            };
            material.SetFloat("_SurfaceType", transparent ? 1 : 0);
            material.SetFloat("_AlphaCutoffEnable", surface is 1 or 2 ? 1 : 0);
            material.SetFloat("_DoubleSidedEnable", surface == 2 ? 1 : 0);
            material.SetTexture("_NormalMap", normal == 1 ? placeholder : null);
            if (materialType == 1)
            {
                material.SetFloat("_MaterialID", 4f);
                material.SetTexture("_SpecularColorMap", placeholder);
            }
            if (materialType == 2)
                material.SetTexture("_EmissiveColorMap", placeholder);
            if (glass)
            {
                material.SetFloat("_EnableBlendModePreserveSpecularLighting", 1f);
                material.SetFloat("_ReceivesSSRTransparent", 1f);
                material.SetFloat("_TransparentDepthPrepassEnable", 1f);
            }
            HDMaterial.ValidateMaterial(material);
            AssetDatabase.CreateAsset(material, $"{VariantFolder}/{material.name}.mat");
        }
        AssetDatabase.SaveAssets();
    }
    public static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        int outputIndex = Array.IndexOf(args, "-gta4WindowsOutput") + 1;
        if (outputIndex == 0 || outputIndex >= args.Length)
            throw new BuildFailedException("Missing Win64 output path.");

        var hdrp = AssetDatabase.LoadAssetAtPath<HDRenderPipelineAsset>("Assets/PC Rendering/MapHDRP.asset");
        if (hdrp == null) throw new BuildFailedException("Missing Windows HDRP asset.");
        const string settingsPath = "ProjectSettings/GraphicsSettings.asset";
        byte[] originalSettings = File.ReadAllBytes(settingsPath);
        var originalGraphicsApis = PlayerSettings.GetGraphicsAPIs(BuildTarget.StandaloneWindows64);
        bool originalDefaultGraphicsApis = PlayerSettings.GetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64);
        var originalBackend = PlayerSettings.GetScriptingBackend(NamedBuildTarget.Standalone);
        if (AssetDatabase.IsValidFolder(VariantFolder))
            throw new BuildFailedException($"Temporary build asset directory already exists: {VariantFolder}");
        try
        {
            IncludeMapMaterialVariants();
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.Direct3D12 });
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
            var graphics = new SerializedObject(GraphicsSettings.GetGraphicsSettings());
            graphics.FindProperty("m_CustomRenderPipeline").objectReferenceValue = hdrp;
            graphics.ApplyModifiedPropertiesWithoutUndo();
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                target = BuildTarget.StandaloneWindows64,
                scenes = Array.ConvertAll(Array.FindAll(EditorBuildSettings.scenes, scene => scene.enabled), scene => scene.path),
                locationPathName = Path.GetFullPath(args[outputIndex]),
                extraScriptingDefines = new[] { "GTA4_WINDOWS_HDRP_ONLY" },
                options = BuildOptions.None
            });
            if (report.summary.result != BuildResult.Succeeded)
                throw new BuildFailedException($"GTA4Unity Win64 build failed: {report.summary.result}");
            Debug.Log($"GTA4_WIN64_HDRP bytes={report.summary.totalSize} path={report.summary.outputPath}");
        }
        finally
        {
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, originalGraphicsApis);
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, originalDefaultGraphicsApis);
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, originalBackend);
            File.WriteAllBytes(settingsPath, originalSettings);
            AssetDatabase.DeleteAsset(VariantFolder);
        }
    }
}
