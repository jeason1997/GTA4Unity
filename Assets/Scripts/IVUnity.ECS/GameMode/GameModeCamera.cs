using Unity.Entities;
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
        private RenderPipelineAsset previousPipeline;
        private UniversalRenderPipelineAsset gamePipeline;
        private Camera gameCamera;
        private UniversalAdditionalCameraData cameraData;
        private int appliedWidth;
        private float fullShadowDistance;
        private int fullShadowResolution;
        private int previousFrameRate;
        private AnisotropicFiltering previousFiltering;
        private readonly MapBakedLighting bakedLighting = new MapBakedLighting();

        private void OnEnable()
        {
            GameSettings.Initialize();
            gameCamera = GetComponent<Camera>();
            cameraData = gameCamera.GetUniversalAdditionalCameraData();
            previousFrameRate = Application.targetFrameRate;
            previousFiltering = QualitySettings.anisotropicFiltering;
            appliedWidth = 0;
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
            bakedLighting.SetEnabled(settings.bakedLighting);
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
            cameraData.renderShadows = settings.shadows > 0;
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
            bakedLighting.Dispose();
            GameSettings.Changed -= ApplySettings;
            Application.targetFrameRate = previousFrameRate;
            QualitySettings.anisotropicFiltering = previousFiltering;
            Shader.SetGlobalFloat(ShadowFill, 0f);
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
            transform.position = target.Position;
            transform.rotation = target.Rotation;
            bakedLighting.Update(transform.position);
        }
    }
}
