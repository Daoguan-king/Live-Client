using System;
using System.Globalization;
using System.Reflection;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Player;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.Modules.Render
{
    /// <summary>
    /// 状态栏 HUD：把 Body 上的关键生命体征画在 HUD 层（HudLayer），支持整体缩放与拖动。
    /// 行的顺序是用户给定的真值（22 行），每行一个独立开关（默认全开）。
    ///
    /// 每一项的取证（AsmScan，Assembly-CSharp.dll；序号即本文件顺序）：
    ///   ① 脑组织完整度 Body::brainHealth（public Single，0–100：MovementCourse/&lt;ForceMaxStamina&gt;d__4::MoveNext
    ///      用 100 初始化；PlayerCamera::HandleScreenShaders 对 consciousness 等做 *0.01 归一化，量纲同为 0–100）。
    ///   ② 意识 Body::consciousness（public Single，0–100）。
    ///   ③ 疼痛 Body::averagePain（public Single，0–100；shader 里 (averagePain-50)*0.0025 以 50 为轴）。
    ///   ④ 血量 与 HealthBar 同公式：min(brainHealth, 每个 Limb 的 min(skinHealth, muscleHealth)) / 100。
    ///   ⑤ 出血速度 与游戏自己的出血读数同公式（WoundView::UpdateView IL_0907-IL_094c）：
    ///      totalBleedSpeed &gt; 0.0001 时 bloodToLiters(totalBleedSpeed * bloodScale) * 60 ⇒「升/分」，闪红阈值 0.06（IL_0968）。
    ///   ⑥ 免疫力 Body::immunity（public Single）：Body::HandlePeriodicChecks IL_0fde-100f 是
    ///      「100 + 各修正 − sicknessAmount*0.8 − radiationSickness*0.5」，IL_1034-104a Clamp(0,200)，
    ///      抗生素再 +70（IL_1022-102f），IL_0d23-0d35 在 ≥199.5 时解锁成就 LEUKOCYTEOVERFLOW
    ///      ⇒ 100 = 正常，所以按百分比显示（进度条满格 = 100）。
    ///   ⑦ 体温 Body::temperature（public Single，摄氏度；Start/ForceMaxStamina 用 37 初始化）。
    ///   ⑧ 饥饿 Body::hunger、⑨ 口渴 Body::thirst（public Single，0–100）。
    ///   ⑩ 反胃：游戏里没有 nausea 字段，真正驱动呕吐的是 Vomiter::vomitTime（private Single）——
    ///      Vomiter::Update IL_0000-0057 按 body.sicknessAmount 累积（sick&gt;50 时 0.01/s，否则 0.0025/s），
    ///      IL_00e8-0101 在 &gt;60 时清零并调用 Vomiter::Vomit() ⇒ 本行显示 vomitTime/60 的进度（0–100%）。
    ///      该字段是私有的，用反射读（Body::vomiter 是 public 字段、Vomiter 是 public 类型）；读不到就显示 "-"。
    ///   11 体重(kg)：Body::weightOffset / Body::weightVisualOffset（public Single）。
    ///      WoundView::UpdateView IL_0c89-0cac 的公式是 Units::ConvertWeight(weightOffset*0.34 + 50 + weightVisualOffset)，
    ///      而 Units::ConvertWeight 的 IL 在「单位=公制」分支原样返回、Units::WeightUnit IL_002a 给的是 "kg"
    ///      ⇒ 原始值就是 kg（用户要 kg，所以不跟随游戏设置里的 lb/brg）。
    ///   12 心情 Body::totalHappiness（P Single + M get_totalHappiness）：happiness 扣掉饥饿/口渴等罚项后的合成值，
    ///      基准 0 且可以为负 ⇒ 只显示带符号数值，不画 0–100 进度条。
    ///   13 精力 Body::energy（public Single，0–100；Body::Start IL_0088-0097 随机 80–100 初始化，
    ///      被 MoodleManager::AddAllMoodles、WoundView::UpdateView、get_canTakeNap 等读取）—— 与 stamina 不是同一个字段。
    ///   14 呼吸频率 Body::respiratoryRate：游戏自己的读数是 RoundToInt(respiratoryRate*0.25) + "/m"
    ///      （Body::HandleCirculation IL_0b84-0ba9），Body::Start IL_00b3-00b8 初始 100 ⇒ 100 = 25 次/分。
    ///   15 辐射 Body::radiationSickness（public Single）：HandleRadiationSickness IL_0071-008b 按该值扣脑健康、
    ///      IL_0090 起 &gt;30 时扣肢体健康；「gy」换算照 WoundView::UpdateView IL_0bf8-0c09 的 ×0.3、IL_0c78-0c84 的 &gt;25 闪红。
    ///   16 心率 Body::heartRate（public Single）：Body::Start IL_00a8-00ad 初始 70（次/分），
    ///      get_inCardiacArrest / get_fibrillationRising 都读它 ⇒ 显示整数 + bpm，心跳停止时标红。
    ///   17 血压 直接取 Body::bloodPressureReadout（public String，由 Body::HandleCirculation 每帧写）：
    ///      IL_0b46-0b7f 的构造是 RoundToInt(bloodPressure) + "/" + RoundToInt(bloodPressure*0.66)
    ///      ⇒ 高压 = bloodPressure、低压 = bloodPressure*0.66（heartRatePressureOffset 不参与这个读数）。字段为空时按同一公式兜底。
    ///   18 血氧饱和度 Body::bloodOxygen（public Single，0–100：HandleCirculation IL_015f-0175 Clamp(0,100)；
    ///      游戏自己的读数用 RoundToInt(bloodOxygen) + "%"）。
    ///   19/20/21 力量/韧性/智力 Body::skills 的 STR/RES/INT（F Skills::STR / RES / INT : Int32 public）。
    ///   22 剩余时间：WorldGeneration::maxTimePerLayer - WorldGeneration::layerTimeSpent，
    ///      与 WoundView::LayerTimerDisplay 完全一致（IL_0006-0025 取差值，占比 = 值/max）；
    ///      maxTimePerLayer 由 WorldGeneration::Start 每层写入，世界没开始时为 0 ⇒ 该行不显示（不做假数据）。
    ///   23 体力 Body::stamina（public Single，0–100：ForceMaxStamina IL 用 100 初始化）—— 与 13「精力」是不同字段，两项都要。
    ///   24 层数 WorldGeneration::biomeDepth（public Int32，world 是 WorldGeneration.world 的 public static 字段）。
    ///
    /// 性能：数值快照 0.5s 刷新一次（Time.unscaledTime 节流），只读 PlayerCamera.main.body 与
    /// WorldGeneration.world，不做任何场景扫描，也不每帧格式化字符串（字符串在刷新时一次生成）。
    /// </summary>
    public sealed class StatusHud : ModuleBase, IHudElement
    {
        private const float PollInterval = 0.5f;
        private const int MaxRows = 24;

        /// <summary>纯显示阈值（25%）：与游戏自己把 25/100 当作饥饿/口渴临界点的归一化一致（见类注释的 IL）。</summary>
        private const float LowMark = 0.25f;

        /// <summary>radiationSickness → gy 的换算系数，取自 WoundView::UpdateView IL_0bf8-0c09（×0.3）。</summary>
        internal const float RadiationGain = 0.3f;

        /// <summary>Vomiter::vomitTime 的呕吐阈值（IL_00e8-0101：&gt;60 ⇒ 清零并 Vomit()）。</summary>
        private const float VomitThreshold = 60f;

        private readonly SliderSetting _size;
        private readonly SliderSetting _posX;
        private readonly SliderSetting _posY;

        // 开关顺序 = 显示顺序 = 用户给定顺序（22 行，默认全开）。
        private readonly BoolSetting _brain, _consciousness, _pain, _health, _bleed, _immunity, _temperature,
            _hunger, _thirst, _vomit, _weight, _happiness, _energy, _respiratory, _radiation, _heart, _bloodPressure,
            _oxygen, _strength, _resilience, _intel, _time, _stamina, _depth;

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

        private Vomiter _vomiter;
        private FieldInfo _vomitTime;

        public StatusHud()
        {
            _size = Add(new SliderSetting("size", L.K("statushud_scale"), 1.0, 0.6, 2.5, 2, "x"));
            _posX = Add(new SliderSetting("posX", L.K("statushud_position_x"), 1.5, 0.0, 100.0, 1, "%"));
            _posY = Add(new SliderSetting("posY", L.K("statushud_position_y"), 12.0, 0.0, 100.0, 1, "%"));

            _brain = Add(new BoolSetting("brain", L.K("statushud_brain"), true));
            _consciousness = Add(new BoolSetting("consciousness", L.K("statushud_consciousness"), true));
            _pain = Add(new BoolSetting("pain", L.K("statushud_pain"), true));
            _health = Add(new BoolSetting("health", L.K("statushud_health"), true));
            _bleed = Add(new BoolSetting("bleed", L.K("statushud_bleeding"), true));
            _immunity = Add(new BoolSetting("immunity", L.K("statushud_immunity"), true));
            _temperature = Add(new BoolSetting("temperature", L.K("statushud_temperature"), true));
            _hunger = Add(new BoolSetting("hunger", L.K("statushud_hunger"), true));
            _thirst = Add(new BoolSetting("thirst", L.K("statushud_thirst"), true));
            _vomit = Add(new BoolSetting("vomit", L.K("statushud_nausea"), true));
            _weight = Add(new BoolSetting("weight", L.K("statushud_weight"), true));
            _happiness = Add(new BoolSetting("happiness", L.K("statushud_happiness"), true));
            _energy = Add(new BoolSetting("energy", L.K("statushud_energy"), true));
            _respiratory = Add(new BoolSetting("respiratory", L.K("statushud_respiratory"), true));
            _radiation = Add(new BoolSetting("radiation", L.K("statushud_radiation"), true));
            _heart = Add(new BoolSetting("heart", L.K("statushud_heart_rate"), true));
            _bloodPressure = Add(new BoolSetting("bloodPressure", L.K("statushud_blood_pressure"), true));
            _oxygen = Add(new BoolSetting("oxygen", L.K("statushud_blood_oxygen"), true));
            _strength = Add(new BoolSetting("strength", L.K("statushud_strength"), true));
            _resilience = Add(new BoolSetting("resilience", L.K("statushud_resilience"), true));
            _intel = Add(new BoolSetting("int", L.K("statushud_intelligence"), true));
            _time = Add(new BoolSetting("time", L.K("statushud_time_left"), true));

            // 23/24：用户追加的两行（原模块就有，不能被新清单替换掉）。
            _stamina = Add(new BoolSetting("stamina", L.K("statushud_stamina"), true));
            _depth = Add(new BoolSetting("depth", L.K("statushud_depth"), true));
        }

        public override string Name => "StatusHud";

        public override string DisplayName => L.K("statushud");

        public override string Description => L.K("tooltip_statushud");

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

            if (_brain.Value)
                Gauge(L.K("statushud_brain"), body.brainHealth, body.brainHealth * 0.01f, body.brainHealth <= LowMark * 100f);

            if (_consciousness.Value)
                Gauge(L.K("statushud_consciousness"), body.consciousness, body.consciousness * 0.01f,
                    body.consciousness <= LowMark * 100f);

            if (_pain.Value)
                Gauge(L.K("statushud_pain"), body.averagePain, body.averagePain * 0.01f, body.averagePain >= 50f);

            if (_health.Value)
            {
                float fraction = HealthBar.Fraction(body);
                Gauge(L.K("statushud_health"), fraction * 100f, fraction, fraction <= LowMark);
            }

            if (_bleed.Value)
            {
                float perMinute = LitersPerMinute(body);
                Plain(L.K("statushud_bleeding"),
                    perMinute > 0f ? perMinute.ToString("0.00", CultureInfo.InvariantCulture) + " l/m" : "-",
                    body.totalBleedSpeed > 0.06f);
            }

            if (_immunity.Value)
                Gauge(L.K("statushud_immunity"), body.immunity, body.immunity * 0.01f, body.immunity < 50f,
                    Num(body.immunity) + "%");

            if (_temperature.Value)
                Plain(L.K("statushud_temperature"), One(body.temperature) + "°C",
                    body.temperature < 35f || body.temperature > 40f);

            if (_hunger.Value)
                Gauge(L.K("statushud_hunger"), body.hunger, body.hunger * 0.01f, body.hunger <= LowMark * 100f);

            if (_thirst.Value)
                Gauge(L.K("statushud_thirst"), body.thirst, body.thirst * 0.01f, body.thirst <= LowMark * 100f);

            if (_vomit.Value)
            {
                float progress = VomitProgress(body);
                if (progress < 0f) Plain(L.K("statushud_nausea"), "-", false);
                else Gauge(L.K("statushud_nausea"), progress * 100f, progress, progress >= 0.6f,
                    Num(progress * 100f) + "%");
            }

            if (_weight.Value)
                Plain(L.K("statushud_weight"), WeightKg(body).ToString("0.0", CultureInfo.InvariantCulture) + " kg", false);

            if (_happiness.Value)
                Plain(L.K("statushud_happiness"), Signed(body.totalHappiness), body.totalHappiness < 0f);

            if (_energy.Value)
                Gauge(L.K("statushud_energy"), body.energy, body.energy * 0.01f, body.energy <= LowMark * 100f);

            if (_respiratory.Value)
                Plain(L.K("statushud_respiratory"), Num(body.respiratoryRate * 0.25f) + " /m",
                    body.respiratoryRate <= 0.5f);

            if (_radiation.Value)
                Plain(L.K("statushud_radiation"), One(body.radiationSickness * RadiationGain) + "gy",
                    body.radiationSickness > 25f);

            if (_heart.Value)
                Plain(L.K("statushud_heart_rate"), Num(body.heartRate) + " bpm", body.inCardiacArrest);

            if (_bloodPressure.Value)
                Plain(L.K("statushud_blood_pressure"), BloodPressure(body), body.inCardiacArrest);

            if (_oxygen.Value)
                Gauge(L.K("statushud_blood_oxygen"), body.bloodOxygen, body.bloodOxygen * 0.01f,
                    body.bloodOxygen <= LowMark * 100f, Num(body.bloodOxygen) + "%");

            if (_strength.Value)
                Plain(L.K("statushud_strength"), Skill(body, 0), false);

            if (_resilience.Value)
                Plain(L.K("statushud_resilience"), Skill(body, 1), false);

            if (_intel.Value)
                Plain(L.K("statushud_intelligence"), Skill(body, 2), false);

            WorldGeneration world = WorldGeneration.world;
            if (world != null && _time.Value && world.maxTimePerLayer > 0f)
            {
                float left = Mathf.Max(0f, world.maxTimePerLayer - world.layerTimeSpent);
                Gauge(L.K("statushud_time_left"), 0f, left / world.maxTimePerLayer, left <= world.maxTimePerLayer * 0.2f,
                    Clock(left));
            }

            // 追加行：体力在 22 项之后（用户把「精力」和「体力」当两项，都要看），层数沿用原显示。
            if (_stamina.Value)
                Gauge(L.K("statushud_stamina"), body.stamina, body.stamina * 0.01f, body.stamina <= LowMark * 100f);

            // 层号是 1 基：游戏自己的显示/存档都是 biomeDepth + 1（如 FinishWorldGeneration IL_021f-0225），
            // 直接写 biomeDepth 会在第 1 层显示 0、整体少 1。
            if (world != null && _depth.Value)
                Plain(L.K("statushud_depth"), (world.biomeDepth + 1).ToString(CultureInfo.InvariantCulture), false);
        }

        /// <summary>带进度条的行；bar &lt; 0 表示不画条（体温/体重/心情/血压这类没有天然 0–100 区间的项）。</summary>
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
            // M25：拖拽走全部事件趟（HandleDrag 依赖 MouseDown 等事件），绘制只在 Repaint 趟。
            HandleDrag(panel);

            Event current = Event.current;
            if (current != null && current.type != EventType.Repaint) return;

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

            // 起拖防穿透：指针落在画在 HUD 之上的 ClickGUI 窗口上时，这一下属于 ClickGUI，HUD 不起拖、不消费事件。
            // 已在拖拽中的帧不受限（拖到 ClickGUI 窗口上方仍跟手，松手正常结束）。
            if (!_dragging && current.type == EventType.MouseDown && current.button == 0 && rect.Contains(mouse)
                && HudLayer.PointerOverClickGui(mouse))
                return;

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

        /// <summary>与 WoundView::UpdateView IL_0c89-0cac 相同的体重公式，原始值即 kg。</summary>
        private static float WeightKg(Body body)
        {
            return body.weightOffset * 0.34f + 50f + body.weightVisualOffset;
        }

        /// <summary>与 Body::HandleCirculation IL_0b46-0b7f 相同的血压读数（高压/低压）；字段为空时按同一公式兜底。</summary>
        private static string BloodPressure(Body body)
        {
            string readout = body.bloodPressureReadout;
            if (!string.IsNullOrEmpty(readout)) return readout;
            return Num(body.bloodPressure) + "/" + Num(body.bloodPressure * 0.66f);
        }

        /// <summary>0 = STR，1 = RES，2 = INT；skills 未初始化时显示 "-"。</summary>
        private static string Skill(Body body, int index)
        {
            Skills skills = body.skills;
            if (skills == null) return "-";
            int value = index == 0 ? skills.STR : index == 1 ? skills.RES : skills.INT;
            return value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 反胃进度 = Vomiter::vomitTime / 60（Vomiter::Update IL_00e8-0101：&gt;60 就吐）。
        /// 字段是私有的，只能反射；拿不到返回 -1（该行显示 "-"），不猜数值。
        /// </summary>
        private float VomitProgress(Body body)
        {
            try
            {
                Vomiter vomiter = body.vomiter;
                if (vomiter == null) return -1f;

                if (!ReferenceEquals(vomiter, _vomiter) || _vomitTime == null)
                {
                    _vomiter = vomiter;
                    _vomitTime = typeof(Vomiter).GetField("vomitTime", BindingFlags.Instance | BindingFlags.NonPublic);
                }

                if (_vomitTime == null || _vomitTime.FieldType != typeof(float)) return -1f;
                return Mathf.Clamp01((float)_vomitTime.GetValue(vomiter) / VomitThreshold);
            }
            catch (Exception e)
            {
                RenderLog.Once("StatusHud.Vomit", e);
                return -1f;
            }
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
