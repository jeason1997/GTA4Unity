using Unity.Entities;
using UnityEngine;
#if UNITY_EDITOR || UNITY_STANDALONE || UNITY_IOS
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

#if UNITY_EDITOR || UNITY_STANDALONE || UNITY_IOS
        private static readonly int ShadowFill = Shader.PropertyToID("_GTA_ShadowFill");
        private RenderPipelineAsset previousPipeline;
        private UniversalRenderPipelineAsset gamePipeline;

        private void OnEnable()
        {
            var gameCamera = GetComponent<Camera>();
            var cameraData = gameCamera.GetUniversalAdditionalCameraData();
            gameCamera.allowMSAA = true;
            if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset current)
            {
                previousPipeline = QualitySettings.renderPipeline;
                gamePipeline = Instantiate(current);
                gamePipeline.msaaSampleCount = Mathf.Max(4, current.msaaSampleCount);
                gamePipeline.renderScale = 1f;
                QualitySettings.renderPipeline = gamePipeline;
            }
            cameraData.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            cameraData.antialiasingQuality = AntialiasingQuality.High;
            Shader.SetGlobalFloat(ShadowFill, 1f);
        }

        private void OnDisable()
        {
            Shader.SetGlobalFloat(ShadowFill, 0f);
            if (gamePipeline != null)
            {
                if (QualitySettings.renderPipeline == gamePipeline)
                    QualitySettings.renderPipeline = previousPipeline;
                Destroy(gamePipeline);
                gamePipeline = null;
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
