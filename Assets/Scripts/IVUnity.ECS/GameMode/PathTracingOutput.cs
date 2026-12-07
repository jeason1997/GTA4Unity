#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace IVUnity.ECS.GameMode
{
    // HDRP disables dynamic resolution on path-traced cameras. Scale the finished image.
    internal sealed class PathTracingOutput : IDisposable
    {
        private static readonly int Input = Shader.PropertyToID("_GtaPathFsrSource");
        private static readonly int Output = Shader.PropertyToID("_GtaPathFsrDestination");
        private readonly Camera camera;
        private readonly Camera screenCamera;
        private readonly HDAdditionalCameraData screenCameraData;
        private readonly ComputeShader shader;
        private readonly int prepareKernel;
        private readonly int upscaleKernel;
        private readonly int sharpenKernel;
        private RenderTexture destination;
        private RenderTexture source;
        private RenderTexture prepared;
        private RenderTexture upscaled;
        private RenderTexture sharpened;
        private Vector2Int outputSize;
        private int percent;
        private bool useFsr;
        private PathTracingDlss dlss;
        private DlssSuperResolution dlssQuality;
        internal Vector2Int OutputSize => destination != null
            ? new Vector2Int(destination.width, destination.height)
            : new Vector2Int(Screen.width, Screen.height);
        internal bool DlssFailed => dlss?.Failed == true;
        internal bool PresentsToScreen => destination == null && screenCamera.isActiveAndEnabled;

        public PathTracingOutput(Camera camera)
        {
            this.camera = camera;
            shader = Resources.Load<ComputeShader>("PcLighting/PathTracingFsr");
            if (shader == null) throw new InvalidOperationException("Missing path tracing FSR shader.");
            prepareKernel = shader.FindKernel("Prepare");
            upscaleKernel = shader.FindKernel("Upscale");
            sharpenKernel = shader.FindKernel("Sharpen");
            destination = camera.targetTexture;
            var presenter = new GameObject("Path tracing screen output") { hideFlags = HideFlags.HideAndDontSave };
            presenter.transform.SetParent(camera.transform, false);
            screenCamera = presenter.AddComponent<Camera>();
            screenCamera.cullingMask = 0;
            screenCamera.depth = camera.depth + 1;
            screenCamera.targetDisplay = camera.targetDisplay;
            screenCameraData = presenter.AddComponent<HDAdditionalCameraData>();
            screenCameraData.customRender += PresentToScreen;
            RenderPipelineManager.endContextRendering += Present;
        }

        public void Update(int renderPercent, bool fsr, DlssSuperResolution quality)
        {
            dlssQuality = quality;
            if (quality != DlssSuperResolution.Off) dlss ??= new PathTracingDlss(camera);
            percent = renderPercent;
            useFsr = fsr;
            Update();
        }

        public void Update()
        {
            if (camera.targetTexture != source) destination = camera.targetTexture;
            outputSize = OutputSize;
            int width = Mathf.Max(1, Mathf.RoundToInt(outputSize.x * percent / 100f));
            int height = Mathf.Max(1, Mathf.RoundToInt(outputSize.y * percent / 100f));
            if (dlss != null && dlss.Configure(outputSize, dlssQuality, out var input))
            {
                width = input.x;
                height = input.y;
            }
            if (source == null || source.width != width || source.height != height)
            {
                if (source != null) UnityEngine.Object.Destroy(source);
                source = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                {
                    name = "Path tracing render resolution",
                    filterMode = FilterMode.Bilinear
                };
            }
            if (camera.targetTexture != source) camera.targetTexture = source;
            screenCamera.enabled = destination == null;
            if (useFsr)
            {
                ResizeIntermediate(ref prepared, width, height, "Path FSR input");
                ResizeIntermediate(ref upscaled, outputSize.x, outputSize.y, "Path FSR upscaled");
                ResizeIntermediate(ref sharpened, outputSize.x, outputSize.y, "Path FSR sharpened");
            }
            else if (prepared != null)
            {
                UnityEngine.Object.Destroy(prepared);
                UnityEngine.Object.Destroy(upscaled);
                UnityEngine.Object.Destroy(sharpened);
                prepared = upscaled = sharpened = null;
            }
        }

        private static void ResizeIntermediate(ref RenderTexture texture, int width, int height, string name)
        {
            if (texture != null && texture.width == width && texture.height == height) return;
            UnityEngine.Object.Destroy(texture);
            texture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = name,
                wrapMode = TextureWrapMode.Clamp,
                enableRandomWrite = true
            };
            texture.Create();
        }

        private void Present(ScriptableRenderContext _, List<Camera> cameras)
        {
            if (destination == null || source == null || !source.IsCreated() || !cameras.Contains(camera)) return;
            var cmd = CommandBufferPool.Get("Path tracing texture output");
            var frame = Filter(cmd);
            cmd.Blit(frame, destination);
            Graphics.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        private void PresentToScreen(ScriptableRenderContext context, HDCamera presenter)
        {
            if (source == null || !source.IsCreated()) return;
            var cmd = CommandBufferPool.Get("Path tracing screen output");
            var frame = Filter(cmd);
            cmd.Blit(frame, BuiltinRenderTextureType.CameraTarget);
            // The custom HDRP presenter bypasses the normal screen-space UI pass.
            cmd.DrawRendererList(context.CreateUIOverlayRendererList(presenter.camera, UISubset.All));
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        private RenderTexture Filter(CommandBuffer cmd)
        {
            if (dlss?.Upscale(cmd, source) is RenderTexture reconstructed) return reconstructed;
            if (useFsr)
            {
                Dispatch(cmd, prepareKernel, source, prepared);
                var inputSize = new Vector2(source.width, source.height);
                FSRUtils.SetEasuConstants(cmd, inputSize, inputSize, outputSize);
                Dispatch(cmd, upscaleKernel, prepared, upscaled);
                FSRUtils.SetRcasConstantsLinear(cmd);
                Dispatch(cmd, sharpenKernel, upscaled, sharpened);
            }
            return useFsr ? sharpened : source;
        }

        private void Dispatch(CommandBuffer cmd, int kernel, RenderTexture input, RenderTexture target)
        {
            cmd.SetComputeTextureParam(shader, kernel, Input, input);
            cmd.SetComputeTextureParam(shader, kernel, Output, target);
            cmd.DispatchCompute(shader, kernel, (target.width + 7) / 8, (target.height + 7) / 8, 1);
        }

        public void Dispose()
        {
            dlss?.Unregister();
            RenderPipelineManager.endContextRendering -= Present;
            if (screenCameraData != null) screenCameraData.customRender -= PresentToScreen;
            if (screenCamera != null)
            {
                screenCamera.enabled = false;
                UnityEngine.Object.Destroy(screenCamera.gameObject);
            }
            if (camera != null && camera.targetTexture == source) camera.targetTexture = destination;
            UnityEngine.Object.Destroy(source);
            UnityEngine.Object.Destroy(prepared);
            UnityEngine.Object.Destroy(upscaled);
            UnityEngine.Object.Destroy(sharpened);
        }
    }
}
#endif
