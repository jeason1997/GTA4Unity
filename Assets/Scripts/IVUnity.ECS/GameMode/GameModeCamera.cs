using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace IVUnity.ECS.GameMode
{
    [RequireComponent(typeof(Camera))]
    public class GameModeCamera : MonoBehaviour
    {
        private EntityQuery cameraQuery;
        private World world;

        private static readonly int ShadowFill = Shader.PropertyToID("_GTA_ShadowFill");
        private static readonly int FunlandOnly = Shader.PropertyToID("_GTA_FunlandOnly");
        private static readonly int NightEmissionBoost = Shader.PropertyToID("_GTA_NightEmissionBoost");
        private RenderPipelineAsset previousPipeline;
        private UniversalRenderPipelineAsset gamePipeline;
        private Camera gameCamera;
        private UniversalAdditionalCameraData cameraData;
        private int appliedWidth;
        private float fullShadowDistance;
        private int fullShadowResolution;
        private int previousFrameRate;
        private AnisotropicFiltering previousFiltering;
        private MapEnvironment environment;
        private MapRain rain;
        private MapReflection mapReflection;
        private bool environmentRefreshPending;
        private StreamedMapLights mapLights;
        private CameraTarget pathSignalCamera;
        private bool hasPathSignalCamera;
        private readonly MapBakedLighting bakedLighting = new MapBakedLighting();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private PcLighting pcLighting;
#endif

        private void OnEnable()
        {
            GameSettings.Initialize();
            gameCamera = GetComponent<Camera>();
            cameraData = gameCamera.GetUniversalAdditionalCameraData();
            previousFrameRate = Application.targetFrameRate;
            previousFiltering = QualitySettings.anisotropicFiltering;
            appliedWidth = 0;
            environment = new MapEnvironment();
            environmentRefreshPending = false;
            mapLights = new StreamedMapLights();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (GameSettings.IsHardwareLighting(GameSettings.StartupLightingMode))
                pcLighting = new PcLighting(gameCamera);
#endif
            if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset current)
            {
                previousPipeline = QualitySettings.renderPipeline;
                gamePipeline = Instantiate(current);
                fullShadowDistance = current.shadowDistance;
                fullShadowResolution = current.mainLightShadowmapResolution;
                QualitySettings.renderPipeline = gamePipeline;
            }
            Shader.SetGlobalFloat(ShadowFill, 1f);
            GameSettings.Changed += ApplySettings;
            ApplySettings();
        }

        private void ApplySettings()
        {
            var settings = GameSettings.Current;
            bool night = GameSettings.NightLightsEnabled;
            int lightingMode = GameSettings.ActiveLightingMode;
            Resolver.MaterialResolver.SetNightEmission(night, lightingMode == GameSettings.RealtimeRayTracing);
            Shader.SetGlobalFloat(NightEmissionBoost, night ? .65f : 0f);
            if (environment.Apply(lightingMode, settings))
            {
                mapReflection?.Invalidate();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (pcLighting != null) pcLighting.UpdateEnvironment(environment);
                else
#endif
                    environmentRefreshPending = true;
            }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            pcLighting?.Apply(lightingMode, settings);
#endif
            if (environment.IsRaining && settings.rainIntensity > 0)
                rain ??= new MapRain(gameCamera);
            rain?.SetIntensity(environment.IsRaining ? settings.rainIntensity : 0,
                GameSettings.IsPathLighting(lightingMode));
            bakedLighting.SetMode(lightingMode == 1 ? 1 : 0);
            bool funlandOnly = lightingMode is 2 or GameSettings.HdrpBakedLighting;
            Shader.SetGlobalFloat(FunlandOnly, funlandOnly ? 1f : 0f);
            cameraData.renderShadows = (lightingMode is 0 or GameSettings.HdrpBakedLighting) && settings.shadows > 0;
            if (GameSettings.Profile.windowed && !Application.isEditor && appliedWidth != settings.windowWidth)
            {
                Screen.SetResolution(settings.windowWidth, Mathf.RoundToInt(settings.windowWidth * 9f / 16f), FullScreenMode.Windowed);
                appliedWidth = settings.windowWidth;
            }
            gameCamera.fieldOfView = settings.fieldOfView;
            Application.targetFrameRate = settings.frameRate;
            QualitySettings.anisotropicFiltering = settings.anisotropic ? AnisotropicFiltering.Enable : AnisotropicFiltering.Disable;
            if (gamePipeline == null) return;

            gamePipeline.renderScale = settings.renderPercent / 100f;
            gamePipeline.upscalingFilter = settings.renderPercent < 100 && settings.fsr && FSRUtils.IsSupported()
                ? UpscalingFilterSelection.FSR : UpscalingFilterSelection.Linear;
            gamePipeline.shadowDistance = settings.shadows == 1 ? fullShadowDistance * 0.5f : fullShadowDistance;
            gamePipeline.mainLightShadowmapResolution = settings.shadows == 1 ? fullShadowResolution / 2 : fullShadowResolution;

            var aa = settings.antiAliasing;
            int samples = aa == EdgeSmoothing.MSAA4 || aa == EdgeSmoothing.SMAAWithMSAA4 ? 4 : aa == EdgeSmoothing.MSAA2 ? 2 : 1;
            gamePipeline.msaaSampleCount = samples;
            gameCamera.allowMSAA = samples > 1;
            cameraData.antialiasing = aa switch
            {
                EdgeSmoothing.FXAA => AntialiasingMode.FastApproximateAntialiasing,
                EdgeSmoothing.SMAA or EdgeSmoothing.SMAAWithMSAA4 => AntialiasingMode.SubpixelMorphologicalAntiAliasing,
                _ => AntialiasingMode.None
            };
            cameraData.antialiasingQuality = AntialiasingQuality.High;
        }

        private void OnDisable()
        {
            mapLights?.Dispose();
            mapLights = null;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            pcLighting?.Dispose();
            pcLighting = null;
#endif
            rain?.Dispose();
            rain = null;
            mapReflection?.Dispose();
            mapReflection = null;
            environment?.Dispose();
            environment = null;
            bakedLighting.Dispose();
            GameSettings.Changed -= ApplySettings;
            Application.targetFrameRate = previousFrameRate;
            QualitySettings.anisotropicFiltering = previousFiltering;
            Shader.SetGlobalFloat(ShadowFill, 0f);
            Shader.SetGlobalFloat(FunlandOnly, 0f);
            Shader.SetGlobalFloat(NightEmissionBoost, 0f);
            if (gamePipeline != null)
            {
                if (QualitySettings.renderPipeline == gamePipeline)
                    QualitySettings.renderPipeline = previousPipeline;
                Destroy(gamePipeline);
                gamePipeline = null;
            }
        }

        private void LateUpdate()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            pcLighting?.UpdateOutput();
#endif
            if (world == null || !world.IsCreated)
            {
                world = World.DefaultGameObjectInjectionWorld;
                if (world == null) return;

                cameraQuery = world.EntityManager.CreateEntityQuery(
                    typeof(Possessed),
                    typeof(CameraTarget));
            }

            if (cameraQuery.IsEmpty) return;

            var target = cameraQuery.GetSingleton<CameraTarget>();
            // Capture matching signal meshes and lights for each path-traced view.
            // A live signal cycle would keep invalidating an otherwise still exposure.
            if (GameSettings.ActiveLightingMode == GameSettings.PathTracing)
            {
                if (!hasPathSignalCamera ||
                    math.distancesq(pathSignalCamera.Position, target.Position) > .000001f ||
                    math.abs(math.dot(pathSignalCamera.Rotation.value, target.Rotation.value)) < .9999999f)
                {
                    pathSignalCamera = target;
                    hasPathSignalCamera = true;
                    GameSettings.PathSignalPhase = Time.time % 32f;
                }
            }
            else
                hasPathSignalCamera = false;
            transform.position = target.Position;
            transform.rotation = target.Rotation;
            rain?.Follow(transform);
            if (gamePipeline != null && GameSettings.ActiveLightingMode == 0)
            {
                if (mapReflection == null && GameCore.IsReady()) mapReflection = new MapReflection(gameCamera);
                mapReflection?.Update(transform.position);
            }
            else if (mapReflection != null)
            {
                mapReflection.Dispose();
                mapReflection = null;
            }
            if (environmentRefreshPending && (mapReflection != null || GameCore.IsReady()))
            {
                // Apply the final sky once after settings changes in this frame.
                DynamicGI.UpdateEnvironment();
                environmentRefreshPending = false;
            }
            bakedLighting.Update(transform.position);
            mapLights.Update(world, transform.position, transform.forward);
        }
    }
}
