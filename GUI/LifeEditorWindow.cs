using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Live.Core;
using Live.GUI.Hud;
using Live.Modules.Player;
using UnityEngine;
using UGUI = UnityEngine.GUI;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    /// <summary>
    /// 人生修改器窗口（「玩家」分类的 LifeEditor 模块）：把玩家全部可调属性与器官做成一个可编辑窗口。
    ///
    /// 骨架照 DebugPanel（<see cref="DebugPanel"/>）：
    ///   · 视觉 = Theme 尺寸 + Draw 原语 + GuiStyles，没有第二套样式/控件库；
    ///   · 输入 = Open() 置 HudLayer.WantsInput、Close() 复位，Plugin.SyncInputLock 随即阻断游戏键鼠；
    ///   · 打开时只登记「下一帧收起 ClickGUI」的意图，由 HUD 层执行（DebugPanel.cs:87-91 同一做法）；
    ///   · 绘制异常一律 Close() + 只记一条日志，绝不让输入闩停在 true。
    /// 额外加了拖拽与位置记忆（同 GuiWindow.HandleEvents 的 MouseDrag 写法）。
    ///
    /// 数据来源（不另造表）：
    ///   · 躯干 21 项 = Live/Modules/Player/BodyFields.cs:100-123 的 Table，经该文件 :129 的 Rows 只读暴露（名字/Kind/OnlyWhenAlive/默认值都从那里读，
    ///     本文件只补「编辑器安全区间」，见 Spec() 的逐行注释）；写入方式沿用同一个 FieldInfo + 类型对账 + 单字段失败不拖垮整体。
    ///   · 器官 = Body::limbs 的每个 Limb，字段取自 Limb::skinHealth/muscleHealth/infectionAmount/pain/bleedAmount/
    ///     infected/dislocated/broken/splinted（AsmScan members ^Limb$ 复核）。
    ///   · 技能与经验 = Body::skills 的 Game.Skills::STR/RES/INT（Int32）与 expSTR/expRES/expINT（Single），
    ///     等级上限取 Skills::GetExperienceForLevel 的分段（10/20/30 三个折点，见该方法的 IL）。
    ///
    /// 安全：
    ///   · 未进入游戏（PlayerCamera.main/body 为空）只画提示，一个字段都不写；
    ///   · 玩家已死亡同样拒绝写入（Body::alive 就是「脑健康 &gt; 0」，把脑健康写回 100 会把尸体判定翻回活着）；
    ///   · 写入前按 [Min,Max] 钳制并取整，越界每个字段只记一条日志；每次写回/每个工具条动作各汇总一条日志。
    /// </summary>
    internal sealed class LifeEditorWindow : IHudElement
    {
        /// <summary>窗口宽基准（× Theme.Scale，与 DebugPanel.WidthBase 同一约定）。</summary>
        private const float WidthBase = 520f;

        /// <summary>窗口高基准（× Theme.Scale），实际取它与屏幕高的较小值。</summary>
        private const float HeightBase = 620f;

        /// <summary>自动刷新间隔（秒）：只在「自动刷新」开着时按这个节奏重读游戏数值。</summary>
        private const float RefreshInterval = 0.5f;

        // 行宽比例：标签 34% / 数值 14% / 按钮区 22%（「写回」与「锁/已锁」两个按钮平分）/ 剩余给滑条。
        private const float LabelFraction = 0.34f;
        private const float ValueFraction = 0.14f;
        private const float ButtonFraction = 0.22f;

        // 人体图 15 个热点的百分比坐标（x 向右、y 向下，相对图块矩形；与 SaveEditor/src/panels/Limbs.tsx:16-22 一致）。
        // 已用 AsmScan 复核游戏 Body::limbs 顺序：Head, UpTorso, DownTorso, UpArmF/DownArmF/HandF, UpArmB/DownArmB/HandB,
        // ThighF/CrusF/FootF, ThighB/CrusB/FootB（F=右、B=左），与 SaveEditor 的假设一致。
        private static readonly float[] LimbHotX = { 50f, 50f, 50f, 33f, 19f, 7f, 66f, 80f, 93f, 42f, 42f, 42f, 57f, 57f, 57f };
        private static readonly float[] LimbHotY = { 15f, 31f, 45f, 31f, 31f, 31f, 31f, 31f, 31f, 60f, 75f, 86f, 60f, 75f, 86f };

        /// <summary>唯一实例：模块只拿它做 Open/Close，不构造第二份状态。</summary>
        internal static readonly LifeEditorWindow Instance = new LifeEditorWindow();

        /// <summary>「自动刷新」开关（模块的 BoolSetting 写入；默认开）。</summary>
        internal static bool AutoRefresh = true;

        // ───────────────────────────── 行 / 分组模型 ─────────────────────────────

        /// <summary>一行 = 一个可编辑字段。读写都是一次反射调用，钳制/取整/日志在写入方统一处理。</summary>
        private sealed class Row
        {
            internal string Key;
            internal string FieldName;
            internal string LabelKey;
            internal string Suffix;

            internal bool IsBool;
            internal bool ReadOnly;
            internal bool OnlyWhenAlive;

            internal float Min;
            internal float Max;
            internal int Decimals;

            /// <summary>动态上界（技能经验：随等级行的待写值变化），null = 用 Max。</summary>
            internal Func<float> MaxFn;

            internal Func<float> ReadFloat;
            internal Action<float> WriteFloat;
            internal Func<bool> ReadBool;
            internal Action<bool> WriteBool;

            internal float DefaultFloat;
            internal bool DefaultBool;

            internal float Pending;
            internal bool PendingBool;
            internal float Live;
            internal bool LiveBool;
            internal bool Dirty;

            /// <summary>写回成功后短暂高亮数值文本：用户点一下就能看到「这次点击确实落地了」。</summary>
            internal float FlashUntil;

            /// <summary>
            /// 窗口打开期间保持「写回」过的值。生命体征每帧都被 Body::HandleBody/HandleCirculation 重算，
            /// 一次性写入会被拉回原值；这里按帧回写（先读后写、值一致就不碰），关闭窗口即停止。
            /// </summary>
            internal bool Hold;
            internal float HoldFloat;
            internal bool HoldBool;

            /// <summary>
            /// 锁定（跨窗口）：关闭窗口后仍由模块 OnUpdate 调 EnforceLocks 每帧保持，直到解除锁定或模块关闭。
            /// 锁定值 = 按下「锁定」那一刻该行的待写值。与窗口内的 Hold 分开：锁优先，Hold 不叠加。
            /// </summary>
            internal bool Locked;
            internal float LockFloat;
            internal bool LockBool;

            internal float MaxValue
            {
                get
                {
                    if (MaxFn == null) return Max;
                    try { return MaxFn(); }
                    catch (Exception exception)
                    {
                        PlayerLog.Once("LifeEditor.max." + Key, exception);
                        return Max;
                    }
                }
            }

            internal void Read()
            {
                if (IsBool)
                {
                    LiveBool = ReadBool != null && ReadBool();
                    // 锁定行：游戏值每帧可能被重算，但界面上的待写值必须始终显示锁定值。
                    if (Locked) PendingBool = LockBool;
                    else if (!Dirty) PendingBool = LiveBool;
                    return;
                }

                Live = ReadFloat == null ? 0f : ReadFloat();
                if (Locked) Pending = LockFloat;
                else if (!Dirty) Pending = Live;
            }
        }

        /// <summary>一个分组：躯干 / 器官（其下每个 Limb 一个子分组）/ 负面状态 / 技能与经验。</summary>
        private sealed class Section
        {
            internal string Key;
            internal Func<string> TitleFn;
            internal readonly List<Row> Rows = new List<Row>();
            internal readonly List<Section> Children = new List<Section>();

            internal string Title => TitleFn == null ? string.Empty : TitleFn();
        }

        /// <summary>一次写入操作的计数：汇总成一条日志，不逐字段刷屏。</summary>
        private sealed class Op
        {
            internal int Written;
            internal int Clamped;
            internal int Skipped;
        }

        /// <summary>编辑器安全区间（BodyFields 表只给默认值，区间取游戏自己的 Clamp/阈值，逐行注明出处）。</summary>
        private struct Spec
        {
            internal readonly string LabelKey;
            internal readonly float Min;
            internal readonly float Max;
            internal readonly int Decimals;
            internal readonly string Suffix;
            internal readonly float Default;

            internal Spec(string labelKey, float min, float max, int decimals, float @default, string suffix = "")
            {
                LabelKey = labelKey;
                Min = min;
                Max = max;
                Decimals = decimals;
                Default = @default;
                Suffix = suffix;
            }
        }

        // ───────────────────────────── 状态 ─────────────────────────────

        private bool _open;
        private bool _closeGuiPending;

        private float _x = -1f;
        private float _y = -1f;
        private bool _dragging;
        private Vector2 _grab;

        // 拖拽（窗口 / 滑条）开始的那一帧：同帧内不判「已松手」，保护极快的点按。
        // 续拖不押在 EventType.MouseDrag / MouseUp 上（本游戏里这两个事件不可靠，见 SettingsPopup.Slider）：
        // 每个 OnGUI 趟用 Input.GetMouseButton(0) 判断是否还按着，位置取本趟的 _mouse（已由 Input.mousePosition 刷新），
        // 松手（MouseUp 事件或轮询到已松开）时收尾。同一时刻只会有一个拖拽在进行。
        private int _dragStartFrame = -1;

        private float _scroll;
        private float _contentHeight;

        // 垂直滚动条拖拽：_scrollDragging 为按住滑块中，_scrollGrab = 起抓时指针到滑块顶端的像素偏移（与 _dragStartFrame 配对）。
        private bool _scrollDragging;
        private float _scrollGrab;

        private int _clickFrame = -1;
        private int _wheelFrame = -1;
        private int _escFrame = -1;

        private Vector2 _mouse;

        private string _dragRow;
        private int _holdFrame = -1;

        private Body _rowsBody;
        private int _rowsLimbCount = -1;
        private Limb _rowsLimbFirst;
        private Limb[] _rowsLimbs;
        private int _selectedLimb = -1;

        private readonly List<Section> _sections = new List<Section>();
        private readonly List<Row> _allRows = new List<Row>();
        private readonly Dictionary<string, Row> _rowsByKey = new Dictionary<string, Row>(StringComparer.Ordinal);
        private readonly HashSet<string> _collapsed = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _knownSections = new HashSet<string>(StringComparer.Ordinal);
        // 窗口打开后第一次重建分组时把所有分组（含子分组）置为收起；打开时只置这个标志，真正收在下一次 EnsureRows 里。
        private bool _collapseAllOnOpen;
        private readonly HashSet<string> _clampLogged = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _probeLogged = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _warned = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// 跨窗口的锁定表：key = row.Key，值单独存一份。Row 实例在换局/读档/重开窗口时会重建，
        /// Row 上的 Locked/LockFloat/LockBool 只是当前行实例的镜像，EnsureRows 重建后由 RestoreLocks 按 key 恢复。
        /// </summary>
        private struct LockState
        {
            internal bool IsBool;
            internal float Float;
            internal bool Bool;
        }

        private readonly Dictionary<string, LockState> _locks = new Dictionary<string, LockState>(StringComparer.Ordinal);
        private readonly List<string> _staleLocks = new List<string>();

        private static bool _errorLogged;

        /// <summary>躯干字段表的唯一出处是 BodyFields.Rows（表在那边只写一次，这里不复制第二份）。</summary>
        private static readonly Dictionary<string, FieldInfo> FieldCache =
            new Dictionary<string, FieldInfo>(StringComparer.Ordinal);

        public bool Visible => _open;

        // ───────────────────────────── 生命周期 ─────────────────────────────

        internal void Open()
        {
            if (_open) return;

            try
            {
                _open = true;
                _scroll = 0f;
                _dragRow = null;
                _dragging = false;
                _dragStartFrame = -1;
                _scrollDragging = false;
                _rowsBody = null;          // 下次绘制重建行（换局/读档后 Limb 实例会变）
                _rowsLimbCount = -1;
                _rowsLimbFirst = null;
                _rowsLimbs = null;
                _selectedLimb = -1;
                _collapseAllOnOpen = true;   // 每次打开：所有分组默认收起（之前展开过的也收起来）

                HudLayer.Register(this);
                HudLayer.RequestInput(this);

                // 按钮就在 ClickGUI 的设置弹层里：收起它才知道窗口画在哪（实际收起在下一帧 HUD 绘制时）。
                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                _closeGuiPending = gui != null && gui.Visible;
            }
            catch (Exception exception)
            {
                Close();
                LogOnce(exception);
            }
        }

        internal void Toggle()
        {
            if (_open) Close();
            else Open();
        }

        /// <summary>关闭并复位输入闩；重复调用无副作用（关闭按钮 / Esc / 绘制异常都走这里）。</summary>
        internal void Close()
        {
            _open = false;
            _dragRow = null;
            _dragging = false;
            _dragStartFrame = -1;
            _scrollDragging = false;
            _closeGuiPending = false;
            ReleaseHolds();          // 关窗即停止保持：不在玩家看不见的时候继续改身体
            HudLayer.Unregister(this);
            HudLayer.ReleaseInput(this);
        }

        public void Draw()
        {
            if (!_open) return;

            try
            {
                if (_closeGuiPending) HideClickGui();
                DrawCore();
            }
            catch (Exception exception)
            {
                Close();
                LogOnce(exception);
            }
        }

        private void HideClickGui()
        {
            _closeGuiPending = false;
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.Visible) gui.Toggle();
        }

        // ───────────────────────────── 绘制 ─────────────────────────────

        private void DrawCore()
        {
            EnsureRows();
            ApplyHolds();
            // 窗口打开时 OnGUI 在所有 Update 之后执行：锁定值在这里再兜一次（关闭窗口后由模块 OnUpdate 保持）。
            EnforceLocks();
            RefreshValues(false);

            float width = WidthBase * Theme.Scale;
            float height = PanelHeight();
            if (_x < 0f) _x = (Screen.width - width) * 0.5f;
            if (_y < 0f) _y = Mathf.Max(0f, (Screen.height - height) * 0.35f);
            ClampPosition();

            Rect panel = new Rect(_x, _y, width, height);
            _mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);

            bool inGameNow = InGameNow();
            bool writable = inGameNow && PlayerAlive();
            _contentHeight = inGameNow
                ? MeasureSections(_sections) + (writable ? 0f : Theme.OptionRowHeight + Theme.Padding)
                : HintHeight();

            HandleKeys();   // 先处理 Esc：后面任何一行绘制抛异常也不影响关闭

            GD.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Max(0.88f, Theme.Opacity)));
            GD.Border(panel, Theme.WindowOutline, Theme.OutlineWidth);

            Rect title = new Rect(panel.x, panel.y, panel.width, Theme.TitleBarHeight);
            GD.Fill(title, Theme.TitleBackground);
            GD.Text(new Rect(panel.x + Theme.Padding, panel.y,
                    Mathf.Max(0f, panel.width - Theme.Padding * 2f), Theme.TitleBarHeight),
                L.K("life_editor"), GuiStyles.Center, Theme.Text);

            float left = panel.x + Theme.Padding;
            float inner = Mathf.Max(1f, panel.width - Theme.Padding * 2f);

            Rect toolbar = new Rect(left, panel.y + Theme.TitleBarHeight + Theme.Padding, inner, Theme.ButtonHeight);
            DrawToolbar(toolbar, _mouse, writable);

            float top = toolbar.yMax + Theme.Padding;
            Rect content = new Rect(left, top, inner, Mathf.Max(1f, panel.yMax - Theme.Padding - top));
            DrawContent(content, inGameNow, writable);

            HandleDrag(title);
        }

        private static float PanelHeight()
        {
            return Mathf.Min(Screen.height * 0.82f, HeightBase * Theme.Scale);
        }

        private void DrawContent(Rect content, bool inGame, bool writable)
        {
            _scroll = Mathf.Clamp(_scroll, 0f, Mathf.Max(0f, _contentHeight - content.height));

            // 滚动条交互先于内容控件（标题栏/滑条/按钮）：抓取带贴在内容区右缘，先命中并 e.Use()，
            // 否则贴着边缘的按下会先被行内控件吃掉，滚动条永远收不到 MouseDown。
            HandleScrollBar(content);

            GD.Fill(content, Theme.WithAlpha(Color.black, 0.25f));
            GD.Border(content, Theme.WithAlpha(Theme.TextDim, 0.35f), Theme.OutlineWidth);

            UGUI.BeginGroup(content);
            try
            {
                Vector2 local = new Vector2(_mouse.x - content.x, _mouse.y - content.y);
                float y = -_scroll;

                if (!inGame)
                {
                    DrawHint(local, content.width, ref y);
                }
                else
                {
                    if (!writable) y = DrawWarn(local, content.width, y, L.K("le_dead"));
                    y = DrawSections(_sections, 0, content.width, local, y);
                }
            }
            finally
            {
                UGUI.EndGroup();
            }

            if (_contentHeight > content.height) DrawScrollBar(content);
        }

        /// <summary>滚动条几何（屏幕坐标）：滑块高按可见比例、至少 RowHeight*0.8，并夹在内容高度内；span 为滑块行程。</summary>
        private void ScrollGeometry(Rect content, out float thumbHeight, out float span, out float maxScroll)
        {
            maxScroll = Mathf.Max(0f, _contentHeight - content.height);
            float ratio = Mathf.Clamp01(content.height / Mathf.Max(1f, _contentHeight));
            thumbHeight = Mathf.Min(content.height, Mathf.Max(Theme.RowHeight * 0.8f, content.height * ratio));
            span = Mathf.Max(1f, content.height - thumbHeight);
        }

        /// <summary>
        /// 垂直滚动条交互：抓取带 = max(ScrollBarWidth, 8*Scale)，先于内容控件命中并 e.Use()。
        /// 滑块：MouseDown 抓住，之后每趟用 Input.GetMouseButton(0)/_mouse 轮询续拖（本游戏 OnGUI 的
        /// MouseDrag/MouseUp 事件不可靠，理由同字段 _dragStartFrame 的注释），指针移出内容区/窗口也继续跟随，松手结束。
        /// 轨道空白：翻一页（page = 可见内容高度减一行），方向由点击在滑块上方/下方决定。
        /// </summary>
        private void HandleScrollBar(Rect content)
        {
            if (GuiVisible())
            {
                _scrollDragging = false;
                return;
            }
            Event e = Event.current;
            if (e == null) return;

            float thumbHeight, span, maxScroll;
            ScrollGeometry(content, out thumbHeight, out span, out maxScroll);

            if (_scrollDragging)
            {
                if (e.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _scrollDragging = false;
                    _dragStartFrame = -1;
                    return;
                }
                if (maxScroll <= 0f)
                {
                    _scrollDragging = false;
                    return;
                }
                float t = Mathf.Clamp01((_mouse.y - _scrollGrab - content.y) / span);
                _scroll = Mathf.Clamp(t * maxScroll, 0f, maxScroll);
                if (e.type == EventType.MouseDrag || e.type == EventType.MouseDown) e.Use();
                return;
            }

            if (maxScroll <= 0f) return;
            if (e.type != EventType.MouseDown || e.button != 0) return;
            if (_clickFrame == Time.frameCount) return;

            float zone = Mathf.Max(Theme.ScrollBarWidth, 8f * Theme.Scale);
            Rect zoneHit = new Rect(content.xMax - zone, content.y, zone, content.height);
            if (!zoneHit.Contains(_mouse)) return;

            float tt = Mathf.Clamp01(_scroll / maxScroll);
            float thumbY = content.y + span * tt;
            Rect thumbHit = new Rect(content.xMax - zone, thumbY, zone, thumbHeight);
            _clickFrame = Time.frameCount;
            if (thumbHit.Contains(_mouse))
            {
                _scrollDragging = true;
                _dragStartFrame = Time.frameCount;
                _scrollGrab = _mouse.y - thumbY;
            }
            else
            {
                float page = Mathf.Max(Theme.RowHeight, content.height - Theme.RowHeight);
                _scroll = Mathf.Clamp(_scroll + (_mouse.y < thumbY ? -page : page), 0f, maxScroll);
            }
            e.Use();
        }

        private void DrawScrollBar(Rect content)
        {
            float trackWidth = Theme.ScrollBarWidth;
            float x = content.xMax - trackWidth;
            GD.Fill(new Rect(x, content.y, trackWidth, content.height), Theme.WithAlpha(Color.black, 0.35f));

            float thumbHeight, span, maxScroll;
            ScrollGeometry(content, out thumbHeight, out span, out maxScroll);
            float t = maxScroll <= 0f ? 0f : Mathf.Clamp01(_scroll / maxScroll);
            GD.Fill(new Rect(x, content.y + span * t, trackWidth, thumbHeight),
                Theme.WithAlpha(Theme.Accent, _scrollDragging ? 1f : 0.85f));
        }

        private float DrawSections(List<Section> sections, int depth, float width, Vector2 local, float y)
        {
            for (int i = 0; i < sections.Count; i++)
            {
                Section section = sections[i];
                bool collapsed = _collapsed.Contains(section.Key);
                float headerHeight = Theme.OptionRowHeight;

                Rect header = new Rect(0f, y, width, headerHeight);
                bool hot = header.Contains(local);
                GD.Fill(header, Theme.WithAlpha(Color.black, hot ? 0.5f : 0.35f));
                GD.Fill(new Rect(0f, y, Mathf.Max(1f, Theme.OutlineWidth * 2f), headerHeight),
                    Theme.WithAlpha(Theme.Accent, 0.6f));

                float indent = Theme.Padding * (2f + depth * 4f);
                float arrowSize = Mathf.Max(Theme.OutlineWidth * 3f, Theme.RowHeight * 0.5f);
                Rect arrow = new Rect(indent, y + (headerHeight - arrowSize) * 0.5f, arrowSize, arrowSize);
                GD.Arrow(arrow, !collapsed, collapsed ? Theme.TextDim : Theme.Accent);
                GD.Text(new Rect(arrow.xMax + Theme.Padding, y,
                        Mathf.Max(0f, width - arrow.xMax - Theme.Padding * 2f), headerHeight),
                    section.Title, GuiStyles.Left, depth == 0 ? Theme.Text : Theme.TextDim);

                if (Clicked(header, local))
                {
                    if (collapsed)
                    {
                        // 肢体子分组是手风琴：展开一个部位时，其余 limb.* 自动收起（和点人体图热点同一套行为）。
                        if (section.Key.StartsWith("limb.", StringComparison.Ordinal))
                        {
                            foreach (string known in _knownSections)
                            {
                                if (known.StartsWith("limb.", StringComparison.Ordinal)) _collapsed.Add(known);
                            }
                        }
                        _collapsed.Remove(section.Key);
                    }
                    else _collapsed.Add(section.Key);
                    collapsed = !collapsed;
                }

                y += headerHeight;
                if (collapsed) continue;

                // 「器官（按肢体）」分组展开后，先画可点击的人体图（高度已计入 MeasureSections）。
                if (section.Key == "organs") y = DrawBodyMap(width, local, y);

                for (int r = 0; r < section.Rows.Count; r++)
                {
                    DrawRow(section.Rows[r], new Rect(0f, y, width, Theme.RowHeight), local, indent, section.Title);
                    y += Theme.RowHeight;
                }

                y = DrawSections(section.Children, depth + 1, width, local, y);
            }

            return y;
        }

        private float MeasureSections(List<Section> sections)
        {
            float height = 0f;
            for (int i = 0; i < sections.Count; i++)
            {
                Section section = sections[i];
                height += Theme.OptionRowHeight;
                if (_collapsed.Contains(section.Key)) continue;
                if (section.Key == "organs") height += BodyMapBlockHeight();
                height += section.Rows.Count * Theme.RowHeight;
                height += MeasureSections(section.Children);
            }
            return height;
        }

        // ───────────────────────────── 人体图（器官（按肢体））─────────────────────────────

        /// <summary>人体图图块高（× Theme.Scale）；热点百分比按它换算，总占位见 BodyMapBlockHeight。</summary>
        private static float BodyMapHeight() => 210f * Theme.Scale;

        private float BodyMapBlockHeight()
        {
            if (!HasBodyMap()) return 0f;
            return BodyMapHeight() + Theme.RowHeight + Theme.Padding * 3f;
        }

        private bool HasBodyMap()
        {
            return _rowsLimbs != null && _rowsLimbs.Length > 0;
        }

        /// <summary>伤病状态：0 正常 / 1 受伤 / 2 严重（dismembered/broken/dislocated/infected/出血/高痛/低健康度）。</summary>
        private static int LimbState(Limb limb)
        {
            if (limb == null) return 0;
            if (limb.dismembered || limb.broken || limb.dislocated || limb.infected ||
                limb.bleedAmount > 0f || limb.pain > 60f || limb.infectionAmount > 20f ||
                limb.skinHealth < 50f || limb.muscleHealth < 50f) return 2;
            if (limb.splinted || limb.pain > 20f || limb.infectionAmount > 0f ||
                limb.skinHealth < 99.5f || limb.muscleHealth < 99.5f) return 1;
            return 0;
        }

        private static Color LimbStateColor(int state)
        {
            if (state >= 2) return new Color(0.90f, 0.28f, 0.22f, 0.95f);
            if (state == 1) return new Color(0.95f, 0.75f, 0.20f, 0.95f);
            return Theme.WithAlpha(Theme.Enabled, 0.92f);
        }

        /// <summary>百分比坐标 → 内容组坐标（图块矩形内）。</summary>
        private static Rect MapRect(Rect map, float x0, float y0, float x1, float y1)
        {
            return new Rect(
                map.x + map.width * (x0 / 100f),
                map.y + map.height * (y0 / 100f),
                map.width * ((x1 - x0) / 100f),
                map.height * ((y1 - y0) / 100f));
        }

        private static Rect HotRect(Rect map, int index, float radius)
        {
            float cx = map.x + map.width * (LimbHotX[index] / 100f);
            float cy = map.y + map.height * (LimbHotY[index] / 100f);
            return new Rect(cx - radius, cy - radius, radius * 2f, radius * 2f);
        }

        private void DrawSilhouette(Rect map)
        {
            Color fill = Theme.WithAlpha(Theme.TextDim, 0.22f);
            Color line = Theme.WithAlpha(Theme.TextDim, 0.6f);

            // 头 / 胸 / 腹
            SilhouetteBlock(map, 42f, 5f, 58f, 22f, fill, line);
            SilhouetteBlock(map, 38f, 23f, 62f, 38f, fill, line);
            SilhouetteBlock(map, 40f, 39f, 60f, 52f, fill, line);

            // 右臂（画面左侧）：上臂 → 前臂 → 手
            SilhouetteBlock(map, 26f, 27f, 38f, 35f, fill, line);
            SilhouetteBlock(map, 12f, 27.5f, 26f, 34.5f, fill, line);
            SilhouetteBlock(map, 2f, 28f, 12f, 34f, fill, line);

            // 左臂（画面右侧）
            SilhouetteBlock(map, 62f, 27f, 74f, 35f, fill, line);
            SilhouetteBlock(map, 74f, 27.5f, 87f, 34.5f, fill, line);
            SilhouetteBlock(map, 87f, 28f, 98f, 34f, fill, line);

            // 右腿（画面左侧）：大腿 → 小腿 → 脚
            SilhouetteBlock(map, 36f, 53f, 48f, 66f, fill, line);
            SilhouetteBlock(map, 37f, 66f, 47f, 80f, fill, line);
            SilhouetteBlock(map, 35f, 80f, 49f, 92f, fill, line);

            // 左腿（画面右侧）
            SilhouetteBlock(map, 52f, 53f, 64f, 66f, fill, line);
            SilhouetteBlock(map, 52f, 66f, 62f, 80f, fill, line);
            SilhouetteBlock(map, 50f, 80f, 64f, 92f, fill, line);
        }

        private static void SilhouetteBlock(Rect map, float x0, float y0, float x1, float y1, Color fill, Color line)
        {
            Rect block = MapRect(map, x0, y0, x1, y1);
            GD.Fill(block, fill);
            GD.Border(block, line, Theme.OutlineWidth);
        }

        /// <summary>
        /// 器官（按肢体）分组内的人体图：静态剪影 + 15 个按 LIMB_HOT 百分比定位的热点。
        /// 热点颜色按伤病状态区分；悬停/选中在下方一行显示「名字 + 皮肤 x% / 肌肉 y%」；
        /// 点击 → 选中高亮 + 展开 limb.&lt;i&gt; + 把 _scroll 滚到该子分组标题。
        /// 矩形与 local 都是「内容组」坐标系（与 DrawRow 的命中判定同一约定）。
        /// </summary>
        private float DrawBodyMap(float width, Vector2 local, float y)
        {
            if (!HasBodyMap()) return y;

            float mapW = Mathf.Min(Mathf.Max(1f, width - Theme.Padding * 4f), 360f * Theme.Scale);
            float mapH = BodyMapHeight();
            Rect map = new Rect(Mathf.Max(Theme.Padding * 2f, (width - mapW) * 0.5f), y + Theme.Padding, mapW, mapH);

            // 人体图底图：内嵌的剪影贴图 —— 与存档修改器（SaveEditor）同一张图：游戏 sharedassets1 里解包的
            // Texture2D experimentBody（228×228，黑身体 + 白描边 + 透明底）。作为嵌入资源随 Live.dll 分发
            // （Live/Assets/experimentBody.png → 清单资源 Live.Assets.experimentBody.png），BodyArt 负责解码成 Texture2D。
            // 读不到时退回原来的手画方块剪影。
            Rect art = map;
            bool textured = BodyArt.TryDraw(map, out art);
            if (!textured)
            {
                art = map;
                GD.Fill(map, Theme.WithAlpha(Color.black, 0.18f));
                DrawSilhouette(map);
            }
            GD.Border(map, Theme.WithAlpha(Theme.TextDim, 0.35f), Theme.OutlineWidth);

            Limb[] limbs = _rowsLimbs;
            // 热点位置：按百分比表落在剪影实际摆放的 art 矩形上（不是整个图块矩形）——
            // 图块是 360×210 的横条，剪影是 228×228 的正方形；百分比若按图块算，x 方向会被拉宽、和贴图对不上。
            float radius = Mathf.Clamp(art.width * 0.034f, 4.5f * Theme.Scale, 10f * Theme.Scale);
            Rect[] hots = new Rect[15];
            for (int i = 0; i < 15; i++) hots[i] = HotRect(art, i, radius);

            int hovered = -1;
            float best = float.MaxValue;
            for (int i = 0; i < 15 && i < limbs.Length; i++)
            {
                if (limbs[i] == null) continue;
                Rect hot = hots[i];
                if (!hot.Contains(local)) continue;
                float dx = local.x - (hot.x + radius);
                float dy = local.y - (hot.y + radius);
                float dist = dx * dx + dy * dy;
                if (dist < best)
                {
                    best = dist;
                    hovered = i;
                }
            }

            // 热点样式照存档修改器：小方块按钮（常态深色底），中间一个状态小圆点（正常灰 / 轻伤黄 / 重伤红），
            // 选中的按钮底色换成强调色。不再是整块亮黄方块盖在肢体上。
            for (int i = 0; i < 15 && i < limbs.Length; i++)
            {
                Limb limb = limbs[i];
                if (limb == null) continue;
                Rect hot = hots[i];
                bool selected = i == _selectedLimb;
                Color bg = selected ? Theme.WithAlpha(Theme.Accent, 0.92f) : Theme.WithAlpha(Theme.Text, 0.12f);
                if (i == hovered) bg = Theme.Lighten(bg, selected ? 0.12f : 0.22f);
                GD.Fill(hot, bg);
                GD.Border(hot, selected ? Color.white : Theme.WithAlpha(Theme.TextDim, 0.55f),
                    selected ? Mathf.Max(1.5f, Theme.OutlineWidth * 1.5f) : Theme.OutlineWidth);
                float d = hot.width * 0.32f;
                Color dot = LimbStateColor(LimbState(limb));
                GD.Fill(new Rect(hot.x + (hot.width - d) * 0.5f, hot.y + (hot.height - d) * 0.5f, d, d), dot);
            }

            if (hovered >= 0 && Clicked(hots[hovered], local)) SelectLimb(hovered);

            int infoIndex = hovered >= 0 ? hovered : _selectedLimb;
            if (infoIndex >= 0 && infoIndex < limbs.Length && limbs[infoIndex] != null)
            {
                Limb shown = limbs[infoIndex];
                string info = LimbTitle(shown, infoIndex) + "   " +
                    L.K("le_skin_health") + " " + shown.skinHealth.ToString("F0", CultureInfo.InvariantCulture) + "% / " +
                    L.K("le_muscle_health") + " " + shown.muscleHealth.ToString("F0", CultureInfo.InvariantCulture) + "%";
                GD.Text(new Rect(map.x, map.yMax + Theme.Padding, mapW, Theme.RowHeight), info, GuiStyles.Center, Theme.Text);
            }

            return y + BodyMapBlockHeight();
        }

        /// <summary>点击热点：选中高亮 → 展开 limb.i（父分组 organs 也确保展开）→ 把该子分组标题滚到可视区顶部。</summary>
        private void SelectLimb(int index)
        {
            if (index < 0 || index >= 15) return;
            _selectedLimb = index;
            string key = "limb." + index;
            _collapsed.Remove("organs");   // 人体图在 organs 分组里：父分组折叠时子分组不可见
            // 人体图里一次只展开一个部位：先把所有 limb.* 子分组收起，再展开点中的那一个。
            foreach (string known in _knownSections)
            {
                if (known.StartsWith("limb.", StringComparison.Ordinal)) _collapsed.Add(known);
            }
            _collapsed.Remove(key);
            float cursor = 0f;
            float top;
            if (TrySectionTop(_sections, key, ref cursor, out top)) _scroll = Mathf.Max(0f, top);
        }

        /// <summary>与 DrawSections/MeasureSections 同一套布局：求 section.Key 标题在内容坐标里的顶部偏移。</summary>
        private bool TrySectionTop(List<Section> sections, string key, ref float y, out float top)
        {
            for (int i = 0; i < sections.Count; i++)
            {
                Section section = sections[i];
                if (string.Equals(section.Key, key, StringComparison.Ordinal))
                {
                    top = y;
                    return true;
                }
                y += Theme.OptionRowHeight;
                if (_collapsed.Contains(section.Key)) continue;
                if (section.Key == "organs") y += BodyMapBlockHeight();
                y += section.Rows.Count * Theme.RowHeight;
                if (TrySectionTop(section.Children, key, ref y, out top)) return true;
            }
            top = 0f;
            return false;
        }

        private void DrawRow(Row row, Rect area, Vector2 local, float indent, string category)
        {
            float rh = area.height;
            if (area.Contains(local)) GD.Fill(area, Theme.WithAlpha(Color.white, 0.06f));

            float buttonWidth = Mathf.Max(Theme.RowHeight * 3.4f, area.width * ButtonFraction);
            float valueWidth = Mathf.Max(Theme.RowHeight * 3.2f, area.width * ValueFraction);
            float labelWidth = Mathf.Max(Theme.RowHeight * 4f, area.width * LabelFraction);
            float sliderWidth = Mathf.Max(Theme.RowHeight, area.width - labelWidth - valueWidth - buttonWidth);

            Rect labelRect = new Rect(area.x + indent, area.y, Mathf.Max(1f, labelWidth - indent), rh);
            Rect sliderRect = new Rect(labelRect.xMax, area.y, sliderWidth, rh);
            Rect valueRect = new Rect(sliderRect.xMax, area.y, valueWidth, rh);
            Rect buttonRect = new Rect(area.xMax - buttonWidth, area.y + (rh - Theme.ButtonHeight) * 0.5f,
                Mathf.Max(1f, buttonWidth - Theme.Padding), Mathf.Min(rh, Theme.ButtonHeight));

            GD.TextScrolled(labelRect, L.K(row.LabelKey), GuiStyles.Left,
                row.ReadOnly ? Theme.WithAlpha(Theme.TextDim, 0.8f) : Theme.Text,
                row.Key + "/label", area.Contains(local) && labelRect.Contains(local));

            if (row.IsBool)
            {
                DrawBool(row, sliderRect, rh, local);
            }
            else
            {
                DrawSlider(row, sliderRect, rh, local);
                bool flash = row.Hold || row.Locked || Time.unscaledTime < row.FlashUntil;
                GD.Text(valueRect, FormatValue(row), GuiStyles.Right,
                    row.ReadOnly ? Theme.TextDim : (flash ? Theme.HoverOn : (row.Dirty ? Theme.Enabled : Theme.Text)));

                // 保持中的行在数值列左缘画一根细绿条：不新增控件，也不用新文案。
                if (row.Hold || row.Locked)
                    GD.Fill(new Rect(valueRect.x, area.y + rh * 0.3f, Mathf.Max(1f, Theme.OutlineWidth * 2f), rh * 0.4f), Theme.HoverOn);
            }

            if (row.ReadOnly)
            {
                GD.Text(buttonRect, L.K("le_readonly"), GuiStyles.Center, Theme.WithAlpha(Theme.TextDim, 0.7f));
                return;
            }

            // 命中判定：buttonRect 与 local 都在「内容组」坐标系内（曾经把 local 再减一次 buttonRect 原点，
            // 结果 area.Contains(local) 永远为假 —— 点「写回」什么都不会发生，这就是用户报的那个 bug）。
            // 两个按钮平分原按钮区：左「写回」，右「锁 / 已锁」；只读行在上面已经返回，不显示锁定按钮。
            float gap = Theme.Padding;
            float half = Mathf.Max(1f, (buttonRect.width - gap) * 0.5f);
            Rect writeRect = new Rect(buttonRect.x, buttonRect.y, half, buttonRect.height);
            Rect lockRect = new Rect(writeRect.xMax + gap, buttonRect.y, Mathf.Max(1f, buttonRect.width - half - gap), buttonRect.height);

            if (Button(writeRect, L.K("le_write"), local))
                WriteRowWithLog(row, category);

            DrawLockButton(row, lockRect, local, category);
        }

        /// <summary>
        /// 「锁 / 已锁」切换按钮。未锁定 → 锁定（立即写回一次并登记）；已锁定 → 解除。
        /// 已锁定的按钮用绿色边框/文字高亮，悬停时文字换成「解锁」提示再点一下即可解除。
        /// </summary>
        private void DrawLockButton(Row row, Rect area, Vector2 local, string category)
        {
            bool locked = row.Locked;
            bool hot = area.Contains(local);
            Color background = locked
                ? Theme.WithAlpha(Theme.HoverOn, hot ? 0.3f : 0.16f)
                : Theme.WithAlpha(hot ? Theme.Accent : Color.black, hot ? 0.55f : 0.45f);
            Color border = locked ? Theme.HoverOn : (hot ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f));
            GD.Fill(area, background);
            GD.Border(area, border, Theme.OutlineWidth);

            string label = locked ? (hot ? L.K("le_unlock") : L.K("le_locked")) : L.K("le_lock");
            GD.Text(area, label, GuiStyles.Center, locked ? Theme.HoverOn : Theme.Text);

            if (Clicked(area, local)) ToggleLock(row, category);
        }

        private void DrawBool(Row row, Rect area, float rh, Vector2 local)
        {
            float size = Mathf.Min(rh * 0.6f, Theme.ButtonHeight);
            Rect box = new Rect(area.x + Theme.Padding, area.y + (rh - size) * 0.5f, size, size);
            GD.Fill(box, row.PendingBool ? Theme.Enabled : Theme.Disabled);
            GD.Border(box, Theme.WithAlpha(Color.black, 0.55f), Theme.OutlineWidth);
            GD.Text(new Rect(box.xMax + Theme.Padding, area.y,
                    Mathf.Max(0f, area.width - size - Theme.Padding * 2f), rh),
                row.PendingBool ? L.K("on") : L.K("off"), GuiStyles.Left, Theme.TextDim);

            if (row.ReadOnly) return;
            Rect hit = new Rect(area.x, area.y, area.width, rh);
            if (row.Locked || !Clicked(hit, local)) return;   // 已锁定：不允许改待写值，先解锁
            row.PendingBool = !row.PendingBool;
            row.Dirty = true;
            row.Hold = false;
        }

        private void DrawSlider(Row row, Rect area, float rh, Vector2 local)
        {
            float trackHeight = Mathf.Max(Theme.OutlineWidth * 2f, rh * 0.28f);
            Rect track = new Rect(area.x + Theme.Padding, area.y + (rh - trackHeight) * 0.5f,
                Mathf.Max(1f, area.width - Theme.Padding * 2f), trackHeight);

            float min = row.Min;
            float max = Mathf.Max(min, row.MaxValue);
            float span = max - min;
            float t = span <= 1e-6f ? 0f : Mathf.Clamp01((row.Pending - min) / span);

            GD.Fill(track, Theme.WithAlpha(Color.black, 0.55f));
            if (!row.ReadOnly)
                GD.Fill(new Rect(track.x, track.y, track.width * t, trackHeight), Theme.WithAlpha(Theme.Accent, 0.8f));

            float knobWidth = Theme.ScrollTrackWidth;
            GD.Fill(new Rect(track.x + track.width * t - knobWidth * 0.5f, track.y - trackHeight * 0.6f,
                knobWidth, trackHeight * 2.2f), row.ReadOnly ? Theme.TextDim : Color.white);

            if (row.ReadOnly) return;
            HandleSlider(row, track, rh, local);
        }

        /// <summary>滑条：按下即改待写值，拖动继续；拖动状态记在 _dragRow（跨帧、移出窗口也能拖）。</summary>
        private void HandleSlider(Row row, Rect track, float rh, Vector2 local)
        {
            if (row.Locked) return;   // 已锁定：滑条只显示锁定值，先解锁才能改
            if (GuiVisible()) return;
            Event e = Event.current;
            if (e == null) return;

            if (_dragRow != null && _dragRow == row.Key)
            {
                // 续拖 / 松手不认 MouseDrag / MouseUp 事件（理由见字段 _dragStartFrame 的注释）：
                // 按住与否看 Input，位置取本趟的 local（local 由每趟刷新过的 _mouse 换算，指针移出窗口也继续跟随）。
                if (e.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _dragRow = null;
                    _dragStartFrame = -1;
                    return;
                }

                SetPendingFromMouse(row, track, local.x);
                if (e.type == EventType.MouseDrag || e.type == EventType.MouseDown) e.Use();
                return;
            }

            if (e.type != EventType.MouseDown || e.button != 0) return;
            if (_clickFrame == Time.frameCount) return;

            Rect hit = new Rect(track.x, track.y - (rh - track.height) * 0.5f, track.width, rh);
            if (!hit.Contains(local)) return;

            _clickFrame = Time.frameCount;
            _dragRow = row.Key;
            _dragStartFrame = Time.frameCount;
            SetPendingFromMouse(row, track, local.x);
            e.Use();
        }

        private static void SetPendingFromMouse(Row row, Rect track, float x)
        {
            float max = Mathf.Max(row.Min, row.MaxValue);
            float t = Mathf.Clamp01((x - track.x) / Mathf.Max(1f, track.width));
            float value = Mathf.Lerp(row.Min, max, t);
            value = Round(row, value);
            row.Pending = Mathf.Clamp(value, row.Min, max);
            row.Dirty = true;
            row.Hold = false;   // 正在改这一行：先松手，点「写回」再重新保持
        }

        private static float Round(Row row, float value)
        {
            return row.Decimals <= 0 ? Mathf.Round(value) : (float)Math.Round(value, row.Decimals);
        }

        private static string FormatValue(Row row)
        {
            if (row.IsBool) return row.PendingBool ? L.K("on") : L.K("off");
            return Format(row, row.Pending);
        }

        // ───────────────────────────── 工具条 ─────────────────────────────

        /// <summary>工具条在内容组之外绘制：矩形与 mouse 都是屏幕（GUI）坐标，btn 的命中判定才成立。</summary>
        private void DrawToolbar(Rect bar, Vector2 mouse, bool writable)
        {
            // 6 个按钮：全部治疗 / 满血 / 清空负面 / 重置为默认 / 全部解锁 / 关闭。
            // 等分按钮区（间距 Theme.Padding），文字由 GD.Text 按按钮宽自适应裁切，不溢出窗口。
            const int buttonCount = 6;
            float gap = Theme.Padding;
            float width = Mathf.Max(1f, (bar.width - gap * (buttonCount - 1)) / buttonCount);
            float x = bar.x;

            if (writable)
            {
                if (Button(new Rect(x, bar.y, width, bar.height), L.K("le_heal_all"), mouse)) HealAll();
                x += width + gap;
                if (Button(new Rect(x, bar.y, width, bar.height), L.K("le_full_health"), mouse)) FullHealth();
                x += width + gap;
                if (Button(new Rect(x, bar.y, width, bar.height), L.K("le_clear_negative"), mouse)) ClearNegative();
                x += width + gap;
                if (Button(new Rect(x, bar.y, width, bar.height), L.K("le_reset_defaults"), mouse)) ResetDefaults();
                x += width + gap;
            }
            else
            {
                Dim(new Rect(x, bar.y, width, bar.height), L.K("le_heal_all"));
                x += width + gap;
                Dim(new Rect(x, bar.y, width, bar.height), L.K("le_full_health"));
                x += width + gap;
                Dim(new Rect(x, bar.y, width, bar.height), L.K("le_clear_negative"));
                x += width + gap;
                Dim(new Rect(x, bar.y, width, bar.height), L.K("le_reset_defaults"));
                x += width + gap;
            }

            // 「全部解锁」不随 writable 变灰：未进入游戏 / 死亡时也必须能解掉残留的锁。
            if (Button(new Rect(x, bar.y, width, bar.height), L.K("le_unlock_all"), mouse))
            {
                int unlocked = ReleaseAllLocks();
                PlayerLog.Info("LifeEditor: [全部解锁] 已解除 " + unlocked + " 个锁定，停止保持");
            }
            x += width + gap;

            if (Button(new Rect(x, bar.y, width, bar.height), L.K("le_close"), mouse))
                Close();
        }

        // ───────────────────────────── 提示 ─────────────────────────────

        private void DrawHint(Vector2 local, float width, ref float y)
        {
            y = DrawWarn(local, width, y, L.K("le_not_in_game"));
        }

        private static float HintHeight()
        {
            return Theme.OptionRowHeight + Theme.Padding * 2f;
        }

        private float DrawWarn(Vector2 local, float width, float y, string text)
        {
            float rowHeight = Theme.OptionRowHeight;
            Rect area = new Rect(0f, y, width, rowHeight);
            GD.Fill(area, Theme.WithAlpha(Theme.Disabled, 0.18f));
            GD.Border(area, Theme.WithAlpha(Theme.Disabled, 0.6f), Theme.OutlineWidth);
            GD.TextScrolled(new Rect(area.x + Theme.Padding, area.y,
                    Mathf.Max(0f, area.width - Theme.Padding * 2f), area.height),
                text, GuiStyles.Left, Theme.Text, "le/warn/" + text, area.Contains(local));
            return y + rowHeight + Theme.Padding;
        }

        // ───────────────────────────── 行构建 ─────────────────────────────

        private void EnsureRows()
        {
            Body body = SafeBody();
            if (body == null) return;

            Limb[] limbs = null;
            try { limbs = body.limbs; }
            catch (Exception exception) { LogOnce(exception); }

            int count = limbs == null ? 0 : limbs.Length;
            Limb first = count > 0 ? limbs[0] : null;
            if (ReferenceEquals(_rowsBody, body) && _rowsLimbCount == count && ReferenceEquals(_rowsLimbFirst, first)) return;

            _rowsBody = body;
            _rowsLimbCount = count;
            _rowsLimbFirst = first;
            _rowsLimbs = limbs;
            if (_selectedLimb >= count) _selectedLimb = -1;

            _sections.Clear();
            _allRows.Clear();
            _rowsByKey.Clear();

            BuildTorso(body);
            BuildOrgans(body, limbs);
            BuildNegative(body);
            BuildSkills(body);

            if (_collapseAllOnOpen)
            {
                _collapseAllOnOpen = false;
                CollapseAll(_sections);
            }

            RestoreLocks();   // 行实例重建后按 row.Key 恢复锁定（新表里没有的 key 自动解除）
            RefreshValues(true);
        }

        /// <summary>递归把一组分组（含所有子分组）全部置为收起。</summary>
        private void CollapseAll(List<Section> sections)
        {
            if (sections == null) return;
            for (int i = 0; i < sections.Count; i++)
            {
                Section section = sections[i];
                if (section == null) continue;
                _collapsed.Add(section.Key);
                CollapseAll(section.Children);
            }
        }

        private void BuildTorso(Body body)
        {
            Section section = new Section { Key = "torso", TitleFn = () => L.K("le_torso") };
            _sections.Add(section);

            BodyFieldRow[] table = TorsoTable(out string error);
            if (table == null)
            {
                WarnOnce("torso.table", L.K("le_torso_unavailable") + "：" + error);
            }
            else
            {
                for (int i = 0; i < table.Length; i++)
                {
                    BodyFieldRow declared = table[i];
                    if (declared == null) continue;

                    FieldInfo field = declared.Resolve();
                    if (field == null)
                    {
                        WarnOnce("torso." + declared.Name, "Body::" + declared.Name + " 不存在，已跳过（游戏改名？）");
                        continue;
                    }

                    if (field.FieldType != declared.ExpectedType)
                    {
                        WarnOnce("torso.type." + declared.Name, "Body::" + declared.Name + " 类型不符：表里是 " +
                            declared.ExpectedType.Name + "，实际是 " + field.FieldType.Name + "，已跳过");
                        continue;
                    }

                    Spec spec = SpecFor(declared.Name);
                    Row row = Field(body, typeof(Body), declared.Name, "body.", spec.LabelKey,
                        spec.Min, spec.Max, spec.Decimals, spec.Suffix, false, spec.Default);
                    if (row == null) continue;

                    row.OnlyWhenAlive = declared.OnlyWhenAlive;
                    if (declared.Kind == BodyFieldKind.Boolean)
                    {
                        row.IsBool = true;
                        row.DefaultBool = (bool)declared.TargetValue;
                    }
                    else
                    {
                        row.DefaultFloat = Convert.ToSingle(declared.TargetValue, CultureInfo.InvariantCulture);
                    }

                    AddRow(section, row);
                }
            }

            // 未植入芯片不是 Body 字段（与躯干 21 项同组显示）：读 WorldGeneration.world.unchippedMode，
            // 写 WorldGeneration.world.SetUnchipped(bool)，同样支持「写回」与锁定（见 UnchippedRow）。
            AddRow(section, UnchippedRow());
        }

        /// <summary>
        /// 「未植入芯片」行。AsmScan 复核当前 Assembly-CSharp.dll：
        ///   · WorldGeneration.world 是 public static 字段；unchippedMode 是 public bool；
        ///   · SetUnchipped(bool) 的 IL 先 stfld unchippedMode（IL_0002），随后无条件访问 PlayerCamera.main（IL_0007）；
        ///     非芯片模式还会调 PlayerCamera.main.LOSHole.GetComponent&lt;VisionMask&gt;().ClearMask()（IL_001a-0029）；
        ///     WoundView.view 为空时它自己跳过 ToggleMode（IL_002f brfalse）。
        /// 因此：world 为空读返回 false、写抛异常交给 WriteRow 统一记日志；PlayerCamera.main 为空（主菜单/过场）时
        /// 不调 SetUnchipped（必 NRE），改为直接写 unchippedMode（等价于 SetUnchipped 的第一步）；
        /// 其余情况调 SetUnchipped，UI 同步失败只记一次日志并确保字段值仍为新值。
        /// </summary>
        private static Row UnchippedRow()
        {
            Row row = new Row
            {
                Key = "world.unchipped",
                FieldName = "unchippedMode",
                LabelKey = "le_unchipped",
                IsBool = true,
                DefaultBool = false
            };

            row.ReadBool = () =>
            {
                WorldGeneration world = WorldGeneration.world;
                return world != null && world.unchippedMode;
            };

            row.WriteBool = value =>
            {
                WorldGeneration world = WorldGeneration.world;
                if (world == null) throw new InvalidOperationException("WorldGeneration.world 为空，无法写入 unchippedMode");

                if (PlayerCamera.main == null)
                {
                    // SetUnchipped 的 IL_0007 无条件解引用 PlayerCamera.main；为空时直接写字段，避免 NRE 且效果一致。
                    world.unchippedMode = value;
                    return;
                }

                try
                {
                    // SetUnchipped 内部已判空 WoundView.view（IL_002f）；WoundView.view 为空时它会跳过 ToggleMode。
                    world.SetUnchipped(value);
                }
                catch (Exception exception)
                {
                    // 字段赋值是 SetUnchipped 的第一条指令，后面的 UI 同步失败不回滚字段值。
                    PlayerLog.Once("LifeEditor.unchipped", exception);
                    world.unchippedMode = value;
                }
            };

            return row;
        }

        private void BuildOrgans(Body body, Limb[] limbs)
        {
            Section section = new Section { Key = "organs", TitleFn = () => L.K("le_organs") };
            _sections.Add(section);
            if (limbs == null) return;

            for (int i = 0; i < limbs.Length; i++)
            {
                Limb limb = limbs[i];
                if (limb == null) continue;

                int index = i;
                Section child = new Section { Key = "limb." + index, TitleFn = () => LimbTitle(limb, index) };
                section.Children.Add(child);

                // 值域见 Limb::Update 的 Clamp(0,100)：muscleHealth/skinHealth/infectionAmount/pain/bleedAmount。
                AddRow(child, Field(limb, typeof(Limb), "muscleHealth", "limb." + index + ".", "le_muscle_health", 0f, 100f, 1, "", false, 100f));
                AddRow(child, Field(limb, typeof(Limb), "skinHealth", "limb." + index + ".", "le_skin_health", 0f, 100f, 1, "", false, 100f));
                AddRow(child, Field(limb, typeof(Limb), "infectionAmount", "limb." + index + ".", "le_infection", 0f, 100f, 1, "", false, 0f));
                AddRow(child, Field(limb, typeof(Limb), "pain", "limb." + index + ".", "le_pain", 0f, 100f, 1, "", false, 0f));
                AddRow(child, Field(limb, typeof(Limb), "bleedAmount", "limb." + index + ".", "le_bleed", 0f, 100f, 1, "", false, 0f));
                AddRow(child, Field(limb, typeof(Limb), "infected", "limb." + index + ".", "le_infected", 0f, 1f, 0, "", false));
                AddRow(child, Field(limb, typeof(Limb), "dislocated", "limb." + index + ".", "le_dislocated", 0f, 1f, 0, "", false));
                AddRow(child, Field(limb, typeof(Limb), "broken", "limb." + index + ".", "le_broken", 0f, 1f, 0, "", false));
                AddRow(child, Field(limb, typeof(Limb), "splinted", "limb." + index + ".", "le_splinted", 0f, 1f, 0, "", false));
            }
        }

        private void BuildNegative(Body body)
        {
            Section section = new Section { Key = "negative", TitleFn = () => L.K("le_negative") };
            _sections.Add(section);

            // 出血/血气胸/疾病/辐射病在躯干表里也有：复用同一批 Row，两处显示同一份待写值，避免两个滑条打架。
            Share(section, "body.internalBleeding");
            Share(section, "body.hemothorax");
            Share(section, "body.sicknessAmount");
            Share(section, "body.radiationSickness");

            AddRow(section, Field(body, typeof(Body), "temperature", "body.", "le_temperature", 32f, 41f, 1, "°C", false, 37f));
            AddRow(section, Field(body, typeof(Body), "happiness", "body.", "le_happiness", -100f, 100f, 1, "", false, 0f));
            AddRow(section, Field(body, typeof(Body), "wetness", "body.", "le_wetness", 0f, 100f, 1, "", false, 0f));
            AddRow(section, Field(body, typeof(Body), "dirtyness", "body.", "le_dirtyness", 0f, 100f, 1, "", false, 0f));

            // 疼痛：averagePain 每帧由 Body::HandleBody 重算，写它没用；编辑落点是每个 Limb 的 pain。
            Row pain = new Row
            {
                Key = "limb.all.pain",
                FieldName = "pain",
                LabelKey = "le_pain_all",
                Min = 0f,
                Max = 100f,
                Decimals = 1
            };
            Body owner = body;
            pain.ReadFloat = () =>
            {
                Limb[] all = owner.limbs;
                if (all == null) return 0f;
                float sum = 0f;
                int n = 0;
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] == null) continue;
                    sum += all[i].pain;
                    n++;
                }
                return n == 0 ? 0f : sum / n;
            };
            pain.WriteFloat = value =>
            {
                Limb[] all = owner.limbs;
                if (all == null) return;
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null) all[i].pain = value;
                }
            };
            AddRow(section, pain);

            AddRow(section, Field(body, typeof(Body), "averagePain", "read.body.", "le_avg_pain", 0f, 100f, 1, "", true));
            AddRow(section, Field(body, typeof(Body), "totalBleedSpeed", "read.body.", "le_bleed_speed", 0f, 100f, 2, "", true));
        }

        private void BuildSkills(Body body)
        {
            Section section = new Section { Key = "skills", TitleFn = () => L.K("le_skills") };
            _sections.Add(section);

            Skills skills = body.skills;
            if (skills == null)
            {
                WarnOnce("skills.null", "Body::skills 为空，技能分组不可用");
                return;
            }

            // 等级是 Int32；GetExperienceForLevel 的分段折点在 10 / 20 / 30（见其 IL），30 是最后一个折点，故取 0..30。
            Row str = Field(skills, typeof(Skills), "STR", "skills.", "le_str", 0f, 30f, 0, "", false, 0f,
                false, value => skills.UpdateExpBoundaries());
            Row res = Field(skills, typeof(Skills), "RES", "skills.", "le_res", 0f, 30f, 0, "", false, 0f,
                false, value => skills.UpdateExpBoundaries());
            Row intel = Field(skills, typeof(Skills), "INT", "skills.", "le_int", 0f, 30f, 0, "", false, 0f,
                false, value => skills.UpdateExpBoundaries());
            AddRow(section, str);
            AddRow(section, res);
            AddRow(section, intel);

            AddRow(section, ExpRow(skills, "expSTR", "le_exp_str", str));
            AddRow(section, ExpRow(skills, "expRES", "le_exp_res", res));
            AddRow(section, ExpRow(skills, "expINT", "le_exp_int", intel));

            int[] baseLevels = null;
            try { baseLevels = Skills.BaseSkills(body.charType); }
            catch (Exception exception) { LogOnce(exception); }

            SetDefault(str, baseLevels, 0);
            SetDefault(res, baseLevels, 1);
            SetDefault(intel, baseLevels, 2);

            SetExpDefault("skills.expSTR", baseLevels, 0);
            SetExpDefault("skills.expRES", baseLevels, 1);
            SetExpDefault("skills.expINT", baseLevels, 2);
        }

        private Row ExpRow(Skills skills, string fieldName, string labelKey, Row level)
        {
            // 经验上界 = 当前（待写）等级升到下一级所需的经验，与 Skills::UpdateExpBoundaries 的 maxSTR 同源。
            Row row = Field(skills, typeof(Skills), fieldName, "skills.", labelKey, 0f, 1f, 0, "", false, 0f);
            if (row == null) return null;
            row.MaxFn = () =>
            {
                int levelValue = Mathf.RoundToInt(level == null ? 0f : level.Pending);
                return Mathf.Max(1f, Skills.GetExperienceForLevel(levelValue + 1));
            };
            return row;
        }

        private static void SetDefault(Row row, int[] levels, int index)
        {
            if (row == null || levels == null || index >= levels.Length) return;
            row.DefaultFloat = levels[index];
        }

        private void SetExpDefault(string key, int[] levels, int index)
        {
            Row row;
            if (!_rowsByKey.TryGetValue(key, out row) || row == null) return;
            if (levels == null || index >= levels.Length) return;
            row.DefaultFloat = Skills.GetExperienceForLevel(levels[index]);
        }

        private void Share(Section section, string key)
        {
            Row row;
            if (!_rowsByKey.TryGetValue(key, out row) || row == null) return;
            section.Rows.Add(row);
        }

        private void AddRow(Section section, Row row)
        {
            if (section == null || row == null) return;
            section.Rows.Add(row);
            _allRows.Add(row);
            _rowsByKey[row.Key] = row;
            try { row.Read(); }
            catch (Exception exception) { PlayerLog.Once("LifeEditor.read." + row.Key, exception); }

            // 每个分组第一次出现时决定默认展开/折叠：一律默认收起（打开窗口时所有分组都收着，点标题再展开）。
            if (!_knownSections.Add(section.Key)) return;
            _collapsed.Add(section.Key);
        }

        private static string LimbTitle(Limb limb, int index)
        {
            // 优先用本插件自己的语言键 le_limb_0..14（带左右），不依赖游戏 Locale 的 limb.shortName/fullName。
            if (index >= 0 && index < 15)
            {
                string key = "le_limb_" + index;
                string localized = L.K(key);
                if (!string.IsNullOrEmpty(localized) && !string.Equals(localized, key, StringComparison.Ordinal))
                    return localized;
            }

            string name = null;
            try { name = limb.shortName; }
            catch (Exception) { }
            if (string.IsNullOrEmpty(name))
            {
                try { name = limb.fullName; }
                catch (Exception) { }
            }
            return string.IsNullOrEmpty(name) ? L.K("le_limb") + " " + (index + 1) : name;
        }

        // ───────────────────────────── 反射行工厂 ─────────────────────────────

        private static Row Field(object owner, Type ownerType, string fieldName, string keyPrefix, string labelKey,
            float min, float max, int decimals, string suffix = "", bool readOnly = false, float defaultValue = 0f,
            bool defaultBool = false, Action<float> afterWrite = null)
        {
            FieldInfo field = FieldOf(ownerType, fieldName);
            if (field == null)
            {
                WarnOnceStatic("field." + ownerType.Name + "." + fieldName,
                    ownerType.Name + "::" + fieldName + " 不存在，已跳过（游戏改名？）");
                return null;
            }

            Row row = new Row
            {
                Key = keyPrefix + fieldName,
                FieldName = fieldName,
                LabelKey = labelKey,
                Min = min,
                Max = max,
                Decimals = decimals,
                Suffix = suffix,
                ReadOnly = readOnly,
                DefaultFloat = defaultValue,
                DefaultBool = defaultBool
            };

            FieldInfo resolved = field;
            object target = owner;

            if (resolved.FieldType == typeof(bool))
            {
                row.IsBool = true;
                row.ReadBool = () => (bool)resolved.GetValue(target);
                if (!readOnly) row.WriteBool = value => resolved.SetValue(target, value);
                return row;
            }

            if (resolved.FieldType == typeof(int))
            {
                row.ReadFloat = () => Convert.ToInt32(resolved.GetValue(target), CultureInfo.InvariantCulture);
                if (!readOnly)
                {
                    row.WriteFloat = value =>
                    {
                        resolved.SetValue(target, Mathf.RoundToInt(value));
                        if (afterWrite != null) afterWrite(value);
                    };
                }
                return row;
            }

            if (resolved.FieldType == typeof(float))
            {
                row.ReadFloat = () => Convert.ToSingle(resolved.GetValue(target), CultureInfo.InvariantCulture);
                if (!readOnly)
                {
                    row.WriteFloat = value =>
                    {
                        resolved.SetValue(target, value);
                        if (afterWrite != null) afterWrite(value);
                    };
                }
                return row;
            }

            WarnOnceStatic("field.type." + ownerType.Name + "." + fieldName,
                ownerType.Name + "::" + fieldName + " 类型不符：" + resolved.FieldType.Name + "，已跳过");
            return null;
        }

        /// <summary>
        /// 游戏 Body::HandleVariableUpdates（IL_010c-011d）每帧把「bothEyesGone &amp;&amp; !eyeGone」清回 false：
        /// 打开「双眼失明」时自动把「单眼失明」(eyeGone) 一并置真，否则回读会立刻被打回。
        /// 写回与保持（ApplyHolds）两条落点都走这里。
        /// </summary>
        private void EnsureEyesPair(Body body, Row row, bool wrote)
        {
            if (!wrote || body == null || row == null) return;
            if (!string.Equals(row.Key, "body.bothEyesGone", StringComparison.Ordinal)) return;

            FieldInfo eye = FieldOf(typeof(Body), "eyeGone");
            if (eye == null || eye.FieldType != typeof(bool) || (bool)eye.GetValue(body)) return;

            eye.SetValue(body, true);
            Row eyeRow;
            if (_rowsByKey.TryGetValue("body.eyeGone", out eyeRow) && eyeRow != null)
            {
                eyeRow.LiveBool = true;
                eyeRow.PendingBool = true;
                eyeRow.Dirty = false;
            }
        }

        private static FieldInfo FieldOf(Type type, string name)
        {
            string key = type.FullName + "::" + name;
            FieldInfo field;
            if (FieldCache.TryGetValue(key, out field)) return field;

            field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public);
            FieldCache[key] = field;
            return field;
        }

        private static BodyFieldRow[] TorsoTable(out string error)
        {
            error = null;
            BodyFieldRow[] table = BodyFields.Rows;
            if (table == null || table.Length == 0) error = "BodyFields.Rows 为空（表被改名？）";
            return table;
        }

        /// <summary>
        /// 21 个躯干字段的编辑器区间。默认值不在这里：它来自 BodyFields 表的 TargetValue（= Body::Heal 的 stfld 值）。
        /// 区间出处：
        ///   · brainHealth / strokeAmount / septicShock / fibrillationProgress / respiratoryRate / bloodOxygen /
        ///     hearingLoss / internalBleeding / traumaAmount / clawHealth / dirtyness = 0..100（游戏自己的 Mathf.Clamp）
        ///   · bloodVolume = 0..200（HandleCirculation 钳 -100..200；负血量无意义，下限取 0）
        ///   · bloodViscosity = -100..100（HandleCirculation IL_019c）
        ///   · bloodVesselSize = 0.85..1.15（HandleCirculation IL_0779）
        ///   · heartRate = 0..215（HandleCirculation IL_0793）
        ///   · bloodPressure = 0..300（Remap 60..110/140..200，阈值 20/78/145；上限给到 300 覆盖极端值）
        ///   · hemothorax / sicknessAmount / radiationSickness = 0..100（100 点即占满对应扣减系数）
        /// </summary>
        private static Spec SpecFor(string name)
        {
            switch (name)
            {
                case "brainHealth": return new Spec("le_brain_health", 0f, 100f, 1, 100f);
                case "bloodVolume": return new Spec("le_blood_volume", 0f, 200f, 1, 100f);
                case "bloodOxygen": return new Spec("le_blood_oxygen", 0f, 100f, 1, 100f);
                case "bloodPressure": return new Spec("le_blood_pressure", 0f, 300f, 0, 120f);
                case "heartRate": return new Spec("le_heart_rate", 0f, 215f, 0, 70f);
                case "bloodVesselSize": return new Spec("le_blood_vessel_size", 0.85f, 1.15f, 2, 1f);
                case "bloodViscosity": return new Spec("le_blood_viscosity", -100f, 100f, 1, 0f);
                case "respiratoryRate": return new Spec("le_respiratory_rate", 0f, 100f, 1, 100f);
                case "strokeAmount": return new Spec("le_stroke_amount", 0f, 100f, 1, 0f);
                case "hasPulmonaryEmbolism": return new Spec("le_pulmonary_embolism", 0f, 1f, 0, 0f);
                case "fibrillationProgress": return new Spec("le_fibrillation", 0f, 100f, 1, 0f);
                case "septicShock": return new Spec("le_septic_shock", 0f, 100f, 1, 0f);
                case "sicknessAmount": return new Spec("le_sickness", 0f, 100f, 1, 0f);
                case "radiationSickness": return new Spec("le_radiation_sickness", 0f, 100f, 1, 0f);
                case "internalBleeding": return new Spec("le_internal_bleeding", 0f, 100f, 1, 0f);
                case "hemothorax": return new Spec("le_hemothorax", 0f, 100f, 1, 0f);
                case "traumaAmount": return new Spec("le_trauma", 0f, 100f, 1, 0f);
                case "hearingLoss": return new Spec("le_hearing_loss", 0f, 100f, 1, 0f);
                case "clawHealth": return new Spec("le_claw_health", 0f, 100f, 1, 100f);
                case "disfigured": return new Spec("le_disfigured", 0f, 1f, 0, 0f);
                case "eyeGone": return new Spec("le_eye_gone", 0f, 1f, 0, 0f);
                case "bothEyesGone": return new Spec("le_both_eyes_gone", 0f, 1f, 0, 0f);
                default: return new Spec("le_" + name, 0f, 100f, 1, 0f);
            }
        }

        // ───────────────────────────── 读/写 ─────────────────────────────

        /// <summary>
        /// 「写回」过的行在窗口打开期间持续保持：Body::Update 每帧都会重算生命体征
        /// （AsmScan fld：21 个躯干字段全部被 HandleBody / HandleCirculation / HandlePeriodicChecks 写过），
        /// 所以一次性 SetValue 会被下一次模拟拉回去。这里先读后写：游戏值已经等于保持值就什么都不做，
        /// 既不会和模拟无谓地抢写，也能让玩家看到自己设的数值真的停在原处。关闭窗口 / 重置为默认 / 工具条动作都会解除。
        /// </summary>
        private void ApplyHolds()
        {
            if (_allRows.Count == 0) return;
            if (_holdFrame == Time.frameCount) return;   // 一帧多趟 OnGUI 只回写一次
            _holdFrame = Time.frameCount;

            Body body = SafeBody();
            if (body == null || !body.alive) return;

            for (int i = 0; i < _allRows.Count; i++)
            {
                Row row = _allRows[i];
                if (row == null || row.ReadOnly || !row.Hold || row.Locked) continue;   // 锁定行由 EnforceLocks 保持

                try
                {
                    if (row.IsBool)
                    {
                        if (row.ReadBool == null || row.WriteBool == null) continue;
                        if (row.ReadBool() == row.HoldBool) continue;
                        row.WriteBool(row.HoldBool);
                        row.LiveBool = row.HoldBool;
                        EnsureEyesPair(body, row, row.HoldBool);
                    }
                    else
                    {
                        if (row.ReadFloat == null || row.WriteFloat == null) continue;
                        if (Math.Abs(row.ReadFloat() - row.HoldFloat) < 1e-3f) continue;
                        row.WriteFloat(row.HoldFloat);
                        row.Live = row.HoldFloat;
                    }
                }
                catch (Exception exception)
                {
                    row.Hold = false;   // 字段消失/对象销毁：解除保持，别再每帧抛异常
                    PlayerLog.Once("LifeEditor.hold." + row.Key, exception);
                }
            }
        }

        private void ReleaseHolds()
        {
            for (int i = 0; i < _allRows.Count; i++)
            {
                Row row = _allRows[i];
                if (row != null) row.Hold = false;
            }
        }

        // ───────────────────────────── 锁定（跨窗口）─────────────────────────────

        /// <summary>
        /// 每帧保持锁定行（由 LifeEditor 模块的 OnUpdate 调用 —— 窗口关闭时不画 OnGUI，不能靠 Draw）。
        /// 只在游戏内且玩家存活时写（沿用 InGameNow / PlayerAlive 的 SafeBody 判据）；先读后写、一致就不写。
        /// 换局/读档导致 body 换了实例时先 EnsureRows 重建行，锁按 row.Key 恢复；
        /// 单行读/写抛异常（对象销毁、字段消失）→ 自动解除该锁；异常一律不冒泡到 ModuleManager
        /// （OnUpdate 抛一次异常会把整个模块判故障关掉）。
        /// </summary>
        internal void EnforceLocks()
        {
            if (_locks.Count == 0) return;

            try
            {
                Body body = SafeBody();
                if (body == null || !body.alive) return;   // 与 InGameNow()/PlayerAlive() 同一判据

                EnsureRows();

                for (int i = 0; i < _allRows.Count; i++)
                {
                    Row row = _allRows[i];
                    if (row == null || row.ReadOnly || !row.Locked) continue;

                    try
                    {
                        if (row.IsBool)
                        {
                            if (row.ReadBool == null || row.WriteBool == null) continue;
                            if (row.ReadBool() == row.LockBool) continue;
                            row.WriteBool(row.LockBool);
                            row.LiveBool = row.LockBool;
                            // 与 ApplyHolds 同一处写后处理（bothEyesGone → eyeGone）
                            EnsureEyesPair(body, row, row.LockBool);
                        }
                        else
                        {
                            if (row.ReadFloat == null || row.WriteFloat == null) continue;
                            if (Math.Abs(row.ReadFloat() - row.LockFloat) < 1e-3f) continue;
                            row.WriteFloat(row.LockFloat);
                            row.Live = row.LockFloat;
                        }
                    }
                    catch (Exception exception)
                    {
                        UnlockRow(row);   // 字段消失/对象销毁：自动解除，别再每帧抛异常
                        PlayerLog.Once("LifeEditor.lock." + row.Key, exception);
                    }
                }
            }
            catch (Exception exception)
            {
                PlayerLog.Once("LifeEditor.lock.enforce", exception);
            }
        }

        /// <summary>锁定/解锁一行。锁定 = 把当前 Pending 立即写回一次并记住；写入失败（死亡/无写入器）不创建锁。</summary>
        private void ToggleLock(Row row, string category)
        {
            if (row == null || row.ReadOnly) return;

            if (row.Locked)
            {
                string old = row.IsBool ? (row.LockBool ? "true" : "false") : Format(row, row.LockFloat);
                UnlockRow(row);
                PlayerLog.Info("LifeEditor: [" + category + "] 解除锁定 " + row.Key + "（原锁定值 " + old + "）；立即停止保持");
                return;
            }

            Op op = new Op();
            // 锁住的值 = 锁定那一刻该行的待写值（与 WriteRow 使用同一套钳制/取整，bool 就是 PendingBool）。
            float lockedFloat = row.IsBool ? 0f : ClampValue(row, row.Pending, op);
            bool lockedBool = row.IsBool && row.PendingBool;
            if (row.IsBool) row.PendingBool = lockedBool;
            else row.Pending = lockedFloat;   // 已钳制/取整：WriteRow 再钳制时是一次 no-op，计数不重复

            bool ok = WriteRow(row, op);
            if (!ok)
            {
                PlayerLog.Info("LifeEditor: [" + category + "] 锁定 " + row.Key + " 失败：写回未落地，未创建锁定");
                return;
            }

            row.LockFloat = lockedFloat;
            row.LockBool = lockedBool;
            row.Locked = true;
            // WriteRow 回读后会把 Pending 改成游戏回读值；锁定行的界面待写值以锁定值为准（Row.Read 同样如此）。
            if (row.IsBool) row.PendingBool = row.LockBool;
            else row.Pending = row.LockFloat;
            row.Hold = false;   // 锁优先于窗口内的「写回保持」：避免两套保持每帧互写
            if (string.Equals(_dragRow, row.Key, StringComparison.Ordinal))
            {
                _dragRow = null;
                _dragStartFrame = -1;
            }
            _locks[row.Key] = new LockState { IsBool = row.IsBool, Float = row.LockFloat, Bool = row.LockBool };

            string locked = row.IsBool ? (row.LockBool ? "true" : "false") : Format(row, row.LockFloat);
            PlayerLog.Info("LifeEditor: [" + category + "] 锁定 " + row.Key + " = " + locked +
                "（关闭窗口后仍由模块 OnUpdate 每帧保持，直到解除锁定或关闭模块）");
        }

        private void UnlockRow(Row row)
        {
            if (row == null) return;
            row.Locked = false;
            _locks.Remove(row.Key);
        }

        /// <summary>解除全部锁定（工具条「全部解锁」/ 模块 OnDisable）。返回解除的锁定数量；只清锁定，不动 Hold。</summary>
        internal int ReleaseAllLocks()
        {
            int count = _locks.Count;
            _locks.Clear();
            for (int i = 0; i < _allRows.Count; i++)
            {
                Row row = _allRows[i];
                if (row != null) row.Locked = false;
            }
            return count;
        }

        /// <summary>
        /// EnsureRows 重建行之后按 row.Key 恢复锁定（关闭/重开窗口、换局、读档都会重建 Row 实例）。
        /// 新表里没有的 key（行消失/字段被移除）自动解除；行类型变了也解除。
        /// </summary>
        private void RestoreLocks()
        {
            if (_locks.Count == 0) return;

            for (int i = 0; i < _allRows.Count; i++)
            {
                Row row = _allRows[i];
                if (row == null || row.ReadOnly) continue;

                LockState state;
                if (!_locks.TryGetValue(row.Key, out state)) continue;
                if (state.IsBool != row.IsBool)
                {
                    _locks.Remove(row.Key);
                    continue;
                }

                row.Locked = true;
                row.LockFloat = state.Float;
                row.LockBool = state.Bool;
                row.Dirty = false;
                if (row.IsBool) row.PendingBool = state.Bool;
                else row.Pending = state.Float;
            }

            _staleLocks.Clear();
            foreach (KeyValuePair<string, LockState> pair in _locks)
            {
                Row row;
                if (!_rowsByKey.TryGetValue(pair.Key, out row) || row == null || row.ReadOnly) _staleLocks.Add(pair.Key);
            }
            for (int i = 0; i < _staleLocks.Count; i++)
            {
                Row row;
                _rowsByKey.TryGetValue(_staleLocks[i], out row);
                if (row != null) row.Locked = false;
                _locks.Remove(_staleLocks[i]);
                PlayerLog.Info("LifeEditor: 行 " + _staleLocks[i] + " 已消失，自动解除锁定");
            }
            _staleLocks.Clear();
        }

        private void RefreshValues(bool force)
        {
            if (!force && !AutoRefresh) return;
            if (!force && Time.unscaledTime - _lastRefresh < RefreshInterval) return;
            _lastRefresh = Time.unscaledTime;

            for (int i = 0; i < _allRows.Count; i++)
            {
                Row row = _allRows[i];
                try { row.Read(); }
                catch (Exception exception) { PlayerLog.Once("LifeEditor.read." + row.Key, exception); }
            }
        }

        private float _lastRefresh;

        private static Body SafeBody()
        {
            try
            {
                Body body = PlayerUtil.PlayerBody;
                return body != null && PlayerUtil.IsPlayer(body) ? body : null;
            }
            catch (Exception exception)
            {
                PlayerLog.Once("LifeEditor.body", exception);
                return null;
            }
        }

        private static bool InGameNow()
        {
            return SafeBody() != null;
        }

        private static bool PlayerAlive()
        {
            Body body = SafeBody();
            return body != null && body.alive;
        }

        /// <summary>单行「写回」：钳制 → 写 → 汇总一条日志。</summary>
        private void WriteRowWithLog(Row row, string category)
        {
            if (row == null || row.ReadOnly) return;

            Op op = new Op();
            bool ok = WriteRow(row, op);

            string value = row.IsBool
                ? (row.PendingBool ? "true" : "false")
                : row.Pending.ToString("F" + Mathf.Max(0, row.Decimals), CultureInfo.InvariantCulture);

            if (ok)
            {
                // 锁定行由 EnforceLocks 跨窗口保持；窗口内的 Hold 不叠加，避免两套保持互写。
                row.Hold = !row.Locked;
                row.HoldFloat = row.Pending;
                row.HoldBool = row.PendingBool;
            }

            PlayerLog.Info("LifeEditor: [" + category + "] 写回 " + row.Key + " = " + value +
                "（写入 " + op.Written + " 项，钳制 " + op.Clamped + " 项，跳过 " + op.Skipped + " 项）" +
                (ok ? (row.Locked ? "；该行已锁定，由锁定持续保持" : "；窗口打开期间保持该值（关闭窗口 / 重置为默认 / 工具条动作解除）")
                    : "；写入未落地，详见上面的诊断行"));
        }

        /// <summary>真正落地一行；返回是否写入成功。所有失败都只记一次、从不抛给调用方。</summary>
        private bool WriteRow(Row row, Op op)
        {
            if (row == null)
            {
                if (op != null) op.Skipped++;
                return false;
            }

            // 一次性诊断：证明「点了写回」真的进到了这里，并留下当时的待写值/游戏读数。
            Probe("try." + row.Key, "write " + row.Key + " 尝试：待写=" + Describe(row) +
                "，游戏当前=" + DescribeLive(row) + (row.ReadOnly ? "（只读行，不会写）" : string.Empty));

            if (row.ReadOnly)
            {
                if (op != null) op.Skipped++;
                return false;
            }

            Body body = SafeBody();
            if (body == null)
            {
                Probe("fail.nogame." + row.Key, "write " + row.Key + " 失败：未进入游戏（PlayerCamera.main/body 为空）");
                if (op != null) op.Skipped++;
                return false;
            }

            if (!body.alive)
            {
                Probe("fail.dead." + row.Key, "write " + row.Key + " 失败：玩家已死亡（Body::alive=false，写脑健康会把尸体翻回活着）");
                if (op != null) op.Skipped++;
                return false;
            }

            if (row.IsBool)
            {
                if (row.WriteBool == null)
                {
                    Probe("fail.nobinder." + row.Key,
                        "write " + row.Key + " 失败：没有绑定的写入器（字段解析失败？见上面的「不存在/类型不符」日志）");
                    if (op != null) op.Skipped++;
                    return false;
                }

                try
                {
                    bool wrote = row.PendingBool;
                    row.WriteBool(wrote);
                    EnsureEyesPair(body, row, wrote);
                    bool readback = ReadBackBool(row, wrote);
                    row.LiveBool = readback;
                    row.PendingBool = readback;
                    row.Dirty = false;
                    row.FlashUntil = Time.unscaledTime + 0.8f;
                    if (op != null) op.Written++;
                    Probe("ok." + row.Key, "write " + row.Key + " 成功：写入 " + (wrote ? "true" : "false") +
                        "，游戏回读 " + (readback ? "true" : "false") +
                        (readback != wrote ? "（回读不一致）" : string.Empty));
                    return true;
                }
                catch (Exception exception)
                {
                    PlayerLog.Once("LifeEditor.write." + row.Key, exception);
                    Probe("fail.ex." + row.Key, "write " + row.Key + " 失败：反射写入抛异常 " + exception.GetType().Name + "（详见日志）");
                    if (op != null) op.Skipped++;
                    return false;
                }
            }

            if (row.WriteFloat == null)
            {
                Probe("fail.nobinder." + row.Key,
                    "write " + row.Key + " 失败：没有绑定的写入器（字段解析失败？见上面的「不存在/类型不符」日志）");
                if (op != null) op.Skipped++;
                return false;
            }

            float value = ClampValue(row, row.Pending, op);
            try
            {
                row.WriteFloat(value);
                float readback = ReadBackFloat(row, value);
                row.Pending = readback;
                row.Live = readback;
                row.Dirty = false;
                row.FlashUntil = Time.unscaledTime + 0.8f;
                if (op != null) op.Written++;
                Probe("ok." + row.Key, "write " + row.Key + " 成功：写入 " + Format(row, value) +
                    "，游戏回读 " + Format(row, readback) +
                    (Math.Abs(readback - value) > 1e-3f ? "（回读不一致：该字段可能每帧被游戏重算）" : string.Empty));
                return true;
            }
            catch (Exception exception)
            {
                PlayerLog.Once("LifeEditor.write." + row.Key, exception);
                Probe("fail.ex." + row.Key, "write " + row.Key + " 失败：反射写入抛异常 " + exception.GetType().Name + "（详见日志）");
                if (op != null) op.Skipped++;
                return false;
            }
        }

        /// <summary>关键路径一次性诊断：每个 key 只写一条，既不刷屏，又能证明走到哪一步。</summary>
        private void Probe(string key, string message)
        {
            if (!_probeLogged.Add(key)) return;
            PlayerLog.Info("LifeEditor: " + message);
        }

        private static string Describe(Row row)
        {
            return row.IsBool ? (row.PendingBool ? "true" : "false") : Format(row, row.Pending);
        }

        private static string DescribeLive(Row row)
        {
            try
            {
                if (row.IsBool) return row.ReadBool == null ? "?" : (row.ReadBool() ? "true" : "false");
                return row.ReadFloat == null ? "?" : Format(row, row.ReadFloat());
            }
            catch (Exception exception)
            {
                PlayerLog.Once("LifeEditor.read." + row.Key, exception);
                return "读取失败";
            }
        }

        private static string Format(Row row, float value)
        {
            return value.ToString("F" + Mathf.Max(0, row.Decimals), CultureInfo.InvariantCulture) + (row.Suffix ?? string.Empty);
        }

        private static float ReadBackFloat(Row row, float fallback)
        {
            try { return row.ReadFloat == null ? fallback : row.ReadFloat(); }
            catch (Exception exception)
            {
                PlayerLog.Once("LifeEditor.read." + row.Key, exception);
                return fallback;
            }
        }

        private static bool ReadBackBool(Row row, bool fallback)
        {
            try { return row.ReadBool == null ? fallback : row.ReadBool(); }
            catch (Exception exception)
            {
                PlayerLog.Once("LifeEditor.read." + row.Key, exception);
                return fallback;
            }
        }

        private float ClampValue(Row row, float raw, Op op)
        {
            float min = row.Min;
            float max = Mathf.Max(min, row.MaxValue);
            float clamped = Mathf.Clamp(raw, min, max);
            bool hit = Math.Abs(clamped - raw) > 1e-4f;

            float value = Mathf.Clamp(Round(row, clamped), min, max);
            if (!hit) return value;

            if (op != null) op.Clamped++;
            LogClamp(row, raw, value, min, max);
            return value;
        }

        /// <summary>越界日志每个字段只记一次（同 PlayerLog.Once 的语义，但这里成功路径也要留痕）。</summary>
        private void LogClamp(Row row, float raw, float value, float min, float max)
        {
            if (!_clampLogged.Add(row.Key)) return;
            PlayerLog.Info("LifeEditor: " + row.Key + " 越界 " + raw.ToString("F2", CultureInfo.InvariantCulture) +
                " 已钳制到 " + value.ToString("F" + Mathf.Max(0, row.Decimals), CultureInfo.InvariantCulture) +
                "（允许 " + min.ToString("F2", CultureInfo.InvariantCulture) + " – " + max.ToString("F2", CultureInfo.InvariantCulture) + "）");
        }

        // ───────────────────────────── 工具条动作 ─────────────────────────────

        private bool EnsureWritable(string action)
        {
            Body body = SafeBody();
            if (body == null)
            {
                PlayerLog.Info("LifeEditor: [" + action + "] 未进入游戏，未写入任何字段");
                return false;
            }

            if (!body.alive)
            {
                PlayerLog.Info("LifeEditor: [" + action + "] 玩家已死亡，未写入任何字段（写入脑健康会把尸体判定翻回活着）");
                return false;
            }

            return true;
        }

        /// <summary>全部治疗：四肢走游戏自己的 Limb::Heal（+ Immortal 补的 bandageSlowAmount），躯干走 BodyFields.Apply。</summary>
        private void HealAll()
        {
            Probe("action.heal_all", "工具条「全部治疗」已触发");
            if (!EnsureWritable("全部治疗")) return;

            Body body = SafeBody();
            if (body == null) return;

            int limbs = 0;
            try
            {
                Limb[] all = body.limbs;
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        Limb limb = all[i];
                        if (limb == null) continue;
                        limb.Heal();
                        limb.bandageSlowAmount = 0f;
                        if (limb.dismembered) limb.Reattach();
                        limbs++;
                    }
                }
            }
            catch (Exception exception)
            {
                PlayerLog.Once("LifeEditor.heal.limbs", exception);
            }

            BodyFieldReport report = default;
            try { report = BodyFields.Apply(body); }
            catch (Exception exception) { PlayerLog.Once("LifeEditor.heal.torso", exception); }

            AfterBulkWrite();
            PlayerLog.Info("LifeEditor: [全部治疗] 四肢 " + limbs + " 个（Limb::Heal + bandageSlowAmount=0 + 断肢再接）；躯干写入 " +
                report.Written + "/" + report.Declared +
                (report.Skipped == 0 ? "" : "（跳过 " + report.Skipped + "：" + report.SkippedNames + "）"));
        }

        /// <summary>满血：只补生命池（四肢肌肉/皮肤、脑、血容量、血氧、爪），不碰感染/出血/辐射。</summary>
        private void FullHealth()
        {
            Probe("action.full_health", "工具条「满血」已触发");
            if (!EnsureWritable("满血")) return;

            Op op = new Op();
            SetByField("brainHealth", 100f, op, null);
            SetByField("bloodVolume", 100f, op, null);
            SetByField("bloodOxygen", 100f, op, null);
            SetByField("clawHealth", 100f, op, null);
            SetByField("muscleHealth", 100f, op, "limb.");
            SetByField("skinHealth", 100f, op, "limb.");

            AfterBulkWrite();
            PlayerLog.Info("LifeEditor: [满血] 写入 " + op.Written + " 项，钳制 " + op.Clamped + " 项，跳过 " + op.Skipped + " 项");
        }

        /// <summary>清空负面：出血/血气胸/疾病/辐射病归零，四肢感染与出血与疼痛归零、infected=false，体温回 37。</summary>
        private void ClearNegative()
        {
            Probe("action.clear_negative", "工具条「清空负面」已触发");
            if (!EnsureWritable("清空负面")) return;

            Op op = new Op();
            SetByField("internalBleeding", 0f, op, null);
            SetByField("hemothorax", 0f, op, null);
            SetByField("sicknessAmount", 0f, op, null);
            SetByField("radiationSickness", 0f, op, null);
            SetByField("temperature", 37f, op, null);
            SetByField("infectionAmount", 0f, op, "limb.");
            SetByField("bleedAmount", 0f, op, "limb.");
            SetByField("pain", 0f, op, "limb.");
            SetBoolByField("infected", false, op, "limb.");

            AfterBulkWrite();
            PlayerLog.Info("LifeEditor: [清空负面] 写入 " + op.Written + " 项，钳制 " + op.Clamped + " 项，跳过 " + op.Skipped +
                " 项；心情未改动");
        }

        /// <summary>重置为默认：只把待写值恢复成默认值（躯干 = BodyFields 表值、肢体 = 100/0、技能 = BaseSkills），不写回。</summary>
        private void ResetDefaults()
        {
            Probe("action.reset_defaults", "工具条「重置为默认」已触发（只改待写值，不写回）");
            ReleaseHolds();
            int count = 0;
            string previous = _dragRow;
            _dragRow = null;

            for (int i = 0; i < _allRows.Count; i++)
            {
                Row row = _allRows[i];
                if (row == null || row.ReadOnly || row.Locked) continue;   // 锁定行保持锁定值，不重置待写值

                if (row.IsBool)
                {
                    row.PendingBool = row.DefaultBool;
                    row.Dirty = row.PendingBool != row.LiveBool;
                }
                else
                {
                    row.Pending = row.DefaultFloat;
                    row.Dirty = Math.Abs(row.Pending - row.Live) > 1e-4f;
                }

                count++;
            }

            _dragRow = previous;
            PlayerLog.Info("LifeEditor: [重置为默认] " + count + " 行的待写值已恢复为默认，未写回（点各行「写回」或「全部治疗」才会落地）");
        }

        private void SetByField(string fieldName, float value, Op op, string keyPrefix)
        {
            for (int i = 0; i < _allRows.Count; i++)
            {
                Row row = _allRows[i];
                if (row == null || row.IsBool || row.ReadOnly) continue;
                if (!string.Equals(row.FieldName, fieldName, StringComparison.Ordinal)) continue;
                if (keyPrefix != null && !row.Key.StartsWith(keyPrefix, StringComparison.Ordinal)) continue;

                row.Pending = value;
                row.Dirty = true;
                WriteRow(row, op);
            }
        }

        private void SetBoolByField(string fieldName, bool value, Op op, string keyPrefix)
        {
            for (int i = 0; i < _allRows.Count; i++)
            {
                Row row = _allRows[i];
                if (row == null || !row.IsBool || row.ReadOnly) continue;
                if (!string.Equals(row.FieldName, fieldName, StringComparison.Ordinal)) continue;
                if (keyPrefix != null && !row.Key.StartsWith(keyPrefix, StringComparison.Ordinal)) continue;

                row.PendingBool = value;
                row.Dirty = true;
                WriteRow(row, op);
            }
        }

        /// <summary>工具条动作改了身体：立刻重读一遍并把未写回的行也刷新掉（动作本身就是全局覆盖）。</summary>
        private void AfterBulkWrite()
        {
            ReleaseHolds();          // 工具条是全局覆盖：旧的单行保持值一并作废
            for (int i = 0; i < _allRows.Count; i++)
            {
                Row row = _allRows[i];
                if (row == null) continue;
                row.Dirty = false;
                try { row.Read(); }
                catch (Exception exception) { PlayerLog.Once("LifeEditor.read." + row.Key, exception); }
            }
            _lastRefresh = Time.unscaledTime;
        }

        // ───────────────────────────── 输入 ─────────────────────────────

        /// <summary>ClickGUI 画在本层之上：它可见时窗口只显示、不接输入，避免同一次点击被两层各吃一遍。</summary>
        private static bool GuiVisible()
        {
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            return gui != null && gui.Visible;
        }

        /// <summary>
        /// 命中判定：area 与 point 必须来自<b>同一个坐标系</b>（内容组内就都用组内坐标，内容组外就都用屏幕坐标）。
        /// 上一版在行内按钮上把 point 又减了一次按钮原点，Contains 永远为假 —— 整个「写回」按钮点不动。
        /// </summary>
        private bool Clicked(Rect area, Vector2 point)
        {
            if (GuiVisible()) return false;
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return false;
            if (!area.Contains(point)) return false;
            if (_clickFrame == Time.frameCount) return false;
            _clickFrame = Time.frameCount;
            e.Use();
            return true;
        }

        /// <summary>整块按钮：area 与 point 必须同一坐标系（见 Clicked 的说明）。</summary>
        private bool Button(Rect area, string label, Vector2 point)
        {
            bool hot = area.Contains(point);
            GD.Fill(area, Theme.WithAlpha(hot ? Theme.Accent : Color.black, hot ? 0.55f : 0.45f));
            GD.Border(area, hot ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            GD.Text(area, label, GuiStyles.Center, Theme.Text);
            return Clicked(area, point);
        }

        private static void Dim(Rect area, string label)
        {
            GD.Fill(area, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.3f), Theme.OutlineWidth);
            GD.Text(area, label, GuiStyles.Center, Theme.WithAlpha(Theme.TextDim, 0.6f));
        }

        /// <summary>标题栏拖动；位置记在 _x/_y（关闭再打开仍在原处）。</summary>
        private void HandleDrag(Rect title)
        {
            if (GuiVisible()) return;
            Event e = Event.current;
            if (e == null) return;

            if (_dragging)
            {
                // 续拖 / 松手不认 MouseDrag / MouseUp 事件（理由见字段 _dragStartFrame 的注释）：
                // 按住与否看 Input，位置取本趟的 _mouse（已由 Input.mousePosition 刷新）。
                if (e.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _dragging = false;
                    _dragStartFrame = -1;
                    return;
                }

                _x = _mouse.x - _grab.x;
                _y = _mouse.y - _grab.y;
                ClampPosition();
                if (e.type == EventType.MouseDrag || e.type == EventType.MouseDown) e.Use();
                return;
            }

            if (e.type != EventType.MouseDown || e.button != 0) return;
            if (!title.Contains(_mouse)) return;
            if (_clickFrame == Time.frameCount) return;

            _clickFrame = Time.frameCount;
            _dragging = true;
            _dragStartFrame = Time.frameCount;
            _grab = _mouse - new Vector2(_x, _y);
            e.Use();
        }

        private void ClampPosition()
        {
            float width = WidthBase * Theme.Scale;
            float height = PanelHeight();
            _x = Mathf.Clamp(_x, 0f, Mathf.Max(0f, Screen.width - width));
            _y = Mathf.Clamp(_y, 0f, Mathf.Max(0f, Screen.height - height));
        }

        /// <summary>滚轮 + Esc。Esc 在 ClickGUI 可见时让开（它自己会关 GUI），一次按键只关一层。</summary>
        private void HandleKeys()
        {
            if (GuiVisible()) return;
            Event e = Event.current;
            Rect content = new Rect(_x, _y + Theme.TitleBarHeight, WidthBase * Theme.Scale, PanelHeight() - Theme.TitleBarHeight);
            if (e != null && e.type == EventType.ScrollWheel && content.Contains(_mouse) && _wheelFrame != Time.frameCount)
            {
                _wheelFrame = Time.frameCount;
                int dir = e.delta.y > 0f ? -1 : 1;
                if (ClickGuiManager.ScrollInverted) dir = -dir;
                _scroll = Mathf.Clamp(_scroll + dir * Theme.RowHeight * 2f, 0f,
                    Mathf.Max(0f, _contentHeight - content.height));
                e.Use();
            }

            if (_escFrame == Time.frameCount) return;

            if (!Input.GetKeyDown(KeyCode.Escape)) return;

            _escFrame = Time.frameCount;
            Close();
        }

        // ───────────────────────────── 日志 ─────────────────────────────

        private void WarnOnce(string key, string message)
        {
            if (!_warned.Add(key)) return;
            PlayerLog.Info("LifeEditor: " + message);
        }

        private static readonly HashSet<string> Warned = new HashSet<string>(StringComparer.Ordinal);

        private static void WarnOnceStatic(string key, string message)
        {
            if (!Warned.Add(key)) return;
            PlayerLog.Info("LifeEditor: " + message);
        }

        private static void LogOnce(Exception exception)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            PlayerLog.Once("LifeEditor.window", exception);
        }
    }
}
