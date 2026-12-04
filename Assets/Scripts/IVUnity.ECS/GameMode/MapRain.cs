using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace IVUnity.ECS.GameMode
{
    internal sealed class MapRain : IDisposable
    {
        private readonly ParticleSystem drops;
        private readonly Material material;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private readonly UnityEngine.Rendering.HighDefinition.CustomPassVolume pathRain;
#endif

        public MapRain(Camera camera)
        {
            var volume = new GameObject("Map rain");
            volume.SetActive(false);
            Follow(camera.transform, volume.transform);
            drops = volume.AddComponent<ParticleSystem>();
            var main = drops.main;
            main.playOnAwake = false;
            main.loop = true;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = new ParticleSystem.MinMaxCurve(.6f, 1.1f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(17f, 24f);
            main.startSize = new ParticleSystem.MinMaxCurve(.019f, .028f);
            main.startColor = new ParticleSystem.MinMaxGradient(
                new Color(.37f, .39f, .41f, .24f), new Color(.56f, .58f, .60f, .41f));
            main.maxParticles = 3000;

            var emission = drops.emission;
            emission.rateOverTime = 2400f;
            var shape = drops.shape;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale = new Vector3(24f, 34f, 4f);

            var renderer = volume.GetComponent<ParticleSystemRenderer>();
            renderer.renderMode = ParticleSystemRenderMode.Stretch;
            renderer.velocityScale = 0f;
            renderer.lengthScale = 10f;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            material = new Material(Shader.Find("GTA IV/MapRain"));
            renderer.sharedMaterial = material;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (GraphicsSettings.currentRenderPipeline is UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset)
            {
                pathRain = volume.AddComponent<UnityEngine.Rendering.HighDefinition.CustomPassVolume>();
                pathRain.isGlobal = true;
                pathRain.injectionPoint = UnityEngine.Rendering.HighDefinition.CustomPassInjectionPoint.BeforePostProcess;
                pathRain.customPasses.Add(new PathRainPass(camera, renderer, material));
                pathRain.enabled = false;
            }
#endif
        }

        public void SetIntensity(int percent, bool pathTracing)
        {
            var emission = drops.emission;
            emission.rateOverTime = percent * 40f;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (pathRain != null) pathRain.enabled = pathTracing;
#endif
            SetActive(percent > 0);
        }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private sealed class PathRainPass : UnityEngine.Rendering.HighDefinition.CustomPass
        {
            private readonly Camera camera;
            private readonly Renderer renderer;
            private readonly Material material;

            public PathRainPass(Camera camera, Renderer renderer, Material material)
            {
                name = "Map rain after path tracing";
                this.camera = camera;
                this.renderer = renderer;
                this.material = material;
            }

            protected override void Execute(UnityEngine.Rendering.HighDefinition.CustomPassContext context)
            {
                if (context.hdCamera.camera == camera && renderer != null)
                    context.cmd.DrawRenderer(renderer, material, 0, 0);
            }
        }
#endif

        private void SetActive(bool active)
        {
            if (drops.gameObject.activeSelf == active) return;
            if (active)
            {
                drops.gameObject.SetActive(true);
                drops.Play();
            }
            else
            {
                drops.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                drops.gameObject.SetActive(false);
            }
        }

        public void Follow(Transform camera) => Follow(camera, drops.transform);

        private static void Follow(Transform camera, Transform volume)
        {
            Vector3 forward = Vector3.ProjectOnPlane(camera.forward, Vector3.up).normalized;
            volume.SetPositionAndRotation(camera.position + forward * 9f + Vector3.up * 10f,
                Quaternion.LookRotation(new Vector3(.07f, -1f, .03f), Vector3.forward));
        }

        public void Dispose()
        {
            if (drops != null) UnityEngine.Object.Destroy(drops.gameObject);
            UnityEngine.Object.Destroy(material);
        }
    }
}
