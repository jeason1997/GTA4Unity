#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityRhi;
using RhiTexture = UnityRhi.Texture;

namespace IVUnity.ECS.GameMode
{
    internal sealed class PathTracingDlss : CustomPass
    {
        private const int NgxSuccess = 1;
        private static bool nativeUnavailable;

        private readonly Camera camera;
        private readonly HdrpDlssInputCopy inputCopy = new();
        private Vector2Int outputSize, renderSize;
        private DlssSuperResolution quality;
        private RenderTexture inputColor, inputDepth, inputMotion, result;
        private RhiTexture colorTexture, depthTexture, motionTexture, outputTexture;
        private DlssContext dlss;
        private UnityRhi.CommandList commands;
        private int capturedFrame = -1, submittedFrame = -1, submittedCount, missingInputs;
        private Vector2 jitter;
        private Vector3 previousPosition;
        private Quaternion previousRotation;
        private float previousFov;
        private bool failed;

        internal static bool Supported
        {
            get
            {
                if (nativeUnavailable || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12)
                    return false;
                try { return RhiCore.IsD3D12Active && RhiCore.IsNgxDlssAvailable; }
                catch (DllNotFoundException) { nativeUnavailable = true; }
                catch (EntryPointNotFoundException) { nativeUnavailable = true; }
                return false;
            }
        }

        internal bool Failed => failed;

        internal PathTracingDlss(Camera camera)
        {
            this.camera = camera;
            name = "Path tracing DLSS inputs";
            targetColorBuffer = TargetBuffer.None;
            targetDepthBuffer = TargetBuffer.None;
            if (!inputCopy.Available)
            {
                failed = true;
                return;
            }
            CustomPassVolume.RegisterGlobalCustomPass(CustomPassInjectionPoint.BeforePostProcess, this);
        }

        internal bool Configure(Vector2Int output, DlssSuperResolution requested, out Vector2Int input)
        {
            input = default;
            if (failed || requested == DlssSuperResolution.Off || !Supported)
            {
                if (quality != DlssSuperResolution.Off) Cleanup();
                quality = DlssSuperResolution.Off;
                return false;
            }

            requested = DlssRenderScale.Resolve(output, true, requested);
            if (requested == DlssSuperResolution.Off)
            {
                if (quality != DlssSuperResolution.Off) Cleanup();
                quality = DlssSuperResolution.Off;
                return false;
            }
            if (output != outputSize || requested != quality)
            {
                Cleanup();
                if (!DlssRenderScale.TryGetInput(output, true, requested, out renderSize))
                {
                    quality = DlssSuperResolution.Off;
                    return false;
                }

                outputSize = output;
                quality = requested;
            }

            input = renderSize;
            return true;
        }

        protected override void Execute(CustomPassContext ctx)
        {
            if (failed || quality == DlssSuperResolution.Off || ctx.hdCamera.camera != camera) return;
            int kernel = inputCopy.SelectKernel(ctx.cameraDepthBuffer, ctx.cameraMotionVectorsBuffer);
            if (camera.stereoEnabled || ctx.hdCamera.actualWidth != renderSize.x || ctx.hdCamera.actualHeight != renderSize.y ||
                !ctx.hdCamera.frameSettings.IsEnabled(FrameSettingsField.MotionVectors) ||
                kernel < 0)
            {
                if (++missingInputs >= 3) Fail("HDRP did not supply matching depth and motion vectors.");
                return;
            }

            missingInputs = 0;
            try
            {
                if (dlss == null) Allocate();

                inputCopy.Dispatch(ctx.cmd, kernel, ctx.cameraDepthBuffer, ctx.cameraMotionVectorsBuffer,
                    inputDepth, inputMotion);
                jitter = -(Vector2)ctx.hdCamera.taaJitter;
                capturedFrame = Time.frameCount;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                Fail(error.Message);
            }
        }

        internal RenderTexture Upscale(CommandBuffer cmd, RenderTexture source)
        {
            if (failed || dlss == null || capturedFrame != Time.frameCount ||
                source.width != renderSize.x || source.height != renderSize.y) return null;

            // Native status is published on the render thread after the command is submitted.
            if (submittedCount >= 3 && (RhiCore.DlssLastCreateResult != NgxSuccess ||
                RhiCore.DlssLastEvaluateResult != NgxSuccess))
            {
                Fail($"NGX create 0x{RhiCore.DlssLastCreateResult:X8}, evaluate 0x{RhiCore.DlssLastEvaluateResult:X8}");
                return null;
            }

            var transform = camera.transform;
            bool reset = submittedFrame != Time.frameCount - 1 ||
                (transform.position - previousPosition).sqrMagnitude > 25f ||
                Quaternion.Angle(transform.rotation, previousRotation) > 45f ||
                Mathf.Abs(camera.fieldOfView - previousFov) > 1f;

            // Give the output a valid image even if this asynchronous NGX dispatch fails.
            cmd.Blit(source, result);
            cmd.Blit(source, inputColor);
            try
            {
                Device.Instance.RunGarbageCollection();
                commands.Open();
                dlss.Record(commands, new DlssDispatchDesc
                {
                    Input = colorTexture,
                    Output = outputTexture,
                    MotionVectors = motionTexture,
                    Depth = depthTexture,
                    RenderWidth = renderSize.x,
                    RenderHeight = renderSize.y,
                    OutputWidth = outputSize.x,
                    OutputHeight = outputSize.y,
                    MotionVectorScaleX = -renderSize.x,
                    MotionVectorScaleY = -renderSize.y,
                    CameraJitterPixels = jitter,
                    Mode = DlssRenderScale.DispatchMode(quality),
                    Reset = reset,
                    DepthInverted = SystemInfo.usesReversedZBuffer
                });
                commands.Close();
                commands.SubmitAndForget(cmd);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                Fail(error.Message);
                return null;
            }

            previousPosition = transform.position;
            previousRotation = transform.rotation;
            previousFov = camera.fieldOfView;
            submittedFrame = Time.frameCount;
            submittedCount++;
            return result;
        }

        private void Allocate()
        {
            inputColor = CreateTexture(renderSize, GraphicsFormat.R16G16B16A16_SFloat, "color", false);
            inputDepth = CreateTexture(renderSize, GraphicsFormat.R32_SFloat, "depth", true);
            inputMotion = CreateTexture(renderSize, GraphicsFormat.R16G16_SFloat, "motion", true);
            result = CreateTexture(outputSize, GraphicsFormat.R16G16B16A16_SFloat, "output", true);
            colorTexture = Wrap(inputColor, Format.RGBA16_FLOAT, ResourceStates.RenderTarget);
            depthTexture = Wrap(inputDepth, Format.R32_FLOAT, ResourceStates.UnorderedAccess);
            motionTexture = Wrap(inputMotion, Format.RG16_FLOAT, ResourceStates.UnorderedAccess);
            outputTexture = Wrap(result, Format.RGBA16_FLOAT, ResourceStates.RenderTarget);
            dlss = new DlssContext();
            commands = new UnityRhi.CommandList(8);
        }

        private static RenderTexture CreateTexture(Vector2Int size, GraphicsFormat format, string name, bool uav)
        {
            var texture = new RenderTexture(size.x, size.y, 0)
            {
                name = $"Path tracing DLSS {name}",
                graphicsFormat = format,
                enableRandomWrite = uav
            };
            if (texture.Create()) return texture;
            CoreUtils.Destroy(texture);
            throw new InvalidOperationException($"Could not allocate path tracing DLSS {name}.");
        }

        private static RhiTexture Wrap(RenderTexture texture, Format format, ResourceStates state) =>
            Device.Instance.CreateTextureFromNativeResource(texture.GetNativeTexturePtr(), new TextureDesc
            {
                Width = (uint)texture.width,
                Height = (uint)texture.height,
                Format = format,
                IsShaderResource = true,
                IsUAV = texture.enableRandomWrite,
                IsRenderTarget = true,
                InitialState = state,
                KeepInitialState = true,
                DebugName = texture.name
            });

        private void Fail(string reason)
        {
            failed = true;
            Debug.LogWarning($"Path tracing DLSS disabled. {reason}");
        }

        protected override void Cleanup()
        {
            commands?.Dispose(); commands = null;
            dlss?.Dispose(); dlss = null;
            colorTexture?.Dispose(); colorTexture = null;
            depthTexture?.Dispose(); depthTexture = null;
            motionTexture?.Dispose(); motionTexture = null;
            outputTexture?.Dispose(); outputTexture = null;
            CoreUtils.Destroy(inputColor); inputColor = null;
            CoreUtils.Destroy(inputDepth); inputDepth = null;
            CoreUtils.Destroy(inputMotion); inputMotion = null;
            CoreUtils.Destroy(result); result = null;
            capturedFrame = submittedFrame = -1;
            submittedCount = missingInputs = 0;
        }

        internal void Unregister()
        {
            CustomPassVolume.UnregisterGlobalCustomPass(this);
            Cleanup();
        }
    }
}
#endif
