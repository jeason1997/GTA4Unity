using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;

namespace IVUnity.ECS
{
    [UpdateInGroup(typeof(PresentationSystemGroup), OrderFirst = true)]
    public partial class LodFadeSystem : SystemBase
    {
        private const float FadeZone = 20f;
        private const int MaxLodAncestorDepth = 10;
#if UNITY_EDITOR
        // Opt-in inspection data adds and updates components across the loaded map.
        private static readonly bool DebugLod = System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-gta4DebugLod") >= 0;
#endif

        private EntityQuery hdChildQuery;
        private EntityQuery loadedRootQuery;
        private EntityQuery subMeshQuery;

        private struct ChildCoverage
        {
            public int Count;
            public float ParentAlpha;
        }

        private NativeParallelHashMap<Entity, ChildCoverage> childCoverage;
        private NativeParallelHashMap<Entity, float> fadingMap;

        protected override void OnCreate()
        {
            RequireForUpdate<FocusPointData>();
            RequireForUpdate<StreamingConfig>();

            hdChildQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldInstanceTag, LodRef, LocalTransform, DrawDist, StreamingState>()
                .WithAll<Child>()
                .Build(EntityManager);

            loadedRootQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldInstanceTag, LocalTransform, DrawDist, StreamingState>()
                .Build(EntityManager);

            subMeshQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<SubMeshTag, Parent>()
                .WithAllRW<StippleAlpha>()
                .WithAllRW<MaterialMeshInfo>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(EntityManager);

            childCoverage = new NativeParallelHashMap<Entity, ChildCoverage>(1024, Allocator.Persistent);
            fadingMap = new NativeParallelHashMap<Entity, float>(1024, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            if (childCoverage.IsCreated) childCoverage.Dispose();
            if (fadingMap.IsCreated) fadingMap.Dispose();
        }

        protected override void OnUpdate()
        {
            var focus = SystemAPI.GetSingleton<FocusPointData>();
            var cfg = SystemAPI.GetSingleton<StreamingConfig>();
            float lodScale = cfg.LodDistanceScale;
            float camX = focus.Position.x;
            float camZ = focus.Position.z;
            bool hardSwitch = GameSettings.IsHardwareLighting(GameSettings.ActiveLightingMode);

            var loadedFilter = new StreamingState { Value = StreamingStateValue.Loaded };

            childCoverage.Clear();
            fadingMap.Clear();

            // Step 1: count HD children within draw distance per LOD parent
            hdChildQuery.SetSharedComponentFilter(loadedFilter);
            int hdCount = hdChildQuery.CalculateEntityCount();

            if (childCoverage.Capacity < hdCount)
                childCoverage.Capacity = hdCount;

            var dep = Dependency;

            if (hdCount > 0)
            {
                dep = new CountChildrenJob
                {
                    CamX = camX,
                    CamZ = camZ,
                    LodScale = lodScale,
                    HardSwitch = hardSwitch,
                    HourBit = GameSettings.MapHourBit,
                    HoursHandle = GetComponentTypeHandle<MapVisibilityHours>(true),
                    LodRefHandle = GetComponentTypeHandle<LodRef>(true),
                    TransformHandle = GetComponentTypeHandle<LocalTransform>(true),
                    DrawDistHandle = GetComponentTypeHandle<DrawDist>(true),
                    BoundRadiusHandle = GetComponentTypeHandle<BoundRadius>(true),
                    Coverage = childCoverage,
                }.Schedule(hdChildQuery, dep);
            }
            hdChildQuery.ResetFilter();

            // Step 2: compute alpha — ONLY entities with alpha != 1.0 go into the map
            loadedRootQuery.SetSharedComponentFilter(loadedFilter);
            int rootCount = loadedRootQuery.CalculateEntityCount();
            if (rootCount == 0)
            {
                dep.Complete();
                loadedRootQuery.ResetFilter();
                return;
            }

            if (fadingMap.Capacity < rootCount)
                fadingMap.Capacity = rootCount;

            dep = new ComputeAlphaJob
            {
                CamX = camX,
                CamZ = camZ,
                LodScale = lodScale,
                FadeZone = FadeZone,
                HourBit = GameSettings.MapHourBit,
                HoursHandle = GetComponentTypeHandle<MapVisibilityHours>(true),
                EntityHandle = GetEntityTypeHandle(),
                TransformHandle = GetComponentTypeHandle<LocalTransform>(true),
                DrawDistHandle = GetComponentTypeHandle<DrawDist>(true),
                BoundRadiusHandle = GetComponentTypeHandle<BoundRadius>(true),
                LodLevelHandle = GetComponentTypeHandle<LodLevel>(true),
                LodChildCountHandle = GetComponentTypeHandle<LodChildCount>(true),
                Coverage = childCoverage,
                FadingMap = fadingMap.AsParallelWriter(),
            }.Schedule(loadedRootQuery, dep);

            loadedRootQuery.ResetFilter();

            // Step 3: write alpha to sub-mesh children
            if (!subMeshQuery.IsEmpty)
            {
                dep = new WriteAlphaJob
                {
                    ParentHandle = GetComponentTypeHandle<Parent>(true),
                    SignalHandle = GetComponentTypeHandle<TrafficLens>(true),
                    TransformHandle = GetComponentTypeHandle<LocalToWorld>(true),
                    SignalPhase = GameSettings.MapSignalPhase,
                    AlphaHandle = GetComponentTypeHandle<StippleAlpha>(false),
                    RenderHandle = GetComponentTypeHandle<MaterialMeshInfo>(false),
                    LodParents = GetComponentLookup<LodRef>(true),
                    RenderChildren = GetBufferLookup<Child>(true),
                    HardSwitch = hardSwitch,
                    FadingMap = fadingMap,
                }.ScheduleParallel(subMeshQuery, dep);
            }

            dep.Complete();

            #if UNITY_EDITOR
            if (DebugLod) WriteDebugData(camX, camZ, lodScale);
            #endif
        }

        [BurstCompile]
        struct CountChildrenJob : IJobChunk
        {
            public float CamX, CamZ, LodScale;
            public bool HardSwitch;

            [ReadOnly] public ComponentTypeHandle<LodRef> LodRefHandle;
            public uint HourBit;
            [ReadOnly] public ComponentTypeHandle<MapVisibilityHours> HoursHandle;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> TransformHandle;
            [ReadOnly] public ComponentTypeHandle<DrawDist> DrawDistHandle;
            [ReadOnly] public ComponentTypeHandle<BoundRadius> BoundRadiusHandle;

            public NativeParallelHashMap<Entity, ChildCoverage> Coverage;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                var lodRefs = chunk.GetNativeArray(ref LodRefHandle);
                var transforms = chunk.GetNativeArray(ref TransformHandle);
                var drawDists = chunk.GetNativeArray(ref DrawDistHandle);
                var hours = chunk.Has(ref HoursHandle) ? chunk.GetNativeArray(ref HoursHandle) : default;
                bool hasBounds = chunk.Has(ref BoundRadiusHandle);
                var bounds = hasBounds ? chunk.GetNativeArray(ref BoundRadiusHandle) : default;

                for (int i = 0; i < chunk.Count; i++)
                {
                    if (hours.IsCreated && (hours[i].Mask & HourBit) == 0) continue;
                    Entity lod = lodRefs[i].LodEntity;
                    if (lod == Entity.Null) continue;

                    BoundRadius bound = hasBounds ? bounds[i] : default;
                    float range = drawDists[i].Value * LodScale + bound.Value;
                    float distSq = bound.DistanceSquared(transforms[i].Position, CamX, CamZ);
                    // Match the hard visibility cutoff in HDRP. URP starts blending earlier.
                    float overlap = FadeZone * (HardSwitch ? 0.875f : 0.75f);
                    float end = range + overlap;
                    if (HardSwitch ? distSq > end * end : distSq >= end * end) continue;

                    float parentAlpha = HardSwitch || distSq <= range * range ? 0f : (math.sqrt(distSq) - range) / overlap;
                    Coverage.TryGetValue(lod, out var covered);
                    covered.Count++;
                    covered.ParentAlpha = math.max(covered.ParentAlpha, parentAlpha);
                    Coverage[lod] = covered;
                }
            }
        }

        [BurstCompile]
        struct ComputeAlphaJob : IJobChunk
        {
            public float CamX, CamZ, LodScale, FadeZone;

            [ReadOnly] public EntityTypeHandle EntityHandle;
            public uint HourBit;
            [ReadOnly] public ComponentTypeHandle<MapVisibilityHours> HoursHandle;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> TransformHandle;
            [ReadOnly] public ComponentTypeHandle<DrawDist> DrawDistHandle;
            [ReadOnly] public ComponentTypeHandle<BoundRadius> BoundRadiusHandle;
            [ReadOnly] public ComponentTypeHandle<LodLevel> LodLevelHandle;
            [ReadOnly] public ComponentTypeHandle<LodChildCount> LodChildCountHandle;

            [ReadOnly] public NativeParallelHashMap<Entity, ChildCoverage> Coverage;
            public NativeParallelHashMap<Entity, float>.ParallelWriter FadingMap;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(EntityHandle);
                var transforms = chunk.GetNativeArray(ref TransformHandle);
                var drawDists = chunk.GetNativeArray(ref DrawDistHandle);
                var hours = chunk.Has(ref HoursHandle) ? chunk.GetNativeArray(ref HoursHandle) : default;

                bool hasBounds = chunk.Has(ref BoundRadiusHandle);
                var bounds = hasBounds ? chunk.GetNativeArray(ref BoundRadiusHandle) : default;

                bool hasLodLevel = chunk.Has(ref LodLevelHandle);
                var lodLevels = hasLodLevel ? chunk.GetNativeArray(ref LodLevelHandle) : default;

                bool hasChildCount = chunk.Has(ref LodChildCountHandle);
                var childCounts = hasChildCount ? chunk.GetNativeArray(ref LodChildCountHandle) : default;

                for (int i = 0; i < chunk.Count; i++)
                {
                    if (hours.IsCreated && (hours[i].Mask & HourBit) == 0)
                    {
                        FadingMap.TryAdd(entities[i], 0f);
                        continue;
                    }

                    BoundRadius bound = hasBounds ? bounds[i] : default;
                    float distSq = bound.DistanceSquared(transforms[i].Position, CamX, CamZ);
                    float effectiveDraw = drawDists[i].Value * LodScale + bound.Value;

                    // Fast path: entity well inside draw distance → alpha is 1.0
                    // Only entities within FadeZone of the edge can have alpha < 1.0
                    float safeRange = effectiveDraw - FadeZone;
                    bool needsDistanceFade = safeRange <= 0f || distSq >= safeRange * safeRange;

                    LodType lodType = hasLodLevel ? lodLevels[i].Value : LodType.OrphanHD;
                    bool needsChildFade = lodType == LodType.LOD || lodType == LodType.SLOD;

                    // Skip sqrt and fade math for the vast majority of entities
                    if (!needsDistanceFade && !needsChildFade)
                        continue; // alpha=1.0, not added to map

                    float dist = math.sqrt(distSq);

                    // Part 1: distance edge fade
                    float fadeUp = math.saturate((FadeZone + effectiveDraw - dist) / FadeZone);
                    float alpha = math.saturate(fadeUp * 4.0f);
                    if (alpha > 0.9f) alpha = 1.0f;

                    // Part 2: fade down relative to children
                    if (needsChildFade)
                    {
                        Entity e = entities[i];
                        int totalChildren = hasChildCount ? childCounts[i].Value : 0;
                        if (totalChildren > 0 && Coverage.TryGetValue(e, out var covered) && covered.Count >= totalChildren)
                            alpha = math.min(alpha, covered.ParentAlpha);
                    }

                    // Only add if NOT fully opaque — keeps the map tiny
                    if (alpha < 1.0f)
                        FadingMap.TryAdd(entities[i], alpha);
                }
            }
        }

        [BurstCompile]
        struct WriteAlphaJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<Parent> ParentHandle;
            [ReadOnly] public ComponentTypeHandle<TrafficLens> SignalHandle;
            [ReadOnly] public ComponentTypeHandle<LocalToWorld> TransformHandle;
            public float SignalPhase;
            public ComponentTypeHandle<StippleAlpha> AlphaHandle;
            public ComponentTypeHandle<MaterialMeshInfo> RenderHandle;
            [ReadOnly] public ComponentLookup<LodRef> LodParents;
            [ReadOnly] public BufferLookup<Child> RenderChildren;
            public bool HardSwitch;
            [ReadOnly] public NativeParallelHashMap<Entity, float> FadingMap;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                var parents = chunk.GetNativeArray(ref ParentHandle);
                var alphas = chunk.GetNativeArray(ref AlphaHandle);
                var signals = chunk.Has(ref SignalHandle) ? chunk.GetNativeArray(ref SignalHandle) : default;
                var transforms = signals.IsCreated ? chunk.GetNativeArray(ref TransformHandle) : default;

                for (int i = 0; i < chunk.Count; i++)
                {
                    Entity root = parents[i].Value;
                    float alpha = FadingMap.TryGetValue(root, out float fade) ? fade : 1f;
                    if (signals.IsCreated && !StreamedLight.SignalColorIsActive(
                        signals[i].Color, transforms[i].Value.c2.xyz, SignalPhase))
                        alpha = 0f;
                    // HDRP Lit does not sample the GTA URP stipple property. Use matching
                    // hard visibility for both rasterization and the DXR map query.
                    if (HardSwitch)
                    {
                        bool visible = alpha >= 0.5f;
                        // A compound LOD can cover several HD roots. While its fallback is
                        // needed, suppress every descendant it covers, including loaded siblings.
                        Entity ancestor = root;
                        for (int level = 0; visible && level < MaxLodAncestorDepth &&
                             LodParents.TryGetComponent(ancestor, out var link); level++)
                        {
                            ancestor = link.LodEntity;
                            if (ancestor == root || ancestor == Entity.Null) break;
                            if (RenderChildren.HasBuffer(ancestor) &&
                                (!FadingMap.TryGetValue(ancestor, out var ancestorFade) || ancestorFade >= 0.5f))
                                visible = false;
                        }
                        if (chunk.IsComponentEnabled(ref RenderHandle, i) != visible)
                            chunk.SetComponentEnabled(ref RenderHandle, i, visible);
                    }
                    else if (chunk.IsComponentEnabled(ref RenderHandle, i) != (alpha > 0f))
                        chunk.SetComponentEnabled(ref RenderHandle, i, alpha > 0f);
                    if (alphas[i].Value != alpha)
                        alphas[i] = new StippleAlpha { Value = alpha };
                }
            }
        }

        #if UNITY_EDITOR
        private void WriteDebugData(float camX, float camZ, float lodScale)
        {
            var em = EntityManager;
            loadedRootQuery.SetSharedComponentFilter(new StreamingState { Value = StreamingStateValue.Loaded });
            if (loadedRootQuery.IsEmpty) { loadedRootQuery.ResetFilter(); return; }

            using var entities = loadedRootQuery.ToEntityArray(Allocator.Temp);
            using var transforms = loadedRootQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);

            for (int i = 0; i < entities.Length; i++)
            {
                Entity e = entities[i];
                float dx = transforms[i].Position.x - camX;
                float dz = transforms[i].Position.z - camZ;
                float dist = math.sqrt(dx * dx + dz * dz);

                bool hasChildLodDist = em.HasComponent<ChildLodDist>(e);
                bool hasChildCount = em.HasComponent<LodChildCount>(e);

                int total = hasChildCount ? em.GetComponentData<LodChildCount>(e).Value : 0;
                float childDist = hasChildLodDist ? em.GetComponentData<ChildLodDist>(e).Value * lodScale : 0;
                childCoverage.TryGetValue(e, out var covered);

                var dbg = new DebugFadeReason
                {
                    Value = FadeReason.None,
                    DistToCamera = dist,
                    ChildLodDistScaled = childDist,
                    ChildrenLoaded = covered.Count,
                    ChildrenTotal = total,
                };
                if (em.HasComponent<DebugFadeReason>(e))
                    em.SetComponentData(e, dbg);
                else
                    em.AddComponentData(e, dbg);
            }
            loadedRootQuery.ResetFilter();
        }
        #endif
    }
}
