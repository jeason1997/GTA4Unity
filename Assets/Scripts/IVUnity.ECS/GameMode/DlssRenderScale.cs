#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using UnityEngine;
using UnityEngine.NVIDIA;
using UnityRhi;

namespace IVUnity.ECS.GameMode
{
    internal static class DlssRenderScale
    {
        private static readonly DlssSuperResolution[] AllModes =
        {
            DlssSuperResolution.Quality,
            DlssSuperResolution.Balanced,
            DlssSuperResolution.Performance,
            DlssSuperResolution.UltraPerformance,
            DlssSuperResolution.Dlaa
        };

        private static readonly Vector2Int[] Inputs = new Vector2Int[AllModes.Length + 1];
        private static GraphicsDevice cachedDevice;
        private static Vector2Int cachedOutput;
        private static bool cachedDirect;
        private static DlssSuperResolution[] cachedModes = Array.Empty<DlssSuperResolution>();

        internal static DLSSQuality NativeQuality(DlssSuperResolution quality) => quality switch
        {
            DlssSuperResolution.Quality => DLSSQuality.MaximumQuality,
            DlssSuperResolution.Balanced => DLSSQuality.Balanced,
            DlssSuperResolution.UltraPerformance => DLSSQuality.UltraPerformance,
            DlssSuperResolution.Dlaa => DLSSQuality.DLAA,
            _ => DLSSQuality.MaximumPerformance
        };

        private static UpscalerMode DirectQuality(DlssSuperResolution quality) => quality switch
        {
            DlssSuperResolution.Quality => UpscalerMode.QUALITY,
            DlssSuperResolution.Balanced => UpscalerMode.BALANCED,
            DlssSuperResolution.UltraPerformance => UpscalerMode.ULTRA_PERFORMANCE,
            DlssSuperResolution.Dlaa => UpscalerMode.NATIVE,
            _ => UpscalerMode.PERFORMANCE
        };

        internal static DlssSuperResolution[] SupportedModes(Vector2Int output, bool direct)
        {
            if (output.x <= 0 || output.y <= 0) return Array.Empty<DlssSuperResolution>();

            var device = GraphicsDevice.device;
            if (device == cachedDevice && output == cachedOutput && direct == cachedDirect)
                return cachedModes;

            cachedOutput = default;
            cachedModes = Array.Empty<DlssSuperResolution>();
            var modes = new DlssSuperResolution[AllModes.Length];
            bool nativeAvailable = device != null && device.IsFeatureAvailable(GraphicsDeviceFeature.DLSS);
            int count = 0;
            foreach (var quality in AllModes)
            {
                Vector2Int input = default;
                if (direct && quality != DlssSuperResolution.Dlaa)
                {
                    if (RhiCore.QueryDlssOptimalSettings(output.x, output.y, DirectQuality(quality),
                        out int width, out int height))
                        input = new Vector2Int(width, height);
                }
                else if (nativeAvailable)
                {
                    device.GetOptimalSettings((uint)output.x, (uint)output.y, NativeQuality(quality), out var settings);
                    input = new Vector2Int((int)settings.outRenderWidth, (int)settings.outRenderHeight);
                }

                Inputs[(int)quality] = input;
                if (input.x <= 0 || input.y <= 0 || input.x > output.x || input.y > output.y ||
                    (quality == DlssSuperResolution.Dlaa ? input != output : input == output))
                    continue;
                modes[count++] = quality;
            }

            if (count == 0) return Array.Empty<DlssSuperResolution>();
            Array.Resize(ref modes, count);
            cachedDevice = device;
            cachedOutput = output;
            cachedDirect = direct;
            cachedModes = modes;
            return cachedModes;
        }

        internal static DlssSuperResolution Resolve(Vector2Int output, bool direct, DlssSuperResolution requested)
        {
            if (requested == DlssSuperResolution.Off) return requested;
            var supported = SupportedModes(output, direct);
            if (Array.IndexOf(supported, requested) >= 0) return requested;
            return supported.Length > 0 ? supported[0] : DlssSuperResolution.Off;
        }

        internal static bool TryGetInput(Vector2Int output, bool direct, DlssSuperResolution quality, out Vector2Int input)
        {
            input = default;
            if (Array.IndexOf(SupportedModes(output, direct), quality) < 0) return false;
            input = Inputs[(int)quality];
            return true;
        }

        internal static UpscalerMode DispatchMode(DlssSuperResolution quality) => DirectQuality(quality);
    }
}
#endif
