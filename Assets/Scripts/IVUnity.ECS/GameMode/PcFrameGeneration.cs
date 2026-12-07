#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityRhi;

namespace IVUnity.ECS.GameMode
{
    internal sealed class PcFrameGeneration : CustomPass
    {

        private static PcFrameGeneration active;
        private readonly Camera camera;
        private readonly Func<bool> presentsToScreen;
        private readonly HdrpDlssInputCopy inputCopy = new();
        private RenderTexture depth;
        private RenderTexture motion;
        private IntPtr depthPointer;
        private IntPtr motionPointer;
        private Matrix4x4 previousViewProjection;
        private Vector3 previousPosition;
        private Quaternion previousRotation;
        private int readyFrame = -100;
        private int submittedFrame = -100;
        private int previousOutputWidth;
        private int previousOutputHeight;
        private int appliedMultiplier = 1;
        private int maximumMultiplier = 1;
        private bool nativeUnavailable;

        [DllImport("UnityRHI")]
        private static extern uint UnityRhiGetFrameGenerationMultiplierLimit();

        [DllImport("UnityRHI")]
        private static extern void UnityRhiSetFrameGenerationMultiplier(uint multiplier);

        internal static int MaximumMultiplier => active != null && Time.frameCount - active.readyFrame <= 2
            ? active.maximumMultiplier : 1;

        internal static bool TryGetPresentedFrames(out ulong count)
        {
            if (active != null && active.appliedMultiplier > 1 && MaximumMultiplier > 1)
            {
                count = RhiCore.DisplayedPresentCount;
                return true;
            }

            count = 0;
            return false;
        }

        internal PcFrameGeneration(Camera camera, Func<bool> presentsToScreen)
        {
            this.camera = camera;
            this.presentsToScreen = presentsToScreen;
            name = "DLSS Frame Generation";
            targetColorBuffer = TargetBuffer.None;
            targetDepthBuffer = TargetBuffer.None;
            if (!inputCopy.Available || camera.targetDisplay != 0 ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12) return;

            active = this;
            CustomPassVolume.RegisterGlobalCustomPass(CustomPassInjectionPoint.BeforePostProcess, this);
        }

        protected override void Execute(CustomPassContext ctx)
        {
            if (ctx.hdCamera.camera != camera) return;
            int kernel = inputCopy.SelectKernel(ctx.cameraDepthBuffer, ctx.cameraMotionVectorsBuffer);
            if (!presentsToScreen() || camera.stereoEnabled || camera.orthographic ||
                !ctx.hdCamera.frameSettings.IsEnabled(FrameSettingsField.MotionVectors) ||
                kernel < 0 ||
                (maximumMultiplier = NativeMultiplierLimit()) <= 1)
            {
                readyFrame = -100;
                Disable();
                return;
            }

            int width = ctx.hdCamera.actualWidth;
            int height = ctx.hdCamera.actualHeight;
            int outputWidth = Screen.width;
            int outputHeight = Screen.height;
            if (Math.Min(Math.Min(width, height), Math.Min(outputWidth, outputHeight)) <= 0)
            {
                readyFrame = -100;
                Disable();
                return;
            }

            readyFrame = Time.frameCount;
            int multiplier = Mathf.Clamp(GameSettings.Current?.FrameGenerationMultiplier ?? 1, 1, maximumMultiplier);
            if (multiplier == 1)
            {
                Disable();
                return;
            }

            bool resized = depth == null || depth.width != width || depth.height != height;
            if (resized)
            {
                ReleaseInputs();
                depth = CreateInput(width, height, GraphicsFormat.R32_SFloat);
                motion = CreateInput(width, height, GraphicsFormat.R16G16_SFloat);
                depthPointer = depth.GetNativeTexturePtr();
                motionPointer = motion.GetNativeTexturePtr();
            }

            if (depthPointer == IntPtr.Zero || motionPointer == IntPtr.Zero)
            {
                readyFrame = -100;
                Disable();
                ReleaseInputs();
                return;
            }

            var cmd = ctx.cmd;
            inputCopy.Dispatch(cmd, kernel, ctx.cameraDepthBuffer, ctx.cameraMotionVectorsBuffer, depth, motion);

            var transform = camera.transform;
            var view = ctx.hdCamera.mainViewConstants;
            var projection = view.nonJitteredProjMatrix;
            var viewProjection = projection * camera.worldToCameraMatrix;
            bool reset = resized || submittedFrame != Time.frameCount - 1 ||
                previousOutputWidth != outputWidth || previousOutputHeight != outputHeight ||
                (transform.position - previousPosition).sqrMagnitude > 25f ||
                Quaternion.Angle(transform.rotation, previousRotation) > 45f;
            var clipToPrevious = reset ? Matrix4x4.identity : previousViewProjection * viewProjection.inverse;
            var jitter = view.projMatrix * projection.inverse;

            var inputs = new FrameGenerationInputs
            {
                Depth = depthPointer,
                MotionVectors = motionPointer,
                RenderWidth = (uint)width,
                RenderHeight = (uint)height,
                ColorWidth = (uint)outputWidth,
                ColorHeight = (uint)outputHeight,
                DepthState = FrameGenerationInputs.D3D12ResourceStateNonPixelShaderResource,
                MotionVectorsState = FrameGenerationInputs.D3D12ResourceStateNonPixelShaderResource,
                FrameId = (ulong)Time.frameCount,
                CameraViewToClip = FrameGenerationMatrix.FromUnity(projection),
                ClipToCameraView = FrameGenerationMatrix.FromUnity(projection.inverse),
                ClipToPrevClip = FrameGenerationMatrix.FromUnity(clipToPrevious),
                PrevClipToClip = FrameGenerationMatrix.FromUnity(clipToPrevious.inverse),
                CameraPos = transform.position,
                CameraUp = transform.up,
                CameraRight = transform.right,
                CameraFwd = transform.forward,
                JitterX = -jitter.m03 * width * .5f,
                JitterY = jitter.m13 * height * .5f,
                MotionVectorScaleX = -width,
                MotionVectorScaleY = -height,
                CameraNear = camera.nearClipPlane,
                CameraFar = camera.farClipPlane,
                CameraFov = camera.fieldOfView * Mathf.Deg2Rad,
                CameraAspect = camera.aspect,
                DepthInverted = SystemInfo.usesReversedZBuffer ? 1u : 0u,
                CameraMotionIncluded = 1,
                Reset = reset ? 1u : 0u,
                ColorBuffersHdr = HDROutputSettings.main.active ? 1u : 0u
            };
            if (appliedMultiplier != multiplier)
            {
                UnityRhiSetFrameGenerationMultiplier((uint)multiplier);
                appliedMultiplier = multiplier;
            }
            RhiCore.SubmitFrameGenerationInputs(cmd, in inputs);
            submittedFrame = Time.frameCount;
            previousViewProjection = viewProjection;
            previousPosition = transform.position;
            previousRotation = transform.rotation;
            previousOutputWidth = outputWidth;
            previousOutputHeight = outputHeight;
        }

        private int NativeMultiplierLimit()
        {
            if (nativeUnavailable) return 1;
            try
            {
                return RhiCore.IsD3D12Active ? Mathf.Clamp((int)UnityRhiGetFrameGenerationMultiplierLimit(), 1, 6) : 1;
            }
            catch (DllNotFoundException) { nativeUnavailable = true; }
            catch (EntryPointNotFoundException) { nativeUnavailable = true; }
            return 1;
        }

        private static RenderTexture CreateInput(int width, int height, GraphicsFormat format)
        {
            var input = new RenderTexture(width, height, 0) { graphicsFormat = format, enableRandomWrite = true };
            input.Create();
            return input;
        }

        private void Disable()
        {
            if (appliedMultiplier == 1) return;
            UnityRhiSetFrameGenerationMultiplier(1);
            appliedMultiplier = 1;
            submittedFrame = -100;
        }

        private void ReleaseInputs()
        {
            CoreUtils.Destroy(depth);
            CoreUtils.Destroy(motion);
            depth = motion = null;
            depthPointer = motionPointer = IntPtr.Zero;
        }

        protected override void Cleanup()
        {
            Disable();
            ReleaseInputs();
            readyFrame = -100;
        }

        internal void Unregister()
        {
            if (active != this) return;
            active = null;
            CustomPassVolume.UnregisterGlobalCustomPass(this);
            Cleanup();
        }
    }
}
#endif

