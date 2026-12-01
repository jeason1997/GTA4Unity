using Unity.Entities;
using UnityEngine;
#if UNITY_EDITOR || UNITY_STANDALONE
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#endif

namespace IVUnity.ECS.GameMode
{
    [RequireComponent(typeof(Camera))]
    public class GameModeCamera : MonoBehaviour
    {
        private EntityQuery cameraQuery;
        private World world;

#if UNITY_EDITOR || UNITY_STANDALONE
        private static readonly int DesktopShadowFill = Shader.PropertyToID("_GTA_DesktopShadowFill");
        private RenderPipelineAsset previousPipeline;
        private UniversalRenderPipelineAsset desktopPipeline;

        private void OnEnable()
        {
            var desktopCamera = GetComponent<Camera>();
            var cameraData = desktopCamera.GetUniversalAdditionalCameraData();
            desktopCamera.allowMSAA = true;
            if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset current)
            {
                previousPipeline = QualitySettings.renderPipeline;
                desktopPipeline = Instantiate(current);
                desktopPipeline.msaaSampleCount = Mathf.Max(4, current.msaaSampleCount);
                desktopPipeline.renderScale = 1f;
                QualitySettings.renderPipeline = desktopPipeline;
            }
            cameraData.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            cameraData.antialiasingQuality = AntialiasingQuality.High;
            Shader.SetGlobalFloat(DesktopShadowFill, 1f);
        }

        private void OnDisable()
        {
            Shader.SetGlobalFloat(DesktopShadowFill, 0f);
            if (desktopPipeline != null)
            {
                if (QualitySettings.renderPipeline == desktopPipeline)
                    QualitySettings.renderPipeline = previousPipeline;
                Destroy(desktopPipeline);
                desktopPipeline = null;
            }
        }
#endif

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
        }
    }
}
