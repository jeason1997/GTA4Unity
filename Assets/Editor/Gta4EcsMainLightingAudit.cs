using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IVUnity.ECS;
using Unity.Entities;
using Unity.Transforms;
using IVUnity.ECS.GameMode;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.UIElements;
using IVUnity.ECS.UI;

internal static class Gta4EcsMainLightingAudit
{
    private const string Running = "Gta4.EcsMainLightingAudit";
    private const string SaveKey = "IVUnity.Display.v1.Desktop.LightingAudit";
    private static RenderTexture target;
    private static double readyTime;
    private static double nextDiagnostic;
    private static int travelStage;
    private static int stableInstanceCount;
    private static LocalTransform startTransform;

    public static void Run()
    {
        var arguments = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(arguments, "-gta4AuditMode");
        if (index < 0 || index + 1 >= arguments.Length ||
            !int.TryParse(arguments[index + 1], out int mode) || mode < 0 || mode > 4 ||
            Array.IndexOf(arguments, "-gta4LightingAuditProfile") < 0)
            throw new InvalidOperationException("Specify a lighting mode and the isolated audit profile.");
        SessionState.SetInt(Running, mode);
        if (Array.IndexOf(arguments, "-gta4ReadSavedMode") < 0)
        {
            PlayerPrefs.SetString(SaveKey, JsonUtility.ToJson(new DisplayOptions { lightingMode = mode }));
            PlayerPrefs.Save();
        }
        else if (JsonUtility.FromJson<DisplayOptions>(PlayerPrefs.GetString(SaveKey, "{}")).lightingMode != mode)
        {
            Debug.LogError($"GTA4_ECSMAIN restart could not read saved mode={mode}");
            Finish(1);
            return;
        }
        EditorSceneManager.OpenScene("Assets/Scenes/ECSMain.unity");
        EditorApplication.EnterPlaymode();
    }

    [InitializeOnLoadMethod]
    private static void Register()
    {
        if (SessionState.GetInt(Running, -1) < 0) return;
        EditorApplication.update += Check;
        EditorApplication.quitting += Restore;
    }

    private static void Check()
    {
        if (!EditorApplication.isPlaying) return;
        var mode = SessionState.GetInt(Running, 0);
        if (EditorApplication.timeSinceStartup > 320)
        {
            Debug.LogError("GTA4_ECSMAIN timeout waiting for the streamed DXR scene");
            Finish(1);
            return;
        }
        var world = World.DefaultGameObjectInjectionWorld;
        var camera = Camera.main;
        if (EditorApplication.timeSinceStartup >= nextDiagnostic)
        {
            nextDiagnostic = EditorApplication.timeSinceStartup + 10;
            var currentPipeline = RenderPipelineManager.currentPipeline;
            var rtas = camera != null ? HDCamera.GetOrCreate(camera).rayTracingAccelerationStructure : null;
            Debug.Log($"GTA4_ECSMAIN waiting mode={mode} active={GameSettings.ActiveLightingMode} camera={camera?.name} pipeline={currentPipeline?.GetType().Name} rtas={rtas?.GetInstanceCount() ?? 0}");
        }
        if (world == null || !world.IsCreated || camera == null || GameSettings.ActiveLightingMode != mode) return;
        if (target == null)
        {
            target = new RenderTexture(1280, 800, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            camera.targetTexture = target;
        }
        if (!GameSettings.IsHardwareLighting(mode))
        {
            if (RenderPipelineManager.currentPipeline is not UnityEngine.Rendering.Universal.UniversalRenderPipeline ||
                UnityEngine.Object.FindFirstObjectByType<SettingsMenu>() == null) return;
            Finish(VerifyMenu(mode) ? 0 : 1);
            return;
        }
        using var ready = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<GameReadyTag>());
        if (ready.IsEmpty) return;
        if (RenderPipelineManager.currentPipeline is not HDRenderPipeline pipeline || !pipeline.rayTracingSupported) return;
        var hdCamera = HDCamera.GetOrCreate(camera);
        int count = (int)(hdCamera.rayTracingAccelerationStructure?.GetInstanceCount() ?? 0);
        if (travelStage != 0)
        {
            using var possessed = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<Possessed>(), ComponentType.ReadWrite<LocalTransform>());
            if (possessed.CalculateEntityCount() != 1) return;
            if (travelStage == 1 && count == 0)
            {
                world.EntityManager.SetComponentData(possessed.GetSingletonEntity(), startTransform);
                travelStage = 2;
                Debug.Log($"GTA4_ECSMAIN mode={mode} stream-out rtas=0");
            }
            else if (travelStage == 2 && count > 0)
            {
                Debug.Log($"GTA4_ECSMAIN mode={mode} stream-reload rtas={count}");
                Finish(VerifyMenu(mode) ? 0 : 1);
            }
            return;
        }
        if (count == 0) return;
        using var pending = world.EntityManager.CreateEntityQuery(
            ComponentType.ReadOnly<WorldInstanceTag>(), ComponentType.ReadOnly<StreamingState>());
        pending.SetSharedComponentFilter(new StreamingState { Value = StreamingStateValue.Pending });
        if (!pending.IsEmpty || count != stableInstanceCount)
        {
            stableInstanceCount = count;
            readyTime = EditorApplication.timeSinceStartup;
            return;
        }
        if (EditorApplication.timeSinceStartup - readyTime < 8) return;
        bool gi = hdCamera.volumeStack.GetComponent<GlobalIllumination>().enable.value;
        bool path = hdCamera.volumeStack.GetComponent<PathTracing>().enable.value;
        if (gi != (mode == GameSettings.RealtimeRayTracing) || path != (mode == GameSettings.PathTracing))
        {
            Debug.LogError($"GTA4_ECSMAIN unexpected mode={mode} gi={gi} path={path}");
            Finish(1);
            return;
        }
        if (path && !pipeline.IsFrameCompleted(hdCamera)) return;
        var previous = RenderTexture.active;
        RenderTexture.active = target;
        var image = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
        image.ReadPixels(new Rect(0, 0, image.width, image.height), 0, 0);
        File.WriteAllBytes($"Library/GTA4-ECSMain-Lighting-{mode}.png", image.EncodeToPNG());
        RenderTexture.active = previous;
        UnityEngine.Object.Destroy(image);
        Debug.Log($"GTA4_ECSMAIN scene={camera.gameObject.scene.name} mode={mode} gi={gi} path={path} rtas={count}");
        using var focus = world.EntityManager.CreateEntityQuery(
            ComponentType.ReadOnly<Possessed>(), ComponentType.ReadWrite<LocalTransform>());
        if (focus.CalculateEntityCount() != 1)
        {
            Debug.LogError("GTA4_ECSMAIN could not identify the streaming focus entity");
            Finish(1);
            return;
        }
        var focusEntity = focus.GetSingletonEntity();
        startTransform = world.EntityManager.GetComponentData<LocalTransform>(focusEntity);
        var far = startTransform;
        far.Position.x += 10000;
        world.EntityManager.SetComponentData(focusEntity, far);
        travelStage = 1;
    }

    private static bool VerifyMenu(int startupMode)
    {
        var menu = UnityEngine.Object.FindFirstObjectByType<SettingsMenu>();
        var document = menu?.GetComponent<UIDocument>();
        var open = document?.rootVisualElement.Q<Button>("settings-open");
        var row = document?.rootVisualElement.Q("settings-lighting-mode");
        var forward = row?.Query<Button>().ToList().Find(button => button.text == "›");
        var value = row?.Q<Label>(className: "settings-value");
        if (open == null || forward == null || value == null)
        {
            Debug.LogError("GTA4_ECSMAIN could not locate the lighting menu");
            return false;
        }
        var invoke = typeof(Clickable).GetMethod("Invoke", BindingFlags.Instance | BindingFlags.NonPublic,
            null, new[] { typeof(EventBase) }, null);
        if (invoke == null) throw new MissingMethodException("Clickable.Invoke");
        invoke.Invoke(open.clickable, new object[] { null });
        bool mobileAudit = Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4AuditMobileMenu") >= 0;
        if (mobileAudit && (EditorUserBuildSettings.activeBuildTarget != BuildTarget.iOS || GameSettings.HardwareLightingPlatform))
        {
            Debug.LogError("GTA4_ECSMAIN mobile audit did not run on the iOS target");
            return false;
        }
        var pipelineAssets = new List<HDRenderPipelineAsset>();
        bool includesHdrp = EditorUserBuildSettings.activeBuildTarget.TryGetRenderPipelineAssets(pipelineAssets);
        if (includesHdrp == mobileAudit)
        {
            Debug.LogError($"GTA4_ECSMAIN unexpected HDRP build resources target={EditorUserBuildSettings.activeBuildTarget} included={includesHdrp}");
            return false;
        }
        Debug.Log($"GTA4_ECSMAIN build target={EditorUserBuildSettings.activeBuildTarget} hdrp={includesHdrp}");
        var order = mobileAudit ? new[] { 0, 1, 2 } : new[] { 0, GameSettings.RealtimeRayTracing, GameSettings.PathTracing, 1, 2 };
        int start = Array.IndexOf(order, startupMode);
        for (int offset = 1; offset <= order.Length; offset++)
        {
            int expected = order[(start + offset) % order.Length];
            invoke.Invoke(forward.clickable, new object[] { null });
            var saved = JsonUtility.FromJson<DisplayOptions>(PlayerPrefs.GetString(SaveKey, "{}"));
            bool restart = GameSettings.IsHardwareLighting(startupMode) != GameSettings.IsHardwareLighting(expected);
            if (GameSettings.Current.lightingMode != expected || saved.lightingMode != expected ||
                value.text.Contains("重启后生效", StringComparison.Ordinal) != restart ||
                GameSettings.ActiveLightingMode != (restart ? startupMode : expected))
            {
                Debug.LogError($"GTA4_ECSMAIN menu failed expected={expected} actual={GameSettings.Current.lightingMode} saved={saved.lightingMode} label={value.text}");
                return false;
            }
            Debug.Log($"GTA4_ECSMAIN menu selected={expected} saved={saved.lightingMode} restart={restart}");
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4KeepAuditPrefs") >= 0)
        {
            invoke.Invoke(forward.clickable, new object[] { null });
            Debug.Log($"GTA4_ECSMAIN menu persisted for restart={GameSettings.Current.lightingMode}");
        }
        return true;
    }

    private static void Restore()
    {
        if (SessionState.GetInt(Running, -1) < 0) return;
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4KeepAuditPrefs") < 0)
            PlayerPrefs.DeleteKey(SaveKey);
        PlayerPrefs.Save();
        SessionState.EraseInt(Running);
    }

    private static void Finish(int result)
    {
        EditorApplication.update -= Check;
        Restore();
        EditorApplication.Exit(result);
    }
}
