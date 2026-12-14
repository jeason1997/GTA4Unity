using System;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace IVUnity.ECS
{
    public enum EdgeSmoothing { Off, FXAA, SMAA, MSAA2, MSAA4, SMAAWithMSAA4 }
    public enum DlssSuperResolution { Off, Quality, Balanced, Performance, UltraPerformance, Dlaa }
    public enum MapWeather { Clear, Cloudy, Foggy, ExtraSunny, PartlyCloudy, Rain }

    [Serializable]
    public sealed class DisplayOptions
    {
        public static int MinRenderPercent => Mathf.RoundToInt(UniversalRenderPipeline.minRenderScale * 100f);
        // URP renders at native resolution when the requested scale differs by less than 0.05.
        public const int LastScaledPercent = 95;
        public const int MinFieldOfView = 50;
        public const int MaxFieldOfView = 90;
        public const int MinutesPerDay = 24 * 60;
        public const int Midday = 12 * 60;
        public int windowWidth = 1920;
        public int renderPercent = 100;
        public bool fsr = true;
        public bool automaticExposure = true;
        public int exposureKeyPercent = 18;
        public int exposureSpeedTenths = 20;
        public int minimumExposureHundredths = 2;
        public int maximumExposure = 20;
        public DlssSuperResolution dlssSuperResolution;
        public bool dlssFrameGeneration; // Legacy on/off saves.
        public int dlssFrameGenerationMultiplier;
        public bool showFps;

        internal int FrameGenerationMultiplier
        {
            get => dlssFrameGenerationMultiplier > 0 ? dlssFrameGenerationMultiplier : dlssFrameGeneration ? 2 : 1;
            set
            {
                dlssFrameGenerationMultiplier = value;
                dlssFrameGeneration = value > 1;
            }
        }
        public int shadows = 2;
        public int lightingMode = -1;
        public bool bakedLighting;
        public bool remixAutoPbr;
        public MapWeather weather;
        public int rainIntensity = 60;
        public int roadWetness = 100;
        public int roadPuddles;
        public int wetRoadNormalStrength = 30;
        public int wetRoadSmoothness = 78;
        public int rainFogDensity = 40;
        public int timeMinutes = -1;
        public int timeOfDay; // Legacy preset saved before the clock slider.
        public EdgeSmoothing antiAliasing = EdgeSmoothing.SMAAWithMSAA4;
        public int lodPercent = 100;
        public bool anisotropic = true;
        public int frameRate = -1;
        public int fieldOfView = 60;
        public bool cameraCollision = true;
        public int collisionRadius = 200;
        public int mapLightDistance;
        public int mapLightLimit;

        public static int MaxMapLightDistance => Application.isMobilePlatform ? 350 : 800;
        public static int MaxMapLightLimit => Application.isMobilePlatform ? 32 : 96;
        internal int EffectiveMapLightDistance => mapLightDistance > 0 ? mapLightDistance :
            Application.isMobilePlatform ? 120 : 320;
        internal int EffectiveMapLightLimit => mapLightLimit > 0 ? mapLightLimit :
            Application.isMobilePlatform ? 12 : GameSettings.IsHardwareLighting(GameSettings.ActiveLightingMode) ? 48 : 32;

        internal void Validate()
        {
            windowWidth = Mathf.Clamp(windowWidth, 640, 7680);
            renderPercent = renderPercent > LastScaledPercent ? 100 : Mathf.Max(renderPercent, MinRenderPercent);
            if (!Enum.IsDefined(typeof(DlssSuperResolution), dlssSuperResolution))
                dlssSuperResolution = DlssSuperResolution.Off;
            dlssFrameGenerationMultiplier = Mathf.Clamp(dlssFrameGenerationMultiplier, 0, 6);
            exposureKeyPercent = Mathf.Clamp(exposureKeyPercent, 1, 100);
            exposureSpeedTenths = Mathf.Clamp(exposureSpeedTenths, 1, 100);
            minimumExposureHundredths = Mathf.Clamp(minimumExposureHundredths, 1, 100);
            maximumExposure = Mathf.Clamp(maximumExposure, 1, 40);
            shadows = Mathf.Clamp(shadows, 0, 2);
#if GTA4_WINDOWS_HDRP_ONLY
            if (!GameSettings.IsDxrMode(lightingMode)) lightingMode = GameSettings.RealtimeRayTracing;
#endif
            if (lightingMode < 0) lightingMode = bakedLighting ? 1 : 0;
            lightingMode = Mathf.Clamp(lightingMode, 0, GameSettings.RealtimePathTracing);
            if (!GameSettings.HardwareLightingPlatform && GameSettings.IsDxrMode(lightingMode))
                lightingMode = 0;
            if (!Enum.IsDefined(typeof(MapWeather), weather)) weather = MapWeather.Clear;
            rainIntensity = Mathf.Clamp(rainIntensity, 0, 100);
            roadWetness = Mathf.Clamp(roadWetness, 0, 100);
            roadPuddles = Mathf.Clamp(roadPuddles, 0, 100);
            wetRoadNormalStrength = Mathf.Clamp(wetRoadNormalStrength, 0, 100);
            wetRoadSmoothness = Mathf.Clamp(wetRoadSmoothness, 0, 100);
            rainFogDensity = Mathf.Clamp(rainFogDensity, 0, 100);
            if (timeMinutes < 0)
            {
                timeMinutes = timeOfDay switch { 1 => 420, 3 => 1110, 4 => 0, _ => Midday };
                timeOfDay = 0;
            }
            timeMinutes = Mathf.Clamp(timeMinutes, 0, MinutesPerDay - 1);
            antiAliasing = (EdgeSmoothing)Mathf.Clamp((int)antiAliasing, 0, (int)EdgeSmoothing.SMAAWithMSAA4);
            lodPercent = Mathf.Clamp(lodPercent, 50, 150);
            if (frameRate != -1) frameRate = Mathf.Clamp(frameRate, 30, 120);
            fieldOfView = Mathf.Clamp(fieldOfView, MinFieldOfView, MaxFieldOfView);
            collisionRadius = Mathf.Clamp(collisionRadius, 100, 400);
            if (mapLightDistance != 0) mapLightDistance = Mathf.Clamp(mapLightDistance, 40, MaxMapLightDistance);
            if (mapLightLimit != 0) mapLightLimit = Mathf.Clamp(mapLightLimit, 8, MaxMapLightLimit);
        }
    }

    // Only DisplayOptions can be overridden by a local save. Loader and memory budgets
    // come from the shipped profile even when the player changes a graphics setting.
    [Serializable]
    public sealed class PlatformProfile
    {
        public DisplayOptions display = new DisplayOptions();
        public bool windowed;
        public bool externalMap;
        public int modelWorkers;
        public int outstandingModels;
        public int loadsPerFrame;
        public int uploadsPerFrame;
        public int promotionsPerFrame;
        public int decodedTexturePixels;
        public int decodedTextureEdge;
        public bool conserveTextureMemory;
        public int reserveMemoryMB;
    }

    public static class GameSettings
    {
        public const int RealtimeRayTracing = 3;
        public const int PathTracing = 4;
        public const int HdrpBakedLighting = 5;
        public const int RealtimePathTracing = 6;
        public static bool IsPathLighting(int mode) => mode is PathTracing or RealtimePathTracing;
        internal static bool IsDxrMode(int mode) => mode == RealtimeRayTracing || IsPathLighting(mode);
        public static bool IsHardwareLighting(int mode) => IsDxrMode(mode) && HardwareLightingPlatform;
        public static bool SupportsEnvironmentSettings(int mode) =>
            mode == 0 || IsHardwareLighting(mode);
        internal static uint MapHourBit => 1u << ((Current != null && SupportsEnvironmentSettings(ActiveLightingMode)
            ? Current.timeMinutes : DisplayOptions.Midday) / 60);

        internal static float PathSignalPhase { get; set; }
        internal static float MapSignalPhase => ActiveLightingMode == PathTracing ? PathSignalPhase : Time.time % 32f;

        internal static bool NightLightsEnabled => Current != null && SupportsEnvironmentSettings(ActiveLightingMode) &&
            (Current.timeMinutes < 6 * 60 || Current.timeMinutes >= 18 * 60);
        public static bool HardwareLightingPlatform
        {
            get
            {
#if UNITY_EDITOR_WIN
                return UnityEditor.EditorUserBuildSettings.activeBuildTarget is
                    UnityEditor.BuildTarget.StandaloneWindows or UnityEditor.BuildTarget.StandaloneWindows64;
#elif UNITY_STANDALONE_WIN
                return true;
#else
                return false;
#endif
            }
        }
        public static int StartupLightingMode { get; private set; }
        public static bool LightingRestartRequired => Current != null &&
            IsHardwareLighting(Current.lightingMode) != IsHardwareLighting(StartupLightingMode);
        public static int ActiveLightingMode => LightingRestartRequired ? StartupLightingMode : Current?.lightingMode ?? 0;
        public static PlatformProfile Profile { get; private set; }
        public static DisplayOptions Current { get; private set; }
        public static event Action Changed;
        private static string saveKey;
        private static bool pendingSave;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Profile = null;
            Current = null;
            Changed = null;
            pendingSave = false;
            StartupLightingMode = 0;
            PathSignalPhase = 0f;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        public static void Initialize()
        {
            if (Profile != null) return;
            var asset = Resources.Load<TextAsset>("Profiles/" + Application.platform)
                ?? Resources.Load<TextAsset>("Profiles/Desktop");
            if (asset == null) throw new InvalidOperationException("Missing default settings profile.");
            Profile = JsonUtility.FromJson<PlatformProfile>(asset.text);
            saveKey = "IVUnity.Display.v1." + asset.name;
#if UNITY_EDITOR
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-gta4LightingAuditProfile") >= 0)
                saveKey += ".LightingAudit";
#endif
            LoadOptions();
            StartupLightingMode = Current.lightingMode;
        }

        private static void LoadOptions()
        {
            Current = JsonUtility.FromJson<DisplayOptions>(JsonUtility.ToJson(Profile.display));
            if (PlayerPrefs.HasKey(saveKey))
            {
                try
                {
                    // Legacy saves did not specify a mode. Keep their legacy bool
                    // authoritative even when the platform profile specifies a mode.
                    Current.lightingMode = -1;
                    JsonUtility.FromJsonOverwrite(PlayerPrefs.GetString(saveKey), Current);
                }
                catch (ArgumentException)
                {
                    Debug.LogWarning("[Settings] Invalid saved display settings; using platform defaults.");
                    Current = JsonUtility.FromJson<DisplayOptions>(JsonUtility.ToJson(Profile.display));
                }
            }
            Current.Validate();
        }

        public static void Apply()
        {
            Current.Validate();
            pendingSave = true;
            Changed?.Invoke();
        }

        public static void Flush()
        {
            if (!pendingSave) return;
            PlayerPrefs.SetString(saveKey, JsonUtility.ToJson(Current));
            PlayerPrefs.Save();
            pendingSave = false;
        }

        public static void Save()
        {
            Apply();
            Flush();
        }

        public static void RestoreDefaults()
        {
            PlayerPrefs.DeleteKey(saveKey);
            PlayerPrefs.Save();
            pendingSave = false;
            LoadOptions();
            Changed?.Invoke();
        }
    }
}
