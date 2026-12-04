using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace IVUnity.ECS.GameMode
{
    internal sealed class MapRain : IDisposable
    {
        private readonly ParticleSystem drops;
        private readonly Material material;

        public MapRain(Transform camera)
        {
            var volume = new GameObject("Map rain");
            volume.SetActive(false);
            Follow(camera, volume.transform);
            drops = volume.AddComponent<ParticleSystem>();
            var main = drops.main;
            main.playOnAwake = false;
            main.loop = true;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = new ParticleSystem.MinMaxCurve(.6f, 1.1f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(17f, 24f);
            main.startSize = new ParticleSystem.MinMaxCurve(.013f, .022f);
            main.startColor = new ParticleSystem.MinMaxGradient(
                new Color(.47f, .55f, .64f, .32f), new Color(.72f, .79f, .86f, .52f));
            main.maxParticles = 3000;

            var emission = drops.emission;
            emission.rateOverTime = 2400f;
            var shape = drops.shape;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale = new Vector3(24f, 34f, 4f);

            var renderer = volume.GetComponent<ParticleSystemRenderer>();
            renderer.renderMode = ParticleSystemRenderMode.Stretch;
            renderer.velocityScale = 0f;
            renderer.lengthScale = 13f;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            material = new Material(Shader.Find("GTA IV/MapRain"));
            renderer.sharedMaterial = material;
        }

        public void SetActive(bool active)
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
