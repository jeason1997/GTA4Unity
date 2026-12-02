using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace IVUnity.ECS
{
    public sealed class FunlandDecalIrradiance : ScriptableRendererFeature
    {
        private IrradiancePass pass;

        public override void Create()
        {
            pass = new IrradiancePass { renderPassEvent = RenderPassEvent.AfterRenderingOpaques };
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (Application.isPlaying && GameSettings.ActiveLightingMode == 2 &&
                renderingData.cameraData.cameraType == CameraType.Game)
                renderer.EnqueuePass(pass);
        }

        private sealed class IrradiancePass : ScriptableRenderPass
        {
            private static readonly ShaderTagId PassTag = new("FunlandDecalIrradiance");
            private static readonly int IrradianceTexture = Shader.PropertyToID("_FunlandDecalIrradiance");

            private sealed class PassData
            {
                public RendererListHandle renderers;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resources = frameData.Get<UniversalResourceData>();
                var rendering = frameData.Get<UniversalRenderingData>();
                var camera = frameData.Get<UniversalCameraData>();
                var lights = frameData.Get<UniversalLightData>();
                var drawing = RenderingUtils.CreateDrawingSettings(PassTag, rendering, camera, lights, camera.defaultOpaqueSortFlags);
                var filtering = new FilteringSettings(RenderQueueRange.opaque);
                var renderers = renderGraph.CreateRendererList(new RendererListParams(rendering.cullResults, drawing, filtering));

                var desc = renderGraph.GetTextureDesc(resources.activeColorTexture);
                desc.name = "Funland decal irradiance";
                desc.colorFormat = GraphicsFormat.R16G16B16A16_SFloat;
                desc.msaaSamples = renderGraph.GetTextureDesc(resources.activeDepthTexture).msaaSamples;
                desc.bindTextureMS = false;
                desc.clearBuffer = true;
                desc.clearColor = Color.clear;
                desc.filterMode = FilterMode.Point;
                var irradiance = renderGraph.CreateTexture(desc);

                using var builder = renderGraph.AddRasterRenderPass<PassData>(desc.name, out var data);
                data.renderers = renderers;
                builder.UseRendererList(renderers);
                builder.SetRenderAttachment(irradiance, 0);
                builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.Read);
                builder.SetGlobalTextureAfterPass(irradiance, IrradianceTexture);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (PassData passData, RasterGraphContext context) =>
                    context.cmd.DrawRendererList(passData.renderers));
            }
        }
    }
}
