#ifndef GTA_BAKED_LIGHTING_INCLUDED
#define GTA_BAKED_LIGHTING_INCLUDED

// Each metre stores two heights and an 8 x 8 binary selector. The metre-wide gutter
// lets the four fine-depth comparisons cross tile boundaries without another slot lookup.
TEXTURE2D_ARRAY(_GTA_BakeDepth);
TEXTURE2D_ARRAY(_GTA_BakeMask);
TEXTURE2D_ARRAY(_GTA_BakeIds);
TEXTURE2D_ARRAY(_GTA_BakeFine);
TEXTURE2D_ARRAY(_GTA_BakeProbes);
SAMPLER(sampler_GTA_BakeProbes);
TEXTURE2D_ARRAY(_GTA_RayGiProbes);
SAMPLER(sampler_GTA_RayGiProbes);
float _GTA_RayGiEnabled;
float3 _GTA_RayGiSunColor;
float _GTA_BakeEnabled;
float _GTA_FunlandOnly;
float4 _GTA_BakeSun, _GTA_BakeFocus;
float4 _GTA_BakeTiles[9];

float GTA_ShadowHeight(float2 rg)
{
    return -128.0 + dot(rg, float2(1.0,256.0)) * (1024.0/257.0);
}

float GTA_ShadowDepthTest(int2 pixel, int slot, float receiver)
{
    int2 cell = (int2)floor((float2)pixel/8.0);
    int2 sub = pixel - cell*8;
    int2 coord = cell + 1;
    float4 depths = LOAD_TEXTURE2D_ARRAY(_GTA_BakeDepth,coord,slot);
    float4 rows = LOAD_TEXTURE2D_ARRAY(_GTA_BakeMask,coord+int2(0,(sub.y/4)*258),slot);
    uint row = (uint)round(rows[sub.y%4]*255.0);
    float2 rg = ((row >> sub.x) & 1u) ? depths.ba : depths.rg;
    return step(GTA_ShadowHeight(rg),receiver);
}

half GTA_CoarseSun(float2 uv, int slot, float receiver)
{
    float2 texel = uv*2048.0-0.5;
    int2 base = (int2)floor(texel);
    float2 f = frac(texel);
    int2 cell = (int2)floor((float2)base/8.0);
    int2 sub = base-cell*8;
    // Four fine samples normally share one height pair and four packed rows.
    UNITY_BRANCH if (sub.x < 7 && sub.y%4 < 3)
    {
        float4 depths = LOAD_TEXTURE2D_ARRAY(_GTA_BakeDepth,cell+1,slot);
        half lower = step(GTA_ShadowHeight(depths.rg),receiver);
        half upper = step(GTA_ShadowHeight(depths.ba),receiver);
        UNITY_BRANCH if (lower == upper) return lower;
        float4 rows = LOAD_TEXTURE2D_ARRAY(_GTA_BakeMask,cell+1+int2(0,(sub.y/4)*258),slot);
        uint2 bits = (uint2)round(float2(rows[sub.y%4],rows[sub.y%4+1])*255.0) >> sub.x;
        float2 upperWeight = lerp((float2)(bits & 1u),(float2)((bits >> 1) & 1u),f.x);
        return lerp(lower,upper,lerp(upperWeight.x,upperWeight.y,f.y));
    }
    return lerp(lerp(GTA_ShadowDepthTest(base,slot,receiver),GTA_ShadowDepthTest(base+int2(1,0),slot,receiver),f.x),
                lerp(GTA_ShadowDepthTest(base+int2(0,1),slot,receiver),GTA_ShadowDepthTest(base+1,slot,receiver),f.x),f.y);
}

int GTA_PatternId(int2 cell, int slot)
{
    uint2 bytes = (uint2)round(LOAD_TEXTURE2D_ARRAY(_GTA_BakeIds,cell+1,slot).rg*255.0);
    return (int)(bytes.x | (bytes.y << 8));
}

uint4 GTA_FineRow(int id, int row, int slot)
{
    int pattern = id-1;
    int2 coord = int2((pattern%32)*32+row,pattern/32);
    return (uint4)round(LOAD_TEXTURE2D_ARRAY(_GTA_BakeFine,coord,slot)*255.0);
}

float GTA_FineBit(uint4 row, int x)
{
    return (row[x/8] >> (x%8)) & 1u;
}

float GTA_FineTest(int2 pixel,int slot,float receiver)
{
    int2 cell = (int2)floor((float2)pixel/32.0);
    int2 sub = pixel-cell*32;
    int id = GTA_PatternId(cell,slot);
    if (id == 0) return GTA_CoarseSun(((float2)pixel+0.5)/8192.0,slot,receiver);
    float4 depths = LOAD_TEXTURE2D_ARRAY(_GTA_BakeDepth,cell+1,slot);
    float high = GTA_FineBit(GTA_FineRow(id,sub.y,slot),sub.x);
    return step(GTA_ShadowHeight(lerp(depths.rg,depths.ba,high)),receiver);
}

half GTA_StaticSun(float2 uv,int slot,float receiver,float footprint)
{
    float fineWeight = 1-smoothstep(0.055,0.18,footprint);
    UNITY_BRANCH if (fineWeight <= 0) return GTA_CoarseSun(uv,slot,receiver);
    float2 texel = uv*8192.0-0.5;
    int2 base = (int2)floor(texel);
    int2 cell = (int2)floor((float2)base/32.0);
    int2 sub = base-cell*32;
    float2 f = frac(texel);
    half visibility;
    UNITY_BRANCH if (all(sub<31))
    {
        int id = GTA_PatternId(cell,slot);
        UNITY_BRANCH if (id == 0) return GTA_CoarseSun(uv,slot,receiver);
        float4 depths = LOAD_TEXTURE2D_ARRAY(_GTA_BakeDepth,cell+1,slot);
        half lower = step(GTA_ShadowHeight(depths.rg),receiver);
        half upper = step(GTA_ShadowHeight(depths.ba),receiver);
        if (lower == upper) return lower;
        uint4 a = GTA_FineRow(id,sub.y,slot), b = GTA_FineRow(id,sub.y+1,slot);
        float2 blend = lerp(float2(GTA_FineBit(a,sub.x),GTA_FineBit(b,sub.x)),
                            float2(GTA_FineBit(a,sub.x+1),GTA_FineBit(b,sub.x+1)),f.x);
        visibility = lerp(lower,upper,lerp(blend.x,blend.y,f.y));
    }
    else
        visibility = lerp(lerp(GTA_FineTest(base,slot,receiver),GTA_FineTest(base+int2(1,0),slot,receiver),f.x),
                          lerp(GTA_FineTest(base+int2(0,1),slot,receiver),GTA_FineTest(base+1,slot,receiver),f.x),f.y);
    UNITY_BRANCH if (fineWeight >= 1) return visibility;
    return lerp(GTA_CoarseSun(uv,slot,receiver),visibility,fineWeight);
}

float2 GTA_ProbeUV(float2 local, float layer)
{
    return float2(local.x, local.y + layer*33.0) / float2(33.0, 825.0);
}

float GTA_ProbeLayer(float height)
{
    float y = clamp(height,-16.0,480.0);
    if (y <= 48.0) return (y+16.0)*0.25;
    float k = floor((sqrt(1.0+(2.0/3.0)*(y-48.0))-1.0)*0.5);
    return 16.0+k+(y-48.0-6.0*k*(k+1.0))/(12.0*(k+1.0));
}

// Sky irradiance, solar bounce, sun visibility, and resident probe weight.
half4 GTA_BakedLight(float3 positionWS, float3 normalWS, half3 sunDirection, half realtimeShadow)
{
    UNITY_BRANCH if (_GTA_BakeEnabled < 0.5) return half4(1,0,realtimeShadow,0);
    half4 neutral = half4(1,0,1,0);
    float3 p = positionWS + normalWS*0.04;
    float2 projected = p.xz - p.y * (_GTA_BakeSun.xz / _GTA_BakeSun.y);
    float footprint = max(length(ddx(projected)),length(ddy(projected)));
    float2 distance = abs(projected - _GTA_BakeFocus.xy);
    float weight = saturate((248.0-max(distance.x,distance.y))/48.0);
    UNITY_BRANCH if (weight <= 0) return neutral;
    float2 tile = floor(projected / 256.0);
    int2 index = (int2)(tile - 3.0*floor(tile/3.0));
    int slot = index.x+3*index.y;
    float3 resident = _GTA_BakeTiles[slot].xyz;
    UNITY_BRANCH if (resident.z < 0.5 || any(resident.xy != tile)) return neutral;

    float2 uv = frac(projected/256.0);
    float sunMatch = smoothstep(0.997,0.9998,dot((float3)sunDirection,_GTA_BakeSun.xyz));
    half solarWeight = weight*sunMatch;
    half visibility = 1;
    UNITY_BRANCH if (_GTA_RayGiEnabled > 0.5)
        return half4(0,0,GTA_StaticSun(uv,slot,p.y+0.12,footprint),weight);
    UNITY_BRANCH if (solarWeight > 0)
        visibility = lerp(1,GTA_StaticSun(uv,slot,p.y+0.12,footprint),solarWeight);
    float layer = GTA_ProbeLayer(p.y);
    float2 probe = uv*32.0+0.5;
    half2 a = SAMPLE_TEXTURE2D_ARRAY_LOD(_GTA_BakeProbes,sampler_GTA_BakeProbes,GTA_ProbeUV(probe,floor(layer)),slot,0).rg;
    half2 b = SAMPLE_TEXTURE2D_ARRAY_LOD(_GTA_BakeProbes,sampler_GTA_BakeProbes,GTA_ProbeUV(probe,min(24.0,floor(layer)+1)),slot,0).rg;
    half2 indirect = lerp(a,b,frac(layer));
    return half4(indirect.x,indirect.y*sunMatch,visibility,weight);
}

half4 GTA_BakedLight(float3 positionWS, float3 normalWS, half3 sunDirection)
{
    return GTA_BakedLight(positionWS,normalWS,sunDirection,1.0h);
}

half3 GTA_BakedAmbient(half3 original, half3 skyAmbient, half3 sunColor, half4 baked)
{
    if (_GTA_RayGiEnabled > 0.5) return original;
    half3 sky = max(skyAmbient,0.20h) * lerp(0.45h,1.0h,sqrt(saturate(baked.x)));
    return lerp(original,sky + sunColor*baked.y,baked.w);
}
// The GI atlas stores six cosine-weighted RGB lobes per probe.
half3 GTA_RayGiAxis(float2 probe, float layer, float axis, int slot)
{
    float row = 17.0*(axis*25.0+floor(layer));
    float2 a = (probe + float2(0,row)) / float2(17,2550);
    float2 b = a + float2(0, layer < 24 ? 17.0/2550.0 : 0);
    half3 lo = SAMPLE_TEXTURE2D_ARRAY_LOD(_GTA_RayGiProbes,sampler_GTA_RayGiProbes,a,slot,0).rgb;
    half3 hi = SAMPLE_TEXTURE2D_ARRAY_LOD(_GTA_RayGiProbes,sampler_GTA_RayGiProbes,b,slot,0).rgb;
    return 2.0h*lerp(lo,hi,frac(layer));
}

half GTA_RealtimeSunWeight(half4 baked)
{
    return _GTA_RayGiEnabled > 0.5 ? 1-baked.w : 1;
}

void GTA_ApplyRayGi(float3 positionWS, float3 normalWS, half4 baked, inout half3 ambient, inout half3 direct)
{
    UNITY_BRANCH if (_GTA_RayGiEnabled < 0.5 || baked.w <= 0) return;
    float3 p = positionWS + normalWS*0.04;
    float2 q = p.xz - p.y * (_GTA_BakeSun.xz / _GTA_BakeSun.y);
    float2 tile = floor(q/256.0);
    int2 index = (int2)(tile - 3.0*floor(tile/3.0));
    int slot = index.x + 3*index.y;
    float2 probe = frac(q/256.0)*16.0 + 0.5;
    float layer = GTA_ProbeLayer(p.y);
    half3 weights = normalWS*normalWS;
    half3 indirect = GTA_RayGiAxis(probe,layer,normalWS.x < 0 ? 1 : 0,slot)*weights.x
                   + GTA_RayGiAxis(probe,layer,normalWS.y < 0 ? 3 : 2,slot)*weights.y
                   + GTA_RayGiAxis(probe,layer,normalWS.z < 0 ? 5 : 4,slot)*weights.z;
    // Sparse probes can miss outdoor skylight beneath small overhangs. Retain
    // a neutral minimum fill while preserving the baked RGB bounce differences.
    indirect = 0.15h + indirect * 1.35h;
    half wrapped = saturate(dot(normalWS,_GTA_BakeSun.xyz)*0.5h+0.5h);
    half3 sun = _GTA_RayGiSunColor * (wrapped*wrapped) * baked.z;
    ambient = lerp(ambient,indirect,baked.w);
    direct = lerp(direct,sun,baked.w);
}
#endif
