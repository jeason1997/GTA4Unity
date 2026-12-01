using System;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace IVUnity.ECS
{
    public enum EdgeSmoothing { Off, FXAA, SMAA, MSAA2, MSAA4, SMAAWithMSAA4 }

    [Serializable]
    public sealed class DisplayOptions
    {
        public static int MinRenderPercent => Mathf.RoundToInt(UniversalRenderPipeline.minRenderScale * 100f);
        // URP renders at native resolution when the requested scale differs by less than 0.05.
        public const int LastScaledPercent = 95;
        public const int MinFieldOfView = 50;
        public const int MaxFieldOfView = 90;
        public int windowWidth = 1920;
        public int renderPercent = 100;
        public bool fsr = true;
        public int shadows = 2;
        public bool bakedLighting;
        public EdgeSmoothing antiAliasing = EdgeSmoothing.SMAAWithMSAA4;
        public int lodPercent = 100;
        public bool anisotropic = true;
        public int frameRate = -1;
        public int fieldOfView = 60;
        public bool cameraCollision = true;
        public int collisionRadius = 200;

        internal void Validate()
        {
            windowWidth = Mathf.Clamp(windowWidth, 640, 7680);
            renderPercent = renderPercent > LastScaledPercent ? 100 : Mathf.Max(renderPercent, MinRenderPercent);
            shadows = Mathf.Clamp(shadows, 0, 2);
            antiAliasing = (EdgeSmoothing)Mathf.Clamp((int)antiAliasing, 0, (int)EdgeSmoothing.SMAAWithMSAA4);
            lodPercent = Mathf.Clamp(lodPercent, 50, 150);
            if (frameRate != -1) frameRate = Mathf.Clamp(frameRate, 30, 120);
            fieldOfView = Mathf.Clamp(fieldOfView, MinFieldOfView, MaxFieldOfView);
            collisionRadius = Mathf.Clamp(collisionRadius, 100, 400);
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
            LoadOptions();
        }

        private static void LoadOptions()
        {
            Current = JsonUtility.FromJson<DisplayOptions>(JsonUtility.ToJson(Profile.display));
            if (PlayerPrefs.HasKey(saveKey))
            {
                try { JsonUtility.FromJsonOverwrite(PlayerPrefs.GetString(saveKey), Current); }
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
