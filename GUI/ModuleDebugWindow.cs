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
        }

        internal void Close()
        {
            _open = false;
            _dragging = false;
            _scroll = 0f;
        }

        /// <summary>GUI 关闭/重建时释放拖拽锁（鼠标键可能已在别处松开，必须主动复位）。</summary>
        internal void ReleaseDrag()
        {
            _dragging = false;
            _dragStartFrame = -1;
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

        private void DrawContent(GuiContext ctx, Rect bodyRect, bool interactive)
        {
            Vector2 localMouse = ctx.Mouse - new Vector2(bodyRect.x, bodyRect.y);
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
            float trackWidth = Theme.ScrollTrackWidth;
            float x = _width - trackWidth;
            Draw.Fill(new Rect(x, 0f, trackWidth, _viewHeight), Theme.WithAlpha(Color.black, 0.35f));

            float ratio = Mathf.Clamp01(_viewHeight / Mathf.Max(1f, _contentHeight));
            float thumbHeight = Mathf.Max(Theme.RowHeight * 0.8f, _viewHeight * ratio);
            float maxScroll = Mathf.Max(1e-3f, _contentHeight - _viewHeight);
            float t = Mathf.Clamp01(_scroll / maxScroll);
            Draw.Fill(new Rect(x, (_viewHeight - thumbHeight) * t, trackWidth, thumbHeight),
                Theme.WithAlpha(Theme.Accent, 0.85f));
        }

        private void ClampPosition()
        {
            float height = Theme.TitleBarHeight + _viewHeight;
            _x = Mathf.Clamp(_x, 0f, Mathf.Max(0f, Screen.width - _width));
            _y = Mathf.Clamp(_y, 0f, Mathf.Max(0f, Screen.height - height - Theme.FooterReserve));
        }
    }
}
