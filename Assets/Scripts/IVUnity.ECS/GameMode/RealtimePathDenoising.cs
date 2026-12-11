#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace IVUnity.ECS.GameMode
{
    internal sealed class RealtimePathDenoising : CustomPass, IDisposable
    {
        private readonly Camera camera;
        private readonly HdrpDlssInputCopy inputCopy = new();
        private readonly ComputeShader shader;
        private readonly int filter2D;
        private readonly int filterArray;
        private readonly int resolve;
        private readonly RTHandle[] radiance = new RTHandle[2];
        private readonly RTHandle[] surfaces = new RTHandle[2];
        private RTHandle depth;
        private RTHandle motion;
        private RTHandle resolved;
        private int width, height, historyIndex;
        private int lastFrame = -1;
        private Matrix4x4 previousView;
        private Matrix4x4 previousViewProjection;
        private Vector3 previousPosition;
        private Quaternion previousRotation;
#if UNITY_EDITOR
        internal bool UsedHistory { get; private set; }
#endif

        public RealtimePathDenoising(Camera camera)
        {
            this.camera = camera;
            name = "Realtime path tracing denoising";
            targetColorBuffer = TargetBuffer.None;
            targetDepthBuffer = TargetBuffer.None;
            shader = Resources.Load<ComputeShader>("PcLighting/RealtimePathDenoising");
            if (shader == null) throw new InvalidOperationException("Missing realtime path denoising shader.");
            filter2D = shader.FindKernel("Filter2D");
            filterArray = shader.FindKernel("FilterArray");
            resolve = shader.FindKernel("Resolve");
            CustomPassVolume.RegisterGlobalCustomPass(CustomPassInjectionPoint.BeforePostProcess, this);
        }

        public void Invalidate()
        {
            lastFrame = -1;
#if UNITY_EDITOR
            UsedHistory = false;
#endif
        }

        protected override void Execute(CustomPassContext ctx)
        {
            if (ctx.hdCamera.camera != camera || camera.stereoEnabled ||
                !ctx.hdCamera.frameSettings.IsEnabled(FrameSettingsField.MotionVectors)) return;

            int copy = inputCopy.SelectKernel(ctx.cameraDepthBuffer, ctx.cameraMotionVectorsBuffer);
            var color = ctx.cameraColorBuffer.rt;
            var normal = ctx.cameraNormalBuffer?.rt;
            if (copy < 0 || color == null || normal == null || color.dimension != normal.dimension)
            {
                Invalidate();
                return;
            }

            int w = ctx.hdCamera.actualWidth;
            int h = ctx.hdCamera.actualHeight;
            if (w != width || h != height || depth == null)
            {
                Cleanup();
                width = w;
                height = h;
                depth = Allocate(GraphicsFormat.R32_SFloat, "Realtime path raw depth");
                motion = Allocate(GraphicsFormat.R16G16_SFloat, "Realtime path motion");
                resolved = Allocate(GraphicsFormat.R16G16B16A16_SFloat, "Realtime path resolved radiance");
                for (int i = 0; i < radiance.Length; i++)
                {
                    radiance[i] = Allocate(GraphicsFormat.R16G16B16A16_SFloat, "Realtime path radiance");
                    surfaces[i] = Allocate(GraphicsFormat.R16G16B16A16_SFloat, "Realtime path surface history");
                }
            }

            var cmd = ctx.cmd;
            inputCopy.Dispatch(cmd, copy, ctx.cameraDepthBuffer, ctx.cameraMotionVectorsBuffer, depth.rt, motion.rt);
            int kernel = color.dimension == TextureDimension.Tex2DArray ? filterArray : filter2D;
            int next = 1 - historyIndex;
            var view = camera.worldToCameraMatrix;
            var projection = GL.GetGPUProjectionMatrix(camera.nonJitteredProjectionMatrix, true);
            cmd.SetComputeVectorParam(shader, "_ImageSize", new Vector4(width, height, 1f / width, 1f / height));
            float near = camera.nearClipPlane;
            float far = camera.farClipPlane;
            cmd.SetComputeVectorParam(shader, "_DepthParams", new Vector4(0, 0, 1f / near - 1f / far, 1f / far));
            cmd.SetComputeMatrixParam(shader, "_InverseViewProjection", (projection * view).inverse);
            cmd.SetComputeMatrixParam(shader, "_PreviousView", previousView);
            cmd.SetComputeMatrixParam(shader, "_PreviousViewProjection", previousViewProjection);
            var position = camera.transform.position;
            var rotation = camera.transform.rotation;
            // A teleport or camera cut can leave plausible but unrelated samples on screen.
            bool useHistory = lastFrame >= 0 && lastFrame == Time.frameCount - 1 &&
                (position - previousPosition).sqrMagnitude < 100f &&
                Mathf.Abs(Quaternion.Dot(rotation, previousRotation)) > 0.9659f;
            cmd.SetComputeIntParam(shader, "_UseHistory", useHistory ? 1 : 0);
            bool cameraMoving = !useHistory || (position - previousPosition).sqrMagnitude > 0.0001f ||
                Mathf.Abs(Quaternion.Dot(rotation, previousRotation)) < 0.9999998f;
            cmd.SetComputeIntParam(shader, "_CameraMoving", cameraMoving ? 1 : 0);
            cmd.SetComputeTextureParam(shader, kernel, "_NoisyColor", ctx.cameraColorBuffer);
            cmd.SetComputeTextureParam(shader, kernel, "_CameraNormal", ctx.cameraNormalBuffer);
            cmd.SetComputeTextureParam(shader, kernel, "_Depth", depth);
            cmd.SetComputeTextureParam(shader, kernel, "_Motion", motion);
            cmd.SetComputeTextureParam(shader, kernel, "_HistoryColor", radiance[historyIndex]);
            cmd.SetComputeTextureParam(shader, kernel, "_HistorySurface", surfaces[historyIndex]);
            cmd.SetComputeTextureParam(shader, kernel, "_FilteredColor", radiance[next]);
            cmd.SetComputeTextureParam(shader, kernel, "_CurrentSurface", surfaces[next]);
            cmd.DispatchCompute(shader, kernel, (width + 7) / 8, (height + 7) / 8, 1);
            cmd.SetComputeTextureParam(shader, resolve, "_TemporalColor", radiance[next]);
            cmd.SetComputeTextureParam(shader, resolve, "_TemporalSurface", surfaces[next]);
            cmd.SetComputeTextureParam(shader, resolve, "_ResolvedColor", resolved);
            cmd.DispatchCompute(shader, resolve, (width + 7) / 8, (height + 7) / 8, 1);
            Blitter.BlitCameraTexture2D(cmd, resolved, ctx.cameraColorBuffer);
            previousView = view;
            previousViewProjection = projection * view;
            previousPosition = position;
            previousRotation = rotation;
#if UNITY_EDITOR
            UsedHistory = useHistory;
#endif
            historyIndex = next;
            lastFrame = Time.frameCount;
        }

        private RTHandle Allocate(GraphicsFormat format, string label) =>
            RTHandles.Alloc(width, height, colorFormat: format, enableRandomWrite: true, name: label);

        protected override void Cleanup()
        {
            Invalidate();
            depth?.Release();
            motion?.Release();
            resolved?.Release();
            depth = motion = resolved = null;
            for (int i = 0; i < radiance.Length; i++)
            {
                radiance[i]?.Release();
                surfaces[i]?.Release();
                radiance[i] = surfaces[i] = null;
            }
        }

        public void Dispose()
        {
            CustomPassVolume.UnregisterGlobalCustomPass(this);
            Cleanup();
        }
    }
}
#endif
