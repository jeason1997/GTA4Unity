using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using IVUnity.ECS;
using UnityEditor;
using UnityEngine;

internal sealed class Gta4ExternalResourcesWindow : EditorWindow
{
    private const string StartupKey = "GTA4Unity.ExternalResources.StartupChecked";
    private CancellationTokenSource download;
    private string status;
    private bool failed;

    private static string Streaming => Application.streamingAssetsPath;
    private static string AutoPbrPath => Path.Combine(Streaming, Gta4AutoPbrInstaller.Folder);
    private static bool MapPresent =>
        File.Exists(Path.Combine(Streaming, MapResourcePack.Folder, MapResourcePack.ManifestName)) &&
        File.Exists(Path.Combine(Streaming, MapResourcePack.Folder, MapResourcePack.IndexName)) &&
        File.Exists(Path.Combine(Streaming, MapResourcePack.Folder, MapResourcePack.ChunkName(0)));

    [MenuItem("Tools/GTA IV/External Resources")]
    internal static void Open()
    {
        var window = GetWindow<Gta4ExternalResourcesWindow>("GTA IV 资源");
        window.minSize = new Vector2(520, 260);
    }

    [InitializeOnLoadMethod]
    private static void CheckOnEditorOpen()
    {
        if (Application.isBatchMode) return;
        EditorApplication.delayCall += () =>
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || SessionState.GetBool(StartupKey, false)) return;
            SessionState.SetBool(StartupKey, true);
            if (!MapPresent || !Gta4AutoPbrInstaller.Exists(AutoPbrPath)) Open();
        };
    }

    private void OnEnable() => EditorApplication.playModeStateChanged += OnPlayModeChanged;
    private void OnDisable()
    {
        EditorApplication.playModeStateChanged -= OnPlayModeChanged;
        download?.Cancel();
    }

    private void OnPlayModeChanged(PlayModeStateChange state)
    {
        if (state != PlayModeStateChange.ExitingEditMode || download == null) return;
        EditorApplication.isPlaying = false;
        ShowNotification(new GUIContent("请先完成或取消 AutoPBR 导入。"));
    }

    private void OnInspectorUpdate() => Repaint();

    private void OnGUI()
    {
        bool hasMap = MapPresent;
        bool hasAutoPbr = Gta4AutoPbrInstaller.Exists(AutoPbrPath);
        EditorGUILayout.LabelField("GTA IV 地图", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(hasMap ? "地图资源已就绪。" :
            "未找到地图资源。请选择包含 GTAIV.exe 的游戏目录。", hasMap ? MessageType.Info : MessageType.Error);
        using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode ||
            Gta4MapImporter.IsImporting || download != null))
        {
            if (GUILayout.Button("选择 GTA IV 目录并导入")) Gta4MapImporter.ChooseSource();
        }
        if (Gta4MapImporter.IsImporting)
            EditorGUILayout.LabelField("地图正在导入，进度见 Unity Console。");

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("AutoPBR", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(hasAutoPbr ? "作者材质包已就绪。" :
            "可选。没有材质包时，游戏继续使用原有 HDRP 材质。", MessageType.Info);
        using (new EditorGUI.DisabledScope(hasAutoPbr || EditorApplication.isPlayingOrWillChangePlaymode ||
            Gta4MapImporter.IsImporting || download != null))
        {
            if (GUILayout.Button("从官方 GitHub 下载并导入")) StartDownload();
        }
        if (download != null && GUILayout.Button("取消下载"))
        {
            status = "正在取消…";
            download.Cancel();
        }
        if (!string.IsNullOrEmpty(status))
            EditorGUILayout.HelpBox(status, failed ? MessageType.Error : MessageType.Info);
    }

    private async void StartDownload()
    {
        if (download != null || EditorApplication.isPlayingOrWillChangePlaymode ||
            Gta4MapImporter.IsImporting || Gta4AutoPbrInstaller.Exists(AutoPbrPath)) return;
        download = new CancellationTokenSource();
        var token = download.Token;
        string destination = AutoPbrPath;
        string work = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Library", "Gta4AutoPbrImport");
        failed = false;
        status = "正在连接官方仓库…";
        EditorApplication.LockReloadAssemblies();
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (this == null || download == null || token.IsCancellationRequested) return;
                status = message;
                Repaint();
            });
            await Task.Run(() => Gta4AutoPbrInstaller.InstallAsync(destination, work, progress, token), token);
            AssetDatabase.Refresh();
            status = "AutoPBR 已导入项目。";
        }
        catch (OperationCanceledException)
        {
            status = "已取消。下次导入会校验并复用已下载的文件。";
        }
        catch (Exception exception)
        {
            failed = true;
            status = "AutoPBR 导入失败：" + exception.Message;
            Debug.LogException(exception);
        }
        finally
        {
            download.Dispose();
            download = null;
            EditorApplication.UnlockReloadAssemblies();
            if (this != null) Repaint();
        }
    }
}
