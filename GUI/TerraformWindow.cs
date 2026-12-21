using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using Live.Core;
using Live.GUI.Hud;
using Live.Modules.Misc;
using Live.Modules.World;
using Live.Utils;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    /// <summary>
    /// 创世神（Terraform）的方块与画笔面板（HUD 元素，骨架照 MusicWindow / PickerWindow）：
    ///   · 输入闩只有一条既有通路：Open() 置 HudLayer.WantsInput、Close() 复位，
    ///     Plugin.SyncInputLock 随即把游戏输入一并阻断（此时模块 OnUpdate 不画世界）；
    ///   · 打开时收起 ClickGUI（按钮在 ClickGUI 的设置弹层里）；ClickGUI 再被打开时本窗口让位；
    ///   · 位置落 BepInEx 配置（LiveGUI 段 terraformwindow.x / .y），标题栏拖拽，Esc 关闭；
    ///   · 方块来自 BlockTable（只读，43 个 id / 11 组 + 空气）：分组切换 + 列表滚动 + 点击选中；
    ///   · 画笔大小 / 形状 / 模式直接写模块的 Setting（ConfigStore 自动落盘，与设置弹层同一份值）；
    ///   · 只用 Draw / GuiStyles / Theme，尺寸全部由 Theme.Scale 派生；
    ///   · Draw 内任何异常都走 Close()（幂等）并只记一条日志 —— 绝不让输入闩留在 true。
    /// </summary>
    internal sealed class TerraformWindow : IHudElement
    {
        private const float WidthBase = 440f;
        private const int ListRows = 9;
        private const string Section = "LiveGUI";

        private static readonly TerraformWindow StaticInstance = new TerraformWindow();
        internal static TerraformWindow Instance => StaticInstance;

        private sealed class Rects
        {
            internal Rect Bounds;
            internal Rect Title;
            internal Rect Close;
            internal Rect KindLabel;
            internal Rect KindBlock;
            internal Rect KindLiquid;
            internal Rect GroupPrev;
            internal Rect GroupLabel;
            internal Rect GroupNext;
            internal Rect List;
            internal Rect SizeLabel;
            internal Rect SizeTrack;
            internal Rect SizeValue;
            internal Rect ShapeLabel;
            internal Rect ShapeCircle;
            internal Rect ShapeSquare;
            internal Rect ModeLabel;
            internal Rect ModeBrush;
            internal Rect ModeLine;
            internal Rect ModeRect;
            internal Rect Undo;
            internal Rect Redo;
            internal Rect Selected;
            internal Rect Hint;
        }

        // ── 持久化（位置）──
        private ConfigFile _config;
        private ConfigEntry<float> _xEntry;
        private ConfigEntry<float> _yEntry;
        private bool _dirty;
        private float _x = float.NaN;
        private float _y = float.NaN;

        // ── 交互状态 ──
        private bool _open;
        private bool _closeGuiPending;
        private bool _dragging;
        private Vector2 _grab;
        private Vector2 _mouse;
        private int _clickFrame = -1;
        private int _wheelFrame = -1;
        private int _keyFrame = -1;
        private bool _dragSize;
        /// <summary>开始拖的那一帧（滑条 / 标题栏 / 列表滚动条共用）：该帧内不判「已松手」，保护极快的点按。</summary>
        private int _dragStartFrame = -1;
        /// <summary>列表滚动条：_scrollDrag 为按住滑块中，_scrollGrab = 起抓时指针到滑块顶端的像素偏移（与 _dragStartFrame 配对）。</summary>
        private bool _scrollDrag;
        private float _scrollGrab;

        // ── 列表状态（分类：-1 = 全部，0..GroupCount-1 = BlockTable 分组）──
        private int _group = -1;
        private int _listScroll;
        private readonly List<int> _ids = new List<int>();
        private int _builtGroup = int.MinValue;
        private int _builtVersion = int.MinValue;
        private int _builtLang = int.MinValue;
        private int _builtLiquid = int.MinValue;

        private static bool _errorLogged;

        private TerraformWindow()
        {
            BindConfig();
        }

        public bool Visible => _open;

        internal bool IsOpen => _open;

        // ───────────────────────── 生命周期 ─────────────────────────

        internal void Toggle()
        {
            if (_open) Close();
            else Open();
        }

        internal void Open()
        {
            if (_open) return;
            if (!HudLayer.InGame)
            {
                Notifications.Show(L.K("terraform_not_in_game"), false);
                return;
            }

            try
            {
                EnsureConfig();
                if (float.IsNaN(_x) || float.IsNaN(_y))
                {
                    _x = DefaultX();
                    _y = DefaultY();
                }

                _open = true;
                _dragging = false;
                _dragSize = false;
                _scrollDrag = false;
                _dragStartFrame = -1;
                _group = -1;
                _listScroll = 0;
                _builtGroup = int.MinValue;

                HudLayer.Register(this);
                HudLayer.RequestInput(this);

                // 按钮在 ClickGUI 里：收起它才知道面板画在哪。实际收起发生在下一帧 HUD 绘制阶段。
                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                _closeGuiPending = gui != null && gui.Visible;
            }
            catch (Exception e)
            {
                Close();
                LogOnce(e);
            }
        }

        /// <summary>关闭并复位输入闩；重复调用无副作用（✕ / Esc / 模块禁用 / 绘制异常都走这里）。</summary>
        internal void Close()
        {
            if (!_open) return;
            _open = false;
            _dragging = false;
            _dragSize = false;
            _scrollDrag = false;
            _scrollGrab = 0f;
            _dragStartFrame = -1;
            _closeGuiPending = false;

            HudLayer.Unregister(this);
            HudLayer.ReleaseInput(this);

            SaveConfig();
        }

        public void Draw()
        {
            if (!_open) return;
            Event e = Event.current;
            if (e == null || e.type == EventType.Layout) return;

            try
            {
                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                if (gui != null && gui.Visible && !_closeGuiPending)
                {
                    Close();
                    return;
                }
                if (_closeGuiPending) HideClickGui();

                Terraform module = Terraform.Instance;
                if (module == null || !HudLayer.InGame)
                {
                    Close();
                    return;
                }

                BlockTable.Refresh();

                _mouse = e.mousePosition;
                Rects r = ComputeRects();
                HandleKeys();
                if (!_open) return;

                Paint(r, module);
                if (!_open) return;

                HandleDrag(r);
                if (e.type == EventType.MouseDown && r.Bounds.Contains(_mouse)) e.Use();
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

        // ───────────────────────── 几何 ─────────────────────────

        private Rects ComputeRects()
        {
            float scale = Theme.Scale;
            float width = Mathf.Min(WidthBase * scale, Mathf.Max(240f * scale, Screen.width));
            float pad = Theme.SettingPad;
            float row = Theme.OptionRowHeight;
            float inner = Mathf.Max(1f, width - pad * 2f);
            float height = Theme.TitleBarHeight + pad
                         + row * 3f                  // 对象行（方块 | 液体）+ 分类行 + 画笔大小行
                         + row * ListRows            // 方块 / 液体列表
                         + pad
                         + row * 5f                  // 形状 / 模式 / 撤销重做 / 当前方块 / 提示
                         + pad;

            float maxX = Mathf.Max(0f, Screen.width - width);
            float maxY = Mathf.Max(0f, Screen.height - height - Theme.FooterReserve);
            _x = Mathf.Clamp(_x, 0f, maxX);
            _y = Mathf.Clamp(_y, 0f, maxY);

            Rects r = new Rects();
            r.Bounds = new Rect(_x, _y, width, height);
            r.Title = new Rect(_x, _y, width, Theme.TitleBarHeight);
            float closeSize = Theme.TitleBarHeight;
            r.Close = new Rect(r.Title.xMax - closeSize, _y, closeSize, closeSize);

            float left = _x + pad;
            float y = _y + Theme.TitleBarHeight + pad;

            float labelW = Mathf.Min(inner * 0.32f, 104f * scale);

            // 对象行：方块 | 液体
            r.KindLabel = new Rect(left, y, labelW, row);
            float kindAreaX = left + labelW + pad;
            float kindAreaW = Mathf.Max(1f, left + inner - kindAreaX);
            float kindHalf = (kindAreaW - pad) * 0.5f;
            r.KindBlock = new Rect(kindAreaX, y, kindHalf, row);
            r.KindLiquid = new Rect(kindAreaX + kindHalf + pad, y, Mathf.Max(1f, kindAreaW - kindHalf - pad), row);
            y += row;

            float arrowW = Mathf.Max(22f * scale, row * 1.4f);
            r.GroupPrev = new Rect(left, y, arrowW, row);
            r.GroupNext = new Rect(left + inner - arrowW, y, arrowW, row);
            r.GroupLabel = new Rect(r.GroupPrev.xMax, y, Mathf.Max(0f, r.GroupNext.x - r.GroupPrev.xMax), row);
            y += row;

            r.List = new Rect(left, y, inner, row * ListRows);
            y += row * ListRows + pad;

            float valueW = 44f * scale;
            float trackH = Mathf.Max(3f * scale, Theme.ScrollTrackWidth * 1.5f);
            r.SizeLabel = new Rect(left, y, labelW, row);
            r.SizeValue = new Rect(left + inner - valueW, y, valueW, row);
            float trackX = left + labelW + pad;
            float trackW = Mathf.Max(1f, r.SizeValue.x - pad - trackX);
            r.SizeTrack = new Rect(trackX, y + (row - trackH) * 0.5f, trackW, trackH);
            y += row;

            float btnAreaX = left + labelW + pad;
            float btnAreaW = Mathf.Max(1f, left + inner - btnAreaX);

            r.ShapeLabel = new Rect(left, y, labelW, row);
            float half = (btnAreaW - pad) * 0.5f;
            r.ShapeCircle = new Rect(btnAreaX, y, half, row);
            r.ShapeSquare = new Rect(btnAreaX + half + pad, y, Mathf.Max(1f, btnAreaW - half - pad), row);
            y += row;

            r.ModeLabel = new Rect(left, y, labelW, row);
            float third = (btnAreaW - pad * 2f) / 3f;
            r.ModeBrush = new Rect(btnAreaX, y, third, row);
            r.ModeLine = new Rect(btnAreaX + third + pad, y, third, row);
            r.ModeRect = new Rect(btnAreaX + (third + pad) * 2f, y, Mathf.Max(1f, btnAreaW - (third + pad) * 2f), row);
            y += row;

            float undoW = (inner - pad) * 0.5f;
            r.Undo = new Rect(left, y, undoW, row);
            r.Redo = new Rect(left + undoW + pad, y, Mathf.Max(1f, inner - undoW - pad), row);
            y += row;

            r.Selected = new Rect(left, y, inner, row);
            y += row;
            r.Hint = new Rect(left, y, inner, row);
            return r;
        }

        // ───────────────────────── 绘制 ─────────────────────────

        private void Paint(Rects r, Terraform module)
        {
            GD.Fill(r.Bounds, Theme.WindowBody);
            GD.Border(r.Bounds, Theme.WindowOutline, Theme.OutlineWidth);
            GD.Fill(r.Title, Theme.TitleBackground);

            GD.Text(new Rect(r.Title.x + Theme.Padding * 2f, r.Title.y,
                    Mathf.Max(0f, r.Title.width - Theme.Padding * 4f - r.Close.width), r.Title.height),
                L.K("terraform_window_title"), GuiStyles.Center, Theme.WithAlpha(Color.black, 0.85f));

            bool closeHot = r.Close.Contains(_mouse);
            if (closeHot) GD.Fill(r.Close, Theme.WithAlpha(Color.black, 0.25f));
            GD.Text(r.Close, "×", GuiStyles.Center, Theme.WithAlpha(Color.black, 0.9f));
            if (Clicked(r.Close))
            {
                Close();
                return;
            }

            PaintKind(r, module);
            PaintGroupRow(r, module);
            PaintList(r, module);
            PaintSize(r, module);
            PaintShape(r, module);
            PaintMode(r, module);
            PaintHistory(r, module);
            PaintSelected(r, module);
            GD.Text(r.Hint, L.K("terraform_hint"), GuiStyles.Left, Theme.TextDim);
        }

        /// <summary>对象切换行：方块（BlockTable）| 液体（FluidManager.fluid 的 1..7）。</summary>
        private void PaintKind(Rects r, Terraform module)
        {
            GD.Text(r.KindLabel, L.K("terraform_kind"), GuiStyles.Left, Theme.TextDim);
            if (Button(r.KindBlock, L.K("terraform_kind_block"), !module.LiquidMode))
            {
                module.SetLiquidMode(false);
                _listScroll = 0;
            }
            if (Button(r.KindLiquid, L.K("terraform_kind_liquid"), module.LiquidMode))
            {
                module.SetLiquidMode(true);
                _listScroll = 0;
            }
        }

        private void PaintGroupRow(Rects r, Terraform module)
        {
            // 液体没有分组：整行显示「液体」标题，隐藏 < > 切换。
            if (module.LiquidMode)
            {
                GD.Text(r.GroupLabel, L.K("terraform_liquid_list"), GuiStyles.Center, Theme.Text);
                return;
            }

            int groupCount = Mathf.Max(1, BlockTable.GroupCount);
            if (_group < -1) _group = -1;
            if (_group >= groupCount) _group = groupCount - 1;

            if (Button(r.GroupPrev, "<"))
            {
                _group = _group <= -1 ? groupCount - 1 : _group - 1;
                _listScroll = 0;
            }
            if (Button(r.GroupNext, ">"))
            {
                _group = _group >= groupCount - 1 ? -1 : _group + 1;
                _listScroll = 0;
            }

            string label = _group < 0 ? L.K("terraform_group_all") : (BlockTable.GroupLabel(_group) ?? string.Empty);
            GD.Text(r.GroupLabel, label, GuiStyles.Center, Theme.Text);
        }

        /// <summary>列表项来自 BlockTable：全部（含空气 id 0）或指定分组；滚动位置是起始索引。</summary>
        private void PaintList(Rects r, Terraform module)
        {
            GD.Fill(r.List, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(r.List, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            RebuildIds(module);
            bool liquidMode = module.LiquidMode;

            float rowH = Theme.OptionRowHeight;
            int visible = Mathf.Max(1, Mathf.FloorToInt((r.List.height - Theme.Padding * 2f) / Mathf.Max(1f, rowH)));
            int count = _ids.Count;
            int maxScroll = Mathf.Max(0, count - visible);
            _listScroll = Mathf.Clamp(_listScroll, 0, maxScroll);
            bool scrollable = maxScroll > 0;
            float scrollZone = scrollable ? Mathf.Max(Theme.ScrollTrackWidth, 8f * Theme.Scale) : 0f;
            float rowWidth = Mathf.Max(1f, r.List.width - Theme.Padding * 2f - scrollZone);
            float top = r.List.y + Theme.Padding;

            // 滚动条交互必须先于行点击：命中滑块/轨道时 e.Use()，不会点穿到下面的方块行。
            HandleListScrollBar(r.List, visible, maxScroll);
            _listScroll = Mathf.Clamp(_listScroll, 0, maxScroll);

            for (int i = 0; i < visible; i++)
            {
                int index = _listScroll + i;
                if (index >= count) break;

                int id = _ids[index];
                Rect line = new Rect(r.List.x + Theme.Padding, top + i * rowH, rowWidth, rowH);
                bool selected = liquidMode ? id == module.LiquidId : id == module.BlockId;
                bool hot = line.Contains(_mouse);
                if (selected) GD.Fill(line, Theme.WithAlpha(Theme.Accent, 0.3f));
                else if (hot) GD.Fill(line, Theme.WithAlpha(Color.white, 0.08f));

                float idW = Mathf.Min(rowWidth * 0.25f, 44f * Theme.Scale);
                float textX = line.x + Theme.Padding;
                string label = liquidMode ? Terraform.LiquidName(id) : BlockTable.Label(id);
                if (liquidMode)
                {
                    // 液体色块：直接取 FluidManager.liquidColors[id]（与游戏内液体渲染同源）。
                    float sw = Mathf.Min(line.height - 6f * Theme.Scale, 18f * Theme.Scale);
                    float swY = line.y + (line.height - sw) * 0.5f;
                    Rect swatch = new Rect(textX, swY, sw, sw);
                    GD.Fill(swatch, Terraform.LiquidColor(id));
                    GD.Border(swatch, Theme.WithAlpha(Color.black, 0.6f), Theme.OutlineWidth);
                    textX = swatch.xMax + Theme.Padding;
                }
                GD.TextScrolled(new Rect(textX, line.y,
                        Mathf.Max(0f, line.xMax - idW - Theme.Padding - textX), line.height),
                    label, GuiStyles.Left, selected ? Theme.Enabled : Theme.Text,
                    (liquidMode ? "Terraform/liquid/" : "Terraform/block/") + id + "/" + index, hot);
                GD.Text(new Rect(line.xMax - idW - Theme.Padding, line.y, idW, line.height),
                    "#" + id, GuiStyles.Right, Theme.TextDim);

                if (Clicked(line))
                {
                    if (liquidMode) module.SetLiquidId(id);
                    else module.SetBlockId(id);
                    return;
                }
            }

            if (count == 0)
            {
                GD.Text(new Rect(r.List.x + Theme.Padding, top, Mathf.Max(0f, r.List.width - Theme.Padding * 2f), rowH),
                    L.K("terraform_no_blocks"), GuiStyles.Left, Theme.TextDim);
            }

            if (scrollable) DrawScrollBar(r.List, _listScroll, maxScroll);

            // 滚轮：优先用 ScrollWheel 事件；事件没来也认 Input.mouseScrollDelta 轮询（同一帧两趟只算一次）。
            // 不依赖 MouseDrag / MouseUp。
            Event e = Event.current;
            if (maxScroll > 0 && !_scrollDrag && _wheelFrame != Time.frameCount && r.List.Contains(Pointer()))
            {
                float dy = 0f;
                if (e != null && e.type == EventType.ScrollWheel) dy = e.delta.y;
                else if (e == null || e.type == EventType.Repaint) dy = Input.mouseScrollDelta.y;
                if (Mathf.Abs(dy) > 0.001f)
                {
                    _wheelFrame = Time.frameCount;
                    int dir = dy > 0f ? -1 : 1;
                    if (ClickGuiManager.ScrollInverted) dir = -dir;
                    _listScroll = Mathf.Clamp(_listScroll + dir, 0, maxScroll);
                    if (e != null && e.type == EventType.ScrollWheel) e.Use();
                }
            }
        }

        private void RebuildIds(Terraform module)
        {
            int version = BlockTable.Version;
            int lang = (int)L.Language;
            int liquid = module.LiquidMode ? 1 : 0;
            if (_builtGroup == _group && _builtVersion == version && _builtLang == lang && _builtLiquid == liquid) return;
            _builtGroup = _group;
            _builtVersion = version;
            _builtLang = lang;
            _builtLiquid = liquid;
            _ids.Clear();

            if (liquid == 1)
            {
                for (int id = Terraform.MinLiquidId; id <= Terraform.MaxLiquidId; id++) _ids.Add(id);
                return;
            }

            if (_group < 0)
            {
                for (int id = 0; id <= BlockTable.MaxId; id++)
                    if (BlockTable.Has(id)) _ids.Add(id);
            }
            else
            {
                int[] ids = BlockTable.IdsOfGroup(_group);
                if (ids != null)
                    for (int i = 0; i < ids.Length; i++) _ids.Add(ids[i]);
            }
        }

        private void PaintSize(Rects r, Terraform module)
        {
            // 先处理拖拽再读值：同一趟（当帧）就能把新笔刷大小画出来。
            HandleSizeDrag(r.SizeTrack, module);

            GD.Text(r.SizeLabel, L.K("terraform_brush_size"), GuiStyles.Left, Theme.TextDim);

            int min = Terraform.MinBrushSize;
            int max = Terraform.MaxBrushSize;
            int value = module.BrushSize;
            float t = max <= min ? 0f : Mathf.Clamp01((value - min) / (float)(max - min));

            GD.Fill(r.SizeTrack, Theme.WithAlpha(Color.black, 0.55f));
            GD.Fill(new Rect(r.SizeTrack.x, r.SizeTrack.y, r.SizeTrack.width * t, r.SizeTrack.height),
                Theme.WithAlpha(Theme.Accent, 0.85f));
            float knob = Mathf.Max(2f, Theme.ScrollTrackWidth);
            GD.Fill(new Rect(r.SizeTrack.x + r.SizeTrack.width * t - knob * 0.5f,
                    r.SizeTrack.y - r.SizeTrack.height * 0.4f, knob, r.SizeTrack.height * 1.8f),
                Color.white);

            GD.Text(r.SizeValue, value.ToString(), GuiStyles.Right, Theme.Text);
        }

        private void PaintShape(Rects r, Terraform module)
        {
            GD.Text(r.ShapeLabel, L.K("terraform_shape"), GuiStyles.Left, Theme.TextDim);
            if (Button(r.ShapeCircle, L.K("terraform_shape_circle"), module.ShapeIndex == 0)) module.SetShape(0);
            if (Button(r.ShapeSquare, L.K("terraform_shape_square"), module.ShapeIndex == 1)) module.SetShape(1);
        }

        private void PaintMode(Rects r, Terraform module)
        {
            GD.Text(r.ModeLabel, L.K("terraform_mode"), GuiStyles.Left, Theme.TextDim);
            TerraformMode mode = module.Mode;
            if (Button(r.ModeBrush, L.K("terraform_mode_brush"), mode == TerraformMode.Brush)) module.SetMode(0);
            if (Button(r.ModeLine, L.K("terraform_mode_line"), mode == TerraformMode.Line)) module.SetMode(1);
            if (Button(r.ModeRect, L.K("terraform_mode_rect"), mode == TerraformMode.Rect)) module.SetMode(2);
        }

        private void PaintHistory(Rects r, Terraform module)
        {
            if (Button(r.Undo, L.K("terraform_undo") + " (" + module.UndoCount + ")", false, module.UndoCount > 0))
                module.Undo();
            if (Button(r.Redo, L.K("terraform_redo") + " (" + module.RedoCount + ")", false, module.RedoCount > 0))
                module.Redo();
        }

        private void PaintSelected(Rects r, Terraform module)
        {
            bool liquid = module.LiquidMode;
            int id = liquid ? module.LiquidId : module.BlockId;
            string text = L.K(liquid ? "terraform_selected_liquid" : "terraform_selected") + ": " + module.SelectedName();
            GD.TextScrolled(r.Selected, text, GuiStyles.Left, Theme.Text,
                "Terraform/selected/" + (liquid ? "liquid/" : "block/") + id, r.Selected.Contains(_mouse));
        }

        /// <summary>滚动条几何：滑块高按可见比例（1/(maxScroll+1)），至少 RowHeight*0.8；span = 滑块可走的像素行程。</summary>
        private static void ScrollBarGeometry(Rect area, int maxScroll, out float thumbH, out float span)
        {
            thumbH = area.height;
            span = 1f;
            if (maxScroll <= 0) return;
            float ratio = 1f / (maxScroll + 1f);
            thumbH = Mathf.Min(area.height, Mathf.Max(Theme.RowHeight * 0.8f, area.height * ratio));
            span = Mathf.Max(1f, area.height - thumbH);
        }

        /// <summary>
        /// 列表滚动条交互（与 gui-core 的 MusicWindow / Window / PickerWindow 同一口径）：
        /// 抓取带 = max(Theme.ScrollTrackWidth, 8*Scale)，先于行点击处理并 e.Use() 防点穿。
        /// 滑块：MouseDown 抓住并记 grab 偏移 + 起始帧，之后每趟 OnGUI（含 Repaint）轮询 Input.GetMouseButton(0) + Pointer() 续拖，
        /// 指针移出列表/窗口也继续跟随，像素位置 clamp 到 0..span 再换算成行号（四舍五入、clamp 到 0..maxScroll）；
        /// MouseUp 或 (frame != 起始帧 && !GetMouseButton(0)) 收尾。轨道空白：翻一页（可见行数），上方减、下方加。
        /// </summary>
        private void HandleListScrollBar(Rect area, int visible, int maxScroll)
        {
            Event current = Event.current;
            if (current == null) return;

            if (maxScroll <= 0)
            {
                _scrollDrag = false;
                return;
            }

            float thumbH, span;
            ScrollBarGeometry(area, maxScroll, out thumbH, out span);
            float t = Mathf.Clamp01((float)_listScroll / maxScroll);
            float thumbY = area.y + span * t;

            if (_scrollDrag)
            {
                if (current.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _scrollDrag = false;
                    _dragStartFrame = -1;
                    return;
                }
                float pointerY = Pointer().y;
                float nt = Mathf.Clamp01((pointerY - _scrollGrab - area.y) / span);
                _listScroll = Mathf.Clamp(Mathf.RoundToInt(nt * maxScroll), 0, maxScroll);
                if (current.type != EventType.Repaint) current.Use();
                return;
            }

            if (current.type != EventType.MouseDown || current.button != 0) return;

            float zone = Mathf.Max(Theme.ScrollTrackWidth, 8f * Theme.Scale);
            Rect zoneHit = new Rect(area.xMax - zone, area.y, zone, area.height);
            if (!zoneHit.Contains(_mouse)) return;

            Rect thumbHit = new Rect(area.xMax - zone, thumbY, zone, thumbH);
            if (thumbHit.Contains(_mouse))
            {
                _scrollDrag = true;
                _dragStartFrame = Time.frameCount;
                _scrollGrab = Pointer().y - thumbY;
            }
            else
            {
                int page = Mathf.Max(1, visible);
                _listScroll = Mathf.Clamp(_mouse.y < thumbY ? _listScroll - page : _listScroll + page, 0, maxScroll);
            }
            current.Use();
        }

        private void DrawScrollBar(Rect area, int scroll, int maxScroll)
        {
            float trackWidth = Theme.ScrollTrackWidth;
            float x = area.xMax - trackWidth;
            GD.Fill(new Rect(x, area.y, trackWidth, area.height), Theme.WithAlpha(Color.black, 0.35f));

            float thumbH, span;
            ScrollBarGeometry(area, maxScroll, out thumbH, out span);
            float t = maxScroll <= 0 ? 0f : Mathf.Clamp01((float)scroll / maxScroll);
            GD.Fill(new Rect(x, area.y + span * t, trackWidth, thumbH),
                Theme.WithAlpha(Theme.Accent, _scrollDrag ? 1f : 0.85f));
        }

        private bool Button(Rect area, string label, bool toggled = false, bool enabled = true)
        {
            bool hot = enabled && area.Contains(_mouse);
            Color fill = toggled ? Theme.Accent : Color.black;
            GD.Fill(area, Theme.WithAlpha(fill, toggled ? 0.55f : (hot ? 0.55f : 0.45f)));
            GD.Border(area, hot || toggled ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            GD.Text(area, label, GuiStyles.Center, enabled ? Theme.Text : Theme.WithAlpha(Theme.TextDim, 0.6f));
            return enabled && Clicked(area);
        }

        // ───────────────────────── 输入 ─────────────────────────

        private bool Clicked(Rect area)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return false;
            if (!area.Contains(_mouse)) return false;
            if (_clickFrame == Time.frameCount) return false;
            _clickFrame = Time.frameCount;
            e.Use();
            return true;
        }

        /// <summary>
        /// 画笔大小滑条：续拖不押 EventType.MouseDrag / MouseUp —— 这两个事件在本游戏里不可靠
        /// （见 SettingsPopup.Slider 的说明）。只把 MouseDown 当作「开始拖」，之后每个非 Layout 的
        /// OnGUI 趟（含每帧的 Repaint）自己轮询 Input.GetMouseButton(0) 与 Input.mousePosition 续拖；
        /// MouseUp 若来了也立刻收尾，松开那一帧不判「已松手」保护极快的点按。
        /// </summary>
        private void HandleSizeDrag(Rect track, Terraform module)
        {
            Event e = Event.current;

            if (_dragSize)
            {
                if (e != null && e.type == EventType.MouseUp)
                {
                    _dragSize = false;
                    _dragStartFrame = -1;
                    return;
                }
                if (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0))
                {
                    _dragSize = false;
                    _dragStartFrame = -1;
                    return;
                }
                ApplySizeFromPointer(track, module);
                if (e != null && e.type != EventType.Repaint) e.Use();
                return;
            }

            if (e == null || e.type != EventType.MouseDown || e.button != 0) return;
            Rect hit = new Rect(track.x - 4f * Theme.Scale, track.y - Theme.RowHeight * 0.5f,
                track.width + 8f * Theme.Scale, track.height + Theme.RowHeight);
            if (!hit.Contains(_mouse)) return;
            _dragSize = true;
            _dragStartFrame = Time.frameCount;
            ApplySizeFromPointer(track, module);
            e.Use();
        }

        /// <summary>当前指针（GUI 坐标：原点左上、y 向下），由 Input.mousePosition 换算；与 Event.current.mousePosition 同量纲。</summary>
        private static Vector2 Pointer()
        {
            Vector3 p = Input.mousePosition;
            return new Vector2(p.x, Screen.height - p.y);
        }

        private void ApplySizeFromPointer(Rect track, Terraform module)
        {
            Vector2 pointer = Pointer();
            float t = Mathf.Clamp01((pointer.x - track.x) / Mathf.Max(1f, track.width));
            int min = Terraform.MinBrushSize;
            int max = Terraform.MaxBrushSize;
            module.SetBrushSize(min + Mathf.RoundToInt(t * (max - min)));
        }

        private void HandleKeys()
        {
            if (_keyFrame == Time.frameCount) return;
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                _keyFrame = Time.frameCount;
                Close();
            }
        }

        /// <summary>
        /// 标题栏拖动：与滑条 / GuiWindow 同一口径 —— MouseDown 起拖，之后每趟轮询 Input（不押
        /// MouseDrag / MouseUp 事件）。抓取偏移与续拖都用 Pointer()（Input.mousePosition 换算），首帧不会跳。
        /// </summary>
        private void HandleDrag(Rects r)
        {
            Event e = Event.current;
            if (e == null) return;

            if (_dragging)
            {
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
                e.Use();
                return;
            }

            if (e.type != EventType.MouseDown || e.button != 0) return;
            if (r.Close.Contains(_mouse)) return;
            if (!r.Title.Contains(_mouse)) return;

            _dragging = true;
            _dragStartFrame = Time.frameCount;
            _grab = Pointer() - new Vector2(_x, _y);
            e.Use();
        }

        // ───────────────────────── 持久化 ─────────────────────────

        private void EnsureConfig()
        {
            if (_config != null) return;
            BindConfig();
        }

        private void BindConfig()
        {
            LivePlugin plugin = LivePlugin.Instance;
            ConfigFile config = plugin == null ? null : plugin.Config;
            if (config == null) return;
            _config = config;

            _xEntry = config.Bind(Section, "terraformwindow.x", DefaultX(), "创世神面板 X 坐标（像素）");
            _yEntry = config.Bind(Section, "terraformwindow.y", DefaultY(), "创世神面板 Y 坐标（像素）");
            _x = _xEntry.Value;
            _y = _yEntry.Value;
        }

        private static float DefaultX()
        {
            return Mathf.Max(0f, (Screen.width - WidthBase * Theme.Scale) * 0.5f);
        }

        private static float DefaultY()
        {
            return Mathf.Max(0f, (Screen.height - 340f * Theme.Scale) * 0.4f);
        }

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
                _config.Save();
            }
            catch (Exception e)
            {
                LogOnce(e);
            }
        }

        private static void LogOnce(Exception exception)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            LivePlugin.Log?.LogError("[TerraformWindow] " + exception);
        }
    }
}
