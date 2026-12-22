using System;
using System.Collections.Generic;
using Live.Core;
using UnityEngine;
using UGUI = UnityEngine.GUI;
using CoreSetting = Live.Core.Setting;

namespace Live.GUI
{
    /// <summary>
    /// 「模块调试」浮动窗口（ClickGUI 内嵌，绘制在所有普通窗口之上；由界面设置的「模块调试」按钮开/关）。
    /// 汇总所有带 IsDebug 设置项的模块（ModuleManager 标记的 debug_timing / diag），
    /// 用 SettingsPopup.Measure / Render 原样绘制这些设置项——因此 Bool/Enum/Slider 等控件与普通设置弹层完全一致。
    ///
    /// 可见性隔离：只有本窗口 Layout 与 Render 期间才把 CoreSetting.IncludeDebug 置 true，并一律在 try/finally 中还原。
    /// 普通模块设置弹层在别的时机读取 CoreSetting.IsVisible()，所以 IsDebug 项在那里自动消失，且本窗口未打开时零影响。
    ///
    /// 状态全部在内存里（开关、位置、滚动），不写任何配置项。
    /// 异常策略：调用方 ClickGuiManager.Render 的 try/catch 兜底；本窗口内部所有 IncludeDebug 修改都走 try/finally。
    /// </summary>
    internal sealed class ModuleDebugWindow
    {
        private const float WidthBase = 260f;
        private const float MaxHeightFraction = 0.62f;
        private const float MinVisibleRows = 3f;

        private readonly List<ModuleBase> _modules = new List<ModuleBase>();
        private readonly Dictionary<ModuleBase, List<CoreSetting>> _debugSettings = new Dictionary<ModuleBase, List<CoreSetting>>();
        private int _dataFrame = -1;
        private int _dataModuleCount = -1;

        private bool _open;
        private bool _positioned;
        private float _x;
        private float _y;
        private float _width;
        private float _contentHeight;
        private float _viewHeight;
        private float _scroll;
        private bool _dragging;
        private Vector2 _grab;
        private int _dragStartFrame = -1;
        private bool _scrollDragging;
        private float _scrollGrab;
        private int _scrollStartFrame = -1;
        private int _clickFrame = -1;
        private Rect _bounds;

        internal bool Visible => _open;
        internal Rect Bounds => _bounds;
        internal bool Contains(Vector2 p) => _open && _bounds.Contains(p);

        internal void Toggle()
        {
            if (_open) Close();
            else Open();
        }

        internal void Open()
        {
            if (_open) return;
            _open = true;
            _positioned = false;
            _scroll = 0f;
            _dragging = false;
            _scrollDragging = false;
            _scrollStartFrame = -1;
        }

        internal void Close()
        {
            _open = false;
            _dragging = false;
            _scrollDragging = false;
            _scrollStartFrame = -1;
            _scroll = 0f;
        }

        /// <summary>GUI 关闭/重建时释放拖拽锁（鼠标键可能已在别处松开，必须主动复位）。</summary>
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

        private static string Owner(ModuleBase module) => "ModuleDebug/" + module.Name;

        private void RefreshData(GuiContext ctx)
        {
            ModuleManager manager = ctx == null ? null : ctx.Modules;
            int count = manager == null ? 0 : manager.Modules.Count;
            if (_dataFrame == Time.frameCount && _dataModuleCount == count) return;
            _dataFrame = Time.frameCount;
            _dataModuleCount = count;

            _modules.Clear();
            _debugSettings.Clear();
            if (manager == null) return;

            IReadOnlyList<ModuleBase> all = manager.Modules;
            for (int i = 0; i < all.Count; i++)
            {
                ModuleBase module = all[i];
                if (module == null || module.Settings == null) continue;

                List<CoreSetting> list = null;
                for (int j = 0; j < module.Settings.Count; j++)
                {
                    CoreSetting setting = module.Settings[j];
                    if (setting == null || !setting.IsDebug) continue;
                    if (list == null) list = new List<CoreSetting>();
                    list.Add(setting);
                }
                if (list == null) continue;

                _modules.Add(module);
                _debugSettings[module] = list;
            }

            _modules.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCulture));
        }

        internal void Layout(GuiContext ctx)
        {
            if (!_open || ctx == null)
            {
                _bounds = new Rect(0f, 0f, 0f, 0f);
                return;
            }
            RefreshData(ctx);

            float width = WidthBase * Theme.Scale;
            float rh = Theme.RowHeight;
            float titleH = Theme.TitleBarHeight;
            float padding = Theme.Padding;

            float content;
            bool previous = CoreSetting.IncludeDebug;
            CoreSetting.IncludeDebug = true;
            try
            {
                content = padding;
                if (_modules.Count == 0)
                {
                    content += rh;
                }
                else
                {
                    for (int i = 0; i < _modules.Count; i++)
                    {
                        ModuleBase module = _modules[i];
                        content += rh; // 模块显示名标题行
                        content += SettingsPopup.Measure(ctx, Owner(module), _debugSettings[module]);
                    }
                }
                content += padding;
            }
            finally
            {
                CoreSetting.IncludeDebug = previous;
            }

            _width = width;
            _contentHeight = Mathf.Max(rh, content);
            float maxView = Mathf.Max(rh * MinVisibleRows, Mathf.Min(Screen.height * MaxHeightFraction,
                Screen.height - titleH - Theme.FooterReserve - padding * 2f));
            _viewHeight = Mathf.Min(_contentHeight, maxView);
            _scroll = Mathf.Clamp(_scroll, 0f, Mathf.Max(0f, _contentHeight - _viewHeight));

            if (!_positioned)
            {
                _positioned = true;
                _x = (Screen.width - width) * 0.5f;
                _y = Mathf.Max(0f, Screen.height * 0.12f);
            }
            ClampPosition();
            _bounds = new Rect(_x, _y, _width, titleH + _viewHeight);
        }

        internal void Render(GuiContext ctx)
        {
            if (!_open || ctx == null) return;
            Event e = ctx.E;
            if (e == null) return;

            EventType type = e.type;
            int button = e.button;
            Vector2 mouse = ctx.Mouse;
            float titleH = Theme.TitleBarHeight;
            Rect titleRect = new Rect(_bounds.x, _bounds.y, _bounds.width, titleH);
            Rect bodyRect = new Rect(_bounds.x, _bounds.y + titleH, _bounds.width, _viewHeight);
            Rect closeRect = new Rect(_bounds.xMax - titleH, _bounds.y, titleH, titleH);
            bool overWindow = _bounds.Contains(mouse);
            bool interactive = overWindow && !ctx.MouseConsumed;

            // 外框与标题栏
            Draw.Fill(_bounds, Theme.WindowBody);
            if (_viewHeight > 0f) Draw.Fill(bodyRect, Theme.WindowBody);
            Draw.Fill(titleRect, Theme.TitleBackground);
            Draw.Border(_bounds, Theme.WindowOutline, Theme.OutlineWidth);

            bool hotClose = interactive && closeRect.Contains(mouse);
            Draw.Text(new Rect(_bounds.x + titleH * 0.6f, _bounds.y,
                    Mathf.Max(0f, _bounds.width - titleH * 1.6f), titleH),
                L.K("moduledebug_title"), GuiStyles.Center, Theme.WithAlpha(Color.black, 0.85f));
            Draw.Text(closeRect, "×", GuiStyles.Center,
                hotClose ? Theme.WithAlpha(Color.black, 0.95f) : Theme.WithAlpha(Color.black, 0.7f));

            // 内容：IncludeDebug 只在 SettingsPopup 测量/绘制期间打开，finally 还原。
            if (_viewHeight > 0f) DrawContent(ctx, bodyRect, interactive);

            // 标题栏拖拽（与 Window.cs 同套轮询写法，不押在 MouseDrag/MouseUp 事件上）：
            // 是否还按着只看 Input.GetMouseButton(0)，位置取 Input.mousePosition；
            // 按下那一帧不判松手（极快点击不丢拖拽起点），松手时不需要落盘（本窗口不持久化）。
            if (_dragging)
            {
                if (type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _dragging = false;
                    _dragStartFrame = -1;
                }
                else
                {
                    Vector2 pointer = Pointer();
                    _x = pointer.x - _grab.x;
                    _y = pointer.y - _grab.y;
                    ClampPosition();
                    _bounds = new Rect(_x, _y, _width, titleH + _viewHeight);
                    ctx.MouseConsumed = true;
                }
            }

            if (ctx.MouseConsumed) return;

            if (type == EventType.MouseDown && button == 0 && overWindow && _clickFrame != Time.frameCount)
            {
                _clickFrame = Time.frameCount;
                if (interactive && closeRect.Contains(mouse))
                {
                    ctx.MouseConsumed = true;
                    e.Use();
                    Close();
                    return;
                }
                if (interactive && titleRect.Contains(mouse))
                {
                    ctx.MouseConsumed = true;
                    e.Use();
                    _dragging = true;
                    _dragStartFrame = Time.frameCount;
                    // 抓取偏移与续拖用同一个坐标源（Input 换算），避免首帧因两种鼠标源取整差跳一下。
                    _grab = Pointer() - new Vector2(_x, _y);
                    return;
                }
                // 命中设置项时 SettingsPopup 已消费；剩余点击一律吞掉，不落到下层窗口/底栏。
                if (!ctx.MouseConsumed)
                {
                    ctx.MouseConsumed = true;
                    e.Use();
                }
                return;
            }

            if (interactive && type == EventType.ScrollWheel && bodyRect.Contains(mouse) && _contentHeight > _viewHeight)
            {
                ctx.MouseConsumed = true;
                e.Use();
                float dir = e.delta.y > 0f ? -1f : 1f;
                if (ctx.InvertScroll) dir = -dir;
                _scroll = Mathf.Clamp(_scroll + dir * Theme.RowHeight * 2f, 0f,
                    Mathf.Max(0f, _contentHeight - _viewHeight));
            }
        }

        /// <summary>滚动条几何（局部坐标）：滑块高按可见比例、至少 RowHeight*0.8；span 为滑块可走的像素行程。</summary>
        private void ScrollGeometry(Rect bodyRect, out float thumbHeight, out float thumbY, out float span, out float maxScroll)
        {
            float ratio = Mathf.Clamp01(_viewHeight / Mathf.Max(1f, _contentHeight));
            thumbHeight = Mathf.Min(bodyRect.height, Mathf.Max(Theme.RowHeight * 0.8f, bodyRect.height * ratio));
            span = Mathf.Max(1f, bodyRect.height - thumbHeight);
            maxScroll = Mathf.Max(0f, _contentHeight - _viewHeight);
            float t = maxScroll <= 0f ? 0f : Mathf.Clamp01(_scroll / maxScroll);
            thumbY = span * t;
        }

        /// <summary>
        /// 垂直滚动条交互（与 Window.cs 同套写法）：
        ///   · 抓取带 = max(Theme.ScrollBarWidth, 8*Theme.Scale)（可见轨道 5px@Scale1，抓取带留到 8px 更宽容）；
        ///   · 滑块：MouseDown 命中即抓住，之后每趟 OnGUI 用 Input.GetMouseButton(0) + Input.mousePosition 轮询续拖
        ///     （本游戏 OnGUI 的 MouseDrag/MouseUp 投递不可靠），指针移出窗口也继续跟随；
        ///     MouseUp 或 (frame != 起始帧 && !GetMouseButton(0)) 收尾；
        ///   · 轨道空白：翻一页（方向由点击在滑块上方/下方决定）。
        /// 在设置项/模块行之前调用并 e.Use()，贴着右缘的点击不会点穿到内容控件。
        /// </summary>
        private void HandleScrollBar(GuiContext ctx, Rect bodyRect, Vector2 localMouse, bool interactive)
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
                _scroll = Mathf.Clamp(t * maxScroll, 0f, maxScroll);
                ctx.MouseConsumed = true;
                return;
            }

            if (!interactive || ctx.MouseConsumed) return;
            if (e.type != EventType.MouseDown || e.button != 0) return;

            float th, ty, sp, ms;
            ScrollGeometry(bodyRect, out th, out ty, out sp, out ms);
            if (_contentHeight <= _viewHeight || ms <= 0f) return;

            float zone = Mathf.Max(Theme.ScrollBarWidth, 8f * Theme.Scale);
            Rect zoneRect = new Rect(bodyRect.width - zone, 0f, zone, bodyRect.height);
            if (!zoneRect.Contains(localMouse)) return;

            Rect thumbRect = new Rect(bodyRect.width - zone, ty, zone, th);
            if (thumbRect.Contains(localMouse))
            {
                _scrollDragging = true;
                _scrollStartFrame = Time.frameCount;
                _scrollGrab = (Pointer().y - bodyRect.y) - ty;
            }
            else
            {
                float page = Mathf.Max(Theme.RowHeight, _viewHeight - Theme.RowHeight);
                float dir = localMouse.y < ty ? -1f : 1f;
                _scroll = Mathf.Clamp(_scroll + dir * page, 0f, ms);
            }
            ctx.MouseConsumed = true;
            e.Use();
        }

        private void DrawContent(GuiContext ctx, Rect bodyRect, bool interactive)
        {
            Vector2 localMouse = ctx.Mouse - new Vector2(bodyRect.x, bodyRect.y);
            // 滚动条交互必须先于设置项/模块行：滑块贴在内容右缘，贴着右缘的点击要先归滚动条。
            HandleScrollBar(ctx, bodyRect, localMouse, interactive);
            UGUI.BeginGroup(bodyRect);
            try
            {
                float width = bodyRect.width;
                float y = -_scroll + Theme.Padding;

                if (_modules.Count == 0)
                {
                    Draw.Text(new Rect(Theme.Padding, y, Mathf.Max(0f, width - Theme.Padding * 2f), Theme.RowHeight),
                        L.K("moduledebug_empty"), GuiStyles.Left, Theme.TextDim);
                }
                else
                {
                    bool previous = CoreSetting.IncludeDebug;
                    CoreSetting.IncludeDebug = true;
                    try
                    {
                        for (int i = 0; i < _modules.Count; i++)
                        {
                            ModuleBase module = _modules[i];
                            List<CoreSetting> settings = _debugSettings[module];

                            Draw.Fill(new Rect(0f, y, width, Theme.RowHeight), Theme.WithAlpha(Theme.Accent, 0.16f));
                            Draw.Text(new Rect(Theme.Padding, y, Mathf.Max(0f, width - Theme.Padding * 2f), Theme.RowHeight),
                                module.DisplayName, GuiStyles.Left, Theme.Text);
                            y += Theme.RowHeight;

                            string owner = Owner(module);
                            float height = SettingsPopup.Measure(ctx, owner, settings);
                            if (height <= 0f) continue;
                            SettingsPopup.Render(ctx, new Rect(0f, y, width, height), owner, settings, localMouse, interactive);
                            y += height;
                        }
                    }
                    finally
                    {
                        CoreSetting.IncludeDebug = previous;
                    }
                }

                if (_contentHeight > _viewHeight) DrawScrollBar();
            }
            finally
            {
                UGUI.EndGroup();
            }
        }

        private void DrawScrollBar()
        {
            float trackWidth = Theme.ScrollBarWidth;
            float x = _width - trackWidth;
            Rect bodyRect = new Rect(0f, 0f, _width, _viewHeight);
            Draw.Fill(new Rect(x, 0f, trackWidth, _viewHeight), Theme.WithAlpha(Color.black, 0.35f));

            float thumbHeight, thumbY, span, maxScroll;
            ScrollGeometry(bodyRect, out thumbHeight, out thumbY, out span, out maxScroll);
            Draw.Fill(new Rect(x, thumbY, trackWidth, thumbHeight),
                Theme.WithAlpha(Theme.Accent, _scrollDragging ? 1f : 0.85f));
        }

        private void ClampPosition()
        {
            float height = Theme.TitleBarHeight + _viewHeight;
            _x = Mathf.Clamp(_x, 0f, Mathf.Max(0f, Screen.width - _width));
            _y = Mathf.Clamp(_y, 0f, Mathf.Max(0f, Screen.height - height - Theme.FooterReserve));
        }
    }
}
