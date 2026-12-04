using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace IVUnity.ECS.GameMode
{
    internal sealed class MapReflection : IDisposable
    {
        private static readonly int Cube = Shader.PropertyToID("_GTA_MapReflection");
        private static readonly int Decode = Shader.PropertyToID("_GTA_MapReflectionDecode");
        private static readonly int Origin = Shader.PropertyToID("_GTA_MapReflectionOrigin");
        private const float CaptureInterval = 3f;
        private const float CaptureDistance = 24f;
        private readonly ReflectionProbe probe;
        private int request = -1;
        private bool dirty = true;
        private float nextCapture;

        public MapReflection(Camera camera)
        {
            var capture = new GameObject("Map environment reflection");
            probe = capture.AddComponent<ReflectionProbe>();
            probe.mode = ReflectionProbeMode.Realtime;
            probe.refreshMode = ReflectionProbeRefreshMode.ViaScripting;
            probe.timeSlicingMode = ReflectionProbeTimeSlicingMode.IndividualFaces;
            probe.resolution = Application.isMobilePlatform ? 64 : 128;
            probe.timeSlicingMode = ReflectionProbeTimeSlicingMode.IndividualFaces;
            probe.resolution = 128;
            probe.hdr = true;
            probe.renderDynamicObjects = true;
            probe.cullingMask = camera.cullingMask;
            probe.size = Vector3.one * .1f;
            probe.nearClipPlane = .6f;
            probe.farClipPlane = 170f;
            probe.shadowDistance = 0f;
            nextCapture = Time.unscaledTime + 1f;
        }

        public void Invalidate() => dirty = true;

        public void Update(Vector3 position)
        {
            if (request >= 0)
            {
                if (!probe.IsFinishedRendering(request)) return;
                request = -1;
                if (probe.realtimeTexture != null)
                {
                    Shader.SetGlobalTexture(Cube, probe.realtimeTexture);
                    Shader.SetGlobalVector(Decode, probe.textureHDRDecodeValues);
                    Vector3 center = probe.transform.position;
                    Shader.SetGlobalVector(Origin, new Vector4(center.x, center.y, center.z, 1f));
                }
            }

            if (Time.unscaledTime < nextCapture ||
                (!dirty && (position - probe.transform.position).sqrMagnitude < CaptureDistance * CaptureDistance))
                return;

            Shader.SetGlobalVector(Origin, Vector4.zero);
            probe.transform.position = position;
            request = probe.RenderProbe();
            dirty = request < 0;
            nextCapture = Time.unscaledTime + CaptureInterval;
        }

        public void Dispose()
        {
            Shader.SetGlobalVector(Origin, Vector4.zero);
            Shader.SetGlobalTexture(Cube, null);
            if (probe != null) UnityEngine.Object.Destroy(probe.gameObject);
        }
    }
}
