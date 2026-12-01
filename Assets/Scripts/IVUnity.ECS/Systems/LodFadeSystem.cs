using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace IVUnity.ECS
{
    [UpdateInGroup(typeof(PresentationSystemGroup), OrderFirst = true)]
    public partial class LodFadeSystem : SystemBase
    {
        private const float FadeZone = 20f;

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
                    AlphaHandle = GetComponentTypeHandle<StippleAlpha>(false),
                    FadingMap = fadingMap,
                }.ScheduleParallel(subMeshQuery, dep);
            }

            dep.Complete();

            #if UNITY_EDITOR
            WriteDebugData(camX, camZ, lodScale);
            #endif
        }

        [BurstCompile]
        struct CountChildrenJob : IJobChunk
        {
            public float CamX, CamZ, LodScale;

            [ReadOnly] public ComponentTypeHandle<LodRef> LodRefHandle;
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
                bool hasBounds = chunk.Has(ref BoundRadiusHandle);
                var bounds = hasBounds ? chunk.GetNativeArray(ref BoundRadiusHandle) : default;

                for (int i = 0; i < chunk.Count; i++)
                {
                    Entity lod = lodRefs[i].LodEntity;
                    if (lod == Entity.Null) continue;

                    BoundRadius bound = hasBounds ? bounds[i] : default;
                    float range = drawDists[i].Value * LodScale + bound.Value;
                    float distSq = bound.DistanceSquared(transforms[i].Position, CamX, CamZ);
                    // The child's edge fade stays opaque through the first 3/4 of FadeZone.
                    // Bring the fallback back during that interval, before any HD pixels disappear.
                    const float overlap = FadeZone * 0.75f;
                    float end = range + overlap;
                    if (distSq >= end * end) continue;

                    float parentAlpha = distSq <= range * range ? 0f : (math.sqrt(distSq) - range) / overlap;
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

                bool hasBounds = chunk.Has(ref BoundRadiusHandle);
                var bounds = hasBounds ? chunk.GetNativeArray(ref BoundRadiusHandle) : default;

                bool hasLodLevel = chunk.Has(ref LodLevelHandle);
                var lodLevels = hasLodLevel ? chunk.GetNativeArray(ref LodLevelHandle) : default;

                bool hasChildCount = chunk.Has(ref LodChildCountHandle);
                var childCounts = hasChildCount ? chunk.GetNativeArray(ref LodChildCountHandle) : default;

                for (int i = 0; i < chunk.Count; i++)
                {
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
            public ComponentTypeHandle<StippleAlpha> AlphaHandle;
            [ReadOnly] public NativeParallelHashMap<Entity, float> FadingMap;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                var parents = chunk.GetNativeArray(ref ParentHandle);
                var alphas = chunk.GetNativeArray(ref AlphaHandle);

                for (int i = 0; i < chunk.Count; i++)
                {
                    if (FadingMap.TryGetValue(parents[i].Value, out float a))
                    {
                        // Parent is fading — write the fade value
                        if (alphas[i].Value != a)
                            alphas[i] = new StippleAlpha { Value = a };
                    }
                    else
                    {
                        // Parent not fading — should be fully visible
                        if (alphas[i].Value != 1.0f)
                            alphas[i] = new StippleAlpha { Value = 1.0f };
                    }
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
