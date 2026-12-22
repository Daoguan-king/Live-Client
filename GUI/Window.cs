using System;
using System.Collections.Generic;
using Live.Core;
using UnityEngine;
using UGUI = UnityEngine.GUI;

namespace Live.GUI
{
    internal enum CaptureKind
    {
        None,
        ModuleKey,
        OpenKey
    }

    /// <summary>窗口内的动作按钮（点一次执行一次，不持久化，标签按语言实时取）。</summary>
    internal sealed class GuiAction
    {
        internal readonly Func<string> GetText;
        internal readonly Action Invoke;

        internal GuiAction(Func<string> getText, Action invoke)
        {
            GetText = getText;
            Invoke = invoke;
        }

        internal string Text => GetText == null ? string.Empty : GetText();
    }

    /// <summary>
    /// 一帧内的共享 GUI 状态：鼠标位置、事件消费标记、展开/下拉/编辑/捕获等临时状态。
    /// 由 ClickGuiManager 每帧重置，窗口与设置面板都从这里读写。
    /// </summary>
    internal sealed class GuiContext
    {
        internal ModuleManager Modules;

        internal Event E;
        internal Vector2 Mouse;
        internal bool MouseConsumed;

        /// <summary>滚轮反转（界面设置的 BoolSetting，由 ClickGuiManager.RenderFrame 每帧写入）。</summary>
        internal bool InvertScroll;

        internal GuiWindow Current;
        internal GuiWindow MouseTarget;
        internal GuiWindow DragWindow;

        internal readonly HashSet<string> Expanded = new HashSet<string>();

        internal string OpenEnum;
        internal string DragSlider;

        /// <summary>当前进入编辑态的设置项：TextSetting（文本）或 SliderSetting（数值直接输入），同一时刻只有一个。</summary>
        internal Live.Core.Setting EditTarget;
        internal string EditBuffer = string.Empty;

        internal bool IsEditing(Live.Core.Setting setting)
        {
            return setting != null && ReferenceEquals(EditTarget, setting);
        }

        /// <summary>编辑态光标索引（0..EditBuffer.Length）：方向键/Home/End/Delete 与插入都靠它。</summary>
        internal int EditCaret;
        internal int EditFrame;

        /// <summary>编辑态是否走 IMGUI 原生 TextField（中文输入法）；false 时走旧的 Event.character 自绘兜底。</summary>
        internal bool EditIme;
        /// <summary>进入编辑后的首趟需要把 IMGUI 键盘焦点交给输入框（只请求一次，由 ImeTextInput 清零）。</summary>
        internal bool EditFocusPending;
        /// <summary>上一趟绘制后 TextField 是否真的占着 keyboardControl（焦点没交接成功时退回旧键盘路径）。</summary>
        internal bool EditImeFocused;
        /// <summary>正在编辑的输入框在 GUI 屏幕坐标（左上原点）下的矩形：点在框内不提交，交给 IMGUI 定位光标。</summary>
        internal Rect EditFieldScreen;

        internal CaptureKind Capture = CaptureKind.None;

        /// <summary>进入捕获/编辑的那一帧：同帧的鼠标/按键事件属于「点住那一行」本身，不能当成要绑的键。</summary>
        internal int CaptureFrame;
        internal KeybindSetting CaptureTarget;

        internal bool IsExpanded(string moduleKey)
        {
            return moduleKey != null && Expanded.Contains(moduleKey);
        }

        internal void ToggleExpanded(string moduleKey)
        {
            if (moduleKey == null) return;

            if (Expanded.Remove(moduleKey))
            {
                // 收起模块弹层时一并收起它的颜色选择器，再展开回到「只有标签+色块」的默认态。
                string prefix = moduleKey + "/";
                ExpandedColors.RemoveWhere(id => id.StartsWith(prefix, StringComparison.Ordinal));
                return;
            }

            Expanded.Add(moduleKey);
        }

        /// <summary>展开中的颜色选择器（owner/key）。默认全部收起：只有点色块才展开 R/G/B 三行。
        /// 每个 setting 各自一条记录，同一弹层里多个颜色项可同时展开、互不串扰；
        /// 状态放在 Context 里，因此同一帧的多趟 OnGUI（Layout/Repaint）看到的是同一份。</summary>
        internal readonly HashSet<string> ExpandedColors = new HashSet<string>();

        internal bool IsColorOpen(string owner, string key)
        {
            return owner != null && key != null && ExpandedColors.Contains(owner + "/" + key);
        }

        internal void SetColorOpen(string owner, string key, bool open)
        {
            if (owner == null || key == null) return;
            string id = owner + "/" + key;
            if (open) ExpandedColors.Add(id);
            else ExpandedColors.Remove(id);
        }

        internal bool IsEnumOpen(string owner, string key)
        {
            return OpenEnum != null && OpenEnum == owner + "/" + key;
        }

        internal string EnumKey(string owner, string key) => owner + "/" + key;

        internal void ClearTransient()
        {
            OpenEnum = null;
            ExpandedColors.Clear();
            DragSlider = null;
            DragWindow = null;
            EditTarget = null;
            EditBuffer = string.Empty;
            EditCaret = 0;
            EditIme = false;
            EditFocusPending = false;
            EditImeFocused = false;
            EditFieldScreen = new Rect(0f, 0f, 0f, 0f);
            ImeTextInput.Release();
            Capture = CaptureKind.None;
            CaptureTarget = null;
        }
    }

    /// <summary>
    /// 一个可拖拽的窗口（Wurst 的 ClickGui Window）：标题栏拖动/折叠、内容滚动、
    /// 位置钳制在屏幕内（并避开底部提示条）。几何在 Layout 阶段按 Theme 尺寸算好，
    /// Draw 阶段只绘制与处理事件，因此命中判定与绘制用同一坐标系。
    ///
    /// 两种内容来源：
    ///   * 分类窗口 —— Category 非空，内容是该分类的模块行（可展开设置面板）
    ///   * 界面设置窗口 —— Category 为空，内容是固定的设置项列表 + 动作按钮
    /// </summary>
    internal sealed class GuiWindow
    {
        internal readonly ModuleCategory Category;
        internal readonly string Id;

        private readonly string _title;
        private readonly IReadOnlyList<Live.Core.Setting> _settings;
        private readonly IReadOnlyList<GuiAction> _actions;

        internal float X;
        internal float Y;
        internal bool Collapsed;
        internal float Scroll;

        internal Rect Bounds;
        internal float ContentHeight;
        internal float ViewHeight;

        private bool _dragging;
        private Vector2 _grab;
        private int _dragStartFrame = -1;
        private bool _scrollDragging;
        private float _scrollGrab;
        private int _scrollStartFrame = -1;
        private List<ModuleBase> _modules;
        private int _stamp = -1;

        internal GuiWindow(ModuleCategory category, float x, float y)
        {
            Category = category;
            Id = category == null ? "Window" : category.Id;
            X = x;
            Y = y;
        }

        internal GuiWindow(string id, string title, IReadOnlyList<Live.Core.Setting> settings,
            IReadOnlyList<GuiAction> actions, float x, float y)
        {
            Category = null;
            Id = id;
            _title = title;
            _settings = settings;
            _actions = actions;
            X = x;
            Y = y;
        }

        internal bool IsCategory => Category != null;

        internal string Title => _title ?? (Category == null ? string.Empty : Category.DisplayName);

        internal bool Contains(Vector2 p) => Bounds.Contains(p);

        private List<ModuleBase> Modules(ModuleManager manager)
        {
            int stamp = manager == null ? 0 : manager.Modules.Count;
            if (_modules == null || stamp != _stamp)
            {
                _modules = manager == null ? new List<ModuleBase>() : manager.GetCategory(Category);
                _stamp = stamp;
            }
            return _modules;
        }

        internal void Layout(GuiContext ctx)
        {
            float rh = Theme.RowHeight;
            float titleH = Theme.TitleBarHeight;

            ContentHeight = Mathf.Max(rh, MeasureContent(ctx));

            float maxView = Theme.MaxViewHeight;
            ViewHeight = Collapsed ? 0f : Mathf.Min(ContentHeight, maxView);
            Scroll = Mathf.Clamp(Scroll, 0f, Mathf.Max(0f, ContentHeight - ViewHeight));

            ClampPosition();
            Bounds = new Rect(X, Y, Theme.WindowWidth, titleH + ViewHeight);
        }

        /// <summary>内容自然高度：设置窗口=设置项+按钮，分类窗口=模块行（含展开的设置面板）。</summary>
        private float MeasureContent(GuiContext ctx)
        {
            float rh = Theme.RowHeight;

            if (_settings != null)
            {
                float height = SettingsPopup.Measure(ctx, Id, _settings);
                if (_actions != null) height += _actions.Count * rh;
                return height;
            }

            List<ModuleBase> modules = Modules(ctx.Modules);
            if (modules == null || modules.Count == 0) return rh;

            float content = 0f;
            for (int i = 0; i < modules.Count; i++)
            {
                ModuleBase module = modules[i];
                content += rh;
                if (ctx.IsExpanded(module.Name))
                    content += SettingsPopup.Measure(ctx, module.Name, module.Settings);
            }
            return content;
        }

        internal void Render(GuiContext ctx)
        {
            if (ctx.E == null) return;

            float titleH = Theme.TitleBarHeight;
            float width = Bounds.width;
            bool interactive = ReferenceEquals(ctx.MouseTarget, this);

            Rect titleRect = new Rect(Bounds.x, Bounds.y, width, titleH);
            Rect bodyRect = new Rect(Bounds.x, Bounds.y + titleH, width, ViewHeight);

            Draw.Fill(Bounds, Theme.WindowBody);
            if (ViewHeight > 0f) Draw.Fill(bodyRect, Theme.WindowBody);
            Draw.Fill(titleRect, Theme.TitleBackground);

            float arrowSize = Mathf.Max(Theme.OutlineWidth * 3f, titleH * 0.5f);
            Rect arrowRect = new Rect(Bounds.x + (titleH - arrowSize) * 0.5f,
                Bounds.y + (titleH - arrowSize) * 0.5f, arrowSize, arrowSize);
            Rect arrowHit = new Rect(Bounds.x, Bounds.y, titleH, titleH);

            Draw.Arrow(arrowRect, !Collapsed, Theme.WithAlpha(Color.black, 0.75f));
            Draw.Text(new Rect(Bounds.x + titleH, Bounds.y, Mathf.Max(0f, width - titleH * 2f), titleH),
                Title, GuiStyles.Center, Theme.WithAlpha(Color.black, 0.85f));

            if (ViewHeight > 0f) DrawContent(ctx, bodyRect, interactive);

            Draw.Border(Bounds, Theme.WindowOutline, Theme.OutlineWidth);
            HandleEvents(ctx, interactive, titleRect, arrowHit, bodyRect);
        }

        private void DrawContent(GuiContext ctx, Rect bodyRect, bool interactive)
        {
            float rh = Theme.RowHeight;
            Vector2 local = ctx.Mouse - new Vector2(bodyRect.x, bodyRect.y);

            // 滚动条交互必须先于行/控件处理：滑块贴在内容右缘，若等控件先判定 MouseDown，
            // 贴着边缘的点击会先被行或设置项吃掉，滚动条永远收不到按下。
            HandleScrollBar(ctx, bodyRect, local, interactive);

            UGUI.BeginGroup(bodyRect);
            try
            {
                float y = -Scroll;

                if (_settings != null)
                {
                    y = DrawSettingsContent(ctx, bodyRect, local, interactive, y);
                }
                else
                {
                    List<ModuleBase> modules = Modules(ctx.Modules);
                    if (modules == null || modules.Count == 0)
                    {
                        Draw.Text(new Rect(Theme.Padding, y, Mathf.Max(0f, bodyRect.width - Theme.Padding * 2f), rh),
                            L.K("no_modules_in_this_category"), GuiStyles.Left, Theme.TextDim);
                    }
                    else
                    {
                        for (int i = 0; i < modules.Count; i++)
                        {
                            ModuleBase module = modules[i];
                            ModuleRow.Render(ctx, module, new Rect(0f, y, bodyRect.width, rh), local, interactive);
                            y += rh;

                            if (!ctx.IsExpanded(module.Name)) continue;
                            float settingsHeight = SettingsPopup.Measure(ctx, module.Name, module.Settings);
                            if (settingsHeight <= 0f) continue;
                            SettingsPopup.Render(ctx, new Rect(0f, y, bodyRect.width, settingsHeight),
                                module.Name, module.Settings, local, interactive);
                            y += settingsHeight;
                        }
                    }
                }

                if (ContentHeight > ViewHeight) DrawScrollBar(bodyRect);
            }
            finally
            {
                UGUI.EndGroup();
            }
        }

        /// <summary>界面设置窗口内容：设置项（缩放/不透明度/强调色）+ 动作按钮。</summary>
        private float DrawSettingsContent(GuiContext ctx, Rect bodyRect, Vector2 local, bool interactive, float y)
        {
            float rh = Theme.RowHeight;

            float settingsHeight = SettingsPopup.Measure(ctx, Id, _settings);
            if (settingsHeight > 0f)
            {
                SettingsPopup.Render(ctx, new Rect(0f, y, bodyRect.width, settingsHeight), Id, _settings, local, interactive);
                y += settingsHeight;
            }

            if (_actions == null) return y;

            for (int i = 0; i < _actions.Count; i++)
            {
                GuiAction action = _actions[i];
                if (SettingsPopup.Button(ctx, new Rect(0f, y, bodyRect.width, rh), action, local, interactive))
                    action.Invoke();
                y += rh;
            }
            return y;
        }

        /// <summary>滚动条几何（bodyRect 局部坐标）：滑块高按可见比例、至少 RowHeight*0.8；span 为滑块可走的像素行程。</summary>
        private void ScrollGeometry(Rect bodyRect, out float thumbHeight, out float thumbY, out float span, out float maxScroll)
        {
            float ratio = Mathf.Clamp01(ViewHeight / Mathf.Max(1f, ContentHeight));
            thumbHeight = Mathf.Min(bodyRect.height, Mathf.Max(Theme.RowHeight * 0.8f, bodyRect.height * ratio));
            span = Mathf.Max(1f, bodyRect.height - thumbHeight);
            maxScroll = Mathf.Max(0f, ContentHeight - ViewHeight);
            float t = maxScroll <= 0f ? 0f : Mathf.Clamp01(Scroll / maxScroll);
            thumbY = span * t;
        }

        /// <summary>
        /// 垂直滚动条交互：抓取带 = max(ScrollBarWidth, 8*Scale)（可见轨道 5px@Scale1，抓取带留到 8px 更宽容）。
        /// 滑块：MouseDown 命中即抓住，之后每趟用 Input.GetMouseButton(0)/Pointer() 轮询续拖（本游戏 OnGUI 的
        /// MouseDrag/MouseUp 事件不可靠，理由同 SettingsPopup.Slider），指针移出窗口也继续跟随，松手结束。
        /// 轨道空白：翻一页（与 PickerWindow 的滚动条同语义），方向由点击在滑块上方/下方决定。
        /// 命中在行/控件之前处理并消费事件，贴着右缘的点击不会点穿到下层控件。
        /// </summary>
        private void HandleScrollBar(GuiContext ctx, Rect bodyRect, Vector2 local, bool interactive)
        {
            Event e = ctx.E;
            if (e == null) return;

            if (_scrollDragging)
            {
                if (e.type == EventType.MouseUp || (Time.frameCount != _scrollStartFrame && !Input.GetMouseButton(0)))
                {
                    _scrollDragging = false;
                    _scrollStartFrame = -1;
                    return;
                }
                float thumbHeight, thumbY, span, maxScroll;
                ScrollGeometry(bodyRect, out thumbHeight, out thumbY, out span, out maxScroll);
                float localY = Pointer().y - bodyRect.y;
                float t = Mathf.Clamp01((localY - _scrollGrab) / span);
                Scroll = Mathf.Clamp(t * maxScroll, 0f, maxScroll);
                ctx.MouseConsumed = true;
                return;
            }

            if (!interactive || ctx.MouseConsumed) return;
            if (e.type != EventType.MouseDown || e.button != 0) return;

            float th, ty, sp, ms;
            ScrollGeometry(bodyRect, out th, out ty, out sp, out ms);
            if (ContentHeight <= ViewHeight || ms <= 0f) return;

            float zone = Mathf.Max(Theme.ScrollBarWidth, 8f * Theme.Scale);
            Rect zoneRect = new Rect(bodyRect.width - zone, 0f, zone, bodyRect.height);
            if (!zoneRect.Contains(local)) return;

            Rect thumbRect = new Rect(bodyRect.width - zone, ty, zone, th);
            if (thumbRect.Contains(local))
            {
                _scrollDragging = true;
                _scrollStartFrame = Time.frameCount;
                _scrollGrab = (Pointer().y - bodyRect.y) - ty;
            }
            else
            {
                float page = Mathf.Max(Theme.RowHeight, ViewHeight - Theme.RowHeight);
                float dir = local.y < ty ? -1f : 1f;
                Scroll = Mathf.Clamp(Scroll + dir * page, 0f, ms);
            }
            ctx.MouseConsumed = true;
            e.Use();
        }

        private void DrawScrollBar(Rect bodyRect)
        {
            float trackWidth = Theme.ScrollBarWidth;
            float x = bodyRect.width - trackWidth;
            Draw.Fill(new Rect(x, 0f, trackWidth, bodyRect.height), Theme.WithAlpha(Color.black, 0.35f));

            float thumbHeight, thumbY, span, maxScroll;
            ScrollGeometry(bodyRect, out thumbHeight, out thumbY, out span, out maxScroll);
            Draw.Fill(new Rect(x, thumbY, trackWidth, thumbHeight),
                Theme.WithAlpha(Theme.Accent, _scrollDragging ? 1f : 0.85f));
        }

        /// <summary>
        /// 释放拖拽锁：拖拽期间的 MouseUp 只有在 GUI 仍绘制时才收得到，
        /// 关闭/停绘后必须主动解锁，否则重开 GUI 后窗口会「粘」在鼠标上。
        /// </summary>
        internal void ReleaseDrag()
        {
            _dragging = false;
            _dragStartFrame = -1;
            _scrollDragging = false;
            _scrollStartFrame = -1;
        }

        /// <summary>当前指针（GUI 坐标：原点左上、y 向下），由 Input.mousePosition 换算；与 Event.current.mousePosition 同量纲。</summary>
        private static Vector2 Pointer()
        {
            Vector3 p = Input.mousePosition;
            return new Vector2(p.x, Screen.height - p.y);
        }

        private void HandleEvents(GuiContext ctx, bool interactive, Rect titleRect, Rect arrowHit, Rect bodyRect)
        {
            Event e = ctx.E;
            EventType type = e.type;

            if (_dragging)
            {
                // 标题栏拖拽同样不押在 MouseDrag / MouseUp 事件上（理由见 SettingsPopup.Slider）：
                // 是否还按着只看 Input.GetMouseButton(0)，位置取 Input.mousePosition；按键松开那一趟收尾。
                // 起点那一帧不判「已松手」：极快的点按（按下与松开同一帧）不该被当成松手而丢掉这次拖拽的开始。
                if (type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _dragging = false;
                }
                else
                {
                    Vector2 pointer = Pointer();
                    X = pointer.x - _grab.x;
                    Y = pointer.y - _grab.y;
                    ClampPosition();
                    ctx.MouseConsumed = true;
                }
            }

            if (!interactive || ctx.MouseConsumed) return;

            if (type == EventType.MouseDown && e.button == 0 && titleRect.Contains(ctx.Mouse))
            {
                ctx.MouseConsumed = true;
                e.Use();
                if (arrowHit.Contains(ctx.Mouse))
                {
                    Collapsed = !Collapsed;
                }
                else
                {
                    _dragging = true;
                    _dragStartFrame = Time.frameCount;
                    // 抓取偏移与续拖用同一个坐标源（Input 换算），避免首帧因两种鼠标源取整差跳一下。
                    _grab = Pointer() - new Vector2(X, Y);
                }
                return;
            }

            if (type == EventType.ScrollWheel && bodyRect.Contains(ctx.Mouse) && ContentHeight > ViewHeight)
            {
                ctx.MouseConsumed = true;
                e.Use();
                // 全仓库唯一的滚轮方向读取点：滚轮向上 = 内容上移（Scroll 减小），反转时取反。
                float dir = e.delta.y > 0f ? -1f : 1f;
                if (ctx.InvertScroll) dir = -dir;
                Scroll = Mathf.Clamp(Scroll + dir * Theme.RowHeight * 2f, 0f,
                    Mathf.Max(0f, ContentHeight - ViewHeight));
            }
        }

        /// <summary>位置钳制：整体留在屏幕内，底部为开关键提示条预留一条带，避免与窗口重叠。</summary>
        private void ClampPosition()
        {
            float width = Theme.WindowWidth;
            float height = Theme.TitleBarHeight + ViewHeight;
            X = Mathf.Clamp(X, 0f, Mathf.Max(0f, Screen.width - width));
            Y = Mathf.Clamp(Y, 0f, Mathf.Max(0f, Screen.height - height - Theme.FooterReserve));
        }
    }
}
