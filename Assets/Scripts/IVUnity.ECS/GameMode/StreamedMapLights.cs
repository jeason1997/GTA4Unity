using System;
using System.Collections.Generic;
using RageLib.Models.Resource;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using UnityEngine.Rendering.HighDefinition;
#endif

namespace IVUnity.ECS
{
    internal enum MapLightRole : byte { Standard, StreetLamp, TrafficSignal }

    [InternalBufferCapacity(0)]
    internal struct StreamedLight : IBufferElementData
    {
        public DrawableLight Value;
        public MapLightRole Role;

        internal static byte GetSignalColor(Color32 color)
        {
            if (color.r > 64) return color.g < 32 ? (byte)1 : (byte)2;
            return color.g > 64 ? (byte)3 : (byte)0;
        }

        internal static bool SignalColorIsActive(byte color, float3 direction, float phase)
        {
            // Opposing approaches share a phase. Each direction gets amber and an all-red interval.
            bool xAxis = math.abs(direction.x) >= math.abs(direction.z);
            float localPhase = (phase + (xAxis ? 16f : 0f)) % 32f;
            return color == (localPhase < 12f ? 3 : localPhase < 15f ? 2 : 1);
        }

        internal static MapLightRole GetRole(string modelName)
        {
            if (modelName == null) return MapLightRole.Standard;
            if (modelName.StartsWith("BM_NYtraflite", StringComparison.OrdinalIgnoreCase) ||
                modelName.StartsWith("BM_NYtrafflite", StringComparison.OrdinalIgnoreCase))
                return MapLightRole.TrafficSignal;
            return modelName.StartsWith("BM_NYlamp", StringComparison.OrdinalIgnoreCase) ||
                   modelName.StartsWith("CJ_NYLAMP", StringComparison.OrdinalIgnoreCase)
                ? MapLightRole.StreetLamp : MapLightRole.Standard;
        }

        internal static DrawableLight[] DeduplicateFixtureLights(DrawableLight[] source)
        {
            if (source == null || source.Length < 2) return source;
            var unique = new List<DrawableLight>(source.Length);
            foreach (var lamp in source)
            {
                if (!unique.Exists(other => other.Color.Equals(lamp.Color) && other.Type == lamp.Type &&
                    (other.Position - lamp.Position).sqrMagnitude < .035f * .035f &&
                    (other.Direction - lamp.Direction).sqrMagnitude < .04f * .04f))
                    unique.Add(lamp);
            }
            return unique.ToArray();
        }
        public float3 Center;
        public float3 Span;
        public float Width;
        public bool NightOnly;
        public int SubMesh;

        internal static bool HasIllumination(DrawableLight light) =>
            light.Range is > 0f and <= 500f && light.Intensity is > 0f and <= 1000f;

        internal static bool HasCorona(DrawableLight light) =>
            light.CoronaSize is > 0f and <= 100f && light.CoronaBrightness is > 0f and <= 1000f;

        public static StreamedLight[] FindStrips(List<FlatSubMesh> meshes, ref DrawableLight[] authored)
        {
            List<StreamedLight> result = null;
            for (int index = 0; index < meshes.Count; index++)
            {
                var mesh = meshes[index];
                string shader = mesh.Material?.shaderName;
                if (shader is not ("gta_emissive" or "gta_emissivenight" or "gta_emissivestrong"))
                    continue;
                var positions = mesh.Geometry.positions;
                var triangles = mesh.Geometry.triangleIndices;
                if (positions == null || triangles == null) continue;

                // Join UV seams so each physical strip is considered once.
                var vertices = new Dictionary<int3, int>();
                var parents = new int[positions.Length];
                var underside = new bool[positions.Length];
                for (int i = 0; i < positions.Length; i++)
                {
                    int3 key = (int3)math.round((float3)positions[i] * 100f);
                    if (!vertices.TryGetValue(key, out parents[i]))
                    {
                        parents[i] = i;
                        vertices.Add(key, i);
                    }
                }
                for (int i = 0; i + 2 < triangles.Length; i += 3)
                {
                    int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                    Vector3 normal = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
                    if (normal.y < -.4f * normal.magnitude) underside[a] = true;
                    int root = FindRoot(parents, a);
                    parents[FindRoot(parents, b)] = root;
                    parents[FindRoot(parents, c)] = root;
                }

                var islands = new Dictionary<int, List<Vector3>>();
                for (int i = 0; i < positions.Length; i++)
                    if (underside[i])
                    {
                        int root = FindRoot(parents, i);
                        if (!islands.ContainsKey(root)) islands.Add(root, new List<Vector3>());
                    }
                foreach (var i in vertices.Values)
                    if (islands.TryGetValue(FindRoot(parents, i), out var island))
                        island.Add(positions[i]);

                foreach (var island in islands.Values)
                {
                    Vector3 min = island[0], max = island[0];
                    foreach (var point in island)
                    {
                        min = Vector3.Min(min, point);
                        max = Vector3.Max(max, point);
                    }
                    if (max.y - min.y > .45f) continue;

                    Vector3 axis = Vector3.right;
                    float longest = 0;
                    foreach (var point in island)
                    {
                        Vector3 delta = point - island[0];
                        delta.y = 0;
                        if (delta.sqrMagnitude <= longest) continue;
                        longest = delta.sqrMagnitude;
                        axis = delta.normalized;
                    }
                    Vector3 across = Vector3.Cross(Vector3.up, axis);
                    float start = float.PositiveInfinity, end = float.NegativeInfinity;
                    float left = start, right = end;
                    foreach (var point in island)
                    {
                        float along = Vector3.Dot(point, axis);
                        float side = Vector3.Dot(point, across);
                        start = Mathf.Min(start, along);
                        end = Mathf.Max(end, along);
                        left = Mathf.Min(left, side);
                        right = Mathf.Max(right, side);
                    }
                    float length = end - start, width = right - left;
                    if (length < .75f || length > 18f || width > .55f || width * 5f > length) continue;

                    Vector3 center = axis * ((start + end) * .5f) + across * ((left + right) * .5f);
                    center.y = min.y - .045f;
                    result ??= new List<StreamedLight>();
                    var strip = new StreamedLight
                    {
                        Center = mesh.LocalTransform.TransformPoint(center),
                        Span = mesh.LocalTransform.TransformDirection(axis * (length * mesh.LocalTransform.Scale)),
                        Width = Mathf.Max(.035f, width) * mesh.LocalTransform.Scale,
                        NightOnly = shader == "gta_emissivenight",
                        SubMesh = index
                    };
                    // Twin tubes in one housing should share the same emitter.
                    int twin = result.FindIndex(other => other.SubMesh == strip.SubMesh && other.NightOnly == strip.NightOnly &&
                        math.distancesq(other.Center, strip.Center) < .25f * .25f &&
                        math.abs(math.dot(math.normalize(other.Span), math.normalize(strip.Span))) > .98f &&
                        math.abs(math.length(other.Span) - math.length(strip.Span)) < .25f);
                    if (twin < 0) result.Add(strip);
                    else
                    {
                        var pair = result[twin];
                        pair.Width = math.max(pair.Width, strip.Width) + math.distance(pair.Center, strip.Center);
                        pair.Center = (pair.Center + strip.Center) * .5f;
                        result[twin] = pair;
                    }
                }
            }
            if (result == null || authored == null || authored.Length == 0)
                return result?.ToArray();

            // Some combined fixtures have sparse point lights several metres below the tubes.
            var proxies = new bool[authored.Length];
            for (int i = 0; i < authored.Length; i++)
            {
                var lamp = authored[i];
                if (lamp.Type != 1 || lamp.Range <= 0 || lamp.Intensity <= 0) continue;
                float3 origin = (float3)RageCoordinates.Position(lamp.Position);
                foreach (var strip in result)
                {
                    float3 delta = strip.Center - origin;
                    if (delta.y < 2f || delta.y > 8f || math.lengthsq(delta.xz) >= 8f * 8f) continue;
                    proxies[i] = true;
                    break;
                }
            }

            var strips = new List<StreamedLight>();
            foreach (var fixture in result)
            {
                var strip = fixture;
                int proxy = -1;
                float best = float.PositiveInfinity;
                bool hasLocalLight = false;
                for (int i = 0; i < authored.Length; i++)
                {
                    var lamp = authored[i];
                    if (lamp.Type is not (1 or 2) || lamp.Range <= 0 || lamp.Intensity <= 0) continue;
                    float distance = math.distancesq(strip.Center, (float3)RageCoordinates.Position(lamp.Position));
                    if (!proxies[i])
                    {
                        if (distance < 4f) hasLocalLight = true;
                        continue;
                    }
                    if (distance < best)
                    {
                        proxy = i;
                        best = distance;
                    }
                }
                if (hasLocalLight) continue;
                if (proxy >= 0)
                {
                    strip.Value = authored[proxy];
                    strip.NightOnly |= (strip.Value.Flags & 0x40) != 0;
                }
                strips.Add(strip);
            }

            if (strips.Count > 0)
            {
                var remaining = new List<DrawableLight>();
                for (int i = 0; i < authored.Length; i++)
                    if (!proxies[i]) remaining.Add(authored[i]);
                authored = remaining.ToArray();
            }
            return strips.ToArray();
        }

        private static int FindRoot(int[] parents, int index)
        {
            while (index != parents[index])
            {
                parents[index] = parents[parents[index]];
                index = parents[index];
            }
            return index;
        }
    }
}

namespace IVUnity.ECS.GameMode
{
    internal sealed class StreamedMapLights : IDisposable
    {
        private const uint NightOnly = 0x40;
        private readonly List<Fixture> pool = new();
        private const float DistantLightStart = 65f;
        private readonly AnimationCurve coronaScaleByDistance = new(
            new Keyframe(0f, 1f), new Keyframe(.15f, .54f),
            new Keyframe(.55f, .2f), new Keyframe(1f, .08f));
        private readonly List<Candidate> candidates = new();
        private readonly List<Candidate> selected = new();
        private readonly HashSet<(Entity, int)> selectedKeys = new();
        private readonly Dictionary<(Entity, int), Fixture> active = new();
        private readonly List<(Entity, int)> expired = new();
        private World world;
        private EntityQuery sources;
        private Volume urpGlow;
        private VolumeProfile urpGlowProfile;
        private float nextUpdate;
        private Vector3 previousPosition;
        private int previousTime = -1;
        private int previousLightLimit, previousLightDistance;

        private sealed class Fixture
        {
            public GameObject Root;
            public Light Light;
            public LensFlareComponentSRP Corona;
            public LensFlareDataSRP CoronaData;
            public Light[] StripSpots;
        }

        private struct Candidate
        {
            public (Entity, int) Key;
            public DrawableLight Data;
            public Vector3 Position;
            public Vector3 Direction;
            public float Distance;
            public MapLightRole Role;
            public bool InDistantView;
            public bool InFarView;
            public Vector3 Span;
            public float Width;
        }

        public void Update(World currentWorld, Vector3 cameraPosition, Vector3 cameraForward)
        {
            var options = GameSettings.Current;
            int time = options.timeMinutes;
            int lightLimit = options.EffectiveMapLightLimit;
            int lightDistance = options.EffectiveMapLightDistance;
            float now = Time.unscaledTime;
            if (world == currentWorld && time == previousTime && lightLimit == previousLightLimit &&
                lightDistance == previousLightDistance && now < nextUpdate &&
                (cameraPosition - previousPosition).sqrMagnitude < 9f) return;
            if (world != currentWorld)
            {
                if (world != null && world.IsCreated) sources.Dispose();
                foreach (var fixture in active.Values)
                    if (fixture.Root != null) fixture.Root.SetActive(false);
                active.Clear();
                world = currentWorld;
                sources = world.EntityManager.CreateEntityQuery(typeof(StreamedLight), typeof(LocalToWorld), typeof(Child));
            }
            nextUpdate = now + .2f;
            previousPosition = cameraPosition;
            previousTime = time;
            previousLightLimit = lightLimit;
            previousLightDistance = lightDistance;
            bool night = GameSettings.NightLightsEnabled;
            bool hdrp = GameSettings.IsHardwareLighting(GameSettings.ActiveLightingMode);
            if (!hdrp) UpdateUrpGlow(night);

            var manager = world.EntityManager;
            float loadDistance = lightDistance;
            float farStart = Mathf.Max(DistantLightStart, loadDistance * .48f);
            float loadDistanceSquared = loadDistance * loadDistance;
            candidates.Clear();
            float signalPhase = GameSettings.MapSignalPhase;
            using var entities = sources.ToEntityArray(Allocator.Temp);
            uint hourBit = GameSettings.MapHourBit;
            foreach (var entity in entities)
            {
                if (manager.HasComponent<MapVisibilityHours>(entity) &&
                    (manager.GetComponentData<MapVisibilityHours>(entity).Mask & hourBit) == 0) continue;
                // Follow the renderer's LOD/timed visibility rather than the mesh cache's residency.
                // Enabled children can still be outside the camera frustum and light surfaces in it.
                bool visible = false;
                foreach (var child in manager.GetBuffer<Child>(entity, true))
                {
                    if (!manager.HasComponent<MaterialMeshInfo>(child.Value) ||
                        !manager.IsComponentEnabled<MaterialMeshInfo>(child.Value)) continue;
                    visible = true;
                    break;
                }
                if (!visible) continue;
                var transform = manager.GetComponentData<LocalToWorld>(entity).Value;
                var lights = manager.GetBuffer<StreamedLight>(entity, true);
                for (int i = 0; i < lights.Length; i++)
                {
                    var source = lights[i];
                    if (source.Width > 0f)
                    {
                        if (source.NightOnly && !night) continue;
                        Vector3 center = (Vector3)math.transform(transform, source.Center);
                        Vector3 offset = center - cameraPosition;
                        if (offset.sqrMagnitude > loadDistanceSquared) continue;
                        candidates.Add(new Candidate
                        {
                            Key = (entity, i), Position = center,
                            Direction = (Vector3)math.rotate(transform, new float3(0, -1, 0)),
                            Span = (Vector3)math.rotate(transform, source.Span),
                            Width = source.Width, Data = source.Value, Distance = .65f * Score(offset, cameraForward, 16f),
                            InDistantView = IsDistantView(offset, cameraForward, DistantLightStart),
                            InFarView = IsDistantView(offset, cameraForward, farStart)
                        });
                        continue;
                    }
                    var light = source.Value;
                    bool signal = source.Role == MapLightRole.TrafficSignal;
                    if (light.Type is not (1 or 2) || (!StreamedLight.HasIllumination(light) && !StreamedLight.HasCorona(light)))
                        continue;
                    if (!signal && (light.Flags & NightOnly) != 0 && !night) continue;
                    Vector3 position = (Vector3)math.transform(transform, (float3)RageCoordinates.Position(light.Position));
                    Vector3 direction = (Vector3)math.rotate(transform, (float3)RageCoordinates.Position(light.Direction));
                    if (signal && !StreamedLight.SignalColorIsActive(StreamedLight.GetSignalColor(light.Color), direction, signalPhase)) continue;
                    Vector3 lightOffset = position - cameraPosition;
                    if (signal && Vector3.Dot(direction, -lightOffset) <= 0f) continue;
                    if (!(lightOffset.sqrMagnitude <= loadDistanceSquared)) continue;
                    candidates.Add(new Candidate
                    {
                        Key = (entity, i), Data = light, Position = position,
                        Direction = direction, Role = source.Role,
                        Distance = Score(lightOffset, cameraForward, light.Range),
                        InDistantView = IsDistantView(lightOffset, cameraForward, DistantLightStart),
                        InFarView = IsDistantView(lightOffset, cameraForward, farStart)
                    });
                }
            }
            candidates.Sort((a, b) =>
            {
                // Keep already visible lights over nearly equidistant replacements.
                float aScore = a.Distance * (active.ContainsKey(a.Key) ? .8f : 1f);
                float bScore = b.Distance * (active.ContainsKey(b.Key) ? .8f : 1f);
                return aScore.CompareTo(bScore);
            });

            int budget = lightLimit;
            int distantBudget = budget / 3;
            selected.Clear();
            selectedKeys.Clear();
            // Preserve room for the visible street ahead even in dense blocks.
            foreach (var candidate in candidates)
            {
                if (selected.Count == distantBudget / 2) break;
                if (!candidate.InFarView || candidate.Role == MapLightRole.TrafficSignal) continue;
                selected.Add(candidate);
                selectedKeys.Add(candidate.Key);
            }
            foreach (var candidate in candidates)
            {
                if (selected.Count == distantBudget) break;
                if (!candidate.InDistantView || candidate.Role == MapLightRole.TrafficSignal) continue;
                if (selectedKeys.Add(candidate.Key)) selected.Add(candidate);
            }
            foreach (var candidate in candidates)
            {
                if (selected.Count == budget) break;
                if (candidate.Role != MapLightRole.TrafficSignal && selectedKeys.Add(candidate.Key))
                    selected.Add(candidate);
            }
            int signalBudget = Application.isMobilePlatform ? 6 : 16;
            foreach (var candidate in candidates)
            {
                if (signalBudget == 0) break;
                if (candidate.Role == MapLightRole.TrafficSignal && selectedKeys.Add(candidate.Key))
                {
                    selected.Add(candidate);
                    signalBudget--;
                }
            }

            expired.Clear();
            foreach (var pair in active)
                if (!selectedKeys.Contains(pair.Key)) expired.Add(pair.Key);
            foreach (var key in expired)
            {
                var root = active[key].Root;
                if (root != null) root.SetActive(false);
                active.Remove(key);
            }
            foreach (var candidate in selected)
            {
                if (!active.ContainsKey(candidate.Key))
                    active.Add(candidate.Key, EnableFixture(candidate, hdrp));
            }
        }

        private static bool IsDistantView(Vector3 offset, Vector3 forward, float minimumDistance)
        {
            float distance = offset.magnitude;
            return distance >= minimumDistance && Vector3.Dot(offset, forward) >= .6f * distance;
        }

        private static float Score(Vector3 offset, Vector3 forward, float range)
        {
            float distance = offset.magnitude;
            if (distance <= range || Vector3.Dot(offset, forward) >= .15f * distance)
                return offset.sqrMagnitude;
            return offset.sqrMagnitude * 4f;
        }

        private void UpdateUrpGlow(bool night)
        {
            if (night && urpGlow == null)
            {
                urpGlow = new GameObject("Map lamp glow").AddComponent<Volume>();
                urpGlow.isGlobal = true;
                urpGlow.priority = 10f;
                urpGlowProfile = ScriptableObject.CreateInstance<VolumeProfile>();
                var bloom = urpGlowProfile.Add<UnityEngine.Rendering.Universal.Bloom>();
                bloom.threshold.Override(.92f);
                bloom.intensity.Override(.48f);
                bloom.scatter.Override(.64f);
                urpGlow.sharedProfile = urpGlowProfile;
            }
            if (urpGlow != null) urpGlow.enabled = night;
        }

        private Fixture EnableFixture(Candidate candidate, bool hdrp)
        {
            var fixture = pool.Find(item => item.Root != null && !item.Root.activeSelf);
            if (fixture == null)
            {
                var instance = new GameObject("Streamed map light");
                instance.SetActive(false);
                var emitter = new GameObject("Light emitter");
                emitter.transform.SetParent(instance.transform, false);
                fixture = new Fixture
                {
                    Root = instance,
                    Light = emitter.AddComponent<Light>(),
                    Corona = instance.AddComponent<LensFlareComponentSRP>()
                };
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (hdrp) emitter.AddComponent<HDAdditionalLightData>();
#endif
                pool.Add(fixture);
            }

            var bound = fixture.Light;
            if (fixture.StripSpots != null)
                foreach (var spot in fixture.StripSpots) spot.enabled = false;
            if (candidate.Width > 0)
            {
                ConfigureStrip(fixture, candidate, hdrp);
                fixture.Corona.enabled = false;
                fixture.Root.SetActive(true);
                return fixture;
            }

            var data = candidate.Data;
            Vector3 forward = candidate.Direction.sqrMagnitude > .001f ? candidate.Direction : Vector3.down;
            bool signal = candidate.Role == MapLightRole.TrafficSignal;
            bool streetLamp = candidate.Role == MapLightRole.StreetLamp;
            // Keep the source just outside the opaque lens or housing.
            Vector3 emissionOffset = signal ? forward.normalized * .045f :
                streetLamp ? (data.Type == 2 ? forward.normalized * .11f : Vector3.down * .20f) : Vector3.zero;
            var rotation = Quaternion.LookRotation(forward);
            fixture.Root.transform.SetPositionAndRotation(candidate.Position, rotation);
            bound.transform.SetPositionAndRotation(candidate.Position + emissionOffset, rotation);
            bound.type = data.Type == 2 ? LightType.Spot : LightType.Point;
            bound.color = data.Color;
            bound.enabled = StreamedLight.HasIllumination(data);
            bound.range = bound.enabled ? data.Range : 1f;
            if (bound.type == LightType.Spot)
            {
                bound.spotAngle = data.OuterAngle > 0f && data.OuterAngle <= 179f ? data.OuterAngle : 60f;
                bound.innerSpotAngle = data.InnerAngle >= 0f && data.InnerAngle <= bound.spotAngle ? data.InnerAngle : 0f;
                if (streetLamp)
                {
                    // Let the roadway beam taper over a broader shoulder, around the authored axis.
                    bound.spotAngle = Mathf.Min(150f, bound.spotAngle * 1.2f);
                    bound.innerSpotAngle = Mathf.Min(bound.innerSpotAngle, bound.spotAngle * .55f);
                }
            }
            // GTA IV intensity is an engine multiplier. URP and HDRP use different light units.
            if (hdrp) bound.lightUnit = LightUnit.Candela;
            // Use the authored cone/range. Stronger fixture lights also need more energy
            // than ground-level fill points, whose highlights are already concentrated.
            float calibration = bound.type == LightType.Spot ? (hdrp ? 1.85f : .39f) : (hdrp ? 1.2f : .28f);
            if (streetLamp) calibration = hdrp ? 14f : 1.5f;
            bound.intensity = bound.enabled ? data.Intensity * calibration : 0f;
            if (signal) bound.intensity *= .3f;
            bound.shadows = LightShadows.None;

            var flare = fixture.Corona;
            flare.enabled = !signal && StreamedLight.HasCorona(data);
            if (flare.enabled)
            {
                if (fixture.CoronaData == null)
                {
                    fixture.CoronaData = ScriptableObject.CreateInstance<LensFlareDataSRP>();
                    fixture.CoronaData.elements = new[] {
                        new LensFlareDataElementSRP
                        {
                            flareType = SRPLensFlareType.Circle, uniformScale = .055f, fallOff = .86f
                        },
                        new LensFlareDataElementSRP
                        {
                            flareType = SRPLensFlareType.Circle, uniformScale = .18f, fallOff = .94f
                        }
                    };
                }
                // The flare stays on the authored lens center. Only the analytic Light
                // moves out of the opaque housing to illuminate the street.
                fixture.CoronaData.elements[0].tint = data.Color;
                fixture.CoronaData.elements[1].tint = data.Color;
                fixture.CoronaData.elements[1].localIntensity = streetLamp ? .4f : 0f;
                flare.lensFlareData = fixture.CoronaData;
                flare.scale = Mathf.Clamp(data.CoronaSize, .12f, 3f);
                flare.intensity = Mathf.Min(data.CoronaBrightness * .65f, 2.5f);
                flare.maxAttenuationDistance = data.FadeDistance is > 0f and <= 500f ? data.FadeDistance : 140f;
                // The default SRP scale curve reaches zero at maxAttenuationScale.
                // Match the authored fade distance so the halo does not vanish at 28 m.
                flare.maxAttenuationScale = flare.maxAttenuationDistance;
                flare.scaleByDistanceCurve = coronaScaleByDistance;
                flare.attenuationByLightShape = false;
                flare.useOcclusion = true;
                flare.occlusionOffset = .15f;
                flare.occlusionRadius = .06f;
            }
            fixture.Root.SetActive(true);
            return fixture;
        }

        private static void ConfigureStrip(Fixture fixture, Candidate strip, bool hdrp)
        {
            var light = fixture.Light;
            light.enabled = true;
            var rotation = Quaternion.LookRotation(strip.Direction, Vector3.Cross(strip.Direction, strip.Span));
            light.transform.SetPositionAndRotation(strip.Position, rotation);
            light.color = strip.Data.Type == 1 ? (Color)strip.Data.Color : new Color(1f, .91f, .72f);
            light.range = 16f;
            light.shadows = LightShadows.None;
            if (hdrp)
            {
                light.type = LightType.Rectangle;
                light.areaSize = new Vector2(strip.Span.magnitude, Mathf.Max(strip.Width, .12f));
                light.lightUnit = LightUnit.Nits;
                light.intensity = 100f;
                return;
            }

            light.type = LightType.Spot;
            light.innerSpotAngle = 18f;
            light.spotAngle = 105f;
            light.intensity = 9f;
            if (fixture.StripSpots == null)
            {
                fixture.StripSpots = new Light[2];
                for (int i = 0; i < fixture.StripSpots.Length; i++)
                {
                    var spot = new GameObject("Strip light end").AddComponent<Light>();
                    spot.transform.SetParent(light.transform, false);
                    fixture.StripSpots[i] = spot;
                }
            }
            for (int i = 0; i < fixture.StripSpots.Length; i++)
            {
                var spot = fixture.StripSpots[i];
                spot.transform.localPosition = Vector3.right * (strip.Span.magnitude * (i == 0 ? -.38f : .38f));
                spot.type = light.type;
                spot.color = light.color;
                spot.range = light.range;
                spot.spotAngle = light.spotAngle;
                spot.innerSpotAngle = light.innerSpotAngle;
                spot.intensity = light.intensity;
                spot.enabled = true;
            }
        }

        public void Dispose()
        {
            if (world != null && world.IsCreated) sources.Dispose();
            world = null;
            // Scene teardown can destroy pooled objects before the camera's OnDisable.
            foreach (var fixture in pool)
            {
                if (fixture.Root != null) UnityEngine.Object.Destroy(fixture.Root);
                if (fixture.CoronaData != null) UnityEngine.Object.Destroy(fixture.CoronaData);
            }
            pool.Clear();
            active.Clear();
            if (urpGlow != null) UnityEngine.Object.Destroy(urpGlow.gameObject);
            if (urpGlowProfile != null) UnityEngine.Object.Destroy(urpGlowProfile);
            urpGlow = null;
            urpGlowProfile = null;
        }
    }
}
