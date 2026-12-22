using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using Live.Core;
using Live.GUI.Hud;
using Live.Utils;
using UnityEngine;
using GD = Live.GUI.Draw;
using UGUI = UnityEngine.GUI;

namespace Live.GUI
{
    /// <summary>选择器列表的一行：Id 是给生成入口的东西，Display 是玩家看到的文本。</summary>
    internal sealed class PickerEntry
    {
        internal string Id;
        internal string Display;
    }

    /// <summary>已添加列表的一行（耐久与数量都由数据源在 Add 时定下来，窗口只负责显示与删除）。</summary>
    internal sealed class PickerPick
    {
        internal string Id;
        internal string Display;
        internal int Durability = 100;
        internal int Count = 1;
    }

    /// <summary>
    /// 选择器的可选能力（生成型数据源不实现 = 全默认，因此刷物品/刷生物/大扫除一字不用改）：
    ///   · 名单型数据源把「已添加列表」当成编辑对象（EditsList = true，默认）；
    ///   · 单选型数据源（搜索的「分类 → 物品」回填关键词）点了就走：不要已添加列表与「删除」，
    ///     「添加」成功后立刻关窗。
    /// </summary>
    internal interface IPickerOptions
    {
        /// <summary>false = 不画「已添加列表」与「删除」，明细区吃掉这块空间。</summary>
        bool EditsList { get; }

        /// <summary>true = 「添加」成功后立刻关窗（单选型数据源）。</summary>
        bool ClosesOnAdd { get; }

        /// <summary>「添加」按钮文字（null/空 = 用 picker_add）。</summary>
        string AddText { get; }
    }

    /// <summary>分类行的一项：Id 落盘（picker.&lt;id&gt;.category），Display 是玩家看到的文本。</summary>
    internal sealed class PickerCategory
    {
        internal string Id;
        internal string Display;
    }

    /// <summary>
    /// 选择器窗口的数据源：窗口不认物品 / 生物，只认这五个动作。
    ///
    /// 契约约定（窗口只说这几句话，其余一概不管）：
    ///   · Title / SupportsDurability 决定标题条与中栏是否出现耐久滑条；
    ///   · Revision 是数据源的 O(1) 版本号（建库完成 / 换语言会变），窗口只在它变化时重新拉列表，
    ///     否则每帧 400 次字符串比较就是白烧；
    ///   · Search 自己负责「不区分大小写 + 空搜索=全部 + 上限 400」，窗口还会再兜一次上限；
    ///   · Details 返回原始文本行（可含 \n），窗口负责折行与内部滚动；
    ///   · Picks 由数据源持有（数量/耐久属于它），窗口只按序号 Remove；
    ///   · Confirm(target) 的 target 为 null 表示「默认位置」，非 null 是鼠标世界坐标。
    ///   返回空串表示成功，否则是给玩家看的一句话（窗口原样弹 toast）。
    /// </summary>
    internal interface IPickerSource
    {
        string Title { get; }
        int Revision { get; }

        /// <summary>耐久滑条（0-100）是否出现：只有物品有耐久。</summary>
        bool SupportsDurability { get; }

        /// <summary>数量行（1-10）是否出现：生成型数据源要，名单型数据源（大扫除）不要。</summary>
        bool SupportsCount { get; }

        /// <summary>数量行的默认值（来自模块设置项；窗口打开时取一次，玩家在窗口里可改）。</summary>
        int DefaultCount { get; }

        /// <summary>「到指针 / 放置模式」是否出现：只有能就地生成的数据源需要。</summary>
        bool SupportsPlacement { get; }

        /// <summary>「确认」按钮的文字（生成型 = 确认，名单型 = 完成）。</summary>
        string ConfirmText { get; }

        /// <summary>
        /// 分类筛选的选项（null 或空 = 数据源没有分类，窗口不画分类行）。
        /// 「全部」由窗口自己加在最前面（Id 为 null），数据源只报真实分类。
        /// </summary>
        IReadOnlyList<PickerCategory> Categories { get; }

        /// <summary>搜索 + 分类过滤（category 为 null/空 = 全部）；两者可叠加。</summary>
        void Search(string query, string category, List<PickerEntry> results);
        string[] Details(string id);
        IReadOnlyList<PickerPick> Picks { get; }
        /// <summary>加一行：count 是窗口里的数量（1-10），durability 是窗口里的耐久百分比。</summary>
        string Add(string id, int durability, int count);
        void Remove(int index);
        string Confirm(Vector2? target);
    }

    /// <summary>
    /// 可复用的「选择器窗口」（刷物品 / 刷生物共用一份实现，两个实例各用各的配置段）。
    ///
    /// 为什么是 HUD 元素而不是 ClickGUI 窗口：输入闩只有一条既有通路（DebugPanel / PathNav 同款）——
    /// Open() 置 HudLayer.WantsInput、Close() 复位，Plugin.SyncInputLock 随即把它与 ClickGUI.Visible
    /// 一起汇进 GameInputBlocker.Blocked。不新建闩、不改 ClickGuiManager / Plugin.cs。
    /// 打开时会收起 ClickGUI（按钮本来就在它的设置弹层里），否则窗口画在它下面、点击也被它先吃掉。
    ///
    /// 绘制只用 Draw/Fit/TextScrolled/Measure + GuiStyles + Theme（尺寸全部由 Theme.Scale 派生）。
    /// 几何先算一遍成 Rects，绘制与命中判定共用同一份，缩放/拖拽当帧即生效。
    /// 位置与尺寸落 GUI 配置（LiveGUI 段的 picker.&lt;窗口 id&gt;.*，与 ClickGuiManager 用同一个 ConfigFile）。
    ///
    /// 异常：Draw 内任何异常都走 Close()（幂等）并只记一条日志 —— 面板出错不允许把输入闩留在 true。
    /// </summary>
    internal sealed class PickerWindow : IHudElement
    {
        /// <summary>窗口宽/高的基准（逻辑像素 × Theme.Scale）；落盘的是基准值，换缩放后整体同比缩放。</summary>
        private const float WidthBase = 620f;
        private const float HeightBase = 400f;
        private const float MinWidthBase = 420f;
        private const float MinHeightBase = 240f;

        /// <summary>左栏占内容宽度的比例（用户手绘稿：约 52%）。</summary>
        private const float LeftRatio = 0.52f;

        /// <summary>条目上限：搜索再宽也不许画出 400 行以上，否则滚轮/命中判定都会卡。</summary>
        private const int MaxEntries = 400;

        /// <summary>数量行的取值范围（与模块设置项的 1-10 一致）。</summary>
        private const int MaxCount = 10;

        /// <summary>明细折行后的最大行数（防一条超长描述把缓存撑爆）。</summary>
        private const int MaxDetailLines = 96;

        private const string Section = "LiveGUI";

        private readonly string _id;
        private readonly IPickerSource _source;
        private readonly List<PickerEntry> _filtered = new List<PickerEntry>();
        private readonly List<string> _detailLines = new List<string>();

        // ── 持久化（与 ClickGuiManager 共用同一个 ConfigFile，段名同 LiveGUI）──
        private ConfigFile _config;
        private ConfigEntry<float> _xEntry;
        private ConfigEntry<float> _yEntry;
        private ConfigEntry<float> _widthEntry;
        private ConfigEntry<float> _heightEntry;
        private ConfigEntry<string> _categoryEntry;
        private bool _dirty;

        private bool _open;
        private float _x;
        private float _y;
        private float _widthBase = WidthBase;
        private float _heightBase = HeightBase;

        // ── 交互状态 ──
        private Vector2 _mouse;
        private int _clickFrame = -1;
        private int _keyFrame = -1;
        private bool _dragging;
        private Vector2 _grab;
        private bool _resizing;
        private Vector2 _resizeBase;
        private Vector2 _resizeStart;
        private bool _dragDurability;
        private bool _closeGuiPending;
        private bool _errorLogged;

        // ── 选择状态 ──
        private string _query = string.Empty;
        private bool _searchFocus;
        private bool _searchFocusPending;      // 进入搜索编辑后首趟把 IMGUI 键盘焦点交给 TextField
        private string _builtQuery;

        /// <summary>当前分类（null = 全部）；落盘到 picker.&lt;窗口 id&gt;.category。</summary>
        private string _categoryId;
        private string _builtCategory;
        private int _builtRevision = int.MinValue;
        private string _selectedId;
        private int _listScroll;
        private int _detailScroll;
        private int _addedScroll;
        private int _pickIndex = -1;

        private float _durability = 100f;
        private string _durabilityText = "100";
        private bool _durabilityFocus;
        private bool _durabilityFocusPending;  // 进入耐久数字编辑后首趟把 IMGUI 键盘焦点交给 TextField

        /// <summary>数量（1..MaxCount）：窗口自己的值，打开时取数据源的 DefaultCount，确认/放置按它生成。</summary>
        private int _count = 1;
        private bool _dragCount;

        /// <summary>单选型数据源的能力位（每帧由 IPickerOptions 刷新，缺省 = 名单型）。</summary>
        private bool _closesOnAdd;
        private string _addText;

        // ── 滚动条拖拽（三个列表各一条：0 = 条目，1 = 明细，2 = 已添加）──
        private const int ScrollNone = -1;
        private int _dragScroll = ScrollNone;
        private float _dragScrollGrab;

        // 拖拽（窗口 / 缩放 / 滑条 / 滚动条）开始的那一帧：同帧内不判「已松手」，保护极快的点按。
        // 续拖不押在 EventType.MouseDrag / MouseUp 上（本游戏里这两个事件不可靠，见 SettingsPopup.Slider）：
        // 每个 OnGUI 趟用 Input.GetMouseButton(0) 判断是否还按着、用 Pointer()（Input.mousePosition 换算）
        // 取当前指针位置，松手（MouseUp 事件或轮询到已松开）时收尾。同一时刻只会有一个拖拽在进行。
        private int _dragStartFrame = -1;

        /// <summary>
        /// 放置模式：点「到指针」进入 —— 窗口整体半透明，下一次落在窗口外的左键点击就地在鼠标世界坐标生成，
        /// 不必再按「确认」。右键 / Esc 退出；已添加列表为空时自动退出（见 Place）。
        /// </summary>
        private bool _placing;

        /// <summary>放置模式的整体不透明度（乘在窗口所有颜色上；幽灵预览不乘，保持可读）。</summary>
        private const float PlaceAlpha = 0.45f;

        // ── 分类行（每次几何计算重建：条目 ≤ 二十几个，重算比缓存失效更便宜）──
        private readonly List<Rect> _chipRects = new List<Rect>();
        private readonly List<string> _chipIds = new List<string>();
        private readonly List<string> _chipLabels = new List<string>();



        private string _detailId;
        private float _detailWidth = -1f;
        private L.Lang _detailLanguage = L.Lang.Chinese;

        private sealed class Rects
        {
            internal Rect Bounds;
            internal Rect Title;
            internal Rect Close;
            internal Rect Search;
            internal Rect List;
            internal Rect Hint;
            internal Rect Details;
            internal Rect CountLabel;
            internal Rect CountTrack;
            internal Rect CountValue;
            internal Rect DurabilityLabel;
            internal Rect DurabilityTrack;
            internal Rect DurabilityField;
            internal Rect DurabilityValue;
            internal Rect Add;
            internal Rect Added;
            internal Rect Delete;
            internal Rect ToCursor;
            internal Rect Confirm;
            internal bool HasDurability;
            internal bool HasCount;
            internal bool HasPlacement;
            internal bool EditsList;
        }

        internal PickerWindow(string id, IPickerSource source)
        {
            _id = string.IsNullOrEmpty(id) ? "Picker" : id;
            _source = source;
            BindConfig();
        }

        internal bool IsOpen => _open;

        // ───────────────────────── 生命周期 ─────────────────────────

        internal void Toggle()
        {
            if (_open) Close();
            else Open();
        }

        /// <summary>
        /// 打开：没有世界就不开（Confirm 本来也生成不出来，开着只会把输入闩挂在一个没用的面板上）。
        /// 置 WantsInput 后由 Plugin.SyncInputLock 在下一拍把游戏输入阻断。
        /// </summary>
        internal void Open()
        {
            if (_open) return;

            if (!HudLayer.InGame)
            {
                Notifications.Show(L.K("spawnitem_not_in_game"), false);
                return;
            }

            try
            {
                _open = true;
                _query = string.Empty;
                _searchFocus = false;
                _searchFocusPending = false;
                _durabilityFocus = false;
                _durabilityFocusPending = false;
                _builtQuery = null;
                _builtRevision = int.MinValue;
                _listScroll = 0;
                _detailScroll = 0;
                _addedScroll = 0;
                _pickIndex = -1;
                _placing = false;
                _dragScroll = ScrollNone;
                _dragStartFrame = -1;
                _dragCount = false;
                _count = DefaultCount();
                _dragging = false;
                _resizing = false;
                _dragDurability = false;
                _detailId = null;
                _detailWidth = -1f;
                _filtered.Clear();
                _detailLines.Clear();

                HudLayer.Register(this);
                HudLayer.RequestInput(this);

                // 按钮就在 ClickGUI 里：收起它才知道窗口画在哪。实际收起发生在下一帧 HUD 绘制时。
                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                _closeGuiPending = gui != null && gui.Visible;
            }
            catch (Exception exception)
            {
                Close();
                LogOnce(exception);
            }
        }

        /// <summary>关闭并复位输入闩；重复调用无副作用（✕ / Esc / 模块禁用 / 绘制异常都走这里）。</summary>
        internal void Close()
        {
            bool wasOpen = _open;
            _open = false;
            _dragging = false;
            _resizing = false;
            _dragDurability = false;
            _dragCount = false;
            _dragScroll = ScrollNone;
            _dragStartFrame = -1;
            _placing = false;
            _searchFocus = false;
            _searchFocusPending = false;
            _durabilityFocus = false;
            _durabilityFocusPending = false;
            _closeGuiPending = false;
            ImeTextInput.Release();

            HudLayer.Unregister(this);
            HudLayer.ReleaseInput(this);

            if (wasOpen) SaveConfig();
        }

        /// <summary>把选中项挪到某个 id（模块打开面板时用旧配置里的 category/item 当初始选中）。</summary>
        internal void Select(string id)
        {
            _selectedId = string.IsNullOrEmpty(id) ? null : id;
            _listScroll = 0;
            _detailId = null;
        }

        public bool Visible => _open;

        public void Draw()
        {
            if (!_open) return;

            Event e = Event.current;
            if (e == null || e.type == EventType.Layout) return;

            try
            {
                // ClickGUI 被重新打开（例如玩家按了开关键）就让它接管：两层叠加时先画的这层会截走点击，
                // 看起来「点不到自己」。收起本窗口，输入闩由 ClickGUI.Visible 继续维持。
                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                if (gui != null && gui.Visible && !_closeGuiPending)
                {
                    Close();
                    return;
                }

                if (_closeGuiPending) HideClickGui();

                // 世界没了（死亡回菜单 / 重新生成）：先放闩再走，绝不留一个不可见的输入闩。
                if (!HudLayer.InGame)
                {
                    Close();
                    return;
                }

                _mouse = e.mousePosition;

                Rects rects = ComputeRects();
                HandleKeys();

                Paint(rects);
                DrawGhost();
                HandlePlacement(rects);

                if (e.type == EventType.MouseDown && rects.Bounds.Contains(_mouse)) e.Use();
            }
            catch (Exception exception)
            {
                Close();
                LogOnce(exception);
            }
        }

        /// <summary>把 ClickGUI 收起来（只做一次）。在 HUD 绘制阶段执行，ClickGUI 本帧就不会再画。</summary>
        private void HideClickGui()
        {
            _closeGuiPending = false;
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.Visible) gui.Toggle();
        }

        // ───────────────────────── 几何 ─────────────────────────

        private float Width => Mathf.Max(MinWidthBase, _widthBase) * Theme.Scale;
        private float Height => Mathf.Max(MinHeightBase, _heightBase) * Theme.Scale;

        /// <summary>一帧的几何：绘制与命中判定共用同一份，绝不会出现「看见的框点不到」。</summary>
        private Rects ComputeRects()
        {
            float width = Mathf.Min(Width, Mathf.Max(MinWidthBase * Theme.Scale, Screen.width));
            float height = Mathf.Min(Height, Mathf.Max(MinHeightBase * Theme.Scale, Screen.height));

            // 位置钳制：整体留在屏幕内，底部为开关键提示条预留一条带（与 GuiWindow.ClampPosition 同一约定）。
            float maxX = Mathf.Max(0f, Screen.width - width);
            float maxY = Mathf.Max(0f, Screen.height - height - Theme.FooterReserve);
            _x = Mathf.Clamp(_x, 0f, maxX);
            _y = Mathf.Clamp(_y, 0f, maxY);

            Rects r = new Rects();
            r.Bounds = new Rect(_x, _y, width, height);
            r.Title = new Rect(_x, _y, width, Theme.TitleBarHeight);
            float closeSize = Theme.TitleBarHeight;
            r.Close = new Rect(r.Title.xMax - closeSize, _y, closeSize, closeSize);

            float pad = Theme.SettingPad;
            float row = Theme.OptionRowHeight;
            float box = Theme.TextBoxHeight;
            float button = Theme.ButtonHeight;

            float left = _x + pad;
            float top = _y + Theme.TitleBarHeight + pad;
            float innerWidth = Mathf.Max(1f, width - pad * 2f);
            // 放置模式在底部按钮上方多一行状态提示（「点击世界放置……」）。
            float bottomHeight = button + pad * 2f + (_placing ? row + pad : 0f);
            float innerHeight = Mathf.Max(1f, height - Theme.TitleBarHeight - pad * 2f - bottomHeight);

            float leftWidth = Mathf.Max(80f * Theme.Scale, innerWidth * LeftRatio);
            float rightWidth = Mathf.Max(1f, innerWidth - leftWidth - pad);
            float rightX = left + leftWidth + pad;

            // 分类行在搜索框上方（数据源没有分类时高度为 0，搜索框回到顶部）。
            float chipArea = LayoutCategories(left, top, leftWidth, pad);
            r.Search = new Rect(left, top + chipArea, leftWidth, box);
            float listTop = top + chipArea + box + pad;
            r.List = new Rect(left, listTop, leftWidth, Mathf.Max(row, top + innerHeight - listTop));

            // 右栏：明细在上、中栏控件居中、已添加列表与「删除」在下。
            r.HasCount = _source.SupportsCount;
            r.HasDurability = _source.SupportsDurability;
            r.HasPlacement = _source.SupportsPlacement;

            IPickerOptions options = _source as IPickerOptions;
            r.EditsList = options == null || options.EditsList;
            _closesOnAdd = options != null && options.ClosesOnAdd;
            _addText = options == null ? null : options.AddText;

            float valueWidth = 46f * Theme.Scale;
            float trackHeight = Mathf.Max(2f, Theme.ScrollTrackWidth * 1.5f);

            // 中栏控件高度先算出来：单选型数据源没有已添加列表，明细区就把那块空间吃掉。
            float middleHeight = 0f;
            if (r.HasCount) middleHeight += row + pad * 0.5f;
            if (r.HasDurability) middleHeight += row + pad * 0.5f + box + pad;
            else middleHeight += button + pad;

            float detailsHeight = r.EditsList
                ? Mathf.Clamp(innerHeight * 0.42f, row * 3f, Mathf.Max(row * 3f, innerHeight - row * 6f))
                : Mathf.Max(row * 3f, innerHeight - middleHeight - pad);

            r.Details = new Rect(rightX, top, rightWidth, detailsHeight);

            float y = r.Details.yMax + pad;
            float addWidth = Mathf.Max(80f * Theme.Scale, rightWidth * 0.42f);
            float fieldWidth = Mathf.Min(rightWidth - addWidth - pad, 84f * Theme.Scale);

            // 数量行在耐久上面一行（玩家要求的位置）；两者都是「标签 + 滑条 + 读数」同一种行。
            if (r.HasCount)
            {
                float countLabelWidth = SliderLabelWidth(L.K("picker_count"), rightWidth, pad);
                r.CountLabel = new Rect(rightX, y, Mathf.Max(1f, countLabelWidth), row);
                r.CountTrack = new Rect(rightX + countLabelWidth, y + (row - trackHeight) * 0.5f,
                    Mathf.Max(1f, rightWidth - countLabelWidth - valueWidth - pad * 2f), trackHeight);
                r.CountValue = new Rect(r.CountTrack.xMax + pad, y, Mathf.Max(1f, valueWidth), row);
                y += row + pad * 0.5f;
            }

            if (r.HasDurability)
            {
                float labelWidth = SliderLabelWidth(L.K("picker_durability"), rightWidth, pad);

                r.DurabilityLabel = new Rect(rightX, y, Mathf.Max(1f, labelWidth), row);
                r.DurabilityTrack = new Rect(rightX + labelWidth, y + (row - trackHeight) * 0.5f,
                    Mathf.Max(1f, rightWidth - labelWidth - valueWidth - pad * 2f), trackHeight);
                r.DurabilityValue = new Rect(r.DurabilityTrack.xMax + pad, y, Mathf.Max(1f, valueWidth), row);
                y += row + pad * 0.5f;

                r.DurabilityField = new Rect(rightX, y, fieldWidth, box);
                r.Add = new Rect(r.DurabilityField.xMax + pad, y, Mathf.Max(1f, rightWidth - fieldWidth - pad), box);
                y += box + pad;
            }
            else
            {
                r.Add = new Rect(rightX, y, rightWidth, button);
                y += button + pad;
            }

            if (r.EditsList)
            {
                r.Delete = new Rect(rightX, top + innerHeight - button, rightWidth, button);
                float addedTop = y;
                r.Added = new Rect(rightX, addedTop, rightWidth, Mathf.Max(row, r.Delete.y - pad - addedTop));
            }
            else
            {
                // 单选型数据源：没有已添加列表，也没有「删除」。
                r.Delete = new Rect(0f, 0f, 0f, 0f);
                r.Added = new Rect(0f, 0f, 0f, 0f);
            }

            float bottomY = _y + height - pad - button;
            if (r.HasPlacement)
            {
                float half = Mathf.Max(1f, (innerWidth - pad) * 0.5f);
                r.ToCursor = new Rect(left, bottomY, half, button);
                r.Confirm = new Rect(left + half + pad, bottomY, Mathf.Max(1f, innerWidth - half - pad), button);
            }
            else
            {
                // 名单型数据源没有「就地生成」：不画「到指针」，「确认」占满整行（文字由数据源给，通常是「完成」）。
                r.ToCursor = new Rect(0f, 0f, 0f, 0f);
                r.Confirm = new Rect(left, bottomY, innerWidth, button);
            }

            if (_placing) r.Hint = new Rect(left, bottomY - pad - row, innerWidth, row);

            return r;
        }

        /// <summary>
        /// 分类行：把「全部 + 各分类」按可用宽度折成若干行（分类最多二十几个，折行比横向滚动少一个可交互状态）。
        /// 返回占用高度，0 表示数据源没有分类、不画分类行。布局与命中判定共用同一批矩形。
        /// </summary>
        private float LayoutCategories(float x, float y, float width, float pad)
        {
            _chipRects.Clear();
            _chipIds.Clear();
            _chipLabels.Clear();

            IReadOnlyList<PickerCategory> categories = Categories();
            if (categories == null || categories.Count == 0) return 0f;

            float height = Mathf.Max(Theme.ButtonHeight, Theme.OptionRowHeight);
            float gap = Mathf.Max(1f, pad);
            float minimum = 34f * Theme.Scale;

            float cursorX = x;
            float cursorY = y;
            int rows = 1;

            // i < 0 的那一项是「全部」（Id = null）：窗口自己提供的第一个分类按钮。
            for (int i = -1; i < categories.Count; i++)
            {
                PickerCategory category = i < 0 ? null : categories[i];
                string id = category == null ? null : category.Id;
                string label = category == null
                    ? L.K("picker_category_all")
                    : (string.IsNullOrEmpty(category.Display) ? (id ?? string.Empty) : category.Display);

                float chipWidth = Mathf.Min(width, Mathf.Max(minimum,
                    GD.Measure(label, GuiStyles.Left).x + pad * 3f));

                if (cursorX > x && cursorX + chipWidth > x + width)
                {
                    cursorX = x;
                    cursorY += height + gap;
                    rows++;
                }

                _chipRects.Add(new Rect(cursorX, cursorY, chipWidth, height));
                _chipIds.Add(id);
                _chipLabels.Add(label);
                cursorX += chipWidth + gap;
            }

            return rows * height + (rows - 1) * gap + pad;
        }

        /// <summary>滑条行的标签宽：文字宽 + 两侧留白，最多占右栏 45%（与旧耐久行同一比例）。</summary>
        private static float SliderLabelWidth(string text, float rightWidth, float pad)
            => Mathf.Min(rightWidth * 0.45f, GD.Measure(text, GuiStyles.Left).x + pad * 2f);

        private IReadOnlyList<PickerCategory> Categories()
        {
            try { return _source.Categories; }
            catch (Exception exception)
            {
                LogOnce(exception);
                return null;
            }
        }

        // ───────────────────────── 半透明（放置模式）─────────────────────────

        /// <summary>
        /// 放置模式下整窗半透明：窗口画的所有颜色都过一次这里（幽灵预览故意不过 —— 它要指着世界）。
        /// 不能靠 GUI.color 全局乘：Draw.Fill 自己会覆盖 GUI.color，所以逐色乘是唯一可靠的写法。
        /// </summary>
        private Color Fade(Color color) => _placing ? Theme.WithAlpha(color, color.a * PlaceAlpha) : color;

        private void Fill(Rect area, Color color) => GD.Fill(area, Fade(color));

        private void Border(Rect area, Color color, float width) => GD.Border(area, Fade(color), width);

        private void Text(Rect area, string text, GUIStyle style, Color color)
            => GD.Text(area, text, style, Fade(color));

        private void TextScrolled(Rect area, string text, GUIStyle style, Color color, string key, bool hovered)
            => GD.TextScrolled(area, text, style, Fade(color), key, hovered);

        private void Caret(Rect area, Color color) => GD.Caret(area, Fade(color));

        // ───────────────────────── 绘制 ─────────────────────────

        private void Paint(Rects r)
        {
            // 点窗口里任何地方都先放掉上一处键盘焦点：点到的控件会在本趟自己重新拿走焦点，
            // 没点到的控件不该继续吃键盘（否则点完列表再打字会莫名其妙进搜索框）。
            Event e = Event.current;
            if (e != null && e.type == EventType.MouseDown && r.Bounds.Contains(_mouse))
            {
                bool onField = r.HasDurability && r.DurabilityField.Contains(_mouse);
                if (_durabilityFocus && !onField) CommitDurability();
                if (!r.Search.Contains(_mouse)) _searchFocus = false;
            }

            Fill(r.Bounds, Theme.WindowBody);
            Border(r.Bounds, Theme.WindowOutline, Theme.OutlineWidth);
            Fill(r.Title, Theme.TitleBackground);

            string title = SafeTitle();
            Text(new Rect(r.Title.x + Theme.Padding * 2f, r.Title.y,
                    Mathf.Max(0f, r.Title.width - Theme.Padding * 4f - r.Close.width), r.Title.height),
                title, GuiStyles.Center, Theme.WithAlpha(Color.black, 0.85f));

            bool closeHot = r.Close.Contains(_mouse);
            if (closeHot) Fill(r.Close, Theme.WithAlpha(Color.black, 0.25f));
            Text(r.Close, "×", GuiStyles.Center, Theme.WithAlpha(Color.black, 0.9f));
            if (Clicked(r.Close))
            {
                Close();
                return;
            }

            PaintCategories(r);
            PaintSearch(r);
            PaintList(r);
            PaintDetails(r);

            // 数量行在耐久上面一行；耐久滑条只在数据源声明了耐久时出现；
            // 「添加」按钮永远在（刷生物没有耐久，但必须有添加）。
            if (r.HasCount) PaintCount(r);
            if (r.HasDurability) PaintDurability(r);
            if (Button(r.Add, string.IsNullOrEmpty(_addText) ? L.K("picker_add") : _addText)) AddCurrent();
            if (!_open) return;      // 单选型数据源点完就走：本帧不再画剩下的控件

            if (r.EditsList)
            {
                PaintAdded(r);
                if (Button(r.Delete, L.K("picker_delete"))) RemovePick(_pickIndex);
            }

            if (r.HasPlacement && Button(r.ToCursor, L.K("picker_to_cursor"), _placing)) TogglePlacement();

            if (Button(r.Confirm, ConfirmText())) Confirm();
            if (!_open) return;      // 「完成」关掉面板后本帧不再画剩下的东西

            if (_placing) Text(r.Hint, L.K("picker_place_hint"), GuiStyles.Left, Theme.Enabled);

            HandleDragAndResize(r);
        }

        /// <summary>数量行的初始值：数据源给的模块设置值（1-10），异常/越界一律钳进来。</summary>
        private int DefaultCount()
        {
            int value;
            try { value = _source.DefaultCount; }
            catch (Exception exception)
            {
                LogOnce(exception);
                value = 1;
            }
            return Mathf.Clamp(value, 1, MaxCount);
        }

        /// <summary>「确认」按钮文字由数据源给（生成型 = 确认，名单型 = 完成）；取不到就退回旧键。</summary>
        private string ConfirmText()
        {
            try
            {
                string text = _source.ConfirmText;
                return string.IsNullOrEmpty(text) ? L.K("confirm") : text;
            }
            catch (Exception exception)
            {
                LogOnce(exception);
                return L.K("confirm");
            }
        }

        private string SafeTitle()
        {
            try { return _source.Title ?? string.Empty; }
            catch (Exception exception)
            {
                LogOnce(exception);
                return string.Empty;
            }
        }

        /// <summary>分类行：点一个就换筛选（并落盘），与搜索框里的关键词叠加生效。</summary>
        private void PaintCategories(Rects r)
        {
            for (int i = 0; i < _chipRects.Count; i++)
            {
                string id = _chipIds[i];
                bool selected = string.Equals(id, _categoryId, StringComparison.Ordinal);
                if (!Button(_chipRects[i], _chipLabels[i], selected)) continue;
                if (selected) return;

                _categoryId = id;
                _listScroll = 0;
                _dirty = true;
                SaveConfig();
                return;
            }
        }

        private void PaintSearch(Rects r)
        {
            Refill();

            Fill(r.Search, Theme.WithAlpha(Color.black, 0.55f));
            Border(r.Search, _searchFocus ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);

            Rect inner = new Rect(r.Search.x + Theme.Padding, r.Search.y,
                Mathf.Max(0f, r.Search.width - Theme.Padding * 2f), r.Search.height);

            string searchId = "Live.Picker." + _id + ".search";
            if (_searchFocus && ImeTextInput.Available)
            {
                // IMGUI 原生 TextField（中文输入法）：最多 64 字符（旧 Input.inputString 路径的上限）。
                // 搜索框没有 Enter 语义（输入即筛选）；Esc/点别处由 HandleKeys / Paint 取消聚焦。
                string next = ImeTextInput.Field(searchId, r.Search, _query, true, ref _searchFocusPending, 64);
                if (!string.Equals(next, _query, StringComparison.Ordinal))
                {
                    _query = next ?? string.Empty;
                }
                return;
            }
            ImeTextInput.Blur(searchId);   // 非编辑态：若上一趟还占着键盘焦点，这里失焦

            string shown = _query.Length > 0 ? _query : L.K("search");
            TextScrolled(inner, shown, GuiStyles.Left, _query.Length > 0 ? Theme.Text : Theme.TextDim,
                "Picker/" + _id + "/search", !_searchFocus && r.Search.Contains(_mouse));

            if (_searchFocus && Event.current != null && Event.current.type == EventType.Repaint)
            {
                // 旧自绘路径的闪烁光标（仅 IMGUI 不可用时的兜底）
                float caretX = Mathf.Min(inner.x + GD.Measure(_query, GuiStyles.Left).x,
                    inner.xMax - Mathf.Max(1f, Theme.OutlineWidth));
                Caret(new Rect(caretX, inner.y + Theme.TextInset, Mathf.Max(1f, Theme.OutlineWidth),
                    Mathf.Max(1f, inner.height - Theme.TextInset * 2f)), Theme.Enabled);
            }

            if (!Clicked(r.Search)) return;
            _searchFocus = true;
            _searchFocusPending = ImeTextInput.Available;
            _durabilityFocus = false;
            _durabilityFocusPending = false;
        }

        /// <summary>
        /// 条目列表：只画可见行（滚动位置只是起点索引，不搬列表、不复制数组），
        /// 滚轮方向与 ClickGUI 共用同一个设置（ClickGuiManager.ScrollInverted），否则同一个手里滚轮两个方向。
        /// </summary>
        private void PaintList(Rects r)
        {
            Fill(r.List, Theme.WithAlpha(Color.black, 0.35f));
            Border(r.List, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            float row = Theme.OptionRowHeight;
            int visible = Mathf.Max(1, Mathf.FloorToInt(r.List.height / Mathf.Max(1f, row)));
            int count = _filtered.Count;
            int maxScroll = Mathf.Max(0, count - visible);
            _listScroll = Mathf.Clamp(_listScroll, 0, maxScroll);
            HandleScrollBar(r.List, 0, count, visible, ref _listScroll);

            // 有滚动条时行宽让出抓取带：行点击和滑块点击各占各的像素。
            float rowWidth = Mathf.Max(1f, r.List.width - (maxScroll > 0 ? ScrollZone : 0f));

            if (count == 0)
            {
                Text(new Rect(r.List.x + Theme.Padding, r.List.y, Mathf.Max(0f, r.List.width - Theme.Padding * 2f), row),
                    L.K("picker_no_match"), GuiStyles.Left, Theme.TextDim);
            }
            else
            {
                for (int i = 0; i < visible; i++)
                {
                    int index = _listScroll + i;
                    if (index >= count) break;

                    PickerEntry entry = _filtered[index];
                    if (entry == null) continue;

                    Rect line = new Rect(r.List.x, r.List.y + i * row, rowWidth, row);
                    bool selected = _selectedId != null && string.Equals(entry.Id, _selectedId, StringComparison.Ordinal);
                    bool hot = line.Contains(_mouse);

                    if (selected) Fill(line, Theme.WithAlpha(Theme.Accent, 0.3f));
                    else if (hot) Fill(line, Theme.WithAlpha(Color.white, 0.1f));

                    TextScrolled(new Rect(line.x + Theme.Padding, line.y,
                            Mathf.Max(0f, line.width - Theme.Padding * 2f), line.height),
                        entry.Display, GuiStyles.Left, selected ? Theme.Enabled : Theme.Text,
                        "Picker/" + _id + "/row/" + index + "/" + entry.Id, hot);

                    if (!Clicked(line)) continue;
                    _selectedId = entry.Id;
                    _detailScroll = 0;
                }
            }

            if (count > visible) DrawScrollBar(r.List, _listScroll, count - visible, 0);

            Event e = Event.current;
            if (e != null && e.type == EventType.ScrollWheel && r.List.Contains(_mouse) && maxScroll > 0)
            {
                int dir = e.delta.y > 0f ? -1 : 1;
                if (ClickGuiManager.ScrollInverted) dir = -dir;
                _listScroll = Mathf.Clamp(_listScroll + dir, 0, maxScroll);
                e.Use();
            }
        }

        /// <summary>明细：内容来自游戏本体，太长就整块内部滚动（组剪切 + 负偏移，不裁剪字符串）。</summary>
        private void PaintDetails(Rects r)
        {
            Fill(r.Details, Theme.WithAlpha(Color.black, 0.35f));
            Border(r.Details, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            float row = Theme.OptionRowHeight;
            float innerWidth = Mathf.Max(1f, r.Details.width - Theme.Padding * 2f - Theme.ScrollBarWidth);
            RebuildDetails(innerWidth);

            int lineCount = _detailLines.Count;
            int visible = Mathf.Max(1, Mathf.FloorToInt((r.Details.height - Theme.Padding * 2f) / Mathf.Max(1f, row)));
            int maxScroll = Mathf.Max(0, lineCount - visible);
            _detailScroll = Mathf.Clamp(_detailScroll, 0, maxScroll);
            HandleScrollBar(r.Details, 1, lineCount, visible, ref _detailScroll);

            if (lineCount == 0)
            {
                Text(new Rect(r.Details.x + Theme.Padding, r.Details.y + Theme.Padding, innerWidth, row),
                    L.K("picker_no_selection"), GuiStyles.Left, Theme.TextDim);
            }
            else
            {
                Rect clip = new Rect(r.Details.x + Theme.Padding, r.Details.y + Theme.Padding,
                    r.Details.width - Theme.Padding * 2f, Mathf.Max(0f, r.Details.height - Theme.Padding * 2f));

                UGUI.BeginGroup(clip);
                try
                {
                    for (int i = 0; i < lineCount; i++)
                    {
                        float y = i * row - _detailScroll * row;
                        if (y > clip.height) break;
                        if (y + row < 0f) continue;

                        TextScrolled(new Rect(0f, y, innerWidth, row), _detailLines[i], GuiStyles.Left,
                            i == 0 ? Theme.Text : Theme.TextDim, "Picker/" + _id + "/detail/" + i,
                            clip.Contains(_mouse) && new Rect(0f, y, innerWidth, row).Contains(
                                new Vector2(_mouse.x - clip.x, _mouse.y - clip.y)));
                    }
                }
                finally
                {
                    UGUI.EndGroup();
                }

                if (lineCount > visible) DrawScrollBar(r.Details, _detailScroll, lineCount - visible, 1);
            }

            Event e = Event.current;
            if (e != null && e.type == EventType.ScrollWheel && r.Details.Contains(_mouse) && maxScroll > 0)
            {
                int dir = e.delta.y > 0f ? -1 : 1;
                if (ClickGuiManager.ScrollInverted) dir = -dir;
                _detailScroll = Mathf.Clamp(_detailScroll + dir, 0, maxScroll);
                e.Use();
            }
        }

        /// <summary>数量行：与耐久同一种「标签 + 滑条 + 读数」，但只取 1..MaxCount 的整数。</summary>
        private void PaintCount(Rects r)
        {
            Text(r.CountLabel, L.K("picker_count"), GuiStyles.Left, Theme.TextDim);

            float t = MaxCount <= 1 ? 0f : Mathf.Clamp01((_count - 1f) / (MaxCount - 1f));
            Fill(r.CountTrack, Theme.WithAlpha(Color.black, 0.55f));
            Fill(new Rect(r.CountTrack.x, r.CountTrack.y, r.CountTrack.width * t, r.CountTrack.height),
                Theme.WithAlpha(Theme.Accent, 0.85f));

            float knobWidth = Mathf.Max(2f, Theme.ScrollTrackWidth);
            Fill(new Rect(r.CountTrack.x + r.CountTrack.width * t - knobWidth * 0.5f,
                    r.CountTrack.y - r.CountTrack.height * 0.4f, knobWidth, r.CountTrack.height * 1.8f),
                Color.white);

            HandleSliderDrag(ref _dragCount, r.CountTrack, true);

            Text(r.CountValue, _count.ToString(), GuiStyles.Right, Theme.Text);
        }

        private void PaintDurability(Rects r)
        {
            float row = Theme.OptionRowHeight;

            Text(r.DurabilityLabel, L.K("picker_durability"), GuiStyles.Left, Theme.TextDim);

            float t = Mathf.Clamp01(_durability / 100f);
            Fill(r.DurabilityTrack, Theme.WithAlpha(Color.black, 0.55f));
            Fill(new Rect(r.DurabilityTrack.x, r.DurabilityTrack.y, r.DurabilityTrack.width * t,
                r.DurabilityTrack.height), Theme.WithAlpha(Theme.Accent, 0.85f));

            float knobWidth = Mathf.Max(2f, Theme.ScrollTrackWidth);
            Fill(new Rect(r.DurabilityTrack.x + r.DurabilityTrack.width * t - knobWidth * 0.5f,
                    r.DurabilityTrack.y - r.DurabilityTrack.height * 0.4f, knobWidth, r.DurabilityTrack.height * 1.8f),
                Color.white);

            HandleSliderDrag(ref _dragDurability, r.DurabilityTrack, false);

            Text(r.DurabilityValue, Mathf.RoundToInt(_durability) + "%", GuiStyles.Right, Theme.Text);

            Fill(r.DurabilityField, Theme.WithAlpha(Color.black, 0.55f));
            Border(r.DurabilityField, _durabilityFocus ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f),
                Theme.OutlineWidth);
            Rect fieldText = new Rect(r.DurabilityField.x + Theme.Padding, r.DurabilityField.y,
                Mathf.Max(0f, r.DurabilityField.width - Theme.Padding * 2f), r.DurabilityField.height);

            string durabilityId = "Live.Picker." + _id + ".durability";
            if (_durabilityFocus && ImeTextInput.Available)
            {
                // IMGUI 原生 TextField（中文输入法/系统数字键盘都走它）：最多 3 位，非数字字符过滤掉
                // （DoTextField 每趟都用传入串重置 editor.text，所以过滤后的值下一趟会立刻生效）。
                string next = ImeTextInput.Field(durabilityId, r.DurabilityField, _durabilityText, true,
                    ref _durabilityFocusPending, 3);
                _durabilityText = DigitsOnly(next, 3);
                return;
            }
            ImeTextInput.Blur(durabilityId);
            Text(fieldText, _durabilityText, GuiStyles.Left, Theme.Text);

            if (Clicked(r.DurabilityField))
            {
                _durabilityFocus = true;
                _durabilityFocusPending = ImeTextInput.Available;
                _searchFocus = false;
                _durabilityText = string.Empty;
            }
        }

        /// <summary>只保留数字字符并截到 max 位（耐久输入框：旧 Input.inputString 路径同一规则）。</summary>
        private static string DigitsOnly(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            int length = Mathf.Min(max, text.Length);
            var sb = new System.Text.StringBuilder(length);
            for (int i = 0; i < text.Length && sb.Length < max; i++)
            {
                char c = text[i];
                if (c >= '0' && c <= '9') sb.Append(c);
            }
            return sb.ToString();
        }

        private void PaintAdded(Rects r)
        {
            Fill(r.Added, Theme.WithAlpha(Color.black, 0.35f));
            Border(r.Added, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            IReadOnlyList<PickerPick> picks = Picks();
            float row = Theme.OptionRowHeight;
            int visible = Mathf.Max(1, Mathf.FloorToInt(r.Added.height / Mathf.Max(1f, row)));
            int count = picks == null ? 0 : picks.Count;
            int maxScroll = Mathf.Max(0, count - visible);
            _addedScroll = Mathf.Clamp(_addedScroll, 0, maxScroll);
            _pickIndex = count == 0 ? -1 : Mathf.Clamp(_pickIndex, -1, count - 1);
            HandleScrollBar(r.Added, 2, count, visible, ref _addedScroll);

            // 行与行尾的 × 都让出滚动条抓取带（否则溢出时的 × 会被滑块抢走）。
            float rowWidth = Mathf.Max(1f, r.Added.width - (maxScroll > 0 ? ScrollZone : 0f));

            if (count == 0)
            {
                Text(new Rect(r.Added.x + Theme.Padding, r.Added.y, Mathf.Max(0f, r.Added.width - Theme.Padding * 2f), row),
                    L.K("empty"), GuiStyles.Left, Theme.TextDim);
            }
            else
            {
                for (int i = 0; i < visible; i++)
                {
                    int index = _addedScroll + i;
                    if (index >= count) break;

                    PickerPick pick = picks[index];
                    if (pick == null) continue;

                    Rect line = new Rect(r.Added.x, r.Added.y + i * row, rowWidth, row);
                    Rect remove = new Rect(line.xMax - row, line.y, row, row);
                    Rect label = new Rect(line.x, line.y, Mathf.Max(0f, line.width - row), row);
                    bool selected = index == _pickIndex;

                    if (selected) Fill(line, Theme.WithAlpha(Theme.Accent, 0.3f));
                    else if (line.Contains(_mouse)) Fill(line, Theme.WithAlpha(Color.white, 0.08f));

                    TextScrolled(new Rect(label.x + Theme.Padding, label.y,
                            Mathf.Max(0f, label.width - Theme.Padding), label.height),
                        PickText(pick), GuiStyles.Left, selected ? Theme.Enabled : Theme.Text,
                        "Picker/" + _id + "/pick/" + index + "/" + pick.Id, label.Contains(_mouse));

                    bool removeHot = remove.Contains(_mouse);
                    if (removeHot) Fill(remove, Theme.WithAlpha(Theme.Disabled, 0.45f));
                    Text(remove, "×", GuiStyles.Center, removeHot ? Color.white : Theme.TextDim);

                    if (Clicked(remove))
                    {
                        RemovePick(index);
                        return;
                    }
                    if (Clicked(line)) _pickIndex = index;
                }
            }

            if (count > visible) DrawScrollBar(r.Added, _addedScroll, count - visible, 2);

            Event e = Event.current;
            if (e != null && e.type == EventType.ScrollWheel && r.Added.Contains(_mouse) && maxScroll > 0)
            {
                int dir = e.delta.y > 0f ? -1 : 1;
                if (ClickGuiManager.ScrollInverted) dir = -dir;
                _addedScroll = Mathf.Clamp(_addedScroll + dir, 0, maxScroll);
                e.Use();
            }
        }

        /// <summary>已添加行文本：名字 ×数量 耐久%。数量与耐久是数字，用符号拼，不引入新句式。</summary>
        private static string PickText(PickerPick pick)
        {
            string text = pick.Display ?? pick.Id ?? string.Empty;
            if (pick.Count > 1) text += "  x" + pick.Count;
            if (pick.Durability < 100) text += "  " + pick.Durability + "%";
            return text;
        }

        /// <summary>半透明幽灵轮廓：到指针模式下把「生成点」画在鼠标世界坐标上，玩家点确认前就知道落在哪。</summary>
        private void DrawGhost()
        {
            if (!_placing) return;

            Camera cam = Camera.main;
            if (cam == null) return;

            Vector2 world = MouseWorld(cam);
            Vector3 screen = cam.WorldToScreenPoint(new Vector3(world.x, world.y, 0f));
            if (screen.z < 0f) return;

            // 半径用世界单位投影：0.5m 在屏幕上有多宽就拿它当半边长，缩放/镜头远近都自动跟随。
            Vector3 edge = cam.WorldToScreenPoint(new Vector3(world.x + 0.5f, world.y, 0f));
            float radius = Mathf.Max(6f * Theme.Scale, Mathf.Abs(edge.x - screen.x));

            Rect ghost = new Rect(screen.x - radius, Screen.height - screen.y - radius, radius * 2f, radius * 2f);
            // 幽灵预览不过 Fade：它指着世界，要能看清（半透明窗口下再乘 0.45 就看不见了）。
            GD.Fill(ghost, Theme.WithAlpha(Theme.Accent, 0.12f));
            GD.Border(ghost, Theme.WithAlpha(Theme.Accent, 0.6f), Theme.OutlineWidth);
        }

        /// <summary>
        /// 滚动条的抓取带宽：可见轨道 ScrollBarWidth（Scale=1 时 5px），命中/行裁剪按 max(ScrollBarWidth, 8*Scale)
        /// 算（Scale=1 时 8px），这样「轨道好瞄准」且行点击不会吃掉滚动条的像素。
        /// </summary>
        private static float ScrollZone => Mathf.Max(Theme.ScrollBarWidth, 8f * Theme.Scale);

        /// <summary>
        /// 滚动条几何：轨道宽度固定（Theme.ScrollBarWidth），滑块高按可见比例、至少 RowHeight*0.8。
        /// 绘制与命中判定共用这一份，避免「看见的滑块抓不住」。
        /// </summary>
        private static void ScrollBarGeometry(Rect area, int maxScroll, int scroll,
            out Rect track, out Rect thumb, out float span)
        {
            float trackWidth = Theme.ScrollBarWidth;
            track = new Rect(area.xMax - trackWidth, area.y, trackWidth, area.height);

            float ratio = 1f / (maxScroll + 1f);
            float thumbHeight = Mathf.Min(area.height,
                Mathf.Max(Theme.RowHeight * 0.8f, area.height * ratio));
            span = Mathf.Max(1f, area.height - thumbHeight);
            float t = Mathf.Clamp01((float)scroll / Mathf.Max(1, maxScroll));
            thumb = new Rect(track.x, area.y + span * t, trackWidth, thumbHeight);
        }

        /// <summary>
        /// 滚动条交互：按住滑块即跟随（跨帧、越界钳制到 0..maxScroll），点轨道空白处翻一页。
        /// 命中区在轨道左侧放宽到 max(ScrollBarWidth, 8*Scale)，并且在行点击之前处理 ——
        /// 贴着右边缘的点击算滚动条，不会顺带选中一行。滚轮不在里处理（各列表自己按同一设置走）。
        /// </summary>
        private void HandleScrollBar(Rect area, int which, int count, int visible, ref int scroll)
        {
            int maxScroll = Mathf.Max(0, count - visible);
            if (maxScroll <= 0)
            {
                if (_dragScroll == which) _dragScroll = ScrollNone;
                return;
            }

            Rect track;
            Rect thumb;
            float span;
            ScrollBarGeometry(area, maxScroll, scroll, out track, out thumb, out span);

            Event e = Event.current;
            if (e == null) return;

            if (_dragScroll == which)
            {
                // 续拖不认 MouseDrag / MouseUp：按住与否看 Input，位置取 Pointer()（指针移出窗口也继续跟随）。
                if (e.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _dragScroll = ScrollNone;
                    _dragStartFrame = -1;
                    return;
                }
                float t = Mathf.Clamp01((Pointer().y - _dragScrollGrab - area.y) / Mathf.Max(1f, span));
                scroll = Mathf.Clamp(Mathf.RoundToInt(t * maxScroll), 0, maxScroll);
                if (e.type == EventType.MouseDown || e.type == EventType.MouseDrag) e.Use();
                return;
            }

            if (e.type != EventType.MouseDown || e.button != 0) return;

            // 抓取带比可见轨道宽（见 ScrollZone）：列表行已经按这个宽度裁短，所以不会和行点击抢像素。
            float zone = ScrollZone;
            Rect hit = new Rect(area.xMax - zone, area.y, zone, area.height);
            if (!hit.Contains(_mouse)) return;

            Rect thumbHit = new Rect(area.xMax - zone, thumb.y, zone, thumb.height);
            if (thumbHit.Contains(_mouse))
            {
                _dragScroll = which;
                _dragStartFrame = Time.frameCount;
                _dragScrollGrab = Pointer().y - thumb.y;
                e.Use();
                return;
            }

            int page = Mathf.Max(1, visible);
            scroll = Mathf.Clamp(_mouse.y < thumb.y ? scroll - page : scroll + page, 0, maxScroll);
            e.Use();
        }

        private void DrawScrollBar(Rect area, int scroll, int maxScroll, int which)
        {
            Rect track;
            Rect thumb;
            ScrollBarGeometry(area, maxScroll, scroll, out track, out thumb, out _);

            Fill(track, Theme.WithAlpha(Color.black, 0.35f));
            Fill(thumb, Theme.WithAlpha(Theme.Accent, _dragScroll == which ? 1f : 0.85f));
        }

        private bool Button(Rect area, string label, bool toggled = false)
        {
            bool hot = area.Contains(_mouse);
            Color fill = toggled ? Theme.Accent : Color.black;
            Fill(area, Theme.WithAlpha(fill, toggled ? 0.55f : (hot ? 0.55f : 0.45f)));
            Border(area, hot || toggled ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            Text(area, label, GuiStyles.Center, Theme.Text);
            return Clicked(area);
        }

        // ───────────────────────── 数据 ─────────────────────────

        /// <summary>
        /// 拉一次列表：只在搜索文本 / 分类 / 数据源版本号变化时重建（版本号必须是 O(1)，每帧都会问一次）。
        /// 事件里重建而不是 Layout 里：Layout 事件已经被 Draw 挡掉了，这里拿到的一定是能画的帧。
        /// </summary>
        private void Refill()
        {
            int revision;
            try { revision = _source.Revision; }
            catch (Exception exception) { LogOnce(exception); revision = 0; }

            ValidateCategory();

            if (string.Equals(_builtQuery, _query, StringComparison.Ordinal)
                && string.Equals(_builtCategory, _categoryId, StringComparison.Ordinal)
                && revision == _builtRevision) return;

            _builtQuery = _query;
            _builtCategory = _categoryId;
            _builtRevision = revision;
            _filtered.Clear();
            try { _source.Search(_query, _categoryId, _filtered); }
            catch (Exception exception) { LogOnce(exception); }

            if (_filtered.Count > MaxEntries) _filtered.RemoveRange(MaxEntries, _filtered.Count - MaxEntries);

            bool stillThere = false;
            if (_selectedId != null)
            {
                for (int i = 0; i < _filtered.Count; i++)
                {
                    if (_filtered[i] != null && string.Equals(_filtered[i].Id, _selectedId, StringComparison.Ordinal))
                    {
                        stillThere = true;
                        break;
                    }
                }
            }

            if (!stillThere) _selectedId = _filtered.Count > 0 && _filtered[0] != null ? _filtered[0].Id : null;
            _listScroll = 0;
        }

        /// <summary>
        /// 落盘的分类可能在新版本里没了（分类表变了 / 换了数据源）：找不到就退回「全部」，
        /// 否则玩家会对着一个永远空着的列表发呆。
        /// </summary>
        private void ValidateCategory()
        {
            if (_categoryId == null) return;

            IReadOnlyList<PickerCategory> categories = Categories();
            if (categories == null || categories.Count == 0) return;

            for (int i = 0; i < categories.Count; i++)
            {
                PickerCategory category = categories[i];
                if (category != null && string.Equals(category.Id, _categoryId, StringComparison.Ordinal)) return;
            }

            _categoryId = null;
            _dirty = true;
        }

        private IReadOnlyList<PickerPick> Picks()
        {
            try { return _source.Picks; }
            catch (Exception exception)
            {
                LogOnce(exception);
                return null;
            }
        }

        private void RebuildDetails(float width)
        {
            if (_selectedId != null && string.Equals(_detailId, _selectedId, StringComparison.Ordinal)
                && Mathf.Abs(_detailWidth - width) < 0.5f && _detailLanguage == L.Language) return;

            _detailId = _selectedId;
            _detailWidth = width;
            _detailLanguage = L.Language;
            _detailLines.Clear();
            _detailScroll = 0;
            if (_selectedId == null) return;

            string[] raw;
            try { raw = _source.Details(_selectedId); }
            catch (Exception exception)
            {
                LogOnce(exception);
                return;
            }
            if (raw == null) return;

            for (int i = 0; i < raw.Length && _detailLines.Count < MaxDetailLines; i++)
                Wrap(raw[i], width, _detailLines);
        }

        /// <summary>把一段文本折成若干行（明细区宽度变了才重算，缓存命中时每帧零开销）。</summary>
        private static void Wrap(string text, float width, List<string> into)
        {
            if (string.IsNullOrEmpty(text))
            {
                into.Add(string.Empty);
                return;
            }

            string[] paragraphs = text.Split('\n');
            for (int p = 0; p < paragraphs.Length && into.Count < MaxDetailLines; p++)
            {
                string rest = paragraphs[p];
                if (rest.Length == 0)
                {
                    into.Add(string.Empty);
                    continue;
                }

                while (rest.Length > 0 && into.Count < MaxDetailLines)
                {
                    int cut = GreedyCut(rest, width);
                    if (cut <= 0) cut = 1;
                    if (cut >= rest.Length)
                    {
                        into.Add(rest);
                        break;
                    }

                    into.Add(rest.Substring(0, cut).TrimEnd());
                    rest = rest.Substring(cut).TrimStart();
                }
            }
        }

        /// <summary>二分找「放得下的最长前缀」：只在明细重建时跑，per-frame 不参与。</summary>
        private static int GreedyCut(string text, float width)
        {
            GUIStyle style = GuiStyles.Left;
            if (GD.Measure(text, style).x <= width) return text.Length;

            int lo = 1;
            int hi = text.Length - 1;
            int best = 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (mid > 0 && char.IsLowSurrogate(text[mid])) mid--;
                if (mid <= 0) break;

                if (GD.Measure(text.Substring(0, mid), style).x <= width)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return best;
        }

        // ───────────────────────── 动作 ─────────────────────────

        private void AddCurrent()
        {
            // 没选中条目也照样问数据源：拒绝文案（picker_no_selection）由它给，窗口不自己编一句。
            string message;
            try { message = _source.Add(_selectedId, Mathf.RoundToInt(_durability), _count); }
            catch (Exception exception)
            {
                LogOnce(exception);
                message = exception.Message;
            }

            if (!string.IsNullOrEmpty(message))
            {
                Notifications.Show(message, false);
                return;
            }

            // 单选型数据源（搜索的「分类 → 物品」）：点一下就把值填回去，窗口跟着收起。
            if (_closesOnAdd)
            {
                Close();
                return;
            }

            IReadOnlyList<PickerPick> picks = Picks();
            if (picks != null) _addedScroll = Mathf.Max(0, picks.Count - 1);
        }

        private void RemovePick(int index)
        {
            if (index < 0) return;
            try { _source.Remove(index); }
            catch (Exception exception) { LogOnce(exception); }
            _pickIndex = -1;
        }

        /// <summary>
        /// 「确认」= 在默认位置（玩家前方）生成全部已添加条目，永远不取鼠标坐标；
        /// 鼠标世界坐标只有放置模式的点击路径（PlaceInWorld）才传给数据源。
        /// </summary>
        private void Confirm()
        {
            string message;
            try { message = _source.Confirm(null); }
            catch (Exception exception)
            {
                LogOnce(exception);
                message = exception.Message;
            }

            if (!string.IsNullOrEmpty(message))
            {
                Notifications.Show(message, false);
                return;
            }

            // 名单型数据源（没有就地生成）的「完成」没有可执行动作：关掉面板才是它该做的事。
            if (!PlacementSupported()) Close();
        }

        /// <summary>数据源是否支持放置模式（异常一律当作不支持：宁可少一个按钮，也别让面板出错）。</summary>
        private bool PlacementSupported()
        {
            try { return _source.SupportsPlacement; }
            catch (Exception exception)
            {
                LogOnce(exception);
                return true;
            }
        }

        /// <summary>「到指针」= 放置模式开关（进入前要求已添加列表非空，否则点世界什么都不会出现）。</summary>
        private void TogglePlacement()
        {
            if (_placing)
            {
                _placing = false;
                return;
            }

            IReadOnlyList<PickerPick> picks = Picks();
            if (picks == null || picks.Count == 0)
            {
                Notifications.Show(L.K("picker_nothing_added"), false);
                return;
            }

            _searchFocus = false;
            _durabilityFocus = false;
            _placing = true;
        }

        /// <summary>
        /// 放置模式的点击路径：下一次落在窗口外的左键点击就地生成（不再按「确认」），右键退出。
        /// 「点窗口自身不算放置」的判据是 rects.Bounds.Contains(_mouse) —— 与窗口吃掉点击用的是
        /// 同一个矩形，所以标题栏拖动 / 按钮 / 输入框都照常工作。
        /// </summary>
        private void HandlePlacement(Rects r)
        {
            if (!_placing) return;

            Event e = Event.current;
            if (e == null) return;

            if (e.type == EventType.MouseDown && e.button == 1)
            {
                _placing = false;
                e.Use();
                return;
            }

            if (e.type != EventType.MouseDown || e.button != 0) return;
            if (r.Bounds.Contains(_mouse)) return;

            Camera cam = Camera.main;
            if (cam == null) return;

            e.Use();
            PlaceInWorld(MouseWorld(cam));
        }

        /// <summary>
        /// 就地生成：数据源的 Confirm(target) 用鼠标世界坐标走一次完整生成。
        /// 生成成功后仍留在放置模式（列表不清空 = 可以连续摆；与「确认」保留列表的语义一致），
        /// 已添加列表为空时自动退出。
        /// </summary>
        private void PlaceInWorld(Vector2 world)
        {
            string message;
            try { message = _source.Confirm(world); }
            catch (Exception exception)
            {
                LogOnce(exception);
                message = exception.Message;
            }

            if (!string.IsNullOrEmpty(message)) Notifications.Show(message, false);

            // 列表空了就没有可摆的东西：退回普通模式（玩家不必再按一次 Esc）。
            IReadOnlyList<PickerPick> picks = Picks();
            if (picks == null || picks.Count == 0) _placing = false;
        }

        /// <summary>鼠标世界坐标：与 SpawnItem 的「朝向兜底」同一套取数（Camera.main.ScreenToWorldPoint）。</summary>
        private static Vector2 MouseWorld(Camera cam)
        {
            return cam.ScreenToWorldPoint(Input.mousePosition);
        }

        // ───────────────────────── 输入 ─────────────────────────

        /// <summary>当前指针（GUI 坐标：原点左上、y 向下），由 Input.mousePosition 换算；与 Event.current.mousePosition 同量纲。</summary>
        private static Vector2 Pointer()
        {
            Vector3 p = Input.mousePosition;
            return new Vector2(p.x, Screen.height - p.y);
        }

        private bool Clicked(Rect area)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return false;
            if (!area.Contains(_mouse)) return false;
            // 一帧多趟 OnGUI（Layout 已挡掉，但鼠标事件与 Repaint 仍可能都来）：一次点击只允许触发一次动作。
            if (_clickFrame == Time.frameCount) return false;
            _clickFrame = Time.frameCount;
            e.Use();
            return true;
        }

        /// <summary>
        /// 滑条拖拽（数量 / 耐久共用）：指针移出窗口也要能继续拖，所以状态记在字段里而不是靠 IMGUI 热区。
        /// 命中区上下各放宽一份轨道高（细轨道抓不住）。
        /// </summary>
        private void HandleSliderDrag(ref bool dragging, Rect track, bool count)
        {
            Event e = Event.current;
            if (e == null) return;

            if (dragging)
            {
                // 续拖不认 MouseDrag / MouseUp：按住与否看 Input，位置取 Pointer()（指针移出窗口也继续跟随）。
                if (e.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    dragging = false;
                    _dragStartFrame = -1;
                    return;
                }
                ApplySlider(count, Mathf.Clamp01((Pointer().x - track.x) / Mathf.Max(1f, track.width)));
                if (e.type == EventType.MouseDown || e.type == EventType.MouseDrag) e.Use();
                return;
            }

            if (e.type != EventType.MouseDown || e.button != 0) return;

            Rect hit = new Rect(track.x, track.y - track.height, track.width, track.height * 3f);
            if (!hit.Contains(_mouse)) return;

            dragging = true;
            _dragStartFrame = Time.frameCount;
            ApplySlider(count, Mathf.Clamp01((Pointer().x - track.x) / Mathf.Max(1f, track.width)));
            e.Use();
        }

        /// <summary>t 是轨道上的 0..1 位置：数量取 1..MaxCount 的整数，耐久取 0..100 的百分比。</summary>
        private void ApplySlider(bool count, float t)
        {
            if (count)
            {
                _count = Mathf.Clamp(Mathf.RoundToInt(1f + t * (MaxCount - 1)), 1, MaxCount);
                return;
            }

            SetDurability(t * 100f);
        }

        private void SetDurability(float percent)
        {
            _durability = Mathf.Clamp(percent, 0f, 100f);
            _durabilityText = Mathf.RoundToInt(_durability).ToString();
        }

        private void HandleDragAndResize(Rects r)
        {
            Event e = Event.current;
            if (e == null) return;

            if (_dragging)
            {
                // 续拖 / 松手都不押在 MouseDrag / MouseUp 事件上（理由见字段 _dragStartFrame 的注释）。
                if (e.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _dragging = false;
                    _dragStartFrame = -1;
                    _dirty = true;
                    SaveConfig();
                    return;
                }

                Vector2 pointer = Pointer();
                _x = pointer.x - _grab.x;
                _y = pointer.y - _grab.y;
                if (e.type == EventType.MouseDown || e.type == EventType.MouseDrag) e.Use();
                return;
            }

            if (_resizing)
            {
                if (e.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _resizing = false;
                    _dragStartFrame = -1;
                    _dirty = true;
                    SaveConfig();
                    return;
                }

                Vector2 delta = Pointer() - _resizeStart;
                _widthBase = Mathf.Max(MinWidthBase, (_resizeBase.x + delta.x) / Mathf.Max(0.01f, Theme.Scale));
                _heightBase = Mathf.Max(MinHeightBase, (_resizeBase.y + delta.y) / Mathf.Max(0.01f, Theme.Scale));
                if (e.type == EventType.MouseDown || e.type == EventType.MouseDrag) e.Use();
                return;
            }

            if (e.type != EventType.MouseDown || e.button != 0) return;

            if (r.Close.Contains(_mouse)) return;

            // 右下角手柄：拖它改尺寸（尺寸也落盘，见 picker.<id>.width/height）。
            float grip = Mathf.Max(10f * Theme.Scale, Theme.TitleBarHeight * 0.6f);
            Rect handle = new Rect(r.Bounds.xMax - grip, r.Bounds.yMax - grip, grip, grip);
            if (handle.Contains(_mouse))
            {
                _resizing = true;
                _dragStartFrame = Time.frameCount;
                _resizeStart = Pointer();
                _resizeBase = new Vector2(Width, Height);
                e.Use();
                return;
            }

            if (!r.Title.Contains(_mouse)) return;

            _dragging = true;
            _dragStartFrame = Time.frameCount;
            _grab = Pointer() - new Vector2(_x, _y);
            e.Use();
        }

        /// <summary>
        /// 键盘：搜索框 / 耐久框靠自己画的焦点分流（面板打开时游戏键位已被阻断，走 Input 才「一定能收到」）。
        /// Esc：放置模式 → 退出放置模式；正在输入 → 只取消聚焦；否则关窗口（与 PathNav 同一套手感）。
        /// </summary>
        private void HandleKeys()
        {
            if (_keyFrame == Time.frameCount) return;

            // 输入法组合中（Input.compositionString 非空）的 Esc/Enter 属于候选窗，不能拿来取消聚焦/提交。
            bool composing = ImeTextInput.IsComposing();

            if (Input.GetKeyDown(KeyCode.Escape) && !composing)
            {
                _keyFrame = Time.frameCount;
                if (_placing)
                {
                    _placing = false;
                    _searchFocus = false;
                    _searchFocusPending = false;
                    _durabilityFocus = false;
                    _durabilityFocusPending = false;
                    ImeTextInput.Release();
                    return;
                }
                if (_searchFocus || _durabilityFocus)
                {
                    _searchFocus = false;
                    _searchFocusPending = false;
                    _durabilityFocus = false;
                    _durabilityFocusPending = false;
                    ImeTextInput.Release();
                    return;
                }
                Close();
                return;
            }

            if (composing) return;

            if (_durabilityFocus)
            {
                _keyFrame = Time.frameCount;
                if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
                {
                    CommitDurability();
                    return;
                }
                // IMGUI 路径下字符/退格由 TextField 自己处理；只有 IMGUI 不可用时才走旧的 Input 通道。
                if (!ImeTextInput.Available)
                {
                    if (Input.GetKeyDown(KeyCode.Backspace) && _durabilityText.Length > 0)
                    {
                        _durabilityText = _durabilityText.Substring(0, _durabilityText.Length - 1);
                        return;
                    }

                    string digits = Input.inputString;
                    for (int i = 0; i < digits.Length; i++)
                    {
                        char c = digits[i];
                        if (c < '0' || c > '9') continue;
                        if (_durabilityText.Length >= 3) break;
                        _durabilityText += c;
                    }
                }
                return;
            }

            if (!_searchFocus) return;

            _keyFrame = Time.frameCount;
            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) return;

            // IMGUI 路径下筛选随 TextField 的返回值实时更新；旧的 Input 通道只在 IMGUI 不可用时兜底。
            if (!ImeTextInput.Available)
            {
                string buffer = _query;
                if (Input.GetKeyDown(KeyCode.Backspace) && buffer.Length > 0)
                    buffer = buffer.Substring(0, buffer.Length - 1);

                string typed = Input.inputString;
                for (int i = 0; i < typed.Length; i++)
                {
                    char c = typed[i];
                    if (c < ' ' || c == (char)127) continue;   // 回车/退格走上面的判据，不混进关键词
                    if (buffer.Length >= 64) break;
                    buffer += c;
                }
                _query = buffer;
            }
        }

        private void CommitDurability()
        {
            int value;
            if (int.TryParse(_durabilityText, out value)) SetDurability(Mathf.Clamp(value, 0, 100));
            else _durabilityText = Mathf.RoundToInt(_durability).ToString();
            _durabilityFocus = false;
            _durabilityFocusPending = false;
        }

        // ───────────────────────── 持久化 ─────────────────────────

        private void BindConfig()
        {
            LivePlugin plugin = LivePlugin.Instance;
            _config = plugin == null ? null : plugin.Config;
            if (_config == null) return;

            string prefix = "picker." + _id + ".";
            _xEntry = _config.Bind(Section, prefix + "x", DefaultX(), "选择器窗口 X 坐标（像素，缩放无关）");
            _yEntry = _config.Bind(Section, prefix + "y", DefaultY(), "选择器窗口 Y 坐标（像素，缩放无关）");
            _widthEntry = _config.Bind(Section, prefix + "width", WidthBase, "选择器窗口宽度（逻辑像素，乘 GUI 缩放）");
            _heightEntry = _config.Bind(Section, prefix + "height", HeightBase, "选择器窗口高度（逻辑像素，乘 GUI 缩放）");
            _categoryEntry = _config.Bind(Section, prefix + "category", string.Empty,
                "选择器窗口上次选的分类 id（空 = 全部）");

            _categoryId = _categoryEntry != null && _categoryEntry.Value.Length > 0 ? _categoryEntry.Value : null;

            _x = _xEntry.Value;
            _y = _yEntry.Value;
            _widthBase = Mathf.Max(MinWidthBase, _widthEntry.Value);
            _heightBase = Mathf.Max(MinHeightBase, _heightEntry.Value);
        }

        private static float DefaultX() => Mathf.Max(0f, (Screen.width - WidthBase * Theme.Scale) * 0.5f);

        private static float DefaultY() => Mathf.Max(0f, (Screen.height - HeightBase * Theme.Scale) * 0.4f);

        private void SaveConfig()
        {
            if (_config == null || !_dirty)
            {
                _dirty = false;
                return;
            }

            _dirty = false;
            try
            {
                if (_xEntry != null) _xEntry.Value = _x;
                if (_yEntry != null) _yEntry.Value = _y;
                if (_widthEntry != null) _widthEntry.Value = _widthBase;
                if (_heightEntry != null) _heightEntry.Value = _heightBase;
                if (_categoryEntry != null) _categoryEntry.Value = _categoryId ?? string.Empty;
                _config.Save();
            }
            catch (Exception exception)
            {
                LogOnce(exception);
            }
        }

        private void LogOnce(Exception exception)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            LivePlugin.Log?.LogError("[PickerWindow:" + _id + "] " + exception);
        }
    }

    /// <summary>
    /// 「名单型」数据源基类：已添加列表就是某个设置项里的逗号串（旧键原样，加/删立刻写回），
    /// 没有耐久 / 数量 / 放置，「确认」显示「完成」并关窗。子类只提供候选（分类行 / 搜索 / 明细）
    /// 与显示名 —— 搜索的关注列表、矿透、脆皮生物、自动进食四处共用这一套。
    /// </summary>
    internal abstract class PickerListSource : IPickerSource, IPickerOptions
    {
        internal static readonly string[] NoIds = new string[0];

        /// <summary>与旧 IdPicker 同一批分隔符（旧 INI 里的全角逗号/分号也认）。</summary>
        private static readonly char[] Separators = { ',', '\uff0c', ';', '\uff1b' };

        private readonly Func<string> _read;
        private readonly Action<string> _write;
        private readonly List<PickerPick> _picks = new List<PickerPick>();

        /// <summary>已解析的原文：只有它变了才重解析（窗口每帧都会读 Picks/Tokens）。</summary>
        private string _builtRaw;

        /// <summary>名单的数组视图（名单不变时保持同一实例）。</summary>
        private string[] _tokens = NoIds;

        protected PickerListSource(Func<string> read, Action<string> write)
        {
            _read = read;
            _write = write;
        }

        public abstract string Title { get; }
        public abstract int Revision { get; }
        public abstract IReadOnlyList<PickerCategory> Categories { get; }
        public abstract void Search(string query, string category, List<PickerEntry> results);
        public abstract string[] Details(string id);

        /// <summary>条目 id → 玩家看到的文本（已添加列表里也用这个）。</summary>
        protected abstract string DisplayOf(string id);

        public bool SupportsDurability => false;
        public bool SupportsCount => false;
        public int DefaultCount => 1;
        public bool SupportsPlacement => false;
        public bool EditsList => true;
        public bool ClosesOnAdd => false;

        /// <summary>「添加」按钮沿用 picker_add：名单型的语义就是「加进名单」。</summary>
        public string AddText => null;

        public string ConfirmText => L.K("picker_done");

        /// <summary>
        /// 当前名单（已 Trim、去重、保持写入顺序）。数组只在名单真的变化时重建 ——
        /// 调用方（模块每拍的 Sync）拿它做内容/引用比较，不能每帧新分配一个。
        /// </summary>
        internal string[] Tokens
        {
            get
            {
                Sync();
                return _tokens;
            }
        }

        public IReadOnlyList<PickerPick> Picks
        {
            get
            {
                Sync();
                return _picks;
            }
        }

        public string Add(string id, int durability, int count)
        {
            if (string.IsNullOrEmpty(id)) return L.K("picker_no_selection");
            Sync();

            for (int i = 0; i < _picks.Count; i++)
                if (string.Equals(_picks[i].Id, id, StringComparison.OrdinalIgnoreCase)) return string.Empty;

            _picks.Add(new PickerPick { Id = id, Display = DisplayOf(id), Count = 1 });
            Flush();
            return string.Empty;
        }

        public void Remove(int index)
        {
            Sync();
            if (index < 0 || index >= _picks.Count) return;
            _picks.RemoveAt(index);
            Flush();
        }

        public virtual string Confirm(Vector2? target) => string.Empty;

        /// <summary>原文 → 名单；写回格式与旧 IdPicker 一致（逗号串），旧配置不需要任何迁移。</summary>
        private void Sync()
        {
            string raw = _read == null ? string.Empty : _read() ?? string.Empty;
            if (string.Equals(raw, _builtRaw, StringComparison.Ordinal)) return;

            _builtRaw = raw;
            _picks.Clear();

            string[] tokens = raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string id = tokens[i].Trim();
                if (id.Length == 0) continue;

                bool duplicate = false;
                for (int j = 0; j < _picks.Count; j++)
                {
                    if (!string.Equals(_picks[j].Id, id, StringComparison.OrdinalIgnoreCase)) continue;
                    duplicate = true;
                    break;
                }
                if (duplicate) continue;

                _picks.Add(new PickerPick { Id = id, Display = DisplayOf(id), Count = 1 });
            }

            RebuildTokens();
        }

        /// <summary>名单 → 原文（这里不能再走 Sync，否则会把刚加的条目按旧原文抹掉）。</summary>
        private void Flush()
        {
            if (_write == null) return;

            RebuildTokens();
            _builtRaw = string.Join(",", _tokens);
            _write(_builtRaw);
        }

        private void RebuildTokens()
        {
            if (_picks.Count == 0)
            {
                _tokens = NoIds;
                return;
            }

            string[] ids = new string[_picks.Count];
            for (int i = 0; i < _picks.Count; i++) ids[i] = _picks[i].Id;
            _tokens = ids;
        }
    }
}
