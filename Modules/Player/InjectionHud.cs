using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Render;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.Modules.Player
{
    /// <summary>
    /// 注射剂量 HUD：在注射小游戏里显示「这支注射器还剩多少 / 总共多少」以及本次已注入的每种药剂。
    ///
    /// 量纲取证（AsmScan，Assembly-CSharp.dll）——ml 不是猜的：
    ///   · 注射小游戏 SyringeMinigame::Update 每帧调用 OnUse 委托，参数量是
    ///     Remap(syringe.y, -219, -345, 0, 1) * Time.deltaTime（IL_0202-023f）——即「0..1 的注入速率 × dt」。
    ///   · 该委托的实现 Item/&lt;&gt;c__DisplayClass43_17::&lt;SetupItems&gt;b__84(Single mult) 只有一句：
    ///     wat.Inject(limb, mult * 80)（IL_0000-0013）⇒ 小游戏满速 80 ml/秒，传进 Inject 的 amount 就是 ml。
    ///   另外两条注射路径是一次性剂量（同一批 SetupItems 的 item useAction，签名 (Limb, Item)）：
    ///     Item/&lt;&gt;c::&lt;SetupItems&gt;b__43_60 → Inject(limb, 50)（IL_0035-003b）、
    ///     Item/&lt;&gt;c::&lt;SetupItems&gt;b__43_69 → Inject(limb, 33.334)（IL_0044-0049）——
    ///     它们同样经过 WaterContainerItem::Inject，所以本 HUD 读的是每次调用真实的 amount，不依赖这条 80 的常数。
    ///   · WaterContainerItem::Inject(Limb, Single amount) 的 IL：先 CalculateDrain(amount) 得到每个液体栈的分摊量
    ///     （IL_0000-0007），再逐栈 Liquids::Registry[liquidId] → injectable 为真时
    ///     onHealthUse.Invoke(drains[i], limb)（IL_0088-009e），最后 Drain(drains)（IL_00b3-00b5）。
    ///     ⇒ 单种药剂的真实剂量 = CalculateDrain 结果里与 LiquidStack 同下标的那一项。
    ///   · WaterContainerItem::CalculateDrain IL_002d-0034: amount = Min(amount, CurrentTotal)；
    ///     IL_004f-0066: drains[i] = stack[i].amount * amount / CurrentTotal ⇒ 按栈内比例分摊，单位仍是 ml。
    ///   · LiquidStack::liquidId : String、LiquidStack::amount : Single（members 输出）；
    ///     WaterContainerItem::stack : List&lt;LiquidStack&gt;（public 字段）⇒ 下标与 drains 对齐。
    ///   · 「总量」用 WaterContainerItem::CurrentTotal（public 属性）：get_CurrentTotal IL_0000-002a 就是
    ///     stack.Sum(s =&gt; s.amount)（Enumerable::Sum 配 &lt;get_CurrentTotal&gt;b__15_0），纯读、不碰任何游戏状态，
    ///     所以在 Prefix 里读它拿到的是 Drain 之前的真实液体总量（ml）。剩余 = 该总量 - 本次会话已注入。
    ///   · 指示条本身是 Item::condition（SyringeMinigame::Update IL_0000-0015 把它写进 syringeFill.fillAmount），
    ///     而 WaterContainerItem::UpdateCondition IL_0000-0018 令 condition = CurrentTotal / Capacity
    ///     ⇒ condition 只是 0..1 的剩余比例，真正能给出 ml 的是 CurrentTotal / Inject 的 drains。
    ///
    /// 实现：Harmony Prefix 挂 WaterContainerItem::Inject（不是 Postfix —— Drain 之后栈已经空了），
    /// 在原始方法跑之前读 stack + CalculateDrain(amount)（纯读、不调用游戏写操作），
    /// 把 (liquidId, ml) 累加到本次注射会话里；同一会话内累积，间隔超过 0.4s 或换了一支容器视为新一次注射。
    ///
    /// 显示（Draw 开头遵守 HudLayer.HideOutsideGame/InGame；注射界面本身属于游戏内）：
    ///   · 第一行「{剩余}/{总量}mL」，第二行「已注射：{合计}mL」，之后每种药剂一行「药剂名：XXmL」。
    ///   · 门控是「注射小游戏打开即显示」：MinigameBase::main.currentMinigame 是 SyringeMinigame 就画，
    ///     一进界面就有面板（未注射时第二行 0.0mL、药剂列表为空）。
    ///   · 进界面时用 WaterContainerItem::CurrentTotal 定总量（此刻游戏还没 Drain）：
    ///     容器取自 MinigameBase::main.currentItem → GetComponent&lt;WaterContainerItem&gt;()，与游戏自己
    ///     Item/&lt;&gt;c::&lt;SetupItems&gt;b__43_30 的取法一致（IL_000e-0014 取 wat，IL_0045-0046 把同一件
    ///     item 交给 StartMinigame；StartMinigame IL_0032-0034 写 currentItem，EndMinigame IL_002b-002d 清空）。
    ///   · 界面关掉后：0.4s 内的一次性注射仍显示；「注射结束后保留记录」打开才继续显示这一支的结果。
    ///   · 鼠标靠近时整体淡出（HudFade，与雷达/状态栏同一实现）。
    ///
    /// 列宽：Draw.Fit 用「度量值 &lt;= 可用宽度」的硬比较，而面板宽度是由列宽反推的
    /// （row.width = labelWidth + gap + valueWidth），浮点误差会把正好等宽的那一列判成放不下，
    /// 于是「头孢曲松：」被截成「头孢曲松…」（实测症状：省略号顶掉冒号）。这里给标签列留 LabelSlack
    /// 像素余量并计入面板宽度，标签盒与 Fit 的可用宽度都包含它，中文药剂名不再出现省略号。
    ///
    /// 显示名走本地化，规则与 AutoEat 一致（同 PlayerCamera::ItemHoverDescription 的取值方式）：
    ///   LiquidType::localeFromItem 为真取 Locale::GetItem(liquidId)，否则取 Locale::GetOther(LiquidType::localeName)，
    ///   再过一遍 ItemNames::Strip 去富文本；游戏没给名字时退回 liquidId。
    ///
    /// 性能：Inject 只在注射时按帧调用，每次一次 CalculateDrain 分配（游戏自己也会调）；字符串只在
    /// 0.1s 的快照里生成一次（满速 80 ml/s 下 0.1s 走 8 ml，0.5s 会一次跳 40 ml，所以这里比 StatusHud 快一档）。
    /// </summary>
    public sealed class InjectionHud : ModuleBase, IHudElement
    {
        internal static bool Active;

        /// <summary>同一次注射的判定间隔：Inject 在按住注射时逐帧调用，松手/离开后不再调用。</summary>
        private const float IdleTimeout = 0.4f;

        private const float RefreshInterval = 0.1f;

        /// <summary>2 行表头（剩余/总量、已注射合计）+ 最多 10 种药剂；针筒里混装更多液体时多余的条目不再显示。</summary>
        private const int MaxRows = 12;

        private sealed class Dose
        {
            internal string Id;
            internal string Name;
            internal float Ml;
        }

        /// <summary>本次会话按药剂累加的剂量（新会话开始时清空）。</summary>
        private static readonly List<Dose> Current = new List<Dose>();

        private static float _lastInject = -1000f;

        /// <summary>会话开始时容器里的液体总量（ml，Inject 的 Prefix 在 Drain 之前读 CurrentTotal）。</summary>
        private static float _sessionTotal;

        /// <summary>会话所属容器：换一支注射器/安瓶就是新会话，总量要重新取。</summary>
        private static WaterContainerItem _sessionContainer;

        private readonly SliderSetting _size;
        private readonly SliderSetting _posX;
        private readonly SliderSetting _posY;
        private readonly BoolSetting _keepLast;

        private readonly string[] _rowLabel = new string[MaxRows];
        private readonly string[] _rowValue = new string[MaxRows];
        private readonly Color[] _rowColor = new Color[MaxRows];
        private int _rows;

        private readonly HudFade _fade = new HudFade();

        private float _nextRefresh;
        private bool _refreshed;

        /// <summary>上一帧注射小游戏是否开着：只在「开」的那一刻取一次总量。</summary>
        private bool _wasOpen;

        private bool _dragging;
        private Vector2 _dragOffset;

        public InjectionHud()
        {
            _size = Add(new SliderSetting("size", L.T("缩放", "Scale"), 1.0, 0.6, 2.5, 2, "x"));
            _posX = Add(new SliderSetting("posX", L.T("位置 X", "Position X"), 1.5, 0.0, 100.0, 1, "%"));
            _posY = Add(new SliderSetting("posY", L.T("位置 Y", "Position Y"), 45.0, 0.0, 100.0, 1, "%"));
            // 键名从 keepLast 换成 keepLastRecord：旧实现的 keepLast 默认 true，那正是「打开注射界面就看见上一次记录」
            // 的来源；换个键让老配置里的 true 不再复活这个行为，新行为从默认关闭起步。
            _keepLast = Add(new BoolSetting("keepLastRecord", L.T("注射结束后保留记录", "Keep record after injection ends"), false));
        }

        public override string Name => "InjectionHud";

        public override string DisplayName => L.T("注射剂量 HUD", "Injection Dose HUD");

        public override string Description => L.T(
            "一打开注射小游戏就显示这支注射器的剂量（ml）：第一行「剩余/总量mL」，第二行「已注射：合计mL」，" +
            "再按药剂逐条「药剂名：XXmL」。总量在进入界面时取容器内的实际液体量（WaterContainerItem.CurrentTotal），" +
            "剩余 = 总量 - 本次已注入；还没注射时合计为 0.0mL、药剂列表为空。" +
            "界面关闭后 0.4s 内仍显示一次按下注射的读数；打开「注射结束后保留记录」才会继续显示这一支的结果。" +
            "鼠标靠近时整体淡出。",
            "Appears as soon as the syringe minigame opens: a first line Remaining/Total mL, a second line " +
            "Injected: total mL, then one row per liquid (name: amount mL). The total is the container's actual " +
            "liquid (CurrentTotal) read when the minigame opens, before anything is drained; remaining = total - " +
            "injected, and before you inject the total reads 0.0 mL with no liquid rows. The reading survives 0.4s " +
            "after the interface closes, and Keep record after injection ends makes it persist. Fades out while " +
            "the mouse is near.");

        public override ModuleCategory Category => ModuleCategory.Render;

        public bool Visible => Enabled;

        public override void OnEnable()
        {
            Active = true;
            _dragging = false;
            _refreshed = false;
            _wasOpen = false;
            // 每次开启都从空白开始：上一次启用留下的记录可能已经很旧，显示出来会误导。
            Current.Clear();
            _sessionTotal = 0f;
            _sessionContainer = null;
            _lastInject = -1000f;
            Refresh();
            HudLayer.Register(this);
        }

        public override void OnDisable()
        {
            Active = false;
            _dragging = false;
            _rows = 0;
            _refreshed = false;
            HudLayer.Unregister(this);
        }

        public override void OnUpdate()
        {
            try { Refresh(); }
            catch (Exception e) { PlayerLog.Once("InjectionHud.Update", e); }
        }

        public void Draw()
        {
            try { Render(); }
            catch (Exception e) { PlayerLog.Once("InjectionHud.Draw", e); }
        }

        // ───────────────────────── 记录 ─────────────────────────

        /// <summary>Inject 的 Prefix 调用点：读栈与分摊量，累加到当前会话。</summary>
        internal static void Record(WaterContainerItem container, float amount)
        {
            if (container == null || amount <= 0f) return;

            List<LiquidStack> stack = container.stack;
            if (stack == null || stack.Count == 0) return;

            List<float> drains = container.CalculateDrain(amount);
            if (drains == null || drains.Count == 0) return;

            float now = Time.unscaledTime;
            // 距上次 Inject 太久 / 换了一支容器 / 上一轮没读到液体（总量 0，例如空针筒）⇒ 新会话，
            // 重新记总量（此时还没 Drain，读到的是注入前的液体量）。
            if (now - _lastInject > IdleTimeout || !ReferenceEquals(container, _sessionContainer) || _sessionTotal <= 0f)
                BeginSession(container);
            _lastInject = now;

            int count = drains.Count < stack.Count ? drains.Count : stack.Count;
            for (int i = 0; i < count; i++)
            {
                LiquidStack entry = stack[i];
                if (entry == null) continue;
                float ml = drains[i];
                if (ml <= 0f) continue;
                Accumulate(entry.liquidId, ml);
            }
        }

        private static void BeginSession(WaterContainerItem container)
        {
            Current.Clear();
            _sessionContainer = container;
            _sessionTotal = container != null ? container.CurrentTotal : 0f;
        }

        private static void Accumulate(string liquidId, float ml)
        {
            string id = liquidId ?? "";
            for (int i = 0; i < Current.Count; i++)
            {
                if (!string.Equals(Current[i].Id, id, StringComparison.OrdinalIgnoreCase)) continue;
                Current[i].Ml += ml;
                return;
            }
            Current.Add(new Dose { Id = id, Name = NameOf(id), Ml = ml });
        }

        /// <summary>本地化显示名：LiquidType::localeFromItem 决定走 Locale::GetItem(liquidId) 还是 Locale::GetOther(localeName)。</summary>
        private static string NameOf(string liquidId)
        {
            if (string.IsNullOrEmpty(liquidId)) return "-";
            try
            {
                Dictionary<string, LiquidType> registry = Liquids.Registry;
                LiquidType type;
                if (registry != null && registry.TryGetValue(liquidId, out type) && type != null)
                {
                    string name = type.localeFromItem ? Locale.GetItem(liquidId) : Locale.GetOther(type.localeName);
                    name = ItemNames.Strip(name);
                    if (!string.IsNullOrEmpty(name)) return name;
                }
            }
            catch (Exception e) { PlayerLog.Once("InjectionHud.NameOf", e); }
            return liquidId;
        }

        /// <summary>
        /// 注射小游戏是否开着（MinigameBase::main.currentMinigame 是 SyringeMinigame），
        /// 顺带给出它正在用的那支容器：currentItem 就是 StartMinigame 收到的那件注射器。
        /// </summary>
        private static bool SyringeOpen(out WaterContainerItem container)
        {
            container = null;
            MinigameBase main = MinigameBase.main;
            if (main == null || !(main.currentMinigame is SyringeMinigame)) return false;
            Item item = main.currentItem;
            if (item != null) container = item.GetComponent<WaterContainerItem>();
            return true;
        }

        // ───────────────────────── 快照 ─────────────────────────

        private void Refresh()
        {
            float now = Time.unscaledTime;
            if (_refreshed && now < _nextRefresh) return;
            _nextRefresh = now + RefreshInterval;
            _refreshed = true;

            _rows = 0;

            // 进入注射界面（或换了一支容器）就先定总量：此时游戏还没 Drain，CurrentTotal 是真实液体量。
            // 描不出容器（currentItem 已销毁等）时不动现有会话，别把已在记的剂量清零。
            bool open = SyringeOpen(out WaterContainerItem container);
            if (open && container != null && (!_wasOpen || !ReferenceEquals(container, _sessionContainer)))
                BeginSession(container);
            _wasOpen = open;

            // 门控：小游戏开着就画（一次都没注射也画，第二行 0.0mL）。
            // 关掉后保留 0.4s 内一次性注射的读数；「注射结束后保留记录」打开则继续显示这一支。
            bool show = open || now - _lastInject <= IdleTimeout
                || (_keepLast.Value && _sessionTotal > 0f && Current.Count > 0);
            if (!show) return;

            float injected = 0f;
            for (int i = 0; i < Current.Count; i++) injected += Current[i].Ml;
            float remaining = Mathf.Max(0f, _sessionTotal - injected);

            Push("", One(remaining) + "/" + Ml(_sessionTotal), Theme.Accent);
            Push(L.T("已注射：", "Injected:"), Ml(injected), Theme.TextDim);

            for (int i = 0; i < Current.Count && _rows < MaxRows; i++)
                Push(Current[i].Name + "：", Ml(Current[i].Ml), Theme.Text);
        }

        private void Push(string label, string value, Color color)
        {
            if (_rows >= MaxRows) return;
            _rowLabel[_rows] = label;
            _rowValue[_rows] = value;
            _rowColor[_rows] = color;
            _rows++;
        }

        private static string One(float value) => value.ToString("0.0", CultureInfo.InvariantCulture);

        private static string Ml(float ml) => One(ml) + "mL";

        // ───────────────────────── 绘制 ─────────────────────────

        private void Render()
        {
            // 主菜单/暂停菜单/世界生成中不画（注射界面属于游戏内，不会被这条挡掉）。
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

            // 标签列留余量：面板宽度由列宽反推，等宽的那一列会被 Draw.Fit 的 <= 判成放不下（见类注释）。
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
                Color labelColor = HudFade.Dim(Theme.TextDim, fade);
                Color valueColor = HudFade.Dim(_rowColor[i], fade);
                float labelRoom = Mathf.Max(0f, row.width - valueWidth - gap);
                GD.Text(new Rect(row.x, row.y, labelRoom, row.height), _rowLabel[i], left, labelColor);
                GD.Text(new Rect(row.xMax - valueWidth, row.y, valueWidth, row.height), _rowValue[i], right, valueColor);
            }
        }

        private Rect CurrentRect(float width, float height)
        {
            float screenWidth = Mathf.Max(1f, Screen.width);
            float screenHeight = Mathf.Max(1f, Screen.height);
            float x = Mathf.Clamp((float)(_posX.Value * 0.01) * screenWidth, 0f, Mathf.Max(0f, screenWidth - width));
            float y = Mathf.Clamp((float)(_posY.Value * 0.01) * screenHeight, 0f, Mathf.Max(0f, screenHeight - height));
            return new Rect(Mathf.Round(x), Mathf.Round(y), width, height);
        }

        /// <summary>只在 GUI 可见（HudLayer.EditMode）时允许拖动，和状态栏/雷达一致，避免误触。</summary>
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
    }

    /// <summary>
    /// WaterContainerItem::Inject 的只读观察点。Prefix（不是 Postfix）：原始方法末尾 Drain(drains) 会把液体栈清掉，
    /// 之后再也读不出这一次注射的分摊量与注入前的总量。这里不修改任何游戏状态，也不跳过原方法。
    /// </summary>
    [HarmonyPatch(typeof(WaterContainerItem), "Inject")]
    internal static class InjectionHudPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(WaterContainerItem __instance, float amount)
        {
            if (!InjectionHud.Active) return true;
            try { InjectionHud.Record(__instance, amount); }
            catch (Exception e) { PlayerLog.Once("InjectionHud.Prefix", e); }
            return true;
        }
    }
}
