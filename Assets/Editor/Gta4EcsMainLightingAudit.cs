using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using IVUnity.ECS;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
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
    private static bool positioned;
    private static int currentView;
    private static bool aoDisabledForComparison;
    private static double screenCaptureTime;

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
            bool checkFsr = Array.IndexOf(arguments, "-gta4AuditFsr") >= 0;
            PlayerPrefs.SetString(SaveKey, JsonUtility.ToJson(new DisplayOptions
            {
                lightingMode = mode,
                renderPercent = checkFsr ? 70 : 100,
                fsr = true
            }));
            PlayerPrefs.Save();
        }
        else if (JsonUtility.FromJson<DisplayOptions>(PlayerPrefs.GetString(SaveKey, "{}")).lightingMode != mode)
        {
            Debug.LogError($"GTA4_ECSMAIN restart could not read saved mode={mode}");
            Finish(1);
            return;
        }
        EditorSceneManager.OpenScene("Assets/Scenes/ECSMain.unity");
        if (!Application.isBatchMode && Array.IndexOf(arguments, "-gta4AuditScreen") >= 0)
        {
            var gameView = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            if (gameView != null) EditorWindow.GetWindow(gameView).Focus();
        }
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
        var arguments = Environment.GetCommandLineArgs();
        bool screen = Array.IndexOf(arguments, "-gta4AuditScreen") >= 0;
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
        if (target == null && !screen)
        {
            target = new RenderTexture(1280, 800, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            target.Create();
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
        int view = Array.IndexOf(arguments, "-gta4AuditView", currentView);
        if (view >= 0 && !positioned)
        {
            using var control = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<Possessed>(), ComponentType.ReadWrite<LocalTransform>(),
                ComponentType.ReadWrite<FlyingCameraSettings>());
            if (control.CalculateEntityCount() != 1) return;
            float Parse(int offset) => float.Parse(arguments[view + offset], CultureInfo.InvariantCulture);
            var entity = control.GetSingletonEntity();
            var settings = world.EntityManager.GetComponentData<FlyingCameraSettings>(entity);
            settings.Yaw = Parse(4);
            settings.Pitch = Parse(5);
            world.EntityManager.SetComponentData(entity, settings);
            world.EntityManager.SetComponentData(entity, LocalTransform.FromPositionRotation(
                new float3(Parse(1), Parse(2), Parse(3)),
                quaternion.Euler(math.radians(settings.Pitch), math.radians(settings.Yaw), 0f)));
            positioned = true;
            stableInstanceCount = 0;
            readyTime = EditorApplication.timeSinceStartup;
            return;
        }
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
        if ((!screen || screenCaptureTime == 0) && !VerifyLodVisibility(world.EntityManager))
        {
            Finish(1);
            return;
        }
        if (screen)
        {
            var loading = LoadingScreenView.Instance;
            var loadingRoot = loading != null ? loading.GetComponent<UIDocument>().rootVisualElement?.Q("loading-root") : null;
            if (!LoadingState.Finished || loadingRoot?.resolvedStyle.display == DisplayStyle.Flex) return;
            string capture = $"Library/GTA4-ECSMain-Screen-{mode}.png";
            if (screenCaptureTime == 0)
            {
                File.Delete(capture);
                ScreenCapture.CaptureScreenshot(Path.GetFullPath(capture));
                screenCaptureTime = EditorApplication.timeSinceStartup;
                return;
            }
            if (!File.Exists(capture))
            {
                if (EditorApplication.timeSinceStartup - screenCaptureTime > 15)
                {
                    Debug.LogError("GTA4_ECSMAIN screen capture did not produce a file");
                    Finish(1);
                }
                return;
            }
            var frame = new Texture2D(2, 2);
            if (!frame.LoadImage(File.ReadAllBytes(capture)))
            {
                UnityEngine.Object.Destroy(frame);
                return;
            }
            int lit = 0;
            foreach (var pixel in frame.GetPixels32())
                if (pixel.r >= 16 || pixel.g >= 16 || pixel.b >= 16) lit++;
            var savedTarget = RenderTexture.active;
            var sourceFrame = camera.targetTexture;
            RenderTexture.active = sourceFrame;
            var sourceSample = new Texture2D(sourceFrame.width, sourceFrame.height, TextureFormat.RGB24, false);
            sourceSample.ReadPixels(new Rect(0, 0, sourceFrame.width, sourceFrame.height), 0, 0);
            RenderTexture.active = savedTarget;
            float difference = 0;
            for (int y = 1; y < 9; y++)
            for (int x = 1; x < 9; x++)
            {
                var screenPixel = frame.GetPixel(x * frame.width / 10, y * frame.height / 10);
                var sourcePixel = sourceSample.GetPixel(x * sourceFrame.width / 10, y * sourceFrame.height / 10);
                difference += Mathf.Abs(screenPixel.grayscale - sourcePixel.grayscale);
            }
            UnityEngine.Object.Destroy(sourceSample);
            bool presented = lit >= frame.width * frame.height / 10 && difference / 64 < .12f;
            Debug.Log($"GTA4_ECSMAIN screen mode={mode} output={frame.width}x{frame.height} internal={hdCamera.actualWidth}x{hdCamera.actualHeight} lit={lit} sceneDifference={difference / 64:F3}");
            UnityEngine.Object.Destroy(frame);
            Finish(presented ? 0 : 1);
            return;
        }
        if (Array.IndexOf(arguments, "-gta4AuditFsr") >= 0)
        {
            var settings = ((HDRenderPipelineAsset)GraphicsSettings.currentRenderPipeline).currentPlatformRenderPipelineSettings.dynamicResolutionSettings;
            bool expectedSize = hdCamera.actualWidth == Mathf.RoundToInt(target.width * .7f) &&
                                hdCamera.actualHeight == Mathf.RoundToInt(target.height * .7f);
            bool matches = expectedSize && (path
                ? camera.targetTexture != target && !settings.enabled
                : settings.enabled && settings.upsampleFilter == DynamicResUpscaleFilter.EdgeAdaptiveScalingUpres);
            string scaling = path ? "Path FSR output" : settings.upsampleFilter.ToString();
            Debug.Log($"GTA4_ECSMAIN scaling output={target.width}x{target.height} internal={hdCamera.actualWidth}x{hdCamera.actualHeight} filter={scaling} mode={mode}");
            if (!matches)
            {
                Finish(1);
                return;
            }
        }
        var previous = RenderTexture.active;
        RenderTexture.active = target;
        var image = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
        image.ReadPixels(new Rect(0, 0, image.width, image.height), 0, 0);
        var pixels = image.GetRawTextureData<byte>();
        int litPixels = 0;
        for (int i = 0; i < pixels.Length; i += 3)
            if (pixels[i] >= 16 || pixels[i + 1] >= 16 || pixels[i + 2] >= 16) litPixels++;
        if (litPixels < image.width * image.height / 10)
        {
            RenderTexture.active = previous;
            UnityEngine.Object.Destroy(image);
            Debug.LogError($"GTA4_ECSMAIN mode={mode} output is blank");
            Finish(1);
            return;
        }
        if (path && Array.IndexOf(arguments, "-gta4AuditFsr") >= 0)
        {
            var bilinear = RenderTexture.GetTemporary(target.width, target.height, 0,
                RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Graphics.Blit(camera.targetTexture, bilinear);
            RenderTexture.active = bilinear;
            var reference = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
            reference.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
            var bilinearPixels = reference.GetRawTextureData<byte>();
            long difference = 0;
            for (int i = 0; i < pixels.Length; i++) difference += Math.Abs(pixels[i] - bilinearPixels[i]);
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(bilinear);
            UnityEngine.Object.Destroy(reference);
            Debug.Log($"GTA4_ECSMAIN Path FSR mean difference from bilinear={(double)difference / pixels.Length:F3}");
            if (difference < pixels.Length / 5)
            {
                UnityEngine.Object.Destroy(image);
                Finish(1);
                return;
            }
        }
        string suffix = view >= 0 && view + 6 < arguments.Length ? "-" + arguments[view + 6] : "";
        bool compareAo = mode == GameSettings.RealtimeRayTracing && Array.IndexOf(arguments, "-gta4AuditAo") >= 0;
        string aoSuffix = compareAo ? (aoDisabledForComparison ? "-AO-Off" : "-AO-On") : "";
        File.WriteAllBytes($"Library/GTA4-ECSMain-Lighting-{mode}{suffix}{aoSuffix}.png", image.EncodeToPNG());
        RenderTexture.active = previous;
        UnityEngine.Object.Destroy(image);
        Debug.Log($"GTA4_ECSMAIN scene={camera.gameObject.scene.name} mode={mode} gi={gi} path={path} rtas={count}");
        if (compareAo && !aoDisabledForComparison)
        {
            var ao = hdCamera.volumeStack.GetComponent<ScreenSpaceAmbientOcclusion>();
            Debug.Log($"GTA4_ECSMAIN AO rayTracing={ao.rayTracing.value} strength={ao.intensity.value} direct={ao.directLightingStrength.value} length={ao.rayLength} samples={ao.sampleCount}");
            var volume = camera.transform.Find("Streamed map ray tracing").GetComponent<Volume>();
            volume.sharedProfile.TryGet<ScreenSpaceAmbientOcclusion>(out var sourceAo);
            sourceAo.intensity.Override(0f);
            aoDisabledForComparison = true;
            readyTime = EditorApplication.timeSinceStartup;
            return;
        }
        if (view >= 0 && Array.IndexOf(arguments, "-gta4AuditView", view + 1) >= 0)
        {
            currentView = view + 1;
            positioned = false;
            return;
        }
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

    private static bool VerifyLodVisibility(EntityManager entities)
    {
        using var selected = entities.CreateEntityQuery(
            ComponentType.ReadOnly<SubMeshTag>(), ComponentType.ReadOnly<MaterialMeshInfo>(),
            ComponentType.ReadOnly<Parent>());
        using var parents = selected.ToComponentDataArray<Parent>(Unity.Collections.Allocator.Temp);
        var visibleRoots = new HashSet<Entity>();
        foreach (var parent in parents) visibleRoots.Add(parent.Value);
        int links = 0;
        int overlaps = 0;
        foreach (var root in visibleRoots)
        {
            var ancestor = root;
            for (int level = 0; level < 10 && entities.HasComponent<LodRef>(ancestor); level++)
            {
                ancestor = entities.GetComponentData<LodRef>(ancestor).LodEntity;
                if (ancestor == root || ancestor == Entity.Null) break;
                links++;
                if (visibleRoots.Contains(ancestor)) overlaps++;
            }
        }
        Debug.Log($"GTA4_ECSMAIN LOD visible roots={visibleRoots.Count} checked links={links} overlaps={overlaps}");
        return links > 0 && overlaps == 0;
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
