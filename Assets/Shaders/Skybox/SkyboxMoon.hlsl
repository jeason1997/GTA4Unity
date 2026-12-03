#ifndef SKYBOX_MOON_INCLUDED
#define SKYBOX_MOON_INCLUDED

#include "SkyboxCommon.hlsl"

float MoonDisc(float separation, float radius)
{
    float edge = clamp(fwidth(separation) * 0.5, 0.00001, radius * 0.65);
    return 1.0 - smoothstep(radius - edge, radius + edge, separation);
}

float MoonChordRadius(float diameterDegrees)
{
    return 2.0 * sin(radians(diameterDegrees) * 0.25);
}

float3 ComputeMoon(float3 viewDir, float3 sunDir, float sunAltitude,
    float3 moonDir, float diameterDegrees, float moonGlow)
{
    float visibility = saturate(-sunAltitude * 3.0 + 0.3);
    if (visibility < 0.001)
        return float3(0, 0, 0);

    float cosAngle = dot(viewDir, moonDir);
    float separation = length(viewDir - moonDir);
    float radius = MoonChordRadius(diameterDegrees);
    float normalizedDistance = separation / radius;

    float glow = exp(-normalizedDistance * normalizedDistance / 5.0) * 0.08 * moonGlow;
    float3 glowColor = float3(0.6, 0.65, 0.8);
    float3 result = glowColor * glow;

    float disc = MoonDisc(separation, radius);

    if (disc < 0.001)
        return result * visibility;

    float3 moonColor = float3(0.92, 0.92, 0.88);

    float3 moonToSun = sunDir - moonDir * dot(sunDir, moonDir);
    float tangentLen = length(moonToSun);

    if (tangentLen > 0.001)
    {
        float3 tangent = moonToSun / tangentLen;

        float3 viewOffset = viewDir - moonDir * cosAngle;
        float phaseDot = dot(viewOffset, tangent);

        float phaseAmount = saturate(tangentLen);
        float phase = smoothstep(-radius * 0.3, radius * 0.5, phaseDot);
        moonColor *= lerp(1.0, phase, phaseAmount * 0.8);
    }

    result = lerp(result, moonColor, disc);
    return result * visibility;
}

float MoonMask(float3 viewDir, float3 moonDir, float diameterDegrees)
{
    return MoonDisc(length(viewDir - moonDir), MoonChordRadius(diameterDegrees));
}

#endif // SKYBOX_MOON_INCLUDED
