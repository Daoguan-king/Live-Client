using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Utils;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.Modules.World
{
    /// <summary>
    /// 存档修改器（World）。
    ///
    /// 取证（AsmScan / 反编译，见 SaveFile.cs 头部）：
    ///   · 存档 = Application.persistentDataPath + "\save.sv"，gzip(JSON)，ASCII 编码；
    ///   · SaveSystem::TryLoadGame 读完即 File.Delete，主菜单 PreRunScript::Start 才会读它 ——
    ///     所以「只能在主菜单改」不是限制而是事实：游戏内有世界时既没有可改的档，改完也不会被读。
    ///
    /// 本文件只做两件事：
    ///   1) SaveEditor：ClickGUI 里的模块行（三个动作按钮）；
    ///   2) SaveEditorPanel：条目编辑面板（HUD 元素，与 DebugPanel/PathNav 同一套设施：Theme 尺寸、
    ///      Draw 原语、GuiStyles、HudLayer 输入闩、打开时收起 ClickGUI）。没有新增 GUI 设施，也没改 GUI 文件。
    /// </summary>
    public sealed class SaveEditor : ModuleBase
    {
        public SaveEditor()
        {
            Add(new ActionSetting("open", () => L.K("saveeditor_open"), Open));
            Add(new ActionSetting("reload", () => L.K("saveeditor_reload"), SaveEditorPanel.Instance.ReloadChecked));
            Add(new ActionSetting("restore", () => L.K("saveeditor_restore_backup"), SaveEditorPanel.Instance.RestoreChecked));
        }

        public override string Name => "SaveEditor";

        public override string DisplayName => L.K("saveeditor");

        public override string Description => L.K("tooltip_saveeditor");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnDisable() => SaveEditorPanel.Instance.Close();

        /// <summary>
        /// 进了游戏就关面板：面板注册在 HUD 层、自己拿不到每帧回调（IHudElement 只有 Visible/Draw），
        /// 而模块 OnUpdate 只在启用时跑 —— 所以「启用 → 进游戏 → 面板还在」这条路由这里兜住。
        /// </summary>
        public override void OnUpdate()
        {
            SaveEditorPanel panel = SaveEditorPanel.Instance;
            if (!panel.IsOpen) return;
            if (SaveFile.InMainMenu) return;

            panel.Close();
            Notifications.Show(L.K("saveeditor_in_game_closed"), false);
        }

        private void Open()
        {
            if (!Enabled)
            {
                Notifications.Show(L.K("saveeditor_enable_first"), false);
                return;
            }
            SaveEditorPanel.Instance.OpenChecked();
        }
    }

    /// <summary>
    /// 条目编辑面板。四页：身体 / 肢体 / 物品 / 世界。
    /// 交互与 PathNav 完全同构：左列选对象、右列选字段，点行选中、布尔行点击即切换、Esc 取消聚焦或关闭。
    /// 写回与恢复备份都是两步确认；写回前自动备份 save.sv.bak，写完回读比对，不一致自动回滚。
    /// </summary>
    internal sealed class SaveEditorPanel : IHudElement
    {
        private const float WidthBase = 660f;
        private const int ListRows = 10;
        private const float ConfirmWindow = 4f;
        private const int MaxEditLength = 120;

        private enum Page
        {
            Body = 0,
            Limbs = 1,
            Items = 2,
            World = 3
        }

        private enum Pending
        {
            None = 0,
            Write = 1,
            Restore = 2,
            Reload = 3
        }

        private sealed class TextInput
        {
            internal string Text = "";
            internal bool Focus;
        }

        internal static readonly SaveEditorPanel Instance = new SaveEditorPanel();

        private bool _open;
        private Page _page = Page.Body;
        private SaveFile _file;
        private string _path = "";
        private string _hint = "";
        private bool _hintBad;

        private readonly TextInput _edit = new TextInput();
        private SaveField _selected;

        private int _limbIndex;
        private int _itemIndex;

        private int _listScroll;
        private int _fieldScroll;
        private int _sideScroll;

        private Pending _pending = Pending.None;
        private float _pendingAt;

        private bool _closeGuiPending;
        private Vector2 _mouse;
        private int _clickFrame = -1;
        private int _wheelFrame = -1;
        private int _inputFrame = -1;
        private int _escFrame = -1;

        private readonly List<SaveField> _rows = new List<SaveField>();
        private readonly List<string> _limbs = new List<string>();
        private readonly List<string> _items = new List<string>();

        internal bool IsOpen => _open;

        public bool Visible => _open;

        // ───────────────────────────── 生命周期 ─────────────────────────────

        internal void OpenChecked()
        {
            if (_open)
            {
                Close();
                return;
            }

            if (!SaveFile.InMainMenu)
            {
                Notifications.Show(L.K("saveeditor_only_in_main_menu"), false);
                return;
            }

            try
            {
                _file = SaveFile.Load();
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.Load", e);
                Notifications.Show(Detail("saveeditor_load_failed", e), false);
                return;
            }

            _open = true;
            _page = Page.Body;
            _path = SaveFile.SavePath;
            _hint = "";
            _hintBad = false;
            _pending = Pending.None;
            _selected = null;
            _edit.Focus = false;
            _edit.Text = "";
            _limbIndex = 0;
            _itemIndex = 0;
            _listScroll = 0;
            _fieldScroll = 0;
            _sideScroll = 0;

            BuildSideLists();
            BuildRows();

            HudLayer.Register(this);
            HudLayer.RequestInput(this);

            // 与 DebugPanel 同一条路：按钮就在 ClickGUI 里，收起它才知道面板画在哪（下一帧 HUD 阶段执行）。
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            _closeGuiPending = gui != null && gui.Visible;

            Notifications.Show(L.K("saveeditor_loaded"), true);
        }

        internal void Close()
        {
            _open = false;
            _pending = Pending.None;
            _closeGuiPending = false;
            _edit.Focus = false;
            _selected = null;
            _hint = "";
            HudLayer.Unregister(this);
            HudLayer.ReleaseInput(this);
        }

        internal void ReloadChecked()
        {
            if (!SaveFile.InMainMenu)
            {
                Notifications.Show(L.K("saveeditor_only_in_main_menu"), false);
                return;
            }

            if (_file != null && _file.Dirty)
            {
                if (!Arm(Pending.Reload, "saveeditor_reload_confirm"))
                {
                    if (!_open) Notifications.Show(L.K("saveeditor_reload_confirm"), false);
                    return;
                }
            }
            else
            {
                _pending = Pending.None;
            }

            ReloadFromDisk();
        }

        internal void RestoreChecked()
        {
            if (!SaveFile.InMainMenu)
            {
                Notifications.Show(L.K("saveeditor_only_in_main_menu"), false);
                return;
            }
            if (!SaveFile.HasBackup)
            {
                Notifications.Show(L.K("saveeditor_no_backup"), false);
                return;
            }

            if (!Arm(Pending.Restore, "saveeditor_restore_confirm"))
            {
                if (!_open) Notifications.Show(L.K("saveeditor_restore_confirm"), false);
                return;
            }

            DoRestore();
        }

        private void ReloadFromDisk()
        {
            _pending = Pending.None;
            try
            {
                _file = SaveFile.Load();
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.Reload", e);
                _hint = Detail("saveeditor_load_failed", e);
                _hintBad = true;
                if (!_open) Notifications.Show(_hint, false);
                return;
            }

            _path = SaveFile.SavePath;
            _selected = null;
            _edit.Focus = false;
            _edit.Text = "";
            _limbIndex = Mathf.Clamp(_limbIndex, 0, Mathf.Max(0, _file.LimbCount - 1));
            _itemIndex = Mathf.Clamp(_itemIndex, 0, Mathf.Max(0, _file.ItemCount - 1));
            BuildSideLists();
            BuildRows();

            _hint = L.K("saveeditor_loaded");
            _hintBad = false;
            if (!_open) Notifications.Show(_hint, true);
        }

        private void DoRestore()
        {
            _pending = Pending.None;
            try
            {
                SaveFile.RestoreBackup();
                _file = SaveFile.Load();
                _path = SaveFile.SavePath;
                _selected = null;
                _edit.Focus = false;
                _edit.Text = "";
                BuildSideLists();
                BuildRows();
                _hint = L.K("saveeditor_restored");
                _hintBad = false;
                Notifications.Show(_hint, true);
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.Restore", e);
                _hint = Detail("saveeditor_restore_failed", e);
                _hintBad = true;
                Notifications.Show(_hint, false);
            }
        }

        private void DoWrite()
        {
            _pending = Pending.None;
            if (_file == null)
            {
                _hint = L.K("saveeditor_no_save");
                _hintBad = true;
                return;
            }

            try
            {
                _file.Write();
                BuildRows();   // 写回会把 float 规范化，重建一次让显示与文件一致
                _hint = L.K("saveeditor_written") + " " + SaveFile.BackupPath;
                _hintBad = false;
                Notifications.Show(L.K("saveeditor_written"), true);
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.Write", e);
                _hint = Detail("saveeditor_write_failed", e);
                _hintBad = true;
                Notifications.Show(_hint, false);
            }
        }

        // ───────────────────────────── 两步确认 ─────────────────────────────

        /// <summary>
        /// 危险动作（写回 / 还原备份 / 丢弃改动重读）统一走这里：第一次只登记意图并提示，窗口内再点一次才执行。
        /// 返回 true 表示「这次点击就是确认」。
        /// </summary>
        private bool Arm(Pending pending, string hintKey)
        {
            float now = Time.unscaledTime;
            if (_pending == pending && now - _pendingAt <= ConfirmWindow)
            {
                _pending = Pending.None;
                return true;
            }

            _pending = pending;
            _pendingAt = now;
            _hint = L.K(hintKey);
            _hintBad = false;
            return false;
        }

        // ───────────────────────────── 绘制 ─────────────────────────────

        public void Draw()
        {
            if (!_open) return;

            try
            {
                if (_closeGuiPending) HideClickGui();
                DrawCore();
            }
            catch (Exception e)
            {
                // 面板出错不允许把输入闩留在 true：先关，再记一条（同 key 只记一次）。
                Close();
                WorldLog.Once("SaveEditor.Draw", e);
            }
        }

        private void HideClickGui()
        {
            _closeGuiPending = false;
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.Visible) gui.Toggle();
        }

        private void DrawCore()
        {
            float row = Theme.OptionRowHeight;
            float listHeight = row * ListRows;
            float width = WidthBase * Theme.Scale;
            float height = Theme.TitleBarHeight + Theme.Padding
                         + row * 2f + Theme.Padding * 2f
                         + Theme.ButtonHeight + Theme.Padding
                         + listHeight + Theme.Padding
                         + Theme.TextBoxHeight + Theme.Padding
                         + row * 2f + Theme.Padding
                         + Theme.ButtonHeight + Theme.Padding;

            Rect panel = new Rect(Mathf.Max(0f, (Screen.width - width) * 0.5f),
                Mathf.Max(0f, (Screen.height - height) * 0.5f), width, height);
            _mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);

            HandleKeys();   // 先处理键盘：后面任何一行绘制抛异常也不影响 Esc / 输入

            GD.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Max(0.85f, Theme.Opacity)));
            GD.Border(panel, Theme.WindowOutline, Theme.OutlineWidth);
            GD.Fill(new Rect(panel.x, panel.y, panel.width, Theme.TitleBarHeight), Theme.TitleBackground);
            GD.Text(new Rect(panel.x + Theme.Padding, panel.y,
                    Mathf.Max(0f, panel.width - Theme.Padding * 2f), Theme.TitleBarHeight),
                L.K("saveeditor"), GuiStyles.Center, Theme.Text);

            float left = panel.x + Theme.Padding;
            float inner = Mathf.Max(1f, panel.width - Theme.Padding * 2f);
            float cursor = panel.y + Theme.TitleBarHeight + Theme.Padding;

            // 状态两行：路径 / 大小 + 是否已改 + 备份
            GD.TextScrolled(new Rect(left, cursor, inner, row), StatusPath(), GuiStyles.Left,
                Theme.TextDim, "SaveEditor.path", new Rect(left, cursor, inner, row).Contains(_mouse));
            GD.TextScrolled(new Rect(left, cursor + row, inner, row), StatusState(), GuiStyles.Left,
                _file != null && _file.Dirty ? Theme.Enabled : Theme.TextDim,
                "SaveEditor.state", new Rect(left, cursor + row, inner, row).Contains(_mouse));
            cursor += row * 2f + Theme.Padding * 2f;

            float tabWidth = Mathf.Max(1f, (inner - Theme.Padding * 3f) / 4f);
            Tab(new Rect(left, cursor, tabWidth, Theme.ButtonHeight), Page.Body, L.K("saveeditor_tab_body"));
            Tab(new Rect(left + (tabWidth + Theme.Padding), cursor, tabWidth, Theme.ButtonHeight), Page.Limbs, L.K("saveeditor_tab_limbs"));
            Tab(new Rect(left + (tabWidth + Theme.Padding) * 2f, cursor, tabWidth, Theme.ButtonHeight), Page.Items, L.K("saveeditor_tab_items"));
            Tab(new Rect(left + (tabWidth + Theme.Padding) * 3f, cursor, tabWidth, Theme.ButtonHeight), Page.World, L.K("saveeditor_tab_world"));
            cursor += Theme.ButtonHeight + Theme.Padding;

            if (_page == Page.Limbs || _page == Page.Items)
                DrawTwoPane(new Rect(left, cursor, inner, listHeight));
            else
                DrawFieldList(new Rect(left, cursor, inner, listHeight), _rows, ref _listScroll);
            cursor += listHeight + Theme.Padding;

            DrawEditor(new Rect(left, cursor, inner, Theme.TextBoxHeight));
            cursor += Theme.TextBoxHeight + Theme.Padding;

            DrawHint(new Rect(left, cursor, inner, row * 2f));

            float footer = panel.yMax - Theme.Padding - Theme.ButtonHeight;
            float buttonWidth = Mathf.Max(1f, (inner - Theme.Padding * 3f) / 4f);
            if (Button(new Rect(left, footer, buttonWidth, Theme.ButtonHeight), L.K("saveeditor_reload")))
                ReloadChecked();
            if (Button(new Rect(left + (buttonWidth + Theme.Padding), footer, buttonWidth, Theme.ButtonHeight),
                    _pending == Pending.Write ? L.K("saveeditor_write_confirm") : L.K("saveeditor_write")))
                OnWriteClick();
            if (Button(new Rect(left + (buttonWidth + Theme.Padding) * 2f, footer, buttonWidth, Theme.ButtonHeight),
                    _pending == Pending.Restore ? L.K("saveeditor_restore_confirm") : L.K("saveeditor_restore_backup")))
                OnRestoreClick();
            if (Button(new Rect(left + (buttonWidth + Theme.Padding) * 3f, footer, buttonWidth, Theme.ButtonHeight),
                    L.K("close")))
                Close();
        }

        private void OnWriteClick()
        {
            if (_file == null)
            {
                _hint = L.K("saveeditor_no_save");
                _hintBad = true;
                return;
            }
            if (!SaveFile.InMainMenu)
            {
                _hint = L.K("saveeditor_only_in_main_menu");
                _hintBad = true;
                Close();
                return;
            }
            if (_pending == Pending.Write && Time.unscaledTime - _pendingAt <= ConfirmWindow)
            {
                DoWrite();
                return;
            }
            Arm(Pending.Write, "saveeditor_write_arm");
        }

        private void OnRestoreClick()
        {
            if (!SaveFile.HasBackup)
            {
                _hint = L.K("saveeditor_no_backup");
                _hintBad = true;
                return;
            }
            if (_pending == Pending.Restore && Time.unscaledTime - _pendingAt <= ConfirmWindow)
            {
                DoRestore();
                return;
            }
            Arm(Pending.Restore, "saveeditor_restore_confirm");
        }

        private string StatusPath()
        {
            if (_file == null) return L.K("saveeditor_no_save") + "  " + (string.IsNullOrEmpty(_path) ? SaveFile.SavePath : _path);
            return _path;
        }

        private string StatusState()
        {
            if (_file == null) return "";
            string state = _file.Dirty ? L.K("saveeditor_dirty") : L.K("saveeditor_clean");
            string text = L.K("saveeditor_size") + " " + _file.Bytes + " B   " + state;
            if (SaveFile.HasBackup) text += "   " + L.K("saveeditor_backup_ready");
            return text;
        }

        private void Tab(Rect area, Page page, string label)
        {
            bool active = _page == page;
            bool hot = area.Contains(_mouse);
            GD.Fill(area, Theme.WithAlpha(active || hot ? Theme.Accent : Color.black, active ? 0.55f : (hot ? 0.45f : 0.35f)));
            GD.Border(area, active || hot ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            GD.Text(area, label, GuiStyles.Center, active ? Theme.Text : Theme.TextDim);
            if (Clicked(area)) Go(page);
        }

        private void Go(Page page)
        {
            if (_page == page) return;
            _page = page;
            _selected = null;
            _edit.Focus = false;
            _edit.Text = "";
            _pending = Pending.None;
            BuildRows();
            _listScroll = 0;
            _fieldScroll = 0;
            _sideScroll = 0;
        }

        // ───────────────────────────── 列表 ─────────────────────────────

        private void BuildSideLists()
        {
            _limbs.Clear();
            _items.Clear();
            if (_file == null) return;

            for (int i = 0; i < _file.LimbCount; i++)
                _limbs.Add(i < 15 ? L.K("saveeditor_limb_" + i) : "#" + i);

            for (int i = 0; i < _file.ItemCount; i++)
            {
                int slot = _file.ItemSlot(i);
                _items.Add(_file.ItemId(i) + (slot >= 0 ? "  #" + slot : "  *"));
            }
        }

        private void BuildRows()
        {
            _rows.Clear();
            if (_file == null) return;

            SaveNode root = _file.Root;
            switch (_page)
            {
                case Page.Body:
                    AddRows(root, SaveSchema.Body, -1);
                    AddRows(root, SaveSchema.Skills, -1);
                    break;
                case Page.Limbs:
                    AddRows(root, SaveSchema.Limb, Mathf.Clamp(_limbIndex, 0, Mathf.Max(0, _file.LimbCount - 1)));
                    break;
                case Page.Items:
                    AddRows(root, SaveSchema.Item, Mathf.Clamp(_itemIndex, 0, Mathf.Max(0, _file.ItemCount - 1)));
                    break;
                default:
                    AddRows(root, SaveSchema.World, -1);
                    break;
            }
        }

        private void AddRows(SaveNode root, SaveField[] fields, int index)
        {
            for (int i = 0; i < fields.Length; i++)
            {
                SaveField field = index < 0 ? fields[i] : fields[i].At(index);
                if (field.Resolve(root) != null) _rows.Add(field);
            }
        }

        private void DrawTwoPane(Rect area)
        {
            List<string> labels = _page == Page.Limbs ? _limbs : _items;
            int selected = _page == Page.Limbs ? _limbIndex : _itemIndex;

            float leftWidth = Mathf.Clamp(area.width * 0.34f, 90f * Theme.Scale, area.width * 0.5f);
            Rect leftArea = new Rect(area.x, area.y, leftWidth, area.height);
            Rect rightArea = new Rect(area.x + leftWidth + Theme.Padding, area.y,
                Mathf.Max(1f, area.width - leftWidth - Theme.Padding), area.height);

            int picked = DrawLabelList(leftArea, labels, selected, ref _sideScroll);
            if (picked >= 0)
            {
                if (_page == Page.Limbs) _limbIndex = picked;
                else _itemIndex = picked;
                _selected = null;
                _edit.Focus = false;
                _edit.Text = "";
                BuildRows();
                _fieldScroll = 0;
            }

            int row = DrawFieldList(rightArea, _rows, ref _fieldScroll);
            if (row >= 0 && row < _rows.Count) SelectField(_rows[row]);
        }

        /// <summary>左列：肢体 / 物品对象列表。返回被点的序号（-1 = 没点）。</summary>
        private int DrawLabelList(Rect area, List<string> labels, int selected, ref int scroll)
        {
            GD.Fill(area, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            float rowHeight = Theme.OptionRowHeight;
            int maxScroll = Mathf.Max(0, labels.Count - ListRows);
            scroll = Mathf.Clamp(scroll, 0, maxScroll);

            if (labels.Count == 0)
            {
                GD.Text(new Rect(area.x + Theme.Padding, area.y,
                        Mathf.Max(0f, area.width - Theme.Padding * 2f), rowHeight),
                    L.K("empty"), GuiStyles.Left, Theme.TextDim);
                return -1;
            }

            int clicked = -1;
            for (int i = 0; i < ListRows; i++)
            {
                int index = scroll + i;
                if (index >= labels.Count) break;

                Rect rect = new Rect(area.x, area.y + i * rowHeight, area.width, rowHeight);
                bool hot = rect.Contains(_mouse);
                if (index == selected) GD.Fill(rect, Theme.WithAlpha(Theme.Accent, 0.3f));
                else if (hot) GD.Fill(rect, Theme.WithAlpha(Color.white, 0.1f));

                GD.TextScrolled(new Rect(rect.x + Theme.Padding, rect.y,
                        Mathf.Max(0f, rect.width - Theme.Padding * 2f), rect.height),
                    labels[index], GuiStyles.Left, index == selected ? Theme.Enabled : Theme.Text,
                    "SaveEditor.side/" + index + "/" + labels[index], hot);

                if (Clicked(rect)) clicked = index;
            }

            HandleWheel(area, ref scroll, maxScroll);
            return clicked;
        }

        /// <summary>右列 / 单列：字段行「名称 … 当前值」。返回被点的序号（-1 = 没点）。</summary>
        private int DrawFieldList(Rect area, List<SaveField> rows, ref int scroll)
        {
            GD.Fill(area, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            float rowHeight = Theme.OptionRowHeight;
            int maxScroll = Mathf.Max(0, rows.Count - ListRows);
            scroll = Mathf.Clamp(scroll, 0, maxScroll);

            if (_file == null || rows.Count == 0)
            {
                GD.Text(new Rect(area.x + Theme.Padding, area.y,
                        Mathf.Max(0f, area.width - Theme.Padding * 2f), rowHeight),
                    L.K("saveeditor_hint_select"), GuiStyles.Left, Theme.TextDim);
                return -1;
            }

            int clicked = -1;
            SaveNode root = _file.Root;
            float valueWidth = Mathf.Min(Mathf.Max(60f * Theme.Scale, area.width * 0.26f), 170f * Theme.Scale);

            for (int i = 0; i < ListRows; i++)
            {
                int index = scroll + i;
                if (index >= rows.Count) break;

                SaveField field = rows[index];
                SaveNode node = field.Resolve(root);
                if (node == null) continue;

                Rect rect = new Rect(area.x, area.y + i * rowHeight, area.width, rowHeight);
                bool hot = rect.Contains(_mouse);
                bool selected = ReferenceEquals(field, _selected);
                if (selected) GD.Fill(rect, Theme.WithAlpha(Theme.Accent, 0.3f));
                else if (hot) GD.Fill(rect, Theme.WithAlpha(Color.white, 0.1f));

                GD.TextScrolled(new Rect(rect.x + Theme.Padding, rect.y,
                        Mathf.Max(0f, rect.width - valueWidth - Theme.Padding * 2f), rect.height),
                    L.K(field.LabelKey), GuiStyles.Left, selected ? Theme.Enabled : Theme.Text,
                    "SaveEditor.row/" + field.Section + "/" + field.Index + "/" + field.Name, hot);

                GD.Text(new Rect(rect.xMax - valueWidth - Theme.Padding, rect.y, valueWidth, rect.height),
                    RowValue(field, node), GuiStyles.Right, Theme.TextDim);

                if (Clicked(rect)) clicked = index;
            }

            HandleWheel(area, ref scroll, maxScroll);
            return clicked;
        }

        private static string RowValue(SaveField field, SaveNode node)
        {
            if (field.Type == SaveFieldType.Bool)
            {
                bool on = string.Equals(node.Raw, "true", StringComparison.Ordinal);
                return L.K(on ? "saveeditor_bool_on" : "saveeditor_bool_off");
            }

            string text = field.Display(node);
            return text.Length > 26 ? text.Substring(0, 25) + "…" : text;
        }

        // ───────────────────────────── 编辑行 ─────────────────────────────

        private void DrawEditor(Rect area)
        {
            if (_selected == null || _file == null)
            {
                GD.Fill(area, Theme.WithAlpha(Color.black, 0.3f));
                GD.Text(new Rect(area.x + Theme.Padding, area.y,
                        Mathf.Max(0f, area.width - Theme.Padding * 2f), area.height),
                    L.K("saveeditor_hint_select"), GuiStyles.Left, Theme.TextDim);
                return;
            }

            SaveField field = _selected;
            SaveNode node = field.Resolve(_file.Root);
            float labelWidth = Mathf.Max(70f * Theme.Scale, area.width * 0.36f);

            string label = L.K(field.LabelKey);
            string range = field.RangeText();
            if (range.Length > 0) label += "  " + range;
            GD.Text(new Rect(area.x, area.y, Mathf.Max(1f, labelWidth - Theme.Padding), area.height),
                label, GuiStyles.Left, Theme.Text);

            if (node == null)
            {
                GD.Text(new Rect(area.x + labelWidth, area.y, Mathf.Max(1f, area.width - labelWidth), area.height),
                    L.K("saveeditor_field_missing"), GuiStyles.Left, Theme.Disabled);
                return;
            }

            if (field.Type == SaveFieldType.Bool)
            {
                bool on = string.Equals(node.Raw, "true", StringComparison.Ordinal);
                Rect toggle = new Rect(area.x + labelWidth, area.y, Mathf.Max(1f, area.width - labelWidth), area.height);
                if (Button(toggle, on ? L.K("saveeditor_bool_on") : L.K("saveeditor_bool_off")))
                    ToggleBool(field, node);
                return;
            }

            float applyWidth = Mathf.Min(96f * Theme.Scale, Mathf.Max(48f * Theme.Scale, area.width * 0.18f));
            Rect box = new Rect(area.x + labelWidth, area.y,
                Mathf.Max(1f, area.width - labelWidth - applyWidth - Theme.Padding), area.height);

            GD.Fill(box, Theme.WithAlpha(Color.black, 0.55f));
            GD.Border(box, _edit.Focus ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            GD.TextScrolled(new Rect(box.x + Theme.Padding, box.y,
                    Mathf.Max(0f, box.width - Theme.Padding * 2f), box.height),
                _edit.Text, GuiStyles.Left, Theme.Text, "SaveEditor.edit", !_edit.Focus && box.Contains(_mouse));

            if (_edit.Focus && Event.current != null && Event.current.type == EventType.Repaint)
            {
                float caretX = box.x + Theme.Padding + GD.Measure(_edit.Text ?? "", GuiStyles.Left).x;
                caretX = Mathf.Min(caretX, box.xMax - Mathf.Max(1f, Theme.OutlineWidth));
                GD.Caret(new Rect(caretX, box.y + Theme.TextInset,
                    Mathf.Max(1f, Theme.OutlineWidth), Mathf.Max(1f, box.height - Theme.TextInset * 2f)), Theme.Enabled);
            }

            if (Clicked(box))
            {
                _edit.Focus = true;
                _edit.Text = field.Display(node);
            }

            if (Button(new Rect(area.xMax - applyWidth, area.y, applyWidth, area.height), L.K("saveeditor_apply")))
                ApplySelected();
        }

        private void SelectField(SaveField field)
        {
            if (field == null || _file == null) return;
            SaveNode node = field.Resolve(_file.Root);
            if (node == null) return;

            _selected = field;
            if (field.Type == SaveFieldType.Bool)
            {
                _edit.Focus = false;
                _edit.Text = "";
                ToggleBool(field, node);
                return;
            }

            _edit.Text = field.Display(node);
            _edit.Focus = true;   // 点一行就能直接改：不必再点一次输入框
            _pending = Pending.None;
        }

        private void ToggleBool(SaveField field, SaveNode node)
        {
            bool value;
            if (!node.TryGetBool(out value)) value = false;
            node.SetBool(!value);
            _file.Dirty = true;
            _selected = field;
            _hint = L.K("saveeditor_dirty");
            _hintBad = false;
        }

        private void ApplySelected()
        {
            if (_selected == null || _file == null) return;
            SaveNode node = _selected.Resolve(_file.Root);
            if (node == null)
            {
                _hint = L.K("saveeditor_field_missing");
                _hintBad = true;
                return;
            }

            SaveEditError error = _selected.Apply(node, _edit.Text);
            switch (error)
            {
                case SaveEditError.None:
                    _file.Dirty = true;
                    _edit.Text = _selected.Display(node);
                    _hint = L.K("saveeditor_dirty");
                    _hintBad = false;
                    return;
                case SaveEditError.NotANumber:
                    _hint = L.K("saveeditor_bad_number");
                    break;
                case SaveEditError.OutOfRange:
                    _hint = L.K("saveeditor_out_of_range") + " " + _selected.RangeText();
                    break;
                default:
                    _hint = L.K("saveeditor_type_mismatch");
                    break;
            }
            _hintBad = true;
        }

        private void DrawHint(Rect area)
        {
            string text = _hint;
            if (string.IsNullOrEmpty(text))
            {
                text = _selected == null
                    ? L.K("saveeditor_hint_select")
                    : L.K("saveeditor_hint_edit");
            }

            GD.TextScrolled(new Rect(area.x, area.y, area.width, Theme.OptionRowHeight), text, GuiStyles.Left,
                _hintBad ? Theme.Disabled : Theme.TextDim, "SaveEditor.hint", area.Contains(_mouse));
        }

        // ───────────────────────────── 输入 ─────────────────────────────

        private bool Clicked(Rect area)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return false;
            if (!area.Contains(_mouse)) return false;
            // OnGUI 一帧可能来多趟：一次点击只允许触发一次动作。
            if (_clickFrame == Time.frameCount) return false;
            _clickFrame = Time.frameCount;
            e.Use();   // 吃掉这次点击：ClickGUI 用 EventType.Used 判定「已消费」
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

        private void HandleWheel(Rect area, ref int scroll, int maxScroll)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.ScrollWheel || !area.Contains(_mouse)) return;
            if (_wheelFrame == Time.frameCount) return;
            _wheelFrame = Time.frameCount;

            // 方向与 ClickGUI / 快速导航 / 调试面板共用同一个设置，否则同一个滚轮几处几个方向。
            int dir = e.delta.y > 0f ? -1 : 1;
            if (ClickGuiManager.ScrollInverted) dir = -dir;
            scroll = Mathf.Clamp(scroll + dir, 0, maxScroll);
            e.Use();
        }

        /// <summary>
        /// 键盘：Esc 关面板（编辑中先取消聚焦）；编辑中收字符、退格、Enter 应用。
        /// 走 Input 而不是 IMGUI 焦点：面板打开时 Plugin.SyncInputLock 已经把游戏输入挡住了，这里要的是「一定能收到」。
        /// </summary>
        private void HandleKeys()
        {
            if (_escFrame == Time.frameCount) return;

            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            bool guiVisible = gui != null && gui.Visible;

            if (!guiVisible && Input.GetKeyDown(KeyCode.Escape))
            {
                _escFrame = Time.frameCount;
                if (_edit.Focus)
                {
                    _edit.Focus = false;
                    RestoreEditText();
                }
                else
                {
                    Close();
                }
                return;
            }

            if (!_edit.Focus) return;
            if (_inputFrame == Time.frameCount) return;
            _inputFrame = Time.frameCount;

            bool numeric = _selected != null && _selected.Type != SaveFieldType.Text;
            string buffer = _edit.Text ?? "";
            string typed = Input.inputString;
            for (int i = 0; i < typed.Length; i++)
            {
                char c = typed[i];
                if (c < ' ' || c == (char)127) continue;   // 回车/退格走下面的按键判据，不混进文本
                if (numeric && !(char.IsDigit(c) || c == '-' || c == '.' || c == '+' || c == 'e' || c == 'E'))
                    continue;
                if (buffer.Length >= MaxEditLength) break;
                buffer += c;
            }

            if (Input.GetKeyDown(KeyCode.Backspace) && buffer.Length > 0)
                buffer = buffer.Substring(0, buffer.Length - 1);
            _edit.Text = buffer;

            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) ApplySelected();
        }

        private void RestoreEditText()
        {
            if (_selected == null || _file == null)
            {
                _edit.Text = "";
                return;
            }
            SaveNode node = _selected.Resolve(_file.Root);
            _edit.Text = node == null ? "" : _selected.Display(node);
        }

        private static string Detail(string key, Exception e)
        {
            return L.K(key) + " " + e.GetType().Name + ": " + e.Message;
        }
    }
}
