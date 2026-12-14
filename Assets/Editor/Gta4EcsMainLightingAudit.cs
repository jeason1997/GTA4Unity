using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using IVUnity.ECS;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Profiling.LowLevel;
using Unity.Profiling.LowLevel.Unsafe;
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
    private const string CheckingExit = Running + ".CheckingExit";
    private const string ExitRenderError = Running + ".ExitRenderError";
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
    private static int perfStage;
    private static int hardwareModeSwitchStage;
    private static int initialRealtimeInstances;
    private static double nextHardwareModeSwitch;
    private static readonly Dictionary<Material, Texture> auditBakedAtlases = new();
    private static Texture2DArray auditBlackAtlas;
    private static Color32[] auditBakedReference;
    private static double auditBakedCaptureTime;
    private static double lastPerfFrame;
    private static readonly List<double> PerfFrames = new();
    private static readonly List<double> PerfGpuFrames = new();
    private static readonly FrameTiming[] PerfTimings = new FrameTiming[1];
    private static ulong lastPerfTimestamp;
    private static bool perfSettingsChecked;
    private static int perfScaleIndex;
    private static int[] perfScales;
    private static double perfMeasureStart;
    private static readonly Dictionary<string, ProfilerRecorder> PerfRecorders = new();
    private static readonly List<ProfilingSampler> GpuPassSamplers = new();
    private static readonly List<double> GpuPassTotals = new();
    private static readonly List<int> GpuPassCounts = new();
    private static LocalTransform perfOrigin;
    private static float perfYaw;
    private static bool perfCaptureReady;
    private static int nextPerfCoverageMeter;
    private static readonly List<(int Meters, int Instances)> PerfCoverage = new();

    public static void Run()
    {
        var arguments = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(arguments, "-gta4AuditMode");
        if (index < 0 || index + 1 >= arguments.Length ||
            !int.TryParse(arguments[index + 1], out int mode) || mode < 0 || mode > GameSettings.RealtimePathTracing ||
            Array.IndexOf(arguments, "-gta4LightingAuditProfile") < 0)
            throw new InvalidOperationException("Specify a lighting mode and the isolated audit profile.");
        SessionState.SetInt(Running, mode);
        if (Array.IndexOf(arguments, "-gta4ReadSavedMode") < 0)
        {
            bool checkFsr = Array.IndexOf(arguments, "-gta4AuditFsr") >= 0;
            int clock = Array.IndexOf(arguments, "-gta4AuditClock");
            int dlssTier = Array.IndexOf(arguments, "-gta4AuditDlssTier");
            PlayerPrefs.SetString(SaveKey, JsonUtility.ToJson(new DisplayOptions
            {
                lightingMode = Array.IndexOf(arguments, "-gta4AuditLiveBakedSwitch") >= 0 ? 0 : mode,
                renderPercent = ReadRenderPercent(arguments, checkFsr ? 70 : 100),
                fsr = true,
                automaticExposure = true,
                timeMinutes = clock >= 0 ? int.Parse(arguments[clock + 1], CultureInfo.InvariantCulture) : -1,
                dlssSuperResolution = dlssTier >= 0
                    ? Enum.Parse<DlssSuperResolution>(arguments[dlssTier + 1], true)
                    : Array.IndexOf(arguments, "-gta4AuditDlssQuality") >= 0
                        ? DlssSuperResolution.Quality : DlssSuperResolution.Off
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

    private static int ReadRenderPercent(string[] arguments, int fallback)
    {
        int index = Array.IndexOf(arguments, "-gta4RenderPercent");
        return index >= 0 ? int.Parse(arguments[index + 1], CultureInfo.InvariantCulture) : fallback;
    }

    [InitializeOnLoadMethod]
    private static void Register()
    {
        if (SessionState.GetInt(Running, -1) < 0) return;
        if (SessionState.GetBool(CheckingExit, false))
        {
            WatchPlayModeExit();
            return;
        }
        EditorApplication.update += Check;
        EditorApplication.quitting += Restore;
    }

    private static void Check()
    {
        if (!EditorApplication.isPlaying) return;
        var mode = SessionState.GetInt(Running, 0);
        var arguments = Environment.GetCommandLineArgs();
        bool screen = Array.IndexOf(arguments, "-gta4AuditScreen") >= 0;
        bool perf = Array.IndexOf(arguments, "-gta4AuditPerf") >= 0;
        bool turnInPlace = Array.IndexOf(arguments, "-gta4AuditTurnInPlace") >= 0;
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
        if (world == null || !world.IsCreated || camera == null) return;
        if (target == null && !screen)
        {
            bool fullHd = perf && mode != GameSettings.RealtimePathTracing;
            target = new RenderTexture(fullHd ? 1920 : 1280, fullHd ? 1080 : 800, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            target.Create();
            camera.targetTexture = target;
        }
        if (GameSettings.ActiveLightingMode != mode)
        {
            if (mode != GameSettings.HdrpBakedLighting || GameSettings.ActiveLightingMode != 0 ||
                Array.IndexOf(arguments, "-gta4AuditLiveBakedSwitch") < 0 ||
                RenderPipelineManager.currentPipeline is not UnityEngine.Rendering.Universal.UniversalRenderPipeline) return;
            var document = UnityEngine.Object.FindFirstObjectByType<SettingsMenu>()?.GetComponent<UIDocument>();
            var back = document?.rootVisualElement.Q("settings-lighting-mode")?.Query<Button>().ToList().Find(button => button.text == "‹");
            if (back == null) return;
            typeof(Clickable).GetMethod("Invoke", BindingFlags.Instance | BindingFlags.NonPublic,
                null, new[] { typeof(EventBase) }, null).Invoke(back.clickable, new object[] { null });
            bool switched = GameSettings.StartupLightingMode == 0 && GameSettings.ActiveLightingMode == mode &&
                !GameSettings.LightingRestartRequired;
            Debug.Log($"GTA4_URP_BAKED_LIVE_SWITCH startup={GameSettings.StartupLightingMode} active={GameSettings.ActiveLightingMode} restart={GameSettings.LightingRestartRequired}");
            if (!switched) Finish(1);
            return;
        }
        bool hardware = GameSettings.IsHardwareLighting(mode);
        if (!hardware && mode != GameSettings.HdrpBakedLighting)
        {
            if (RenderPipelineManager.currentPipeline is not UnityEngine.Rendering.Universal.UniversalRenderPipeline ||
                UnityEngine.Object.FindFirstObjectByType<SettingsMenu>() == null) return;
            if (Array.IndexOf(arguments, "-gta4AuditUrpStream") >= 0)
            {
                using var mapReady = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<GameReadyTag>());
                if (mapReady.IsEmpty) return;
                using var mapChildren = world.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<SubMeshTag>(), ComponentType.ReadOnly<MaterialMeshInfo>());
                using var bindings = mapChildren.ToComponentDataArray<MaterialMeshInfo>(Unity.Collections.Allocator.Temp);
                var graphics = world.GetExistingSystemManaged<EntitiesGraphicsSystem>();
                if (graphics == null || bindings.Length < 1000) return;
                int registered = 0;
                foreach (var binding in bindings)
                    if (binding.Mesh > 0 && binding.Material > 0 &&
                        graphics.GetMesh(binding.MeshID) != null && graphics.GetMaterial(binding.MaterialID) != null)
                        registered++;
                if (registered < 1000) return;
                Debug.Log($"GTA4_URP_STREAM registered={registered}");
            }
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
        if (mode == GameSettings.HdrpBakedLighting)
        {
            if (RenderPipelineManager.currentPipeline is not UnityEngine.Rendering.Universal.UniversalRenderPipeline) return;
            using var bakedMeshes = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<FunlandLightmapST>(), ComponentType.ReadOnly<MaterialMeshInfo>());
            int bakedCount = bakedMeshes.CalculateEntityCount();
            if (bakedCount < 100 || target == null || !target.IsCreated()) return;
            if (bakedCount != stableInstanceCount)
            {
                stableInstanceCount = bakedCount;
                readyTime = EditorApplication.timeSinceStartup;
                return;
            }
            if (EditorApplication.timeSinceStartup - readyTime < 4) return;
            var graphics = world.GetExistingSystemManaged<EntitiesGraphicsSystem>();
            using var binding = bakedMeshes.ToComponentDataArray<MaterialMeshInfo>(Unity.Collections.Allocator.Temp);
            int urpLitCount = 0;
            int requiredMeshArg = Array.IndexOf(arguments, "-gta4AuditBakedMeshes");
            var missingMeshes = requiredMeshArg < 0 ? null : new HashSet<string>(arguments[requiredMeshArg + 1].Split(','));
            bool checkContribution = Array.IndexOf(arguments, "-gta4AuditBakedContribution") >= 0;
            foreach (var meshInfo in binding)
            {
                var material = graphics.GetMaterial(meshInfo.MaterialID);
                if (material != null && material.shader.name == "Universal Render Pipeline/Lit" &&
                    material.IsKeywordEnabled("LIGHTMAP_ON") && material.GetTexture("unity_Lightmaps") is Texture2DArray atlas)
                {
                    urpLitCount++;
                    if (missingMeshes != null && graphics.GetMesh(meshInfo.MeshID) is Mesh mesh)
                        missingMeshes.Remove(mesh.name);
                    if (checkContribution && auditBakedReference == null)
                        auditBakedAtlases.TryAdd(material, atlas);
                }
            }
            if (checkContribution && EditorApplication.timeSinceStartup < auditBakedCaptureTime) return;
            if (missingMeshes != null)
                Debug.Log($"GTA4_BAKED_REQUIRED_MESHES missing={string.Join(",", missingMeshes)}");
            var previousTarget = RenderTexture.active;
            RenderTexture.active = target;
            var frame = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
            try
            {
                frame.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                var bakedPixels = frame.GetPixels32();
                int errorPink = 0, lit = 0;
                foreach (var pixel in bakedPixels)
                {
                    if (pixel.r > 220 && pixel.b > 220 && pixel.g < 25) errorPink++;
                    if (pixel.r >= 16 || pixel.g >= 16 || pixel.b >= 16) lit++;
                }
                Debug.Log($"GTA4_HDRP_BAKED urp=True localBindings={bakedCount} nativeLit={urpLitCount} lit={lit} errorPink={errorPink}");
                if (!checkContribution || auditBakedReference == null)
                    File.WriteAllBytes("Library/GTA4-URP-HDRP-Baked-Funland.png", frame.EncodeToPNG());
                int changed = 0;
                if (checkContribution && auditBakedReference == null)
                {
                    auditBakedReference = bakedPixels;
                    auditBlackAtlas = new Texture2DArray(1, 1, 1, TextureFormat.RGBA32, false, true);
                    auditBlackAtlas.SetPixels(new[] { Color.black }, 0);
                    auditBlackAtlas.Apply(false, true);
                    foreach (var material in auditBakedAtlases.Keys)
                        material.SetTexture("unity_Lightmaps", auditBlackAtlas);
                    auditBakedCaptureTime = EditorApplication.timeSinceStartup + 2;
                    return;
                }
                if (checkContribution)
                {
                    for (int i = 0; i < bakedPixels.Length; i++)
                    {
                        var before = auditBakedReference[i];
                        var after = bakedPixels[i];
                        if (before.r + before.g + before.b > after.r + after.g + after.b + 12) changed++;
                    }
                    foreach (var pair in auditBakedAtlases)
                        if (pair.Key != null) pair.Key.SetTexture("unity_Lightmaps", pair.Value);
                    UnityEngine.Object.Destroy(auditBlackAtlas);
                    Debug.Log($"GTA4_HDRP_BAKED_CONTRIBUTION pixels={changed}");
                }
                Finish(urpLitCount == bakedCount && lit > target.width * target.height / 10 &&
                    errorPink < 25 && (!checkContribution || changed > 1000) &&
                    (missingMeshes == null || missingMeshes.Count == 0) && VerifyMenu(mode) ? 0 : 1);
            }
            finally
            {
                RenderTexture.active = previousTarget;
                UnityEngine.Object.Destroy(frame);
            }
            return;
        }
        if (RenderPipelineManager.currentPipeline is not HDRenderPipeline pipeline || !pipeline.rayTracingSupported) return;
        var hdCamera = HDCamera.GetOrCreate(camera);
        if (perf && !perfSettingsChecked)
        {
            perfSettingsChecked = true;
            int requested = ReadRenderPercent(arguments, 100);
            int scaleList = Array.IndexOf(arguments, "-gta4PerfScales");
            perfScales = scaleList >= 0
                ? Array.ConvertAll(arguments[scaleList + 1].Split(','), value => int.Parse(value, CultureInfo.InvariantCulture))
                : new[] { requested };
            requested = perfScales[0];
            if (GameSettings.Current.renderPercent != requested || !GameSettings.Current.fsr)
            {
                GameSettings.Current.renderPercent = requested;
                GameSettings.Current.fsr = true;
                GameSettings.Apply();
            }
            var drs = ((HDRenderPipelineAsset)GraphicsSettings.currentRenderPipeline).currentPlatformRenderPipelineSettings.dynamicResolutionSettings;
            Debug.Log($"GTA4_PERF_CONFIG requested={requested} current={GameSettings.Current.renderPercent} enabled={drs.enabled} forced={drs.forcedPercentage} camera={camera.allowDynamicResolution}");
        }
        int count = (int)(hdCamera.rayTracingAccelerationStructure?.GetInstanceCount() ?? 0);
        if (Array.IndexOf(arguments, "-gta4AuditHardwareModeSwitch") >= 0)
        {
            if (hardwareModeSwitchStage == 0 && count != stableInstanceCount)
            {
                stableInstanceCount = count;
                nextHardwareModeSwitch = EditorApplication.timeSinceStartup + 3;
                return;
            }
            if (count < 3000 || EditorApplication.timeSinceStartup < nextHardwareModeSwitch) return;
            bool pathEnabled = hdCamera.volumeStack.GetComponent<PathTracing>().enable.value;
            bool giEnabled = hdCamera.volumeStack.GetComponent<GlobalIllumination>().enable.value;
            Debug.Log($"GTA4_HARDWARE_SWITCH step={hardwareModeSwitchStage} mode={mode} instances={count} gi={giEnabled} path={pathEnabled}");
            if (pathEnabled != GameSettings.IsPathLighting(mode) ||
                giEnabled != (mode == GameSettings.RealtimeRayTracing))
            {
                Finish(1);
                return;
            }
            if (hardwareModeSwitchStage == 0) initialRealtimeInstances = count;
            if (hardwareModeSwitchStage++ == 2)
            {
                Finish(count == initialRealtimeInstances ? 0 : 1);
                return;
            }
            int nextMode = mode == GameSettings.RealtimeRayTracing ? GameSettings.PathTracing : GameSettings.RealtimeRayTracing;
            GameSettings.Current.lightingMode = nextMode;
            GameSettings.Apply();
            SessionState.SetInt(Running, nextMode);
            nextHardwareModeSwitch = EditorApplication.timeSinceStartup + 3;
            return;
        }
        if (perf && perfStage != 0)
        {
            if (perfStage >= 2)
            {
                using var control = world.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<Possessed>(), ComponentType.ReadWrite<LocalTransform>());
                if (control.CalculateEntityCount() != 1) return;
                var pose = perfOrigin;
                float travel = Mathf.Clamp((float)(EditorApplication.timeSinceStartup - readyTime) * 12f, 0, 120);
                if (travel >= nextPerfCoverageMeter)
                {
                    PerfCoverage.Add((nextPerfCoverageMeter, count));
                    nextPerfCoverageMeter += 12;
                }
                if (!turnInPlace)
                    pose.Position.x += perfStage == 2 ? travel : 120f - travel;
                var entity = control.GetSingletonEntity();
                if (Array.IndexOf(arguments, "-gta4AuditTurn") >= 0)
                {
                    var settings = world.EntityManager.GetComponentData<FlyingCameraSettings>(entity);
                    settings.Yaw = perfYaw + 20f * math.sin(travel * 0.15f);
                    world.EntityManager.SetComponentData(entity, settings);
                }
                world.EntityManager.SetComponentData(entity, pose);
            }
            if (EditorApplication.timeSinceStartup - perfMeasureStart < 10) return;
            PerfFrames.Sort();
            if (PerfFrames.Count == 0) { Finish(1); return; }
            double sum = 0;
            foreach (double frame in PerfFrames) sum += frame;
            PerfGpuFrames.Sort();
            double gpuMedian = PerfGpuFrames.Count > 0 ? PerfGpuFrames[PerfGpuFrames.Count / 2] : 0;
            Debug.Log($"GTA4_PERF stage={perfStage} scale={perfScales[perfScaleIndex]} count={PerfFrames.Count} fps={1000 * PerfFrames.Count / sum:F2} p50={PerfFrames[PerfFrames.Count / 2]:F2}ms p95={PerfFrames[(int)((PerfFrames.Count - 1) * .95)]:F2}ms p99={PerfFrames[(int)((PerfFrames.Count - 1) * .99)]:F2}ms gpuMedian={gpuMedian:F2}ms gpuSamples={PerfGpuFrames.Count} internal={hdCamera.actualWidth}x{hdCamera.actualHeight} rtas={count}");
            if (perfStage >= 2)
            {
                foreach (var sample in PerfCoverage)
                    Debug.Log($"GTA4_PERF_COVERAGE stage={perfStage} traveled={sample.Meters} rtas={sample.Instances}");
                PerfCoverage.Clear();
                nextPerfCoverageMeter = 0;
                LogPerfRecorders();
                if (perfStage == 2 && Array.IndexOf(arguments, "-gta4PerfWarmReturn") >= 0)
                {
                    perfStage = 3;
                    readyTime = EditorApplication.timeSinceStartup;
                    ResetPerfSamples(readyTime);
                    return;
                }
                RenderPipelineManager.endCameraRendering -= SamplePerfFrame;
                foreach (var entry in PerfRecorders) entry.Value.Dispose();
                PerfRecorders.Clear();
                foreach (var sampler in GpuPassSamplers) sampler.enableRecording = false;
                GpuPassSamplers.Clear();
                GpuPassTotals.Clear();
                GpuPassCounts.Clear();
                if (mode == GameSettings.RealtimePathTracing && Array.IndexOf(arguments, "-gta4AuditTurn") >= 0)
                {
                    string motionKind = turnInPlace ? "TurnInPlace" : "NightMotion";
                    CapturePathAuditFrame($"Library/GTA4-RealtimePath-{motionKind}-{GameSettings.Current.dlssSuperResolution}.png");
                }
                if (mode == GameSettings.RealtimePathTracing &&
                    Array.IndexOf(arguments, "-gta4AuditComparePath") >= 0)
                {
                    using var control = world.EntityManager.CreateEntityQuery(
                        ComponentType.ReadOnly<Possessed>(), ComponentType.ReadWrite<LocalTransform>());
                    var entity = control.GetSingletonEntity();
                    world.EntityManager.SetComponentData(entity, perfOrigin);
                    var settings = world.EntityManager.GetComponentData<FlyingCameraSettings>(entity);
                    settings.Yaw = perfYaw;
                    world.EntityManager.SetComponentData(entity, settings);
                    perfCaptureReady = true;
                    perfStage = 0;
                    readyTime = EditorApplication.timeSinceStartup;
                    return;
                }
                Finish(mode != GameSettings.RealtimePathTracing || VerifyMenu(mode) ? 0 : 1);
                return;
            }
            LogPerfRecorders();
            if (screen && perfScaleIndex == 0)
                ScreenCapture.CaptureScreenshot(Path.GetFullPath("Library/GTA4-Perf-GameView.png"));
            if (perfScaleIndex + 1 < perfScales.Length)
            {
                GameSettings.Current.renderPercent = perfScales[++perfScaleIndex];
                GameSettings.Apply();
                ResetPerfSamples(EditorApplication.timeSinceStartup + 4);
                return;
            }
            using var perfFocus = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<Possessed>(), ComponentType.ReadOnly<LocalTransform>());
            if (perfFocus.CalculateEntityCount() != 1) { Finish(1); return; }
            var perfEntity = perfFocus.GetSingletonEntity();
            perfOrigin = world.EntityManager.GetComponentData<LocalTransform>(perfEntity);
            if (Array.IndexOf(arguments, "-gta4AuditTurn") >= 0)
                perfYaw = world.EntityManager.GetComponentData<FlyingCameraSettings>(perfEntity).Yaw;
            int uploadBudget = Array.IndexOf(arguments, "-gta4AuditUploadBudget");
            if (uploadBudget >= 0)
            {
                using var streaming = world.EntityManager.CreateEntityQuery(ComponentType.ReadWrite<StreamingConfig>());
                var configEntity = streaming.GetSingletonEntity();
                var config = world.EntityManager.GetComponentData<StreamingConfig>(configEntity);
                config.MaxUploadsPerFrame = int.Parse(arguments[uploadBudget + 1], CultureInfo.InvariantCulture);
                world.EntityManager.SetComponentData(configEntity, config);
                Debug.Log($"GTA4_PERF_UPLOAD_BUDGET {config.MaxUploadsPerFrame}");
            }
            perfStage++;
            readyTime = EditorApplication.timeSinceStartup;
            ResetPerfSamples(readyTime);
            return;
        }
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
        if (mode == GameSettings.RealtimePathTracing)
        {
            var pathSettings = hdCamera.volumeStack.GetComponent<PathTracing>();
            var exposureMode = hdCamera.volumeStack.GetComponent<Exposure>().mode.value;
            var passes = CustomPassVolume.GetGlobalCustomPasses(CustomPassInjectionPoint.BeforePostProcess);
            var denoiser = passes.Find(pass => pass.instance.name == "Realtime path tracing denoising").instance;
            bool history = denoiser?.GetType().GetProperty("UsedHistory", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(denoiser) is true;
            Debug.Log($"GTA4_REALTIME_PATH enabled={pathSettings.enable.value} samples={pathSettings.maximumSamples.value} depth={pathSettings.maximumDepth.value} history={history} exposure={exposureMode}");
            if (!pathSettings.enable.value || pathSettings.maximumSamples.value != 1 || pathSettings.maximumDepth.value < 4 || !history || exposureMode != (GameSettings.Current.automaticExposure ? ExposureMode.AutomaticHistogram : ExposureMode.Fixed))
            {
                Finish(1);
                return;
            }
            if (GameSettings.Current.dlssSuperResolution != DlssSuperResolution.Off)
            {
                int create = UnityRhi.RhiCore.DlssLastCreateResult;
                int evaluate = UnityRhi.RhiCore.DlssLastEvaluateResult;
                Debug.Log($"GTA4_REALTIME_PATH_DLSS create={create:X8} evaluate={evaluate:X8} internal={hdCamera.actualWidth}x{hdCamera.actualHeight} output={target.width}x{target.height}");
                if (create != 1 || evaluate != 1 || hdCamera.actualWidth >= target.width)
                {
                    Finish(1);
                    return;
                }
            }
        }
        if (perf && !(Array.IndexOf(arguments, "-gta4AuditComparePath") >= 0 && perfCaptureReady))
        {
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            perfStage = 1;
            if (Array.IndexOf(arguments, "-gta4ProfilePerf") >= 0) StartPerfRecorders();
            if (Array.IndexOf(arguments, "-gta4ProfileGpuPasses") >= 0) StartGpuPassSamplers();
            readyTime = EditorApplication.timeSinceStartup;
            perfMeasureStart = readyTime;
            RenderPipelineManager.endCameraRendering += SamplePerfFrame;
            return;
        }
        bool gi = hdCamera.volumeStack.GetComponent<GlobalIllumination>().enable.value;
        bool path = hdCamera.volumeStack.GetComponent<PathTracing>().enable.value;
        if (gi != (mode == GameSettings.RealtimeRayTracing) || path != GameSettings.IsPathLighting(mode))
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
        bool explicitRequest = Array.IndexOf(arguments, "-gta4AuditExplicitRenderRequest") >= 0;
        if (explicitRequest)
        {
            var request = new RenderPipeline.StandardRequest { destination = target };
            if (!RenderPipeline.SupportsRenderRequest(camera, request))
            {
                Debug.LogError("GTA4_ECSMAIN HDRP does not support the explicit render request");
                Finish(1);
                return;
            }
            var previousTarget = RenderTexture.active;
            RenderTexture.active = target;
            GL.Clear(true, true, Color.black);
            RenderTexture.active = previousTarget;

            // Disable the normal camera render to prove this image comes from
            // the explicit request even without a presented Game View.
            camera.enabled = false;
            try { RenderPipeline.SubmitRenderRequest(camera, request); }
            finally { camera.enabled = true; }
        }
        var previous = RenderTexture.active;
        RenderTexture.active = target;
        var image = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
        image.ReadPixels(new Rect(0, 0, image.width, image.height), 0, 0);
        var pixels = image.GetRawTextureData<byte>();
        int litPixels = 0;
        for (int i = 0; i < pixels.Length; i += 3)
            if (pixels[i] >= 16 || pixels[i + 1] >= 16 || pixels[i + 2] >= 16) litPixels++;
        if (explicitRequest)
            Debug.Log($"GTA4_ECSMAIN explicit request lit={litPixels}/{image.width * image.height}");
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
        if (Array.IndexOf(arguments, "-gta4AuditComparePath") >= 0)
        {
            if (mode == GameSettings.RealtimePathTracing)
            {
                GameSettings.Current.lightingMode = GameSettings.PathTracing;
                GameSettings.Apply();
                SessionState.SetInt(Running, GameSettings.PathTracing);
                readyTime = EditorApplication.timeSinceStartup;
            }
            else
                Finish(VerifyMenu(mode) ? 0 : 1);
            return;
        }
        if (mode == GameSettings.RealtimePathTracing)
        {
            Finish(VerifyMenu(mode) ? 0 : 1);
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

    private static void CapturePathAuditFrame(string path)
    {
        var previous = RenderTexture.active;
        var image = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
        try
        {
            RenderTexture.active = target;
            image.ReadPixels(new Rect(0, 0, image.width, image.height), 0, 0);
            File.WriteAllBytes(path, image.EncodeToPNG());
        }
        finally
        {
            RenderTexture.active = previous;
            UnityEngine.Object.Destroy(image);
        }
    }

    private static void SamplePerfFrame(ScriptableRenderContext _, Camera camera)
    {
        // Path tracing may render to an internal DLSS/FSR target before presenting to the audit target.
        if (camera != Camera.main) return;
        double now = EditorApplication.timeSinceStartup;
        if (now < perfMeasureStart) return;
        if (lastPerfFrame > 0) PerfFrames.Add((now - lastPerfFrame) * 1000);
        lastPerfFrame = now;
        for (int i = 0; i < GpuPassSamplers.Count; i++)
        {
            GpuPassTotals[i] += GpuPassSamplers[i].gpuElapsedTime;
            GpuPassCounts[i] += GpuPassSamplers[i].gpuSampleCount;
        }
        FrameTimingManager.CaptureFrameTimings();
        if (FrameTimingManager.GetLatestTimings(1, PerfTimings) == 0) return;
        var timing = PerfTimings[0];
        if (timing.frameStartTimestamp == lastPerfTimestamp || timing.gpuFrameTime <= 0) return;
        lastPerfTimestamp = timing.frameStartTimestamp;
        PerfGpuFrames.Add(timing.gpuFrameTime);
    }

    private static void ResetPerfSamples(double start)
    {
        perfMeasureStart = start;
        lastPerfFrame = 0;
        PerfFrames.Clear();
        PerfGpuFrames.Clear();
        for (int i = 0; i < GpuPassTotals.Count; i++)
        {
            GpuPassTotals[i] = 0;
            GpuPassCounts[i] = 0;
        }
        foreach (var entry in PerfRecorders)
        {
            var recorder = entry.Value;
            recorder.Reset();
            recorder.Start();
        }
    }

    private static void StartGpuPassSamplers()
    {
        var profileType = typeof(HDRenderPipeline).Assembly.GetType("UnityEngine.Rendering.HighDefinition.HDProfileId", true);
        var getSampler = typeof(ProfilingSampler).GetMethod(nameof(ProfilingSampler.Get)).MakeGenericMethod(profileType);
        foreach (string name in new[]
        {
            "RaytracingAmbientOcclusion", "RaytracingFilterAmbientOcclusion",
            "RaytracingIndirectDiffuseEvaluation", "RaytracingFilterIndirectDiffuse",
            "RaytracingBuildCluster", "RaytracingDirectionalLightShadow", "RenderShadowMaps",
            "DeferredDepthPrepass", "ForwardDepthPrepass", "GBuffer", "ForwardOpaque",
            "ForwardTransparent", "ObjectsMotionVector", "CameraMotionVectors", "DepthPyramid",
            "BuildLightList", "RenderSky", "VolumetricLighting", "AmbientOcclusion",
            "TemporalFilter", "PostProcessing", "ContrastAdaptiveSharpen", "FSR2"
        })
        {
            var sampler = (ProfilingSampler)getSampler.Invoke(null, new[] { Enum.Parse(profileType, name) });
            sampler.enableRecording = true;
            GpuPassSamplers.Add(sampler);
            GpuPassTotals.Add(0);
            GpuPassCounts.Add(0);
        }
        var buildType = typeof(GameSettings).Assembly.GetType("IVUnity.ECS.GameMode.StreamedMapRayTracing");
        if (buildType?.GetField("MapBuildGpu", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null)
            is ProfilingSampler buildSampler)
        {
            buildSampler.enableRecording = true;
            GpuPassSamplers.Add(buildSampler);
            GpuPassTotals.Add(0);
            GpuPassCounts.Add(0);
        }
    }

    private static void StartPerfRecorders()
    {
        var handles = new List<ProfilerRecorderHandle>();
        ProfilerRecorderHandle.GetAvailable(handles);
        foreach (var handle in handles)
        {
            var description = ProfilerRecorderHandle.GetDescription(handle);
            string name = description.Name;
            if (description.UnitType != ProfilerMarkerDataUnit.TimeNanoseconds || PerfRecorders.ContainsKey(name)) continue;
            if (name is "Main Thread" or "Render Thread" or "PlayerLoop" or "EditorLoop" ||
                name.Contains("Gfx.Wait") || name.Contains("RenderPipeline") || name.Contains("RayTracing") ||
                name.Contains("Path Tracing") || name.Contains("DLSS") ||
                name is "GC.Collect" or "GC.Alloc" or "GC.Finalizer" ||
                name.StartsWith("IVUnity", StringComparison.Ordinal) || name.StartsWith("GTA4.", StringComparison.Ordinal))
                PerfRecorders.Add(name, new ProfilerRecorder(handle, 512,
                    ProfilerRecorderOptions.StartImmediately | ProfilerRecorderOptions.WrapAroundWhenCapacityReached |
                    ProfilerRecorderOptions.SumAllSamplesInFrame));
        }
    }

    private static void LogPerfRecorders()
    {
        for (int i = 0; i < GpuPassSamplers.Count; i++)
            if (GpuPassCounts[i] > 0)
                Debug.Log($"GTA4_GPU_PASS stage={perfStage} {GpuPassSamplers[i].name}={GpuPassTotals[i] / GpuPassCounts[i]:F3}ms samples={GpuPassCounts[i]}");

        var timings = new List<(string Name, double Milliseconds, double P95, double Max)>();
        foreach (var entry in PerfRecorders)
        {
            var samples = entry.Value.ToArray();
            if (samples.Length == 0) continue;
            double total = 0;
            foreach (var sample in samples) total += sample.Value;
            Array.Sort(samples, (left, right) => left.Value.CompareTo(right.Value));
            timings.Add((entry.Key, total / samples.Length / 1e6,
                samples[(int)((samples.Length - 1) * .95)].Value / 1e6, samples[^1].Value / 1e6));
        }
        timings.Sort((left, right) => right.Milliseconds.CompareTo(left.Milliseconds));
        for (int i = 0; i < timings.Count; i++)
            if (i < 20 || timings[i].Name.StartsWith("GTA4.", StringComparison.Ordinal) ||
                timings[i].Name.StartsWith("GC.", StringComparison.Ordinal))
                Debug.Log($"GTA4_PROFILE stage={perfStage} {timings[i].Name}={timings[i].Milliseconds:F3}ms p95={timings[i].P95:F3}ms max={timings[i].Max:F3}ms");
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
        var order = mobileAudit ? new[] { 0, 1, 2, GameSettings.HdrpBakedLighting } : new[] { 0, GameSettings.RealtimeRayTracing, GameSettings.PathTracing, GameSettings.RealtimePathTracing, 1, 2, GameSettings.HdrpBakedLighting };
        int start = Array.IndexOf(order, startupMode);
        for (int offset = 1; offset <= order.Length; offset++)
        {
            int expected = order[(start + offset) % order.Length];
            invoke.Invoke(forward.clickable, new object[] { null });
            var saved = JsonUtility.FromJson<DisplayOptions>(PlayerPrefs.GetString(SaveKey, "{}"));
            bool restart = GameSettings.IsHardwareLighting(startupMode) != GameSettings.IsHardwareLighting(expected);
            if (GameSettings.Current.lightingMode != expected || saved.lightingMode != expected ||
                value.text.Contains("重启后生效", StringComparison.Ordinal) != restart ||
                GameSettings.ActiveLightingMode != (restart ? GameSettings.StartupLightingMode : expected))
            {
                Debug.LogError($"GTA4_ECSMAIN menu failed expected={expected} actual={GameSettings.Current.lightingMode} saved={saved.lightingMode} label={value.text}");
                return false;
            }
            Debug.Log($"GTA4_ECSMAIN menu selected={expected} saved={saved.lightingMode} restart={restart}");
            if (!restart && GameSettings.IsHardwareLighting(expected) &&
                !VerifyExposureToggle(document, invoke, expected)) return false;
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4KeepAuditPrefs") >= 0)
        {
            invoke.Invoke(forward.clickable, new object[] { null });
            Debug.Log($"GTA4_ECSMAIN menu persisted for restart={GameSettings.Current.lightingMode}");
        }
        return true;
    }

    private static bool VerifyExposureToggle(UIDocument document, MethodInfo invoke, int mode)
    {
        var row = document.rootVisualElement.Q("settings-auto-exposure");
        var controls = document.rootVisualElement.Q("settings-auto-exposure-controls");
        var sliders = new[] { "key", "speed", "min", "max" }
            .Select(name => controls?.Q($"settings-exposure-{name}")?.Q<SliderInt>()).ToArray();
        var forward = row?.Query<Button>().ToList().Find(button => button.text == "›");
        var volume = Camera.main?.transform.Find("Streamed map ray tracing")?.GetComponent<Volume>();
        if (forward == null || sliders.Any(slider => slider == null) || row.style.display == DisplayStyle.None || volume == null ||
            !volume.sharedProfile.TryGet<Exposure>(out var exposure)) return false;

        for (int i = 0; i < 2; i++)
        {
            bool enabled = !GameSettings.Current.automaticExposure;
            invoke.Invoke(forward.clickable, new object[] { null });
            var saved = JsonUtility.FromJson<DisplayOptions>(PlayerPrefs.GetString(SaveKey, "{}"));
            var expected = enabled ? ExposureMode.AutomaticHistogram : ExposureMode.Fixed;
            if (GameSettings.Current.automaticExposure != enabled || saved.automaticExposure != enabled ||
                exposure.mode.value != expected || (controls.style.display == DisplayStyle.Flex) != enabled) return false;
            if (enabled)
            {
                var original = sliders.Select(slider => slider.value).ToArray();
                for (int slider = 0; slider < sliders.Length; slider++)
                    sliders[slider].value = original[slider] == sliders[slider].highValue ? original[slider] - 1 : original[slider] + 1;
                GameSettings.Flush();
                var adjusted = JsonUtility.FromJson<DisplayOptions>(PlayerPrefs.GetString(SaveKey, "{}"));
                if (adjusted.exposureKeyPercent != sliders[0].value || adjusted.exposureSpeedTenths != sliders[1].value ||
                    adjusted.minimumExposureHundredths != sliders[2].value || adjusted.maximumExposure != sliders[3].value ||
                    !Mathf.Approximately(exposure.compensation.value, Mathf.Log(sliders[0].value / 18f, 2f)) ||
                    !Mathf.Approximately(exposure.adaptationSpeedDarkToLight.value, sliders[1].value / 10f) ||
                    !Mathf.Approximately(exposure.adaptationSpeedLightToDark.value, sliders[1].value / 10f) ||
                    !Mathf.Approximately(exposure.limitMin.value, ColorUtils.ConvertExposureToEV100(sliders[3].value)) ||
                    !Mathf.Approximately(exposure.limitMax.value, ColorUtils.ConvertExposureToEV100(sliders[2].value / 100f)))
                    return false;
                Debug.Log($"GTA4_EXPOSURE_CONTROLS mode={mode} adjusted and saved");
                for (int slider = 0; slider < sliders.Length; slider++)
                    sliders[slider].value = original[slider];
                GameSettings.Flush();
            }
            Debug.Log($"GTA4_AUTO_EXPOSURE mode={mode} enabled={enabled} exposure={expected}");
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

    private static void WatchPlayModeExit()
    {
        void CaptureError(string message, string stack, LogType type)
        {
            if (message.Contains("Invalid import") || message.Contains("Render Graph Execution error") ||
                (type == LogType.Exception && (stack.Contains("PathTracingOutput") || stack.Contains("RenderGraph"))))
                SessionState.SetBool(ExitRenderError, true);
        }
        var deadline = EditorApplication.timeSinceStartup + 5;
        void CheckExit()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.timeSinceStartup < deadline) return;
            EditorApplication.update -= CheckExit;
            Application.logMessageReceived -= CaptureError;
            bool renderError = SessionState.GetBool(ExitRenderError, false);
            SessionState.EraseBool(CheckingExit);
            SessionState.EraseBool(ExitRenderError);
            Debug.Log($"GTA4_PLAY_EXIT renderError={renderError}");
            Finish(renderError ? 1 : 0);
        }
        Application.logMessageReceived += CaptureError;
        EditorApplication.update += CheckExit;
    }

    private static void Finish(int result)
    {
        EditorApplication.update -= Check;
        if (result == 0 && EditorApplication.isPlaying &&
            Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4AuditPlayModeExit") >= 0)
        {
            SessionState.SetBool(CheckingExit, true);
            SessionState.SetBool(ExitRenderError, false);
            WatchPlayModeExit();
            EditorApplication.isPlaying = false;
            return;
        }
        Restore();
        EditorApplication.Exit(result);
    }
}
