using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace IVUnity.ECS.GameMode
{
    internal sealed class MapEnvironment : IDisposable
    {
        private static readonly (int Minute, float Altitude, float Yaw, float Intensity, Color Tint)[] SunKeys =
        {
            (0, -32f, 0f, 0f, Color.white),
            (300, -6f, 75f, 0f, new Color(1f, .65f, .45f)),
            (330, 0f, 80f, .14f, new Color(1f, .7f, .5f)),
            (420, 12f, 82f, .65f, new Color(1f, .82f, .68f)),
            (DisplayOptions.Midday, 70f, -150f, 1f, Color.white),
            (1110, 7f, -95f, .52f, new Color(1f, .69f, .48f)),
            (1170, -6f, -82f, 0f, new Color(1f, .59f, .39f)),
            (DisplayOptions.MinutesPerDay, -32f, 0f, 0f, Color.white)
        };
        // Cloud opacity from the GTA IV RAIN timecycle, converted from 0–255.
        private static readonly (int Minute, int CloudOpacity)[] RainCloudKeys =
        {
            (0, 77), (300, 77), (360, 77), (420, 77), (540, 217), (720, 217),
            (1080, 217), (1140, 77), (1200, 77), (1260, 217), (1320, 217), (1440, 77)
        };

        private readonly Light sun = RenderSettings.sun;
        private readonly Material originalSky = RenderSettings.skybox;
        private readonly bool originalFog = RenderSettings.fog;
        private readonly Color originalFogColor = RenderSettings.fogColor;
        private readonly float originalFogDensity = RenderSettings.fogDensity;
        private readonly FogMode originalFogMode = RenderSettings.fogMode;
        private readonly AmbientMode originalAmbientMode = RenderSettings.ambientMode;
        private readonly SphericalHarmonicsL2 originalAmbientProbe = RenderSettings.ambientProbe;
        private readonly Quaternion originalRotation;
        private readonly Color originalSunColor;
        private readonly float originalSunIntensity;
        private Material customSky;
        private bool usingOriginalAmbientProbe;
        private MapWeather weather;
        private int time = DisplayOptions.Midday;
        private int rainFogDensity;
        private int roadWetness;
        private int roadPuddles;
        private int roadNormalStrength;
        private int roadSmoothness;

        public bool IsDefault => weather == MapWeather.Clear && time == DisplayOptions.Midday;
        public bool IsRaining => weather == MapWeather.Rain;
        public float FogDistance => weather switch
        {
            MapWeather.Foggy => 115f,
            MapWeather.Rain when rainFogDensity > 0 => 13040f / rainFogDensity,
            _ => 0f
        };
        public Color FogColor => RenderSettings.fogColor;

        public MapEnvironment()
        {
            if (sun == null) return;
            originalRotation = sun.transform.rotation;
            originalSunColor = sun.color;
            originalSunIntensity = sun.intensity;
        }

        public bool Apply(int mode, DisplayOptions options)
        {
            bool enabled = GameSettings.SupportsEnvironmentSettings(mode);
            MapWeather nextWeather = enabled ? options.weather : MapWeather.Clear;
            int nextTime = enabled ? options.timeMinutes : DisplayOptions.Midday;
            if (mode != 0) ReleaseAmbientOverride();
            bool raining = nextWeather == MapWeather.Rain;
            int nextWetness = raining ? options.roadWetness : 0;
            int nextPuddles = raining ? options.roadPuddles : 0;
            int nextNormal = raining ? options.wetRoadNormalStrength : 0;
            int nextSmoothness = raining ? options.wetRoadSmoothness : 0;
            int nextFog = raining ? options.rainFogDensity : 0;
            bool roadChanged = nextWetness != roadWetness || nextPuddles != roadPuddles ||
                nextNormal != roadNormalStrength || nextSmoothness != roadSmoothness;
            if (nextWeather == weather && nextTime == time && nextFog == rainFogDensity && !roadChanged) return false;
            if (roadChanged)
                SetRain(nextWetness * .01f, nextPuddles * .01f, nextNormal * .01f, nextSmoothness * .01f);
            roadWetness = nextWetness;
            roadPuddles = nextPuddles;
            roadNormalStrength = nextNormal;
            roadSmoothness = nextSmoothness;
            weather = nextWeather;
            time = nextTime;
            rainFogDensity = nextFog;
            if (IsDefault)
            {
                Restore(mode);
                if (mode == 0 && originalAmbientMode == AmbientMode.Skybox)
                {
                    // The scene's authored clear-day probe differs from a runtime
                    // sky capture. Restore the original lighting along with the sky.
                    RenderSettings.ambientMode = AmbientMode.Custom;
                    RenderSettings.ambientProbe = originalAmbientProbe;
                    usingOriginalAmbientProbe = true;
                }
                return true;
            }

            ReleaseAmbientOverride();
            int upper = 1;
            while (time > SunKeys[upper].Minute) upper++;
            var start = SunKeys[upper - 1];
            var end = SunKeys[upper];
            float progress = Mathf.InverseLerp(start.Minute, end.Minute, time);
            float altitude = Mathf.Lerp(start.Altitude, end.Altitude, progress);
            float yaw = Mathf.LerpAngle(start.Yaw, end.Yaw, progress);
            float moonlight = Mathf.InverseLerp(-6f, -32f, altitude);
            float intensity = Mathf.Lerp(start.Intensity, end.Intensity, progress) + moonlight * .045f;
            Color lightColor = altitude < -6f ? new Color(.63f, .76f, 1f) :
                Color.Lerp(start.Tint, end.Tint, progress) * originalSunColor;
            float rainCloud = IsRaining ? RainCloudCoverage(time) : 0f;
            var (weatherWeight, cloudWeight, sunFactor) = weather switch
            {
                MapWeather.ExtraSunny => (0f, -.85f, 1.1f),
                MapWeather.PartlyCloudy => (.14f, .35f, .83f),
                MapWeather.Cloudy => (.8f, .8f, .48f),
                MapWeather.Rain => (Mathf.Lerp(.55f, .98f, rainCloud), rainCloud, Mathf.Lerp(.75f, .25f, rainCloud)),
                MapWeather.Foggy => (.95f, .95f, .38f),
                _ => (0f, 0f, 1f)
            };
            Quaternion skyRotation = time == DisplayOptions.Midday ? originalRotation : Quaternion.Euler(altitude, yaw, 0f);
            Vector3 skySunDirection = -(skyRotation * Vector3.forward);
            if (sun != null)
            {
                // At night the directional light follows the moon, opposite the sky's sun.
                sun.transform.rotation = altitude < -6f ? Quaternion.LookRotation(skySunDirection) : skyRotation;
                sun.color = Color.Lerp(lightColor, new Color(.82f, .89f, 1f), weatherWeight * .65f);
                sun.intensity = SunIntensityFor(mode) * intensity * sunFactor;
            }
            if (originalSky != null)
            {
                customSky ??= new Material(originalSky);
                customSky.SetVector("_BakedSunDirection", new Vector4(skySunDirection.x, skySunDirection.y, skySunDirection.z, 1f));
                customSky.SetFloat("_WeatherOvercast", weatherWeight);
                customSky.SetVector("_WeatherOvercastTint", IsRaining
                    ? new Vector4(.68f, .68f, .68f, 0f) : new Vector4(.88f, .94f, 1f, 0f));
                customSky.SetFloat("_RainSky", IsRaining ? 1f : 0f);
                float originalCoverage = originalSky.GetFloat("_CloudCoverage");
                customSky.SetFloat("_CloudCoverage", Mathf.Lerp(originalCoverage, cloudWeight < 0f ? 0f : IsRaining ? .78f : .95f, Mathf.Abs(cloudWeight)));
                RenderSettings.skybox = customSky;
            }
            RenderSettings.fog = FogDistance > 0f || (!IsRaining && originalFog);
            var dayFog = Color.Lerp(originalFogColor, new Color(.65f, .69f, .72f), weatherWeight);
            RenderSettings.fogColor = Color.Lerp(dayFog, new Color(.045f, .058f, .085f), moonlight);
            RenderSettings.fogDensity = FogDistance > 0f ? 1f / FogDistance : originalFogDensity;
            RenderSettings.fogMode = FogDistance > 0f ? FogMode.Exponential : originalFogMode;
            return true;
        }

        private static float RainCloudCoverage(int minute)
        {
            int upper = 1;
            while (minute > RainCloudKeys[upper].Minute) upper++;
            var start = RainCloudKeys[upper - 1];
            var end = RainCloudKeys[upper];
            float blend = Mathf.InverseLerp(start.Minute, end.Minute, minute);
            return Mathf.InverseLerp(77f, 217f, Mathf.Lerp(start.CloudOpacity, end.CloudOpacity, blend));
        }

        private float SunIntensityFor(int mode) =>
            originalSunIntensity * (GameSettings.IsHardwareLighting(mode) ? Mathf.PI : 1f);

        private void Restore(int mode = 0)
        {
            RenderSettings.skybox = originalSky;
            RenderSettings.fog = originalFog;
            RenderSettings.fogColor = originalFogColor;
            RenderSettings.fogDensity = originalFogDensity;
            RenderSettings.fogMode = originalFogMode;
            if (sun == null) return;
            sun.transform.rotation = originalRotation;
            sun.color = originalSunColor;
            sun.intensity = SunIntensityFor(mode);
        }

        private static void SetRain(float wetness, float puddles, float normalStrength, float smoothness)
        {
            Shader.SetGlobalFloat("_GTA_Wetness", wetness);
            Shader.SetGlobalFloat("_GTA_Puddles", puddles);
            Resolver.MaterialResolver.SetWetSurfaces(wetness, puddles, normalStrength, smoothness);
        }

        private void ReleaseAmbientOverride()
        {
            if (!usingOriginalAmbientProbe) return;
            RenderSettings.ambientMode = originalAmbientMode;
            usingOriginalAmbientProbe = false;
        }

        public void Dispose()
        {
            if (IsRaining) SetRain(0f, 0f, 0f, 0f);
            if (!IsDefault) Restore();
            ReleaseAmbientOverride();
            if (customSky != null) UnityEngine.Object.Destroy(customSky);
        }
    }
}
