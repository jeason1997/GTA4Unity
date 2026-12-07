#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace IVUnity.ECS.GameMode
{
    internal sealed class HdrpDlssInputCopy
    {
        private static readonly int CameraDepth = Shader.PropertyToID("_FrameGenerationCameraDepth");
        private static readonly int CameraMotion = Shader.PropertyToID("_FrameGenerationCameraMotion");
        private static readonly int OutputDepth = Shader.PropertyToID("_FrameGenerationDepth");
        private static readonly int OutputMotion = Shader.PropertyToID("_FrameGenerationMotion");
        private static readonly int InputSize = Shader.PropertyToID("_FrameGenerationSize");
        private readonly ComputeShader shader;
        private readonly int[] kernels;

        internal HdrpDlssInputCopy()
        {
            shader = Resources.Load<ComputeShader>("PcLighting/FrameGenerationInputs");
            if (shader == null) return;

            kernels = new[]
            {
                shader.FindKernel("CopyInputs2D"),
                shader.FindKernel("CopyInputsDepthArray"),
                shader.FindKernel("CopyInputsMotionArray"),
                shader.FindKernel("CopyInputsArrays")
            };
        }

        internal bool Available => shader != null;

        internal int SelectKernel(RTHandle depth, RTHandle motion)
        {
            if (!Available || depth?.rt == null || motion?.rt == null) return -1;
            var depthDimension = depth.rt.dimension;
            var motionDimension = motion.rt.dimension;
            if (depthDimension is not (TextureDimension.Tex2D or TextureDimension.Tex2DArray) ||
                motionDimension is not (TextureDimension.Tex2D or TextureDimension.Tex2DArray)) return -1;

            int index = (depthDimension == TextureDimension.Tex2DArray ? 1 : 0) +
                (motionDimension == TextureDimension.Tex2DArray ? 2 : 0);
            return kernels[index];
        }

        internal void Dispatch(CommandBuffer cmd, int kernel, RTHandle sourceDepth, RTHandle sourceMotion,
            RenderTexture depth, RenderTexture motion)
        {
            var depthAspect = sourceDepth.rt.depthStencilFormat == GraphicsFormat.None
                ? RenderTextureSubElement.Color : RenderTextureSubElement.Depth;
            int width = depth.width;
            int height = depth.height;
            cmd.SetComputeVectorParam(shader, InputSize, new Vector4(width, height, 0, 0));
            cmd.SetComputeTextureParam(shader, kernel, CameraDepth, sourceDepth, 0, depthAspect);
            cmd.SetComputeTextureParam(shader, kernel, CameraMotion, sourceMotion);
            cmd.SetComputeTextureParam(shader, kernel, OutputDepth, depth);
            cmd.SetComputeTextureParam(shader, kernel, OutputMotion, motion);
            cmd.DispatchCompute(shader, kernel, (width + 7) / 8, (height + 7) / 8, 1);
        }
    }
}
#endif
