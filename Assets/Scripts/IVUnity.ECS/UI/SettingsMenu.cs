using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UIElements;
using Cursor = UnityEngine.Cursor;

namespace IVUnity.ECS.UI
{
    [RequireComponent(typeof(UIDocument))]
    public sealed class SettingsMenu : MonoBehaviour
    {
        private static SettingsMenu active;
        private readonly List<Action> refreshRows = new List<Action>();
        private VisualElement safe, backdrop, card, displayRows, worldRows;
        private Button openButton;
        private Label pixels, collisionState;
        private ECSWorldBootstrap bootstrap;
        private bool open, cursorWasVisible;
        private CursorLockMode previousLock;
        private int closedFrame = -1;
        private Rect previousSafeArea;
        private Vector2 previousPanelSize;
        private Vector2Int previousScreenSize;
        private float previousDpi;
        private IVisualElementScheduledItem saveAfterInput;

        public static bool BlocksGameplay => active != null && (active.open || Time.frameCount == active.closedFrame);

        public static bool HitsOpenButton(Vector2 screenPosition)
        {
            if (active == null || active.openButton?.panel == null) return false;
            var p = RuntimePanelUtils.ScreenToPanel(active.openButton.panel, new Vector2(screenPosition.x, Screen.height - screenPosition.y));
            return active.openButton.worldBound.Contains(p);
        }

        private void Start()
        {
            GameSettings.Initialize();
            var document = GetComponent<UIDocument>().rootVisualElement;
            safe = document.Q("settings-safe");
            backdrop = document.Q("settings-backdrop");
            card = safe.Q("settings-card");
            openButton = safe.Q<Button>("settings-open");
            displayRows = safe.Q("display-choices");
            worldRows = safe.Q("world-choices");
            pixels = safe.Q<Label>("settings-pixels");
            collisionState = safe.Q<Label>("settings-collision-state");
            bootstrap = FindFirstObjectByType<ECSWorldBootstrap>();
            openButton.clicked += () => SetOpen(true);
            safe.Q<Button>("settings-close").clicked += () => SetOpen(false);
            safe.Q<Button>("settings-reset").clicked += GameSettings.RestoreDefaults;
            backdrop.RegisterCallback<ClickEvent>(_ => SetOpen(false));
            saveAfterInput = safe.schedule.Execute(GameSettings.Flush);
            saveAfterInput.Pause();
            AddChoices();
            GameSettings.Changed += Refresh;
            active = this;
            Refresh();
        }

        private static DisplayOptions Options => GameSettings.Current;

        private void AddChoices()
        {
            if (GameSettings.Profile.windowed && !Application.isEditor)
                Choice(displayRows, "窗口分辨率", new[]{1280,1600,1920,2560}, () => Options.windowWidth,
                    v => Options.windowWidth = v, v => v + " × " + Mathf.RoundToInt(v * 9f / 16f));
            // The final position is native; intermediate values above 95% produce the same image in URP.
            const int nativeStop = DisplayOptions.LastScaledPercent + 1;
            Range(displayRows, "渲染比例", DisplayOptions.MinRenderPercent, nativeStop,
                () => Mathf.Min(Options.renderPercent, nativeStop), v => Options.renderPercent = v == nativeStop ? 100 : v,
                v => (v == nativeStop ? 100 : v) + "%");
            bool supportsFsr = FSRUtils.IsSupported();
            Choice(displayRows, "放大方式", new[]{0,1}, () => Options.fsr ? 1 : 0, v => Options.fsr = v == 1,
                v => Options.renderPercent == 100 ? "原生分辨率" : v == 1 && supportsFsr ? "FSR 1.0" :
                    GameSettings.ActiveLightingMode == GameSettings.RealtimeRayTracing
                        ? "Catmull–Rom" : "双线性",
                () => Options.renderPercent < 100 && supportsFsr);
            var shadows = new[]{"关闭","标准","高"};
            int[] lightingModes = { 0, 1, 2, GameSettings.HdrpBakedLighting };
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (IVUnity.ECS.GameMode.PcLighting.Available)
                lightingModes = new[] { 0, GameSettings.RealtimeRayTracing, GameSettings.PathTracing, 1, 2, GameSettings.HdrpBakedLighting };
#endif
            Choice(displayRows, "光照模式", lightingModes, () => Options.lightingMode, v => Options.lightingMode = v,
                v => (v switch
                {
                    GameSettings.RealtimeRayTracing => "实时光追",
                    GameSettings.PathTracing => "路径追踪",
                    GameSettings.HdrpBakedLighting => FunlandLightingBindings.HdrpAvailable ? "HDRP 光追烘焙版" : "HDRP 光追烘焙版（缺少数据）",
                    1 => MapBakedLighting.Available ? "现有地图烘焙" : "现有地图烘焙（缺少数据）",
                    2 => FunlandLightingBindings.Available ? "光追烘焙版" : "光追烘焙版（缺少数据）",
                    _ => "实时太阳光"
                }) + (GameSettings.LightingRestartRequired ? "（重启后生效）" : "")).name = "settings-lighting-mode";
            if (GameSettings.HardwareLightingPlatform)
                Choice(displayRows, "HDRP 地图材质", new[] { 0, 1 },
                    () => Options.remixAutoPbr ? 1 : 0, v => Options.remixAutoPbr = v == 1,
                    v => v == 0 ? "原有材质" : Resolver.MaterialResolver.HasRemixAutoPbr ? "AutoPBR" : "AutoPBR（缺少贴图包）",
                    () => GameSettings.IsHardwareLighting(GameSettings.ActiveLightingMode) &&
                        Resolver.MaterialResolver.HasRemixAutoPbr).name = "settings-remix-auto-pbr";
            var weather = new[] { "晴朗", "多云", "雾天", "晴空", "晴间多云", "雨天" };
            bool EnvironmentEnabled() => GameSettings.SupportsEnvironmentSettings(GameSettings.ActiveLightingMode);
            Choice(worldRows, "天气", new[] { 3, 0, 4, 1, 2, 5 }, () => (int)Options.weather,
                v => Options.weather = (MapWeather)v, v => EnvironmentEnabled() ? weather[v] : "跟随烘焙光照",
                EnvironmentEnabled).name = "settings-weather";
            var rainRows = new VisualElement { name = "settings-rain-controls" };
            worldRows.Add(rainRows);
            bool RainControlsEnabled() => EnvironmentEnabled() && Options.weather == MapWeather.Rain;
            string Percent(int value) => $"{value}%";
            Range(rainRows, "降雨大小", 0, 100, () => Options.rainIntensity,
                v => Options.rainIntensity = v, Percent).name = "settings-rain-intensity";
            Range(rainRows, "地面湿润度", 0, 100, () => Options.roadWetness,
                v => Options.roadWetness = v, Percent, RainControlsEnabled, deferApply: true).name = "settings-road-wetness";
            bool HdrpRainControlsEnabled() => RainControlsEnabled() && GameSettings.IsHardwareLighting(GameSettings.ActiveLightingMode);
            var hdrpRoadRows = new VisualElement { name = "settings-hdrp-road-controls" };
            rainRows.Add(hdrpRoadRows);
            Range(hdrpRoadRows, "湿路面法线", 0, 100, () => Options.wetRoadNormalStrength,
                v => Options.wetRoadNormalStrength = v, Percent, HdrpRainControlsEnabled, deferApply: true).name = "settings-wet-road-normal";
            Range(hdrpRoadRows, "湿路面光滑度", 0, 100, () => Options.wetRoadSmoothness,
                v => Options.wetRoadSmoothness = v, Percent, HdrpRainControlsEnabled, deferApply: true).name = "settings-wet-road-smoothness";
            refreshRows.Add(() => hdrpRoadRows.style.display =
                HdrpRainControlsEnabled() ? DisplayStyle.Flex : DisplayStyle.None);
            Range(rainRows, "地面积水", 0, 100, () => Options.roadPuddles,
                v => Options.roadPuddles = v, Percent, RainControlsEnabled, deferApply: true).name = "settings-road-puddles";
            Range(rainRows, "浓雾浓度", 0, 100, () => Options.rainFogDensity,
                v => Options.rainFogDensity = v, Percent, RainControlsEnabled, deferApply: true).name = "settings-rain-fog-density";
            refreshRows.Add(() => rainRows.style.display =
                RainControlsEnabled() ? DisplayStyle.Flex : DisplayStyle.None);
            Range(worldRows, "时间", 0, DisplayOptions.MinutesPerDay - 1, () => Options.timeMinutes,
                v => Options.timeMinutes = v, v => EnvironmentEnabled() ? $"{v / 60:00}:{v % 60:00}" : "跟随烘焙光照",
                EnvironmentEnabled, deferApply: true).name = "settings-time";
            Choice(displayRows, "实时阴影", new[]{0,1,2}, () => Options.shadows, v => Options.shadows = v, v => shadows[v],
                () => GameSettings.ActiveLightingMode is 0 or GameSettings.HdrpBakedLighting);
            var aa = new[]{"关闭","FXAA","SMAA","MSAA 2×","MSAA 4×","SMAA + 4×"};
            Choice(displayRows, "抗锯齿", new[]{0,1,2,3,4,5}, () => (int)Options.antiAliasing,
                v => Options.antiAliasing = (EdgeSmoothing)v, v => aa[v]);
            Choice(displayRows, "各向异性过滤", new[]{0,1}, () => Options.anisotropic ? 1 : 0, v => Options.anisotropic = v == 1, OnOff);
            Choice(displayRows, "帧率上限", new[]{30,60,-1}, () => Options.frameRate, v => Options.frameRate = v, v => v < 0 ? "系统默认" : v + " FPS");
            Choice(worldRows, "模型细节距离", new[]{50,65,80,100,125,150}, () => Options.lodPercent, v => Options.lodPercent = v,
                v => v switch { 50 => "最近", 65 => "近", 80 => "稍近", 100 => "标准", 125 => "远", 150 => "最远", _ => "自定义" });
            Range(worldRows, "灯光加载距离", 40, DisplayOptions.MaxMapLightDistance,
                () => Options.EffectiveMapLightDistance, v => Options.mapLightDistance = v, v => v + " 米",
                deferApply: true).name = "settings-map-light-distance";
            Range(worldRows, "动态灯光上限", 8, DisplayOptions.MaxMapLightLimit,
                () => Options.EffectiveMapLightLimit, v => Options.mapLightLimit = v, v => v + " 盏",
                deferApply: true).name = "settings-map-light-limit";
            Range(worldRows, "镜头视野", DisplayOptions.MinFieldOfView, DisplayOptions.MaxFieldOfView,
                () => Options.fieldOfView, v => Options.fieldOfView = v, v => v + "°");
            Choice(worldRows, "自由镜头碰撞", new[]{0,1}, () => Options.cameraCollision ? 1 : 0, v => Options.cameraCollision = v == 1,
                v => bootstrap != null && bootstrap.GroundRequired ? "角色需要地面" : OnOff(v), () => bootstrap == null || !bootstrap.GroundRequired);
            Choice(worldRows, "碰撞加载半径", new[]{100,200,300,400}, () => Options.collisionRadius, v => Options.collisionRadius = v,
                v => v + " 米", () => Options.cameraCollision || (bootstrap != null && bootstrap.GroundRequired));
        }

        private static string OnOff(int v) => v == 0 ? "关闭" : "开启";

        private VisualElement Range(VisualElement parent, string caption, int min, int max, Func<int> read,
            Action<int> write, Func<int,string> format, Func<bool> enabled = null, bool deferApply = false)
        {
            var row = new VisualElement();
            row.AddToClassList("settings-row");
            row.AddToClassList("settings-range");
            parent.Add(row);
            var heading = new VisualElement();
            heading.AddToClassList("settings-range-heading");
            row.Add(heading);
            heading.Add(new Label(caption));
            var reading = new Label();
            reading.AddToClassList("settings-reading");
            heading.Add(reading);
            var slider = new SliderInt(min, max) { fill = true, tooltip = caption };
            slider.AddToClassList("settings-slider");
            row.Add(slider);
            var deferred = deferApply ? row.schedule.Execute(ApplyDeferred) : null;
            deferred?.Pause();
            bool pending = false;
            void ApplyDeferred()
            {
                pending = false;
                if (!slider.enabledInHierarchy || slider.value == read()) return;
                write(slider.value);
                GameSettings.Save();
            }
            slider.RegisterValueChangedCallback(e =>
            {
                if (deferred != null)
                {
                    pending = true;
                    reading.text = format(e.newValue);
                    deferred.ExecuteLater(180);
                    return;
                }
                write(e.newValue);
                GameSettings.Apply();
                saveAfterInput.ExecuteLater(350);
            });
            slider.RegisterCallback<PointerCaptureOutEvent>(_ =>
            {
                if (deferred == null) GameSettings.Flush();
                else
                {
                    deferred.Pause();
                    ApplyDeferred();
                }
            }, TrickleDown.TrickleDown);
            refreshRows.Add(() =>
            {
                bool available = enabled == null || enabled();
                slider.SetEnabled(available);
                if (pending && available) return;
                if (pending)
                {
                    deferred.Pause();
                    pending = false;
                }
                int value = read();
                slider.SetValueWithoutNotify(value);
                reading.text = format(value);
            });
            return row;
        }

        private VisualElement Choice(VisualElement parent, string caption, int[] values, Func<int> read, Action<int> write,
            Func<int,string> format, Func<bool> enabled = null)
        {
            var row = new VisualElement();
            row.AddToClassList("settings-row");
            parent.Add(row);
            row.Add(new Label(caption));
            var stepper = new VisualElement();
            stepper.AddToClassList("settings-stepper");
            row.Add(stepper);
            void Step(int direction)
            {
                int index = Array.IndexOf(values, read());
                write(values[(index + direction + values.Length) % values.Length]);
                GameSettings.Save();
            }
            stepper.Add(new Button(() => Step(-1)) { text = "‹", tooltip = caption + " −" });
            var value = new Label();
            value.AddToClassList("settings-value");
            stepper.Add(value);
            stepper.Add(new Button(() => Step(1)) { text = "›", tooltip = caption + " +" });
            refreshRows.Add(() =>
            {
                value.text = format(read());
                stepper.SetEnabled(enabled == null || enabled());
            });
            return row;
        }

        private void SetOpen(bool value)
        {
            if (open == value) return;
            open = value;
            backdrop.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
            card.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
            openButton.style.display = value ? DisplayStyle.None : DisplayStyle.Flex;
            if (value)
            {
                previousLock = Cursor.lockState;
                cursorWasVisible = Cursor.visible;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                Refresh();
                card.Q<Button>("settings-close").Focus();
            }
            else
            {
                GameSettings.Flush();
                closedFrame = Time.frameCount;
                Cursor.lockState = previousLock;
                Cursor.visible = cursorWasVisible;
                openButton.Focus();
            }
        }

        private void Refresh()
        {
            foreach (var update in refreshRows) update();
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            float scale = Options.renderPercent / 100f;
            string dimensions = $"场景 {Mathf.FloorToInt(Screen.width * scale)} × {Mathf.FloorToInt(Screen.height * scale)}   →   屏幕 {Screen.width} × {Screen.height}";
            if (pixels.text != dimensions) pixels.text = dimensions;
            string status = bootstrap != null && bootstrap.CollisionLoading ? "正在加载附近的碰撞网格…" : "";
            if (collisionState.text != status) collisionState.text = status;
        }

        private void Update()
        {
            if (safe?.panel == null) return;
            var area = Screen.safeArea;
            var panelSize = safe.parent.contentRect.size;
            var screenSize = new Vector2Int(Screen.width, Screen.height);
            float dpi = Screen.dpi;
            if (panelSize != previousPanelSize || area != previousSafeArea || screenSize != previousScreenSize || dpi != previousDpi)
            {
                previousPanelSize = panelSize;
                previousSafeArea = area;
                previousScreenSize = screenSize;
                previousDpi = dpi;
                LayoutControls(area, screenSize, panelSize, dpi);
            }
            if (Input.GetKeyDown(KeyCode.F1)) SetOpen(!open);
            else if (open && Input.GetKeyDown(KeyCode.Escape)) SetOpen(false);
            if (open && Time.frameCount % 15 == 0) UpdateStatus();
        }

        private void LayoutControls(Rect area, Vector2Int screen, Vector2 panelSize, float dpi)
        {
            if (screen.x <= 0 || screen.y <= 0 || panelSize.x <= 0 || panelSize.y <= 0) return;
            float unitsX = panelSize.x / screen.x;
            float unitsY = panelSize.y / screen.y;
            float scale = unitsX * Mathf.Clamp(dpi / 150f, 1f, 3.5f);
            safe.style.left = area.xMin * unitsX;
            safe.style.top = (screen.y - area.yMax) * unitsY;
            safe.style.transformOrigin = new TransformOrigin(0, 0);
            safe.style.scale = new Scale(new Vector3(scale, scale, 1));
            safe.style.width = area.width * unitsX / scale;
            safe.style.height = area.height * unitsY / scale;
        }

        private void OnApplicationPause(bool paused) { if (paused) GameSettings.Flush(); }
        private void OnDisable() => GameSettings.Flush();

        private void OnDestroy()
        {
            GameSettings.Changed -= Refresh;
            if (open) SetOpen(false);
            if (active == this) active = null;
        }
    }
}
