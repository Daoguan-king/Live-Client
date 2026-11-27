using System;
using System.Globalization;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Player;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.Modules.Render
{
    /// <summary>
    /// 状态栏 HUD：把 Body 上的关键参数画在 HUD 层（HudLayer），支持整体缩放与拖动。
    ///
    /// 每一项的取证（AsmScan，Assembly-CSharp.dll）：
    ///   · 体力 Body::stamina、心情 Body::happiness、体温 Body::temperature、饥饿 Body::hunger、
    ///     口渴 Body::thirst、意识 Body::consciousness、疼痛 Body::averagePain、出血 Body::totalBleedSpeed
    ///     —— 都是 public 字段（members Body 输出）。
    ///   · 0–100 量纲：MovementCourse/&lt;ForceMaxStamina&gt;d__4::MoveNext 用 100 写满
    ///     stamina/energy/hunger/thirst/bloodOxygen/bloodVolume/consciousness/brainHealth（IL_001f/IL_0024 等），
    ///     用 37 写体温（IL_00b5/IL_00ba）；PlayerCamera::HandleScreenShaders 用
    ///     (25 - hunger)/25（IL_0164-IL_017b）、(25 - thirst)/25（IL_0182-IL_019e）、
    ///     consciousness*0.01（IL_064e-IL_065f）、(34 - temperature)*0.17（IL_02e0-IL_02f7）、
    ///     (averagePain - 50)*0.0025（IL_01cb-IL_01d7）做归一化 ⇒ 这些值就是 0–100 / 摄氏度 / 疼痛 0–100。
    ///   · 心情取 Body::totalHappiness（AsmScan find：P Body::totalHappiness : Single + M Body::get_totalHappiness）：
    ///     get_totalHappiness 是 happiness 扣掉饥饿/口渴等罚项后的合成值，基准 0 且可以为负
    ///     ⇒ 只显示带符号的数值，不套 0–100 的进度条（会误导）。
    ///   · 血量与 HealthBar 同公式：min(brainHealth, 每个 Limb 的 min(skinHealth, muscleHealth)) / 100。
    ///   · 出血与游戏自己的出血读数同公式（WoundView::UpdateView IL_0907-IL_094c）：
    ///     totalBleedSpeed &gt; 0.0001 时 bloodToLiters(totalBleedSpeed * bloodScale) * 60 ⇒ 「升/分」；闪红阈值 0.06（IL_0968）。
    ///   · 辐射 Body::radiationSickness（public Single，0–100）：Body::HandleRadiationSickness IL_01f7-0201
    ///     每帧 Clamp(0, 100)、IL_01e4-01f7 以 0.033/s 衰减；IL_0071-008b 按该值扣脑健康，
    ///     IL_0090-01d2 在 &gt;30 时还扣皮肤/肌肉健康、在 &gt;10 时扣血容量 ⇒ 是真·生命体征。
    ///     「gy」不是猜的：WoundView::UpdateView IL_0bf8-0c09 取 radiationSickness * 0.3f，
    ///     IL_0c34/0c56 用 "{0}gy"/"{0:0.0}gy" 写成 gy，IL_0c78-0c84 以 &gt;25 闪红 ⇒ 本行照同一换算显示。
    ///   · 智力 Body::skills.INT（Skills::INT 是 public Int32）。
    ///   · 层数 WorldGeneration::biomeDepth（public Int32，world 是 WorldGeneration.world 的 public static 字段）。
    ///   · 剩余时间：WorldGeneration::maxTimePerLayer - WorldGeneration::layerTimeSpent，
    ///     与游戏自己的 WoundView::LayerTimerDisplay 完全一致（IL_0006-IL_0025：Max(0, max - spent)，
    ///     占比 = 该值 / maxTimePerLayer，再用 TimeSpan.FromSeconds(rest).ToString("hh:mm:ss")，IL_0101-IL_0122）。
    ///     maxTimePerLayer 由 WorldGeneration::Start 每层写入；世界没开始时它是 0 ⇒ 这一行不显示（不做假数据）。
    ///
    /// 性能：数值快照 0.5s 刷新一次（Time.unscaledTime 节流），只读 PlayerCamera.main.body 与
    /// WorldGeneration.world，不做任何场景扫描，也不每帧格式化字符串（字符串在刷新时一次生成）。
    /// </summary>
    public sealed class StatusHud : ModuleBase, IHudElement
    {
        private const float PollInterval = 0.5f;
        private const int MaxRows = 13;

        /// <summary>纯显示阈值（25%）：与游戏自己把 25/100 当作饥饿/口渴临界点的归一化一致（见类注释的 IL）。</summary>
        private const float LowMark = 0.25f;

        /// <summary>radiationSickness → gy 的换算系数，取自 WoundView::UpdateView IL_0bf8-0c09（×0.3）。</summary>
        internal const float RadiationGain = 0.3f;

        private readonly SliderSetting _size;
        private readonly SliderSetting _posX;
        private readonly SliderSetting _posY;

        private readonly BoolSetting _stamina, _happiness, _temperature, _radiation, _hunger, _thirst, _consciousness,
            _health, _pain, _bleed, _intel, _depth, _time;

        private readonly string[] _rowLabel = new string[MaxRows];
        private readonly string[] _rowValue = new string[MaxRows];
        private readonly float[] _rowBar = new float[MaxRows];
        private readonly bool[] _rowAlert = new bool[MaxRows];
        private int _rows;

        private float _nextPoll;
        private bool _polled;

        private bool _dragging;
        private Vector2 _dragOffset;

        /// <summary>鼠标靠近时整体淡出（与雷达/注射剂量 HUD 同一实现）。</summary>
        private readonly HudFade _fade = new HudFade();

        public StatusHud()
        {
            _size = Add(new SliderSetting("size", L.T("缩放", "Scale"), 1.0, 0.6, 2.5, 2, "x"));
            _posX = Add(new SliderSetting("posX", L.T("位置 X", "Position X"), 1.5, 0.0, 100.0, 1, "%"));
            _posY = Add(new SliderSetting("posY", L.T("位置 Y", "Position Y"), 12.0, 0.0, 100.0, 1, "%"));

            _stamina = Add(new BoolSetting("stamina", L.T("体力", "Stamina"), true));
            _happiness = Add(new BoolSetting("happiness", L.T("心情", "Happiness"), true));
            _temperature = Add(new BoolSetting("temperature", L.T("体温", "Temperature"), true));
            _radiation = Add(new BoolSetting("radiation", L.T("辐射", "Radiation"), true));
            _hunger = Add(new BoolSetting("hunger", L.T("饥饿", "Hunger"), true));
            _thirst = Add(new BoolSetting("thirst", L.T("口渴", "Thirst"), true));
            _consciousness = Add(new BoolSetting("consciousness", L.T("意识", "Consciousness"), true));
            _health = Add(new BoolSetting("health", L.T("血量", "Health"), true));
            _pain = Add(new BoolSetting("pain", L.T("疼痛", "Pain"), false));
            _bleed = Add(new BoolSetting("bleed", L.T("出血", "Bleeding"), true));
            _intel = Add(new BoolSetting("int", L.T("智力", "Intelligence"), false));
            _depth = Add(new BoolSetting("depth", L.T("层数", "Depth"), false));
            _time = Add(new BoolSetting("time", L.T("剩余时间", "Time left"), true));
        }

        public override string Name => "StatusHud";

        public override string DisplayName => L.T("状态栏 HUD", "Status HUD");

        public override string Description => L.T(
            "在 HUD 层显示玩家关键参数（体力/心情/体温/辐射/饥饿/口渴/意识/血量/疼痛/出血/智力/层数/剩余时间），每项独立开关；" +
            "拖动与位置沿用 HUD 的编辑模式（打开 GUI 时可拖），缩放 0.6–2.5×。数据每 0.5s 采样一次。",
            "Shows body vitals (stamina/happiness/temperature/radiation/hunger/thirst/consciousness/health/pain/bleeding/" +
            "intelligence/depth/time left) on the HUD layer with per-row toggles, drag-in-edit-mode placement and 0.6-2.5x scale. Sampled every 0.5s.");

        public override ModuleCategory Category => ModuleCategory.Render;

        public bool Visible => Enabled;

        public override void OnEnable()
        {
            _dragging = false;
            _polled = false;
            Refresh();
            HudLayer.Register(this);
        }

        public override void OnDisable()
        {
            _dragging = false;
            _rows = 0;
            _polled = false;
            HudLayer.Unregister(this);
        }

        public override void OnUpdate()
        {
            try { Refresh(); }
            catch (Exception e) { RenderLog.Once("StatusHud.Update", e); }
        }

        public void Draw()
        {
            try { Render(); }
            catch (Exception e) { RenderLog.Once("StatusHud.Draw", e); }
        }

        /// <summary>0.5s 节流的数值快照：字符串在这里生成，Draw 里不再格式化。</summary>
        private void Refresh()
        {
            float now = Time.unscaledTime;
            if (_polled && now < _nextPoll) return;
            _nextPoll = now + PollInterval;
            _polled = true;

            _rows = 0;

            Body body = PlayerCamera.main != null ? PlayerCamera.main.body : null;
            if (body == null || !PlayerUtil.IsPlayer(body)) return;

            if (_stamina.Value)
                Gauge(L.T("体力", "Stamina"), body.stamina, body.stamina * 0.01f, body.stamina <= LowMark * 100f);

            if (_happiness.Value)
                Plain(L.T("心情", "Happiness"), Signed(body.totalHappiness), body.totalHappiness < 0f);

            if (_temperature.Value)
                Plain(L.T("体温", "Temperature"), One(body.temperature) + "°C",
                    body.temperature < 35f || body.temperature > 40f);

            if (_radiation.Value)
                Plain(L.T("辐射", "Radiation"), One(body.radiationSickness * RadiationGain) + "gy",
                    body.radiationSickness > 25f);

            if (_hunger.Value)
                Gauge(L.T("饥饿", "Hunger"), body.hunger, body.hunger * 0.01f, body.hunger <= LowMark * 100f);

            if (_thirst.Value)
                Gauge(L.T("口渴", "Thirst"), body.thirst, body.thirst * 0.01f, body.thirst <= LowMark * 100f);

            if (_consciousness.Value)
                Gauge(L.T("意识", "Consciousness"), body.consciousness, body.consciousness * 0.01f,
                    body.consciousness <= LowMark * 100f);

            if (_health.Value)
            {
                float fraction = HealthBar.Fraction(body);
                Gauge(L.T("血量", "Health"), fraction * 100f, fraction, fraction <= LowMark);
            }

            if (_pain.Value)
                Gauge(L.T("疼痛", "Pain"), body.averagePain, body.averagePain * 0.01f, body.averagePain >= 50f);

            if (_bleed.Value)
            {
                float perMinute = LitersPerMinute(body);
                Plain(L.T("出血", "Bleeding"),
                    perMinute > 0f ? perMinute.ToString("0.00", CultureInfo.InvariantCulture) + " l/m" : "-",
                    body.totalBleedSpeed > 0.06f);
            }

            if (_intel.Value)
                Plain(L.T("智力", "Intelligence"), body.skills != null ? body.skills.INT.ToString(CultureInfo.InvariantCulture) : "-", false);

            WorldGeneration world = WorldGeneration.world;
            if (world != null && _depth.Value)
                Plain(L.T("层数", "Depth"), world.biomeDepth.ToString(CultureInfo.InvariantCulture), false);

            if (world != null && _time.Value && world.maxTimePerLayer > 0f)
            {
                float left = Mathf.Max(0f, world.maxTimePerLayer - world.layerTimeSpent);
                Gauge(L.T("剩余时间", "Time left"), 0f, left / world.maxTimePerLayer, left <= world.maxTimePerLayer * 0.2f,
                    Clock(left));
            }
        }

        /// <summary>带进度条的行；bar &lt; 0 表示不画条（心情/体温/智力/层数这类没有天然 0–100 区间的项）。</summary>
        private void Gauge(string label, float value, float bar, bool alert, string text = null)
        {
            Push(label, text ?? Num(value), bar, alert);
        }

        private void Plain(string label, string value, bool alert)
        {
            Push(label, value, -1f, alert);
        }

        private void Push(string label, string value, float bar, bool alert)
        {
            if (_rows >= MaxRows) return;
            _rowLabel[_rows] = label;
            _rowValue[_rows] = value;
            _rowBar[_rows] = bar < 0f ? -1f : Mathf.Clamp01(bar);
            _rowAlert[_rows] = alert;
            _rows++;
        }

        private void Render()
        {
            // 主菜单/暂停菜单/世界生成中不画（界面设置里的开关由 HudLayer.HideOutsideGame 带过来）。
            if (HudLayer.HideOutsideGame && !HudLayer.InGame) return;

            Refresh();
            if (_rows <= 0) return;

            float scale = _size.ValueF;
            int fontSize = Mathf.Max(6, Mathf.RoundToInt(11f * Theme.Scale * scale));
            GUIStyle left = GuiStyles.Get(TextAnchor.MiddleLeft, fontSize);
            GUIStyle right = GuiStyles.Get(TextAnchor.MiddleRight, fontSize);

            float rowHeight = Mathf.Max(Theme.RowHeight * scale, GuiStyles.LineHeightFor(fontSize) + Theme.TextInset * 2f);
            float pad = 3f * Theme.Scale * scale;
            float gap = 6f * Theme.Scale * scale;

            float labelWidth = 0f;
            float valueWidth = 0f;
            for (int i = 0; i < _rows; i++)
            {
                labelWidth = Mathf.Max(labelWidth, GD.Measure(_rowLabel[i], left).x);
                valueWidth = Mathf.Max(valueWidth, GD.Measure(_rowValue[i], right).x);
            }

            // 标签列留余量：面板宽度由列宽反推，等宽的那一列会被 Draw.Fit 的 <= 判成放不下而截断。
            labelWidth += Mathf.Ceil(2f * Mathf.Max(1f, scale));
            float width = pad * 2f + labelWidth + gap + valueWidth;
            float height = pad * 2f + rowHeight * _rows;
            Rect panel = CurrentRect(width, height);
            HandleDrag(panel);
            float fade = _fade.Update(panel);

            GD.Fill(panel, HudFade.Dim(Theme.WithAlpha(Theme.Background, Mathf.Clamp(Theme.Opacity, 0.55f, 1f)), fade));
            GD.Border(panel, HudFade.Dim(Theme.WindowOutline, fade), Mathf.Max(1f, Theme.OutlineWidth));

            for (int i = 0; i < _rows; i++)
            {
                Rect row = new Rect(panel.x + pad, panel.y + pad + rowHeight * i, width - pad * 2f, rowHeight);

                if (_rowBar[i] >= 0f)
                {
                    GD.Fill(row, HudFade.Dim(Theme.WithAlpha(Theme.Background, 0.45f), fade));
                    if (_rowBar[i] > 0f)
                        GD.Fill(new Rect(row.x, row.y, row.width * _rowBar[i], row.height),
                            HudFade.Dim(Theme.WithAlpha(_rowAlert[i] ? Theme.Disabled : Theme.Accent, 0.28f), fade));
                }

                Color color = HudFade.Dim(_rowAlert[i] ? Theme.Disabled : Theme.Text, fade);
                float labelRoom = Mathf.Max(0f, row.width - valueWidth - gap);
                GD.Text(new Rect(row.x, row.y, labelRoom, row.height), _rowLabel[i], left, HudFade.Dim(Theme.TextDim, fade));
                GD.Text(new Rect(row.xMax - valueWidth, row.y, valueWidth, row.height), _rowValue[i], right, color);
            }
        }

        /// <summary>位置与雷达同模式：百分比 → 像素，并钳进屏幕。</summary>
        private Rect CurrentRect(float width, float height)
        {
            float screenWidth = Mathf.Max(1f, Screen.width);
            float screenHeight = Mathf.Max(1f, Screen.height);
            float x = Mathf.Clamp((float)(_posX.Value * 0.01) * screenWidth, 0f, Mathf.Max(0f, screenWidth - width));
            float y = Mathf.Clamp((float)(_posY.Value * 0.01) * screenHeight, 0f, Mathf.Max(0f, screenHeight - height));
            return new Rect(Mathf.Round(x), Mathf.Round(y), width, height);
        }

        /// <summary>只在 GUI 可见（HudLayer.EditMode）时允许拖动，和雷达/其它 HUD 一致，避免误触。</summary>
        private void HandleDrag(Rect rect)
        {
            if (!HudLayer.EditMode)
            {
                _dragging = false;
                return;
            }

            Event current = Event.current;
            if (current == null) return;

            Vector2 mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            if (current.type == EventType.MouseDown && current.button == 0 && rect.Contains(mouse))
            {
                _dragging = true;
                _dragOffset = mouse - new Vector2(rect.x, rect.y);
            }

            if (!_dragging) return;
            if (!Input.GetMouseButton(0))
            {
                _dragging = false;
                return;
            }

            Vector2 position = mouse - _dragOffset;
            _posX.Value = Mathf.Clamp(position.x / Mathf.Max(1f, Screen.width) * 100f, 0f, 100f);
            _posY.Value = Mathf.Clamp(position.y / Mathf.Max(1f, Screen.height) * 100f, 0f, 100f);
        }

        /// <summary>与 WoundView::UpdateView 相同的出血读数（升/分）。</summary>
        private static float LitersPerMinute(Body body)
        {
            if (body == null || body.totalBleedSpeed <= 0.0001f) return 0f;
            return body.bloodToLiters(body.totalBleedSpeed * body.bloodScale) * 60f;
        }

        private static string Num(float value) => Mathf.RoundToInt(value).ToString(CultureInfo.InvariantCulture);

        private static string Signed(float value)
        {
            int rounded = Mathf.RoundToInt(value);
            return rounded > 0 ? "+" + rounded.ToString(CultureInfo.InvariantCulture) : rounded.ToString(CultureInfo.InvariantCulture);
        }

        private static string One(float value) => value.ToString("0.0", CultureInfo.InvariantCulture);

        private static string Clock(float seconds)
        {
            // 不用 TimeSpan 的自定义格式串：Mono 的 TSF 实现在这里会抛 FormatException（游戏内实测）。
            int total = Mathf.Max(0, Mathf.FloorToInt(seconds));
            int s = total % 60, m = total / 60 % 60, h = total / 3600;
            return h > 0
                ? h.ToString("00", CultureInfo.InvariantCulture) + ":" + m.ToString("00", CultureInfo.InvariantCulture) + ":" + s.ToString("00", CultureInfo.InvariantCulture)
                : m.ToString("00", CultureInfo.InvariantCulture) + ":" + s.ToString("00", CultureInfo.InvariantCulture);
        }
    }
}
