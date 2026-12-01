using System.Threading.Tasks;
using RageLib.FileSystem;
using Unity.Entities;
using UnityEngine;
using Directory = RageLib.FileSystem.Common.Directory;
using File = RageLib.FileSystem.Common.File;

namespace IVUnity.ECS
{
    /// <summary>
    /// Self-contained scene entry point for the ECS world. Owns the entire bootstrap chain:
    ///   1. Set up RageLib filesystem + GTA IV encryption key (replaces Loader.Init).
    ///   2. Load loading-screen textures via GTADatLoader + LoadingScreen.SetupLoadingImages.
    ///   3. GTADatLoader.LoadGameFiles — parses IMG/IDE/IPL/water.
    ///   4. Resolver init — V1 pre-indexes textures globally; V2 wires a lazy TxdStore.
    ///   5. WorldEntityBaker.Bake — one entity per Ipl_INST.
    ///   6. WaterBuilder.Build — water GameObject.
    ///   7. Configure ECS systems with MeshCache / ModelLoader / ModelCatalog.
    ///   8. GameCore.SetReady — UI handoff.
    ///
    /// Deliberately does NOT reference or depend on Loader.cs. The legacy scene still uses
    /// Loader.cs + HighPerformanceLoader; the ECS scene uses this class instead. They are
    /// independent entry points into the same parsing stack.
    /// </summary>
    public class ECSWorldBootstrap : MonoBehaviour
    {
        [Header("Resolver")]

        public ModelCatalog Catalog     { get; private set; }
        public MeshCache    MeshCache   { get; private set; }
        public ModelLoader  ModelLoader { get; private set; }
        private World activeWorld;
        private CollisionBuilder collisions;
        private Entity configEntity;
        private Entity focusEntity;
        private int appliedLodPercent;
        private bool needsGround;
        public bool CollisionLoading => collisions != null && collisions.IsLoading;
        public bool GroundRequired => needsGround;

        private async void Start()
        {
            GameSettings.Initialize();
            try
            {
                await BootstrapAsync();
            }
            catch (System.Exception e)
            {
                LoadingScreen.AdvanceProgress(e.Message, 0);
                Debug.LogError($"[ECSWorldBootstrap] Bootstrap failed: {e}");
            }
        }

        private async Task BootstrapAsync()
        {
            string resourceRoot = await MapResourcePack.OpenAsync();
            var fs = new RealFileSystem();
            fs.Open(resourceRoot);
            Debug.Log($"[ECSWorldBootstrap] Using packaged map: {resourceRoot}");

            SetupLoadingScreenImages(fs);

            await Awaitable.NextFrameAsync();
            
            // --- 3. Parse packaged archive index + IDEs + IPLs + water (managed, awaitable) ---
            var gameLoader = new GTADatLoader(resourceRoot, fs);
            await gameLoader.LoadGameFiles(() => { /* ECS finalizes below */ }, packed: true);
            
            // --- 4. Resolver init ---
            LoadingScreen.AdvanceProgress("Configuring material resolver...", 0);
            IVUnity.Resolver.MaterialResolver.Configure(gameLoader);
            
            // --- 5..8 on main thread ---
            BakeAndFinalize(gameLoader);
        }

        private void BakeAndFinalize(GTADatLoader gameLoader)
        {
            var world = World.DefaultGameObjectInjectionWorld;
            var em = world.EntityManager;

            Catalog     = new ModelCatalog();
            MeshCache   = new MeshCache();
            var flyingCamera = world.GetExistingSystemManaged<GameMode.FlyingCameraSpawnSystem>();
            var profile = GameSettings.Profile;
            ModelLoader = new ModelLoader(profile.modelWorkers, profile.outstandingModels);
            WorldEntityBaker.Bake(em, gameLoader, Catalog, StreamingConfig.FromSettings());
            activeWorld = world;
            using var configQuery = em.CreateEntityQuery(typeof(StreamingConfig));
            using var focusQuery = em.CreateEntityQuery(typeof(FocusPointData));
            configEntity = configQuery.GetSingletonEntity();
            focusEntity = focusQuery.GetSingletonEntity();
            needsGround = flyingCamera == null;
            if (needsGround)
            {
                var spawn = FindAnyObjectByType<GameMode.SpawnPoint>();
                if (spawn != null) em.SetComponentData(focusEntity, new FocusPointData { Position = spawn.transform.position });
            }
            collisions = new CollisionBuilder(world, gameLoader);
            GameSettings.Changed += ApplyWorldSettings;
            ApplyWorldSettings();
            IVUnity.WaterBuilder.Build(gameLoader.waterPlanes, gameLoader.root, transform);
            // IVUnity.CollisionDebugRenderer.RenderAll(gameLoader, transform);

            // Wire per-system managed dependencies. GetExistingSystemManaged is null-safe:
            // if a system type hasn't been created yet for this World, we skip gracefully.
            TryConfigureDispatch(world);
            TryConfigureUpload(world);
            TryConfigurePromotion(world);
            TryConfigureUnload(world);
            TryConfigureEviction(world);
            if (flyingCamera != null) flyingCamera.Enabled = true;

            // Hand the UI transition to InitialLoadGateSystem — it keeps the loading screen
            // up until the initial batch of entities has actually promoted to Loaded, then
            // calls LoadingScreen.Finish + GameCore.SetReady (publishes GameReadyTag).
            var gate = world.GetExistingSystemManaged<InitialLoadGateSystem>();
            if (gate != null) gate.Arm(waitForCollision: needsGround);
            else
            {
                // Fallback if the gate system isn't in this world: release immediately.
                LoadingScreen.Finish();
                GameCore.SetReady();
            }
            Debug.Log("[ECSWorldBootstrap] Bake finished, awaiting initial load for UI handoff");
        }

        private void SetupLoadingScreenImages(RealFileSystem fileSystem)
        {
            try
            {
                Directory pcDirectory = (Directory)fileSystem.RootDirectory.FindByName("pc");
                Directory texturesDirectory = (Directory)pcDirectory.FindByName("textures");
                File loadingScreenFile = (File)texturesDirectory.FindByName("loadingscreens.wtd");
                LoadingScreen.SetupLoadingImages(loadingScreenFile);
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[ECSWorldBootstrap] Loading-screen textures unavailable: " + e.Message);
            }
        }

        private void TryConfigureDispatch(World world)
        {
            var s = world.GetExistingSystemManaged<ModelLoadDispatchSystem>();
            if (s != null) s.Configure(Catalog, MeshCache, ModelLoader);
        }
        private void TryConfigureUpload(World world)
        {
            var s = world.GetExistingSystemManaged<MainThreadMeshUploadSystem>();
            if (s != null) s.Configure(ModelLoader, MeshCache);
        }
        private void TryConfigurePromotion(World world)
        {
            var s = world.GetExistingSystemManaged<InstancePromotionSystem>();
            if (s != null) s.Configure(MeshCache);
        }
        private void TryConfigureUnload(World world)
        {
            var s = world.GetExistingSystemManaged<InstanceUnloadSystem>();
            if (s != null) s.Configure(MeshCache);
        }
        private void TryConfigureEviction(World world)
        {
            var s = world.GetExistingSystemManaged<MeshCacheEvictionSystem>();
            if (s != null) s.Configure(MeshCache);
        }
        private void ApplyWorldSettings()
        {
            if (appliedLodPercent != GameSettings.Current.lodPercent)
            {
                appliedLodPercent = GameSettings.Current.lodPercent;
                activeWorld.EntityManager.SetComponentData(configEntity, StreamingConfig.FromSettings());
            }
            collisions.SetEnabled(needsGround || GameSettings.Current.cameraCollision);
        }

        private void Update()
        {
            if (collisions == null || !activeWorld.IsCreated) return;
            var focus = activeWorld.EntityManager.GetComponentData<FocusPointData>(focusEntity);
            collisions.Update(focus.Position, GameSettings.Current.collisionRadius);
        }

        private void OnDestroy()
        {
            GameSettings.Changed -= ApplyWorldSettings;
            collisions?.Dispose();
            ModelLoader?.Dispose();
        }
    }
}
