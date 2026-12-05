using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using GD = Live.GUI.Draw;
using Live.GUI.Hud;
using Live.Modules.Misc;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>
    /// 快速导航面板（中键呼出）：只登记目标 + 显示读数，不自动移动。
    /// 输入闩：Open() 置 HudLayer.WantsInput = true（Plugin 随即阻断游戏输入，面板点击才拿得到），
    /// Close() 复位且幂等；复位路径见 Baritone（关闭按钮 / Esc / 热键再按 / 模块禁用 / 离开可游玩状态）。
    /// 列表复用既有数据源、不另建扫描：物品 = ItemDatabase（分类 → 条目），生物 = EntityCache 的合成标签。
    /// 目标登记统一走 PathGoals（面板与终端命令同一份拒绝文案），尺寸一律由 Theme 派生。
    /// </summary>
    internal sealed class PathNav : IHudElement
    {
        private enum Page { Main = 0, Items = 1, Entities = 2, Xy = 3 }

        /// <summary>XY 输入框的状态（Text 是待提交的文本，Focus 表示正在编辑）。</summary>
        private sealed class TextInput
        {
            internal string Text = "";
            internal bool Focus;
        }

        private const float WidthBase = 340f;   // 面板宽基准（逻辑像素 × Theme.Scale）
        private const int ListRows = 8;         // 列表可见行数，超出用滚轮
        private const int HintRows = 3;         // 主页提示行数：#help 这类多行输出至少能看个开头
        private const int MaxCommandLength = 200;

        private Page _page = Page.Main;
        private bool _open;
        private string _hint = "";
        private Vector2 _mouse;
        private int _clickFrame = -1;
        private int _wheelFrame = -1;
        private int _inputFrame = -1;
        private int _escFrame = -1;
        private readonly TextInput _x = new TextInput();
        private readonly TextInput _y = new TextInput();
        /// <summary>主页底部的命令行（与终端 # 命令同一份解析，见 PathCommands.TryExecuteLine）。</summary>
        private readonly TextInput _cmd = new TextInput();

        // 物品页：左列分类 → 右列条目（_ids 与 _rows 一一对应；生物页只用 _rows，按标签去重）
        private readonly List<string> _categories = new List<string>();
        private readonly List<string> _rows = new List<string>();
        private readonly List<string> _ids = new List<string>();
        private int _categoryIndex;
        private int _categoryScroll;
        private int _rowScroll;
        private int _builtCategory = -1;
        private int _itemVersion = int.MinValue;
        private bool _entitiesBuilt;

        internal bool IsOpen => _open;

        /// <summary>
        /// 面板里有文本框正在接收键盘（XY 两个框或命令行）。
        /// Baritone 用它屏蔽热键：默认热键是字母 K，否则在命令行里打一个 k 就把面板关了。
        /// </summary>
        internal bool CapturingText => _x.Focus || _y.Focus || _cmd.Focus;

        /// <summary>
        /// Esc 的唯一实现：正在编辑 → 只取消聚焦；否则关面板。模块 OnUpdate 与面板 Draw 都会调，
        /// 帧锁保证一次按键只处理一次（OnUpdate 先跑，OnGUI 那一趟直接返回）。
        /// </summary>
        internal void CancelOrClose()
        {
            if (_escFrame == Time.frameCount) return;
            _escFrame = Time.frameCount;

            if (_x.Focus || _y.Focus || _cmd.Focus)
            {
                _x.Focus = false;
                _y.Focus = false;
                _cmd.Focus = false;
                return;
            }
            Close();
        }

        internal void Open()
        {
            if (_open) return;
            _open = true;
            _page = Page.Main;
            _hint = "";
            _x.Focus = false;
            _y.Focus = false;
            _cmd.Focus = false;
            _cmd.Text = "";
            _entitiesBuilt = false;   // 每次打开都按最新快照重建生物列表
            HudLayer.WantsInput = true;
        }

        /// <summary>关闭并复位输入闩；重复调用无副作用（模块禁用 / 场景切换都走这里）。</summary>
        internal void Close()
        {
            _open = false;
            _page = Page.Main;
            _x.Focus = false;
            _y.Focus = false;
            _cmd.Focus = false;
            _x.Text = "";
            _y.Text = "";
            _cmd.Text = "";
            HudLayer.WantsInput = false;
        }

        public bool Visible
        {
            get
            {
                if (!_open) return false;
                if (HudLayer.HideOutsideGame && !HudLayer.InGame) return false;
                return true;
            }
        }

        public void Draw()
        {
            if (!_open) return;

            float width = WidthBase * Theme.Scale;
            float height = Theme.TitleBarHeight + ContentHeight() + Theme.Padding * 2f;
            Rect panel = new Rect(Screen.width * 0.5f - width * 0.5f, Screen.height * 0.18f, width, height);
            _mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            HandleKeys();   // 放在绘制之前：任何一行绘制抛异常也不影响 Esc / 输入

            GD.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Max(0.85f, Theme.Opacity)));
            GD.Border(panel, Theme.WindowOutline, Theme.OutlineWidth);
            GD.Fill(new Rect(panel.x, panel.y, panel.width, Theme.TitleBarHeight), Theme.TitleBackground);
            GD.Text(new Rect(panel.x + Theme.Padding, panel.y, panel.width - Theme.Padding * 2f, Theme.TitleBarHeight),
                L.T("快速导航", "Quick nav"), GuiStyles.Center, Theme.Text);

            float left = panel.x + Theme.Padding;
            float inner = panel.width - Theme.Padding * 2f;
            float cursor = panel.y + Theme.TitleBarHeight + Theme.Padding;
            switch (_page)
            {
                case Page.Items:
                case Page.Entities: DrawPicker(left, inner, ref cursor); break;
                case Page.Xy: DrawXy(left, inner, ref cursor); break;
                default: DrawMain(left, inner, ref cursor); break;
            }
        }

        /// <summary>内容高度与各页绘制顺序一一对应（写死在这里，避免下半截被裁）。</summary>
        private float ContentHeight()
        {
            if (_page == Page.Items || _page == Page.Entities)
                return Theme.OptionRowHeight * ListRows + Theme.Padding * 2f + Theme.ButtonHeight
                     + Theme.Padding + Theme.OptionRowHeight;
            if (_page == Page.Xy)
                return Theme.OptionRowHeight + Theme.Padding + Theme.TextBoxHeight + Theme.Padding * 2f
                     + Theme.ButtonHeight + Theme.Padding + Theme.OptionRowHeight;
            return Theme.OptionRowHeight * 2.4f + Theme.Padding * 2f + 3f * (Theme.ButtonHeight + Theme.Padding)
                 + Theme.ButtonHeight + Theme.Padding + Theme.TextBoxHeight + Theme.Padding
                 + Theme.OptionRowHeight * HintRows;
        }

        // ───────────────────────── 主页面 ─────────────────────────

        private void DrawMain(float left, float inner, ref float cursor)
        {
            float row = Theme.OptionRowHeight;
            Rect status = new Rect(left, cursor, inner, row * 2.4f);
            GD.Fill(status, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(status, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);
            GD.Text(new Rect(status.x + Theme.Padding, status.y, status.width - Theme.Padding * 2f, row),
                ReadingLine(), GuiStyles.Left, Theme.Text);
            GD.Text(new Rect(status.x + Theme.Padding, status.y + row, status.width - Theme.Padding * 2f, row),
                Baritone.DistanceLine(), GuiStyles.Left, Theme.TextDim);
            cursor += status.height + Theme.Padding * 2f;

            // 按钮与终端命令一一对应：#bottom / #top / #item / #entity / #goto / #stop（关闭无命令）。
            float half = (inner - Theme.Padding) * 0.5f;
            float rightX = left + half + Theme.Padding;
            if (Button(new Rect(left, cursor, half, Theme.ButtonHeight), L.T("底部", "Bottom"))) SetRowGoal(true);
            if (Button(new Rect(rightX, cursor, half, Theme.ButtonHeight), L.T("顶部", "Top"))) SetRowGoal(false);
            cursor += Theme.ButtonHeight + Theme.Padding;
            if (Button(new Rect(left, cursor, half, Theme.ButtonHeight), L.T("物品", "Items"))) Go(Page.Items);
            if (Button(new Rect(rightX, cursor, half, Theme.ButtonHeight), L.T("生物", "Entities"))) Go(Page.Entities);
            cursor += Theme.ButtonHeight + Theme.Padding;
            if (Button(new Rect(left, cursor, half, Theme.ButtonHeight), L.T("XY", "XY"))) Go(Page.Xy);
            if (Button(new Rect(rightX, cursor, half, Theme.ButtonHeight), L.T("停止", "Stop"))) Stop();
            cursor += Theme.ButtonHeight + Theme.Padding;
            if (Button(new Rect(left, cursor, inner, Theme.ButtonHeight), L.T("关闭", "Close"))) Close();
            cursor += Theme.ButtonHeight + Theme.Padding;
            // 主页底部的命令行：与终端 # 命令同一套解析（PathCommands.TryExecuteLine）。
            if (CommandField(new Rect(left, cursor, inner, Theme.TextBoxHeight)))
            {
                _x.Focus = false;
                _y.Focus = false;
            }
            cursor += Theme.TextBoxHeight + Theme.Padding;
            DrawHint(left, inner, cursor, NoPathNote());
        }

        // ───────────────────────── 耗时读数 ─────────────────────────
        // 这一行以前直接用 Baritone.ReadingLine()，读的是 Baritone.SearchSeconds / TickTimer：那个计时器只在
        // 「PathService.Goal 的对象引用变了」时重置起点，而 AutoReplan（Baritone.cs:475-477）与
        // PathService.Invalidate（PathService.cs:220-224）都是用**同一个** goal 实例重开搜索 ——
        // 起点不重置、_searching 又是 false，
        // 于是「耗时」在每一轮重搜里都停在上一轮的总耗时上（状态已经回到「搜索中」，读数却不动）。
        // Stop() 又把 Goal 置 null → SearchSeconds = 0。现在改由 PathClock 采样（见文件末尾的 PathClockPatch）：
        // 搜索中每帧增长，终态锁存本次总耗时，Stop 后显示上一次终态的总耗时。
        private string _readingLine = "";
        private int _readingKey = int.MinValue;

        /// <summary>主页面第一行：状态 + 节点 + 代价 + 耗时（耗时口径见 PathClock）。</summary>
        private string ReadingLine()
        {
            int nodes = PathService.Result.NodesExpanded;
            float cost = PathService.Result.Cost;
            int key = (int)(PathClock.Elapsed * 100f);
            key = key * 31 + nodes;
            key = key * 31 + Mathf.RoundToInt(cost * 10f);
            key = key * 31 + (PathService.Status == null ? 0 : PathService.Status.GetHashCode());
            key = key * 31 + (int)L.Language;   // 切换语言后立即重拼（面板不一定被重建）
            if (key == _readingKey && _readingLine.Length > 0) return _readingLine;

            _readingKey = key;
            _readingLine = L.T("状态：", "status: ") + Baritone.StatusText()
                         + "   " + L.T("节点 ", "nodes ") + nodes
                         + "   " + L.T("代价 ", "cost ") + cost.ToString("F1")
                         + "   " + L.T("耗时 ", "time ") + PathClock.Elapsed.ToString("F2") + "s";
            return _readingLine;
        }

        /// <summary>
        /// 「有目标但一条路都没画出来」时面板必须说话：渲染层这时只剩一个目标十字（PathRenderer.DrawGoal），
        /// 目标若在屏幕外就整帧什么都没有 —— 用户看到的是「路径不显示」，却不知道该看日志。
        /// 判据刻意窄：有目标 + 搜索已收尾 + Cells 为空。搜索中/找到路/没目标各有各的读数，不抢提示行。
        /// 具体原因已经在日志里（PathService 的「起点诊断」与「摘要」两行），这里只负责把指向交出去。
        /// </summary>
        private static string NoPathNote()
        {
            if (PathService.Goal == null) return null;
            if (PathService.Running) return null;
            if (PathService.Result.Cells.Count > 0) return null;
            return L.T("无路径（可查看日志摘要）", "no path (see the log summary)");
        }

        private void Go(Page page)
        {
            _page = page;
            _hint = "";
            _cmd.Focus = false;   // 命令行只在主页存在：换页必须放开焦点，否则按键全被它吃掉
            if (page == Page.Xy) { _x.Text = ""; _y.Text = ""; _x.Focus = false; _y.Focus = false; }
            if (page == Page.Entities) _entitiesBuilt = false;
            // 从生物页回到物品页：_rows 里现在是生物标签，必须重建（分类本身不用重查）。
            if (page == Page.Items) _builtCategory = -1;
        }

        /// <summary>停止当前搜索（面板上的三个「停止」按钮）。</summary>
        private void Stop() { Baritone.FollowCancel(); PathService.Stop(); _hint = L.T("已停止", "stopped"); }

        private void SetRowGoal(bool bottom)
        {
            // 端点不是「世界边界那一行」，而是玩家所在列上第一个真正站得住的格（Edge 在同一列里往下/往上找），
            // 否则顶部目标落在实心岩石里，只会得到永远到不了的「无路径」。
            _hint = PathGoals.Edge(!bottom, out string message) ? L.T("端点目标已设定", "edge goal set") : message;
        }

        /// <summary>
        /// 提示区：命令反馈可能是多行（#help），这里按 \n 拆开最多画 HintRows 行；
        /// 单行过长时用 TextScrolled（悬停可横向滚动），避免把「寻路模块未启用」这类长文案裁掉一半。
        /// </summary>
        private void DrawHint(float left, float inner, float y, string fallback = null)
        {
            // fallback 是「用户什么都没输入时」的常驻提示（见 NoPathNote）：命令反馈永远优先，
            // 一旦有 _hint 说明用户刚做过一件事，那句话比常驻提示重要。
            string source = _hint.Length > 0 ? _hint : fallback;
            if (string.IsNullOrEmpty(source)) return;

            int line = 0;
            int start = 0;
            while (start <= source.Length && line < HintRows)
            {
                int newline = source.IndexOf('\n', start);
                string text = newline < 0 ? source.Substring(start) : source.Substring(start, newline - start);
                if (line == HintRows - 1 && newline >= 0) text += " …";

                Rect row = new Rect(left, y + line * Theme.OptionRowHeight, inner, Theme.OptionRowHeight);
                GD.TextScrolled(row, text, GuiStyles.Left, Theme.Disabled, "PathNav.hint/" + line, row.Contains(_mouse));

                line++;
                if (newline < 0) break;
                start = newline + 1;
            }
        }

        // ───────────────────────── 物品 / 生物列表 ─────────────────────────

        private void DrawPicker(float left, float inner, ref float cursor)
        {
            float listHeight = Theme.OptionRowHeight * ListRows;
            if (_page == Page.Items)
            {
                EnsureItems();
                float leftWidth = Mathf.Max(60f * Theme.Scale, inner * 0.42f);
                float rightWidth = Mathf.Max(1f, inner - leftWidth - Theme.Padding);

                int category = ListBox(new Rect(left, cursor, leftWidth, listHeight), _categories,
                    ref _categoryScroll, _categoryIndex);
                if (category >= 0 && category != _categoryIndex)
                {
                    _categoryIndex = category;
                    _builtCategory = -1;     // 换分类 → 重建右列
                    EnsureItems();
                }

                int entry = ListBox(new Rect(left + leftWidth + Theme.Padding, cursor, rightWidth, listHeight),
                    _rows, ref _rowScroll, -1);
                if (entry >= 0) Pick(entry);
            }
            else
            {
                EnsureEntities();
                int entry = ListBox(new Rect(left, cursor, inner, listHeight), _rows, ref _rowScroll, -1);
                if (entry >= 0) Pick(entry);
            }

            cursor += listHeight + Theme.Padding * 2f;
            float half = (inner - Theme.Padding) * 0.5f;
            if (Button(new Rect(left, cursor, half, Theme.ButtonHeight), L.T("返回", "Back"))) Go(Page.Main);
            if (Button(new Rect(left + half + Theme.Padding, cursor, half, Theme.ButtonHeight), L.T("停止", "Stop")))
                Stop();
            DrawHint(left, inner, cursor + Theme.ButtonHeight + Theme.Padding);
        }

        private void Pick(int index)
        {
            string label = "";
            string message = "";
            bool ok;
            if (_page == Page.Items)
                ok = index < _ids.Count && PathGoals.Item(_ids[index], out label, out message);
            else
                // 生物按「标签 = 一类」登记（标签本身就是匹配片段），跟随切换才有同类可比。
                ok = index < _rows.Count && PathGoals.Entity(_rows[index], out label, out message);

            if (!ok)
            {
                _hint = string.IsNullOrEmpty(message) ? L.T("找不到该目标的实例", "no instance of that target") : message;
                return;
            }

            _hint = L.T("目标：", "goal: ") + label;
            _page = Page.Main;
        }

        /// <summary>分类 → 条目：只在物品库版本变化或换分类时重建（ItemDatabase 是全局表，不扫场景）。</summary>
        private void EnsureItems()
        {
            ItemDatabase.Ensure();
            if (_itemVersion != ItemDatabase.Version)
            {
                _itemVersion = ItemDatabase.Version;
                _categories.Clear();
                for (int i = 0; i < ItemDatabase.CategoryCount; i++)
                    _categories.Add(ItemDatabase.CategoryLabel(ItemDatabase.CategoryAt(i)));
                _builtCategory = -1;
            }

            _categoryIndex = Mathf.Clamp(_categoryIndex, 0, Mathf.Max(0, _categories.Count - 1));
            if (_builtCategory == _categoryIndex) return;

            _builtCategory = _categoryIndex;
            _rows.Clear();
            _ids.Clear();
            if (_categories.Count == 0) return;

            List<ItemDatabase.Entry> entries = ItemDatabase.Items(ItemDatabase.CategoryAt(_categoryIndex));
            if (entries == null) return;
            for (int i = 0; i < entries.Count; i++)
            {
                _rows.Add(entries[i].Display);
                _ids.Add(entries[i].Id);
            }
        }

        /// <summary>生物 / 敌对：一份按标签去重的列表（同标签只留一次，与 ESP 的合成标签同一份）。</summary>
        private void EnsureEntities()
        {
            if (_entitiesBuilt) return;
            _entitiesBuilt = true;
            _rows.Clear();

            EntityCache.Ensure();
            Collect(EntityCache.Bodies);
            Collect(EntityCache.Hostiles);
            _rowScroll = 0;
        }

        private void Collect(List<Entity> source)
        {
            if (source == null) return;
            for (int i = 0; i < source.Count; i++)
            {
                Transform t = source[i].Transform;
                string label = source[i].Label;
                if (t == null || string.IsNullOrEmpty(label) || _rows.IndexOf(label) >= 0) continue;

                _rows.Add(label);
            }
        }

        // ───────────────────────── XY ─────────────────────────

        private void DrawXy(float left, float inner, ref float cursor)
        {
            float row = Theme.OptionRowHeight;
            GD.Text(new Rect(left, cursor, inner, row),
                L.T("格坐标：点框聚焦，数字键输入，Enter 确认，Esc 取消（y 留空 = 玩家当前 y）",
                    "Cell coords: click a field, type digits, Enter confirms, Esc cancels (empty y = player y)"),
                GuiStyles.Left, Theme.TextDim);
            cursor += row + Theme.Padding;

            float half = (inner - Theme.Padding) * 0.5f;
            if (Field(new Rect(left, cursor, half, Theme.TextBoxHeight), "X", _x)) _y.Focus = false;
            if (Field(new Rect(left + half + Theme.Padding, cursor, half, Theme.TextBoxHeight), "Y", _y)) _x.Focus = false;
            cursor += Theme.TextBoxHeight + Theme.Padding * 2f;

            float third = (inner - Theme.Padding * 2f) / 3f;
            if (Button(new Rect(left, cursor, third, Theme.ButtonHeight), L.T("确认", "Confirm"))) CommitXy();
            if (Button(new Rect(left + third + Theme.Padding, cursor, third, Theme.ButtonHeight), L.T("停止", "Stop")))
                Stop();
            if (Button(new Rect(left + (third + Theme.Padding) * 2f, cursor, third, Theme.ButtonHeight), L.T("返回", "Back")))
                Go(Page.Main);
            DrawHint(left, inner, cursor + Theme.ButtonHeight + Theme.Padding);
        }

        /// <summary>只收数字与前置负号的输入框；聚焦时描边高亮并在文字末尾画光标。</summary>
        private bool Field(Rect area, string label, TextInput input)
        {
            GD.Fill(area, Theme.WithAlpha(Color.black, 0.55f));
            GD.Border(area, input.Focus ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);

            float labelWidth = GD.Measure(label, GuiStyles.Left).x + Theme.Padding * 2f;
            GD.Text(new Rect(area.x + Theme.Padding, area.y, labelWidth, area.height), label, GuiStyles.Left, Theme.TextDim);

            Rect textRect = new Rect(area.x + labelWidth, area.y,
                Mathf.Max(0f, area.width - labelWidth - Theme.Padding), area.height);
            GD.Text(textRect, input.Text.Length > 0 ? input.Text : L.T("（留空）", "(empty)"),
                GuiStyles.Left, input.Text.Length > 0 ? Theme.Text : Theme.TextDim);

            if (input.Focus && Event.current != null && Event.current.type == EventType.Repaint)
                GD.Caret(new Rect(textRect.x + GD.Measure(input.Text, GuiStyles.Left).x, textRect.y + Theme.TextInset,
                    Mathf.Max(1f, Theme.OutlineWidth), Mathf.Max(1f, textRect.height - Theme.TextInset * 2f)), Theme.Enabled);

            if (!Clicked(area)) return false;
            if (!input.Focus) { input.Text = ""; input.Focus = true; }
            return true;
        }

        private void CommitXy()
        {
            _x.Focus = false;
            _y.Focus = false;

            if (!int.TryParse(_x.Text, out int x))
            {
                _hint = L.T("x 需要一个整数", "x needs an integer");
                return;
            }

            if (!int.TryParse(_y.Text, out int y))
            {
                // y 留空（或写坏了）就用玩家当前行 —— 与「同级横移」的直觉一致。
                if (!PathWorldSeam.TryPlayerCell(out Vector2Int player))
                {
                    _hint = L.T("取不到玩家位置，请填 y", "no player position, fill y");
                    return;
                }
                y = player.y;
            }

            if (!PathGoals.Cell(x, y, out string message)) { _hint = message; return; }
            _hint = L.T("目标：", "goal: ") + x + "," + y;
            _page = Page.Main;
        }

        // ───────────────────────── 输入 ─────────────────────────

        private bool Clicked(Rect area)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return false;
            if (!area.Contains(_mouse)) return false;
            // OnGUI 每帧可能来多趟（Layout/Repaint/…），一次点击只允许触发一次动作。
            if (_clickFrame == Time.frameCount) return false;
            _clickFrame = Time.frameCount;
            return true;
        }

        private bool Button(Rect area, string label)
        {
            bool hot = area.Contains(_mouse);
            GD.Fill(area, Theme.WithAlpha(hot ? Theme.Accent : Color.black, hot ? 0.55f : 0.45f));
            GD.Border(area, hot ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            GD.Text(area, label, GuiStyles.Center, Theme.Text);
            return Clicked(area);
        }

        private int ListBox(Rect area, List<string> items, ref int scroll, int selected)
        {
            GD.Fill(area, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            float rowHeight = Theme.OptionRowHeight;
            int maxScroll = Mathf.Max(0, (items == null ? 0 : items.Count) - ListRows);
            scroll = Mathf.Clamp(scroll, 0, maxScroll);
            if (items == null || items.Count == 0)
            {
                GD.Text(new Rect(area.x + Theme.Padding, area.y, Mathf.Max(0f, area.width - Theme.Padding * 2f), rowHeight),
                    L.T("（空）", "(empty)"), GuiStyles.Left, Theme.TextDim);
                return -1;
            }

            int clicked = -1;
            for (int i = 0; i < ListRows; i++)
            {
                int index = scroll + i;
                if (index >= items.Count) break;

                Rect row = new Rect(area.x, area.y + i * rowHeight, area.width, rowHeight);
                bool hot = row.Contains(_mouse);
                if (index == selected) GD.Fill(row, Theme.WithAlpha(Theme.Accent, 0.3f));
                else if (hot) GD.Fill(row, Theme.WithAlpha(Color.white, 0.1f));

                GD.TextScrolled(new Rect(row.x + Theme.Padding, row.y,
                        Mathf.Max(0f, row.width - Theme.Padding * 2f), row.height),
                    items[index], GuiStyles.Left, index == selected ? Theme.Enabled : Theme.Text,
                    "PathNav/" + index + "/" + items[index], hot);

                if (Clicked(row)) clicked = index;
            }

            // 滚轮：方向与 ClickGUI 共用同一个设置（ClickGuiManager.ScrollInverted），
            // 否则同一个手里滚轮在两个界面里是反的。IMGUI 的 delta.y 向下滚为负。
            Event e = Event.current;
            if (e != null && e.type == EventType.ScrollWheel && area.Contains(_mouse) && _wheelFrame != Time.frameCount)
            {
                _wheelFrame = Time.frameCount;
                int dir = e.delta.y > 0f ? -1 : 1;
                if (ClickGuiManager.ScrollInverted) dir = -dir;
                scroll = Mathf.Clamp(scroll + dir, 0, maxScroll);
            }

            return clicked;
        }

        /// <summary>
        /// 键盘：Esc 关面板 / 取消聚焦，Enter 提交 XY，编辑中收数字、前置负号、退格。
        /// 走 Input 而不是 IMGUI 焦点：GUI 打开时游戏键位已被阻断，这里要的是「一定能收到」。
        /// </summary>
        private void HandleKeys()
        {
            if (Input.GetKeyDown(KeyCode.Escape)) { CancelOrClose(); return; }

            // 命令行有焦点时独占键盘（Esc 已在上一行处理）。
            if (_cmd.Focus) { HandleCommandKeys(); return; }

            TextInput focused = _x.Focus ? _x : (_y.Focus ? _y : null);
            if (focused == null || _inputFrame == Time.frameCount) return;
            _inputFrame = Time.frameCount;

            string buffer = focused.Text;
            string typed = Input.inputString;
            for (int i = 0; i < typed.Length; i++)
            {
                char c = typed[i];
                if (char.IsDigit(c)) buffer += c;
                else if (c == '-' && buffer.Length == 0) buffer += c;
            }

            if (Input.GetKeyDown(KeyCode.Backspace) && buffer.Length > 0) buffer = buffer.Substring(0, buffer.Length - 1);
            focused.Text = buffer;

            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) CommitXy();
        }

        /// <summary>
        /// 命令行有焦点时独占键盘：字母/数字/符号都进缓冲（Input.inputString 已按当前键盘布局解码），
        /// Enter 执行，Esc 由 HandleKeys 的第一行处理。
        /// </summary>
        private void HandleCommandKeys()
        {
            if (_inputFrame == Time.frameCount) return;
            _inputFrame = Time.frameCount;

            string buffer = _cmd.Text;
            string typed = Input.inputString;
            for (int i = 0; i < typed.Length; i++)
            {
                char c = typed[i];
                if (c < ' ' || c == (char)127) continue;   // 回车/退格走下面的按键判据，不混进文本
                if (buffer.Length >= MaxCommandLength) break;
                buffer += c;
            }

            if (Input.GetKeyDown(KeyCode.Backspace) && buffer.Length > 0)
                buffer = buffer.Substring(0, buffer.Length - 1);
            _cmd.Text = buffer;

            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) RunCommand();
        }

        /// <summary>Enter 的唯一动作：解析与执行都在 PathCommands.TryExecuteLine（与终端 # 命令同一份）。</summary>
        private void RunCommand()
        {
            string message;
            bool ok;
            try
            {
                ok = PathCommands.TryExecuteLine(_cmd.Text, out message);
            }
            catch (Exception e)
            {
                WorldLog.Once("PathNav.RunCommand", e);
                message = L.T("命令执行失败：", "command failed: ") + e.Message;
                ok = false;
            }

            if (!string.IsNullOrEmpty(message)) _hint = message;
            if (ok) _cmd.Text = "";   // 成功就清空；失败保留原文，改一个字再按 Enter
        }

        /// <summary>主页底部的命令行输入框：点击聚焦，Enter 执行（见 RunCommand）。</summary>
        private bool CommandField(Rect area)
        {
            GD.Fill(area, Theme.WithAlpha(Color.black, 0.55f));
            GD.Border(area, _cmd.Focus ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);

            const string prompt = "# ";
            float promptWidth = GD.Measure(prompt, GuiStyles.Left).x;
            GD.Text(new Rect(area.x + Theme.Padding, area.y, promptWidth, area.height), prompt,
                GuiStyles.Left, Theme.Accent);

            Rect textRect = new Rect(area.x + Theme.Padding + promptWidth, area.y,
                Mathf.Max(0f, area.width - Theme.Padding * 2f - promptWidth), area.height);
            string shown = _cmd.Text.Length > 0
                ? _cmd.Text
                : L.T("命令，Enter 执行（#goto 10 20 / #item water / #stop）",
                      "command, Enter runs (#goto 10 20 / #item water / #stop)");
            GD.TextScrolled(textRect, shown, GuiStyles.Left,
                _cmd.Text.Length > 0 ? Theme.Text : Theme.TextDim,
                "PathNav.cmd", !_cmd.Focus && area.Contains(_mouse));

            if (_cmd.Focus && Event.current != null && Event.current.type == EventType.Repaint)
            {
                float caretX = textRect.x + GD.Measure(_cmd.Text, GuiStyles.Left).x;
                caretX = Mathf.Min(caretX, textRect.xMax - Mathf.Max(1f, Theme.OutlineWidth));
                GD.Caret(new Rect(caretX, textRect.y + Theme.TextInset,
                    Mathf.Max(1f, Theme.OutlineWidth), Mathf.Max(1f, textRect.height - Theme.TextInset * 2f)),
                    Theme.Enabled);
            }

            if (!Clicked(area)) return false;
            _cmd.Focus = true;   // 点框才拿得到键盘（HandleKeys 里靠 Focus 分流）
            return true;
        }
    }

    /// <summary>
    /// 面板「耗时」的唯一时钟。采样点是 PathService.Tick 的 postfix（PathClockPatch），
    /// 因此与面板开没开、OnGUI 这一帧跑了几趟无关：搜索中每帧都在走。
    ///
    /// 一次新搜索的判据是「目标对象换了」或「Running 由假转真」——第二条必须有：
    /// AutoReplan（Baritone.cs:475-477，PathService.Invalidate 也是同一形态：PathService.cs:220-224）
    /// 拿同一个 goal 实例重开搜索，只换运行状态不换对象引用（旧 TickTimer 正是拿
    /// ReferenceEquals(goal, _timedGoal) 当唯一判据，重搜时既不重启起点、也不再进入累加分支，
    /// 读数就冻结在上一轮的总耗时上）。
    ///
    /// 终态（Running 变假）把这一拍的时间锁存成总耗时；Stop 之后 Goal 为 null，
    /// 显示的是上一次终态的总耗时——不是搜索被打断那一刻的中间值。
    /// </summary>
    internal static class PathClock
    {
        /// <summary>面板要显示的耗时（秒）：搜索中每帧增大，终态/停止后是某一次搜索的完整墙钟时间。</summary>
        internal static float Elapsed { get; private set; }

        private static PathGoal _goal;
        private static float _start;
        private static bool _wasRunning;
        private static float _lastTotal;

        internal static void Observe()
        {
            float now = Time.realtimeSinceStartup;
            PathGoal goal = PathService.Goal;
            bool running = PathService.Running;

            if (goal == null)
            {
                // Stop / 从未设过目标：保留最近一次终态的总耗时（还没完成过一次搜索时就是 0）。
                _goal = null;
                _wasRunning = false;
                Elapsed = _lastTotal;
                return;
            }

            bool restarted = !ReferenceEquals(goal, _goal) || (running && !_wasRunning);
            if (restarted)
            {
                _goal = goal;
                // 起点回拨「这一拍 Tick 的实测耗时」（PathService.cs:199 的 LastTickMs）：
                // 采样点是 Tick 的 postfix，首拍里的 BeginSearch / 首次展开已经跑过了；
                // 不回拨的话，一次极快的搜索会漏掉它自己全部的工作量。
                _start = now - PathService.LastTickMs * 0.001f;
                Elapsed = 0f;
            }

            bool wasRunning = _wasRunning;
            _wasRunning = running;

            if (running)
            {
                Elapsed = now - _start;   // 搜索中：每帧跟随
                return;
            }

            if (restarted || wasRunning)
            {
                // 这一拍就是终态：锁存总耗时（首拍内就结束的极小搜索也记成 ~0，而不是沿用上一轮的数）。
                Elapsed = now - _start;
                _lastTotal = Elapsed;
            }
        }
    }

    /// <summary>
    /// 耗时采样点：挂在**本程序集自己的** PathService.Tick（Baritone.OnUpdate 每帧调一次，Baritone.cs:408）上，
    /// 不碰任何游戏方法，也不改游戏行为；模块没启用时 Tick 本来就不会被调用。
    /// </summary>
    [HarmonyLib.HarmonyPatch(typeof(PathService), "Tick")]
    internal static class PathClockPatch
    {
        [HarmonyLib.HarmonyPostfix]
        private static void Postfix()
        {
            if (!Baritone.Active) return;
            PathClock.Observe();
        }
    }
}
