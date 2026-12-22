using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Misc;
using Live.Utils;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.Modules.World
{
    /// <summary>
    /// 存档修改器（World）。
    ///
    /// 取证（AsmScan / 反编译，见 SaveFile.cs 头部）：
    ///   · 存档 = Application.persistentDataPath 下的 *.sv 槽（Guid 文件名，每局多个槽），gzip(JSON)，ASCII 编码；
    ///   · SaveSystem::TryLoadGame 读完槽即 File.Delete(runToLoad)，主菜单 PreRunScript::RefreshSaves 才枚举 *.sv ——
    ///     所以「只能在主菜单改」不是限制而是事实：游戏内有世界时改的槽不会被已加载的局读到。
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
    /// 条目编辑面板。七页签：存档槽 / 身体 / 肢体 / 物品 / 世界 / 运行设置 / 配方
    /// （runSettings 按存档 JSON 的动态条数走，与局级标量一起在「运行设置」，savedRecipeData.saved 在「配方」）。
    /// 交互与 PathNav 完全同构：左列选对象、右列选字段，点行选中、布尔行点击即切换、Esc 取消聚焦或关闭。
    /// 写回与恢复备份都是两步确认；写回前自动备份 <槽>.bak（每槽各一份），写完回读比对，不一致自动回滚。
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
            World = 3,
            Add = 4,
            Run = 5,
            Recipes = 6,
            Slots = 7
        }

        private enum Pending
        {
            None = 0,
            Write = 1,
            Restore = 2,
            Reload = 3,
            DeleteItem = 4
        }

        /// <summary>可放物品的目标槽：空槽走 PickUpItem；有占位者时必须确认占位者是容器（否则读档会丢物品）。</summary>
        private struct AddTarget
        {
            internal int Slot;
            internal bool Container;
            internal string Occupant;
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
        private bool _editFocusPending;   // 进入编辑后首趟把 IMGUI 键盘焦点交给 SaveEditor.edit

        private readonly List<SaveField> _rows = new List<SaveField>();
        private readonly List<string> _limbs = new List<string>();
        private readonly List<string> _items = new List<string>();

        /// <summary>没有存档时的原因键（面板上的一句话），空串表示这次加载是正常的。</summary>
        private string _missing = "";
        private bool _hasBackup;

        // 多存档槽（新版：persistentDataPath 下每个 *.sv 一个槽）
        private readonly List<SaveSlotInfo> _slots = new List<SaveSlotInfo>();
        private int _slotIndex;
        private int _slotScroll;

        // 添加物品页
        private readonly List<string> _addCategories = new List<string>();
        private readonly List<string> _addLabels = new List<string>();
        private readonly List<string> _addIds = new List<string>();
        private readonly List<AddTarget> _targets = new List<AddTarget>();
        private int _addCategory;
        private int _addIndex;
        private int _addCatScroll;
        private int _addRowScroll;
        private int _addCount = 1;
        private float _addDurability = 1f;
        private int _targetIndex;
        private int _recipeFilter;   // 0 全部 / 1 未制作 / 2 已制作
        private int _madeCount;
        private int _totalRecipes;
        private static bool _catalogReady;
        private static bool _recipeReady;
        private static bool _runMetaBuilt;
        private static int _itemNamesLanguage = int.MinValue;
        private static readonly Dictionary<string, RunSetting> RunMetaMap = new Dictionary<string, RunSetting>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> ItemNames = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, bool> ContainerCache = new Dictionary<string, bool>(StringComparer.Ordinal);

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

            // 没有存档也把面板打开：主菜单没有 *.sv 槽是常态（TryLoadGame 读完即 File.Delete），
            // 面板自己说清楚并置灰写回/还原，而不是抛一条 SaveFormatException。
            _open = true;
            _pending = Pending.None;
            _slotIndex = 0;
            _slotScroll = 0;
            RefreshSlots();
            _page = _slots.Count == 1 ? Page.Body : Page.Slots;
            _limbIndex = 0;
            _itemIndex = 0;
            _listScroll = 0;
            _fieldScroll = 0;
            _sideScroll = 0;
            _addCategory = 0;
            _addIndex = 0;
            _addCatScroll = 0;
            _addRowScroll = 0;
            _addCount = 1;
            _addDurability = 1f;
            _targetIndex = 0;

            LoadFresh(false);

            HudLayer.Register(this);
            HudLayer.RequestInput(this);

            // 与 DebugPanel 同一条路：按钮就在 ClickGUI 里，收起它才知道面板画在哪（下一帧 HUD 阶段执行）。
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            _closeGuiPending = gui != null && gui.Visible;
        }

        /// <summary>
        /// 不抛异常地读一次档，把「有 / 没有 / 读坏」落成面板状态：
        ///   · 没有文件 → _file = null + 一句人话，不写日志（游戏进档后会删除已载入的槽，这是正常状态）；
        ///   · 读坏 → _file = null + 一句人话，日志只记一次；
        ///   · 正常 → _file 就位并重建列表。
        /// </summary>
        private void LoadFresh(bool announce)
        {
            _pending = Pending.None;
            _missing = "";
            ResetSelection();

            if (_slots.Count == 0 || string.IsNullOrEmpty(_path))
            {
                _file = null;
                _hasBackup = false;
                _missing = "saveeditor_no_save_explained";
                _hint = L.K(_missing);
                _hintBad = false;
                BuildSideLists();
                BuildRows();
                return;
            }

            SaveFile file;
            string error;
            if (!SaveFile.TryLoad(_path, out file, out error))
            {
                _file = null;
                _hasBackup = SaveFile.HasBackup(_path);
                _missing = error == "missing" ? "saveeditor_no_save_explained" : "saveeditor_save_corrupt";

                if (error == "missing")
                {
                    _hint = L.K(_missing);
                    _hintBad = false;
                }
                else
                {
                    _hint = L.K(_missing) + " " + error;
                    _hintBad = true;
                    WorldLog.Once("SaveEditor.Corrupt", new SaveFormatException(error));
                    Notifications.Show(L.K(_missing), false);
                }

                BuildSideLists();
                BuildRows();
                return;
            }

            _file = file;
            _hasBackup = SaveFile.HasBackup(_path);
            _limbIndex = Mathf.Clamp(_limbIndex, 0, Mathf.Max(0, _file.LimbCount - 1));
            _itemIndex = Mathf.Clamp(_itemIndex, 0, Mathf.Max(0, _file.ItemCount - 1));
            BuildSideLists();
            BuildRows();

            _hint = L.K("saveeditor_loaded");
            _hintBad = false;
            if (announce) Notifications.Show(_hint, true);
        }

        private void ResetSelection()
        {
            _selected = null;
            _edit.Focus = false;
            _editFocusPending = false;
            ImeTextInput.Release();
            _edit.Text = "";
        }

        /// <summary>与游戏同一条枚举规则（Directory.GetFiles(persistentDataPath, "*.sv")，按修改时间倒序）。</summary>
        private void RefreshSlots()
        {
            _slots.Clear();
            _slots.AddRange(SaveFile.EnumerateSlots());
            _slotIndex = Mathf.Clamp(_slotIndex, 0, Mathf.Max(0, _slots.Count - 1));
            _slotScroll = Mathf.Clamp(_slotScroll, 0, Mathf.Max(0, _slots.Count - ListRows));
            _path = _slots.Count > 0 ? _slots[_slotIndex].Path : "";
        }

        /// <summary>重读槽列表并保持当前选中的槽（写回/还原会改 mtime，顺序会变）。</summary>
        private void ReloadSlots()
        {
            string keep = _path;
            _slots.Clear();
            _slots.AddRange(SaveFile.EnumerateSlots());

            int index = -1;
            for (int i = 0; i < _slots.Count; i++)
            {
                if (!string.Equals(_slots[i].Path, keep, StringComparison.OrdinalIgnoreCase)) continue;
                index = i;
                break;
            }

            _slotIndex = index >= 0 ? index : 0;
            _path = _slots.Count > 0 ? _slots[_slotIndex].Path : "";
            _slotScroll = Mathf.Clamp(_slotScroll, 0, Mathf.Max(0, _slots.Count - ListRows));
            LoadFresh(true);
        }

        private void SelectSlot(int index)
        {
            if (index < 0 || index >= _slots.Count) return;
            _slotIndex = index;
            _path = _slots[index].Path;
            _limbIndex = 0;
            _itemIndex = 0;
            _listScroll = 0;
            _fieldScroll = 0;
            _sideScroll = 0;
            _pending = Pending.None;
            LoadFresh(false);
            if (_file != null) _hint = L.K("saveeditor_slot_selected") + " " + _slots[index].FileName;
        }

        internal void Close()
        {
            _open = false;
            _pending = Pending.None;
            _closeGuiPending = false;
            _edit.Focus = false;
            _editFocusPending = false;
            ImeTextInput.Release();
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

            ReloadSlots();
        }

        internal void RestoreChecked()
        {
            if (!SaveFile.InMainMenu)
            {
                Notifications.Show(L.K("saveeditor_only_in_main_menu"), false);
                return;
            }
            if (_slots.Count == 0 || string.IsNullOrEmpty(_path)) RefreshSlots();
            if (string.IsNullOrEmpty(_path) || !SaveFile.HasBackup(_path))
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

        private void DoRestore()
        {
            _pending = Pending.None;
            try
            {
                SaveFile.RestoreBackup(_path);
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.Restore", e);
                _hint = Detail("saveeditor_restore_failed", e);
                _hintBad = true;
                Notifications.Show(_hint, false);
                return;
            }

            ReloadSlots();
            _hint = L.K("saveeditor_restored");
            _hintBad = false;
            Notifications.Show(_hint, true);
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
                _hasBackup = SaveFile.HasBackup(_path);
                BuildSideLists();   // 增删/改名都会改左列文本
                BuildRows();        // 写回会把 float 规范化，重建一次让显示与文件一致

                string note = _file.LastClamped.Count > 0
                    ? "  " + L.K("saveeditor_clamped") + " " + _file.LastClamped.Count
                    : "";
                _hint = L.K("saveeditor_written") + note + " " + _file.BackupPath;
                _hintBad = false;
                Notifications.Show(L.K("saveeditor_written") + note, true);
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
            int actionRows = _page == Page.Add ? 2
                : (_page == Page.Items || _page == Page.Recipes ? 1 : 0);

            float width = WidthBase * Theme.Scale;
            float height = Theme.TitleBarHeight + Theme.Padding
                         + row * 2f + Theme.Padding * 2f
                         + Theme.ButtonHeight + Theme.Padding
                         + listHeight + Theme.Padding
                         + Theme.TextBoxHeight + Theme.Padding
                         + actionRows * (Theme.ButtonHeight + Theme.Padding)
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
                _file != null ? Theme.TextDim : Theme.Disabled, "SaveEditor.path", new Rect(left, cursor, inner, row).Contains(_mouse));
            GD.TextScrolled(new Rect(left, cursor + row, inner, row), StatusState(), GuiStyles.Left,
                _file != null && _file.Dirty ? Theme.Enabled : Theme.TextDim,
                "SaveEditor.state", new Rect(left, cursor + row, inner, row).Contains(_mouse));
            cursor += row * 2f + Theme.Padding * 2f;

            float tabWidth = Mathf.Max(1f, (inner - Theme.Padding * 6f) / 7f);
            Tab(new Rect(left, cursor, tabWidth, Theme.ButtonHeight), Page.Slots, L.K("saveeditor_tab_slots"));
            Tab(new Rect(left + (tabWidth + Theme.Padding), cursor, tabWidth, Theme.ButtonHeight), Page.Body, L.K("saveeditor_tab_body"));
            Tab(new Rect(left + (tabWidth + Theme.Padding) * 2f, cursor, tabWidth, Theme.ButtonHeight), Page.Limbs, L.K("saveeditor_tab_limbs"));
            Tab(new Rect(left + (tabWidth + Theme.Padding) * 3f, cursor, tabWidth, Theme.ButtonHeight), Page.Items, L.K("saveeditor_tab_items"));
            Tab(new Rect(left + (tabWidth + Theme.Padding) * 4f, cursor, tabWidth, Theme.ButtonHeight), Page.World, L.K("saveeditor_tab_world"));
            Tab(new Rect(left + (tabWidth + Theme.Padding) * 5f, cursor, tabWidth, Theme.ButtonHeight), Page.Run, L.K("saveeditor_tab_run"));
            Tab(new Rect(left + (tabWidth + Theme.Padding) * 6f, cursor, tabWidth, Theme.ButtonHeight), Page.Recipes, L.K("saveeditor_tab_recipes"));
            cursor += Theme.ButtonHeight + Theme.Padding;

            if (_page == Page.Slots)
            {
                DrawSlotList(new Rect(left, cursor, inner, listHeight));
            }
            else if (_page == Page.Add)
            {
                DrawAddPane(new Rect(left, cursor, inner, listHeight));
            }
            else if (_page == Page.Limbs || _page == Page.Items)
            {
                DrawTwoPane(new Rect(left, cursor, inner, listHeight));
            }
            else
            {
                // 单列页同样必须把「被点的行」交给 SelectField：这里以前把返回值丢了，
                // 于是「身体 / 世界」点行没反应（物品/肢体走 DrawTwoPane 那条路才会 SelectField）。
                int picked = DrawFieldList(new Rect(left, cursor, inner, listHeight), _rows, ref _listScroll);
                if (picked >= 0 && picked < _rows.Count) SelectField(_rows[picked]);
            }
            cursor += listHeight + Theme.Padding;

            DrawEditor(new Rect(left, cursor, inner, Theme.TextBoxHeight));
            cursor += Theme.TextBoxHeight + Theme.Padding;

            DrawActions(left, inner, ref cursor);

            DrawHint(new Rect(left, cursor, inner, row * 2f));

            float footer = panel.yMax - Theme.Padding - Theme.ButtonHeight;
            float buttonWidth = Mathf.Max(1f, (inner - Theme.Padding * 3f) / 4f);
            if (Button(new Rect(left, footer, buttonWidth, Theme.ButtonHeight), L.K("saveeditor_reload")))
                ReloadChecked();
            if (Button(new Rect(left + (buttonWidth + Theme.Padding), footer, buttonWidth, Theme.ButtonHeight),
                    _pending == Pending.Write ? L.K("saveeditor_write_confirm") : L.K("saveeditor_write"),
                    _file != null))
                OnWriteClick();
            if (Button(new Rect(left + (buttonWidth + Theme.Padding) * 2f, footer, buttonWidth, Theme.ButtonHeight),
                    _pending == Pending.Restore ? L.K("saveeditor_restore_confirm") : L.K("saveeditor_restore_backup"),
                    _hasBackup))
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
            if (string.IsNullOrEmpty(_path) || !SaveFile.HasBackup(_path))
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
            if (_file == null) return L.K(string.IsNullOrEmpty(_missing) ? "saveeditor_no_save" : _missing);
            return _path;
        }

        private string SlotCounter()
        {
            return _slots.Count == 0 ? "" : L.K("saveeditor_slot_counter") + " " + (_slotIndex + 1) + " / " + _slots.Count;
        }

        private string StatusState()
        {
            if (_file == null) return "";
            string state = _file.Dirty ? L.K("saveeditor_dirty") : L.K("saveeditor_clean");
            string text = SlotCounter() + "   " + L.K("saveeditor_size") + " " + _file.Bytes + " B   " + state;
            if (_hasBackup) text += "   " + L.K("saveeditor_backup_ready");
            return text;
        }

        private void Tab(Rect area, Page page, string label)
        {
            // 添加物品页属于「物品」页签的子页，页签高亮跟着物品走。
            bool active = _page == page || (_page == Page.Add && page == Page.Items);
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
            ResetSelection();
            _pending = Pending.None;
            BuildRows();
            _listScroll = 0;
            _fieldScroll = 0;
            _sideScroll = 0;

            if (page == Page.Add)
            {
                _addCategory = 0;
                _addIndex = 0;
                _addCatScroll = 0;
                _addRowScroll = 0;
                EnsureItemCatalog();
                BuildAddLists();
                BuildAddTargets();
            }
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
                case Page.Add:
                    break;
                case Page.Run:
                    BuildRunRows(root);
                    break;
                case Page.Recipes:
                    BuildRecipeRows();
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
                _editFocusPending = false;
                ImeTextInput.Release();
                _edit.Text = "";
                BuildRows();
                _fieldScroll = 0;
            }

            int row = DrawFieldList(rightArea, _rows, ref _fieldScroll);
            if (row >= 0 && row < _rows.Count) SelectField(_rows[row]);
        }

        // ───────────────────────────── 物品增删 ─────────────────────────────

        /// <summary>
        /// 物品库：主菜单里 Item::GlobalItems 还是空的 —— 全仓只有 WorldGeneration::Awake 调 Item::SetupItems
        /// （AsmScan calls 'Item::SetupItems' 仅 1 个调用者），所以这里按需建一次。
        /// SetupItems 的第一条指令就是 new Dictionary 覆盖静态字段（IL_0000-0005），重复调用幂等，
        /// 不会和进档后 Awake 那次冲突（那次也是整份替换）。
        /// </summary>
        internal static void EnsureItemCatalog()
        {
            int language = (int)L.Language;
            // 语言变了就重建：ItemNames 存的是建库那一刻的显示名（和 ItemDatabase 里的名字），
            // 只建一次的话换语言后配方页还是旧语言。
            if (_catalogReady && _itemNamesLanguage == language) return;
            try
            {
                if (Item.GlobalItems == null || Item.GlobalItems.Count == 0) Item.SetupItems();
                ItemDatabase.Ensure();
                _catalogReady = ItemDatabase.CategoryCount > 0;
                if (!_catalogReady) return;
                if (ItemNames.Count == 0 || _itemNamesLanguage != language)
                {
                    ItemNames.Clear();
                    BuildItemNames();
                    _itemNamesLanguage = language;
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.Catalog", e);
            }
        }

        /// <summary>id → 显示名（配方名要用；ItemDatabase 已经把富文本剥掉了）。</summary>
        private static void BuildItemNames()
        {
            for (int c = 0; c < ItemDatabase.CategoryCount; c++)
            {
                List<ItemDatabase.Entry> entries = ItemDatabase.Items(ItemDatabase.CategoryAt(c));
                if (entries == null) continue;
                for (int i = 0; i < entries.Count; i++)
                {
                    ItemDatabase.Entry entry = entries[i];
                    if (entry == null || string.IsNullOrEmpty(entry.Id) || ItemNames.ContainsKey(entry.Id)) continue;
                    ItemNames[entry.Id] = entry.Display;
                }
            }
        }

        /// <summary>存档里出现过的最大 slot + 1（Body.slots 是 6 格，0..5；存档若出现更大的就按它扩展，不写死上限）。</summary>
        private int SlotCount
        {
            get
            {
                int max = 5;
                if (_file != null)
                    for (int i = 0; i < _file.ItemCount; i++) max = Mathf.Max(max, _file.ItemSlot(i));
                return max + 1;
            }
        }

        private void BuildAddLists()
        {
            _addCategories.Clear();
            _addLabels.Clear();
            _addIds.Clear();
            if (!_catalogReady) return;

            for (int i = 0; i < ItemDatabase.CategoryCount; i++)
                _addCategories.Add(ItemDatabase.CategoryLabel(ItemDatabase.CategoryAt(i)));
            if (_addCategories.Count == 0) return;

            _addCategory = Mathf.Clamp(_addCategory, 0, _addCategories.Count - 1);
            List<ItemDatabase.Entry> entries = ItemDatabase.Items(ItemDatabase.CategoryAt(_addCategory));
            if (entries == null) return;

            for (int i = 0; i < entries.Count; i++)
            {
                _addLabels.Add(entries[i].Display);
                _addIds.Add(entries[i].Id);
            }
            _addIndex = Mathf.Clamp(_addIndex, 0, Mathf.Max(0, _addLabels.Count - 1));
        }

        private string SelectedAddId()
            => _addIndex >= 0 && _addIndex < _addIds.Count ? _addIds[_addIndex] : null;

        private void BuildAddTargets()
        {
            _targets.Clear();
            if (_file == null) return;

            for (int slot = 0; slot < SlotCount; slot++)
            {
                if (!_file.IsSlotOccupied(slot))
                {
                    _targets.Add(new AddTarget { Slot = slot });
                    continue;
                }

                // 占位者不是容器时，读档会 GetComponent<Container>().LoadItem 抛异常并把这件物品丢掉
                // （SaveSystem.cs:322/340「Loading will continue」），所以这种槽位根本不提供。
                string occupant = _file.SlotOccupantId(slot);
                if (IsContainer(occupant)) _targets.Add(new AddTarget { Slot = slot, Container = true, Occupant = occupant });
            }

            _targetIndex = Mathf.Clamp(_targetIndex, 0, Mathf.Max(0, _targets.Count - 1));
        }

        /// <summary>
        /// 占位物品是不是容器：菜单里没有物品实例，只能用读档时同一个资源名探 prefab
        /// （SaveSystem.cs:304 Resources.Load(savedItem.id) 用的就是这个 id）。
        /// </summary>
        private static bool IsContainer(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            bool known;
            if (ContainerCache.TryGetValue(id, out known)) return known;

            bool result = false;
            try
            {
                GameObject prefab = Resources.Load<GameObject>(id);
                result = prefab != null && prefab.GetComponent<Container>() != null;
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.ContainerProbe", e);
            }

            ContainerCache[id] = result;
            return result;
        }

        private string TargetLabel()
        {
            if (_targets.Count == 0) return L.K("saveeditor_add_no_target");
            _targetIndex = Mathf.Clamp(_targetIndex, 0, _targets.Count - 1);
            AddTarget target = _targets[_targetIndex];
            return L.K("saveeditor_add_target") + " " + (target.Container
                ? L.K("saveeditor_add_container") + " " + target.Slot + " · " + target.Occupant
                : L.K("saveeditor_add_free") + " " + target.Slot);
        }

        private string AddSummary()
        {
            string id = SelectedAddId();
            if (string.IsNullOrEmpty(id)) return L.K("saveeditor_add_pick_id");
            return id + "   " + L.K("saveeditor_add_durability") + " "
                + _addDurability.ToString("F2", CultureInfo.InvariantCulture)
                + "   " + L.K("saveeditor_add_count") + " " + _addCount;
        }

        private void DrawActions(float left, float inner, ref float cursor)
        {
            float gap = Theme.Padding;

            if (_page == Page.Items)
            {
                float half = Mathf.Max(1f, (inner - gap) * 0.5f);
                if (Button(new Rect(left, cursor, half, Theme.ButtonHeight), L.K("saveeditor_add_item"), _file != null))
                    Go(Page.Add);
                if (Button(new Rect(left + half + gap, cursor, half, Theme.ButtonHeight),
                        _pending == Pending.DeleteItem ? L.K("saveeditor_delete_confirm") : L.K("saveeditor_delete_item"),
                        _file != null && _file.ItemCount > 0))
                    OnDeleteClick();
                cursor += Theme.ButtonHeight + gap;
                return;
            }

            if (_page == Page.Recipes)
            {
                if (Button(new Rect(left, cursor, inner, Theme.ButtonHeight),
                        L.K("saveeditor_recipe_filter") + " " + FilterLabel()))
                {
                    _recipeFilter = (_recipeFilter + 1) % 3;
                    BuildRows();
                }
                cursor += Theme.ButtonHeight + gap;
                return;
            }

            if (_page != Page.Add) return;

            float quarter = Mathf.Max(1f, (inner - gap * 3f) / 4f);
            if (Button(new Rect(left, cursor, quarter, Theme.ButtonHeight), L.K("saveeditor_durability_minus")))
                _addDurability = Mathf.Clamp(Mathf.Round((_addDurability - 0.1f) * 100f) / 100f, 0f, 1f);
            if (Button(new Rect(left + quarter + gap, cursor, quarter, Theme.ButtonHeight), L.K("saveeditor_durability_plus")))
                _addDurability = Mathf.Clamp(Mathf.Round((_addDurability + 0.1f) * 100f) / 100f, 0f, 1f);
            if (Button(new Rect(left + (quarter + gap) * 2f, cursor, quarter, Theme.ButtonHeight), L.K("saveeditor_count_minus")))
                _addCount = Mathf.Clamp(_addCount - 1, 1, 99);
            if (Button(new Rect(left + (quarter + gap) * 3f, cursor, quarter, Theme.ButtonHeight), L.K("saveeditor_count_plus")))
                _addCount = Mathf.Clamp(_addCount + 1, 1, 99);
            cursor += Theme.ButtonHeight + gap;

            float third = Mathf.Max(1f, (inner - gap * 2f) / 3f);
            if (Button(new Rect(left, cursor, third, Theme.ButtonHeight), TargetLabel()))
                if (_targets.Count > 0) _targetIndex = (_targetIndex + 1) % _targets.Count;
            if (Button(new Rect(left + third + gap, cursor, third, Theme.ButtonHeight), L.K("saveeditor_add_confirm"),
                    _file != null && _targets.Count > 0))
                AddSelectedItem();
            if (Button(new Rect(left + (third + gap) * 2f, cursor, third, Theme.ButtonHeight), L.K("saveeditor_back")))
                Go(Page.Items);
            cursor += Theme.ButtonHeight + gap;
        }

        private void DrawAddPane(Rect area)
        {
            if (!_catalogReady)
            {
                GD.Fill(area, Theme.WithAlpha(Color.black, 0.35f));
                GD.Text(new Rect(area.x + Theme.Padding, area.y,
                        Mathf.Max(0f, area.width - Theme.Padding * 2f), Theme.OptionRowHeight),
                    L.K("saveeditor_catalog_empty"), GuiStyles.Left, Theme.Disabled);
                return;
            }

            float leftWidth = Mathf.Clamp(area.width * 0.34f, 90f * Theme.Scale, area.width * 0.5f);
            Rect catArea = new Rect(area.x, area.y, leftWidth, area.height);
            Rect idArea = new Rect(area.x + leftWidth + Theme.Padding, area.y,
                Mathf.Max(1f, area.width - leftWidth - Theme.Padding), area.height);

            int category = DrawLabelList(catArea, _addCategories, _addCategory, ref _addCatScroll);
            if (category >= 0 && category != _addCategory)
            {
                _addCategory = category;
                _addIndex = 0;
                _addRowScroll = 0;
                BuildAddLists();
            }

            int picked = DrawLabelList(idArea, _addLabels, _addIndex, ref _addRowScroll);
            if (picked >= 0) _addIndex = picked;
        }

        private void AddSelectedItem()
        {
            if (_file == null)
            {
                _hint = L.K("saveeditor_no_save_explained");
                _hintBad = true;
                return;
            }

            string id = SelectedAddId();
            if (string.IsNullOrEmpty(id))
            {
                _hint = L.K("saveeditor_add_pick_id");
                _hintBad = true;
                return;
            }
            if (_targets.Count == 0)
            {
                _hint = L.K("saveeditor_add_no_target");
                _hintBad = true;
                return;
            }

            _targetIndex = Mathf.Clamp(_targetIndex, 0, _targets.Count - 1);
            AddTarget target = _targets[_targetIndex];
            int count = Mathf.Clamp(_addCount, 1, 99);
            List<int> slots = new List<int>();

            if (target.Container)
            {
                for (int i = 0; i < count; i++) slots.Add(target.Slot);
            }
            else
            {
                // 空槽走 PickUpItem(item, slot, force:true)（SaveSystem.cs:326）：一个槽只容第一件，
                // 同槽的第二件会被当成「塞进占位者的容器」，宿主不是容器就读档丢物品。所以每个副本各占一个空槽。
                for (int slot = 0; slot < SlotCount && slots.Count < count; slot++)
                    if (!_file.IsSlotOccupied(slot)) slots.Add(slot);

                if (slots.Count < count)
                {
                    _hint = L.K("saveeditor_add_not_enough_slots") + " " + slots.Count + " / " + count;
                    _hintBad = true;
                    return;
                }
            }

            try
            {
                for (int i = 0; i < slots.Count; i++) _file.AddItem(id, _addDurability, slots[i]);
                _file.Validate();
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.AddItem", e);
                _hint = Detail("saveeditor_add_failed", e);
                _hintBad = true;
                return;
            }

            int added = slots.Count;
            BuildSideLists();
            BuildRows();
            BuildAddTargets();
            _itemIndex = Mathf.Clamp(_file.ItemCount - added, 0, Mathf.Max(0, _file.ItemCount - 1));
            _hint = L.K("saveeditor_added") + " " + id + " ×" + added;
            _hintBad = false;
        }

        private void OnDeleteClick()
        {
            if (_file == null || _file.ItemCount == 0) return;
            if (_pending == Pending.DeleteItem && Time.unscaledTime - _pendingAt <= ConfirmWindow)
            {
                DoDelete();
                return;
            }
            Arm(Pending.DeleteItem, "saveeditor_delete_arm");
        }

        private void DoDelete()
        {
            _pending = Pending.None;
            if (_file == null) return;

            int index = Mathf.Clamp(_itemIndex, 0, _file.ItemCount - 1);
            string id = _file.ItemId(index);
            if (!_file.RemoveItem(index))
            {
                _hint = L.K("saveeditor_delete_failed");
                _hintBad = true;
                return;
            }

            try
            {
                _file.Validate();
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.DeleteItem", e);
                _hint = Detail("saveeditor_delete_failed", e);
                _hintBad = true;
            }

            ResetSelection();
            BuildSideLists();
            BuildRows();
            BuildAddTargets();
            _itemIndex = Mathf.Clamp(index, 0, Mathf.Max(0, _file.ItemCount - 1));
            _hint = L.K("saveeditor_deleted") + " " + id;
            _hintBad = false;
        }

        // ───────────────────────────── 运行设置 / 配方 ─────────────────────────────

        /// <summary>
        /// 运行设置表：RunSettings.settingTypes（public static List&lt;RunSetting&gt;）由 .cctor 建好，
        /// 主菜单 PreRunScript::Start 就是遍历它来铺设置 UI 的，所以菜单里一定可用。
        /// 只读一次；某项拿不到元数据时，类型退回「存档里这个值的 JSON 类型」，绝不改类型。
        /// </summary>
        internal static void EnsureRunMeta()
        {
            if (_runMetaBuilt) return;
            try
            {
                List<RunSetting> settings = RunSettings.settingTypes;
                if (settings == null) return;
                for (int i = 0; i < settings.Count; i++)
                {
                    RunSetting setting = settings[i];
                    if (setting == null || string.IsNullOrEmpty(setting.name) || RunMetaMap.ContainsKey(setting.name)) continue;
                    RunMetaMap[setting.name] = setting;
                }
                // 成功拿到表才置位（原先在 try 之前就置 true：一次异常会让运行设置整会话都拿不到名字/范围）。
                _runMetaBuilt = RunMetaMap.Count > 0;
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.RunMeta", e);
            }
        }

        private static RunSetting RunMeta(string name)
        {
            RunSetting setting;
            return RunMetaMap.TryGetValue(name, out setting) ? setting : null;
        }

        /// <summary>运行设置的显示名 = Locale.GetOther("runset" + name)，与游戏设置界面同一条键（RunSettingDisplay::SetAssociated IL_0024-0034）。</summary>
        private static string RunLabel(string name, RunSetting meta)
        {
            string text = name;
            try
            {
                string key = "runset" + name;
                string local = Locale.GetOther(key);
                if (!string.IsNullOrEmpty(local) && !string.Equals(local, key, StringComparison.Ordinal)) text = Strip(local);
            }
            catch (Exception)
            {
                // Locale 没准备好就退回键名，绝不让一次取词失败把整页关掉
            }

            RunSettingFloat number = meta as RunSettingFloat;
            if (number != null && !string.IsNullOrEmpty(number.postfix)) text += " (" + number.postfix + ")";
            return text;
        }

        /// <summary>下拉选项同样走 "runset" + name + choice（RunSettingDisplay::UpdateSettingDisplay IL_0136-014d）。</summary>
        private static string[] ChoiceLabels(RunSettingDropdown dropdown)
        {
            string[] choices = dropdown.choices ?? new string[0];
            string[] labels = new string[choices.Length];
            for (int i = 0; i < choices.Length; i++)
            {
                string key = "runset" + dropdown.name + choices[i];
                string local = null;
                try { local = Locale.GetOther(key); }
                catch (Exception) { }
                labels[i] = !string.IsNullOrEmpty(local) && !string.Equals(local, key, StringComparison.Ordinal)
                    ? Strip(local)
                    : choices[i];
            }
            return labels;
        }

        private void BuildRunRows(SaveNode root)
        {
            EnsureRunMeta();
            for (int i = 0; i < _file.RunSettingCount; i++)
            {
                string name = _file.RunSettingName(i);
                if (string.IsNullOrEmpty(name)) continue;

                RunSetting meta = RunMeta(name);
                SaveKind actual = _file.RunSettingValueKind(i);

                // 类型永远跟存档里的 JSON 类型走：布尔项写成数字会让读档的 bool.Parse 抛异常（SaveSystem.cs:496）。
                SaveFieldType type;
                double min = double.NaN;
                double max = double.NaN;
                string[] options = null;

                if (actual == SaveKind.Bool)
                {
                    type = SaveFieldType.Bool;
                }
                else
                {
                    RunSettingFloat number = meta as RunSettingFloat;
                    RunSettingDropdown dropdown = meta as RunSettingDropdown;
                    if (dropdown != null)
                    {
                        type = SaveFieldType.Int;
                        options = ChoiceLabels(dropdown);
                        min = 0;
                        max = Math.Max(0, options.Length - 1);
                    }
                    else if (number != null && number.wholeNum)
                    {
                        type = SaveFieldType.Int;
                        min = number.limits.min;
                        max = number.limits.max;
                    }
                    else
                    {
                        type = SaveFieldType.Float;
                        if (number != null)
                        {
                            min = number.limits.min;
                            max = number.limits.max;
                        }
                    }
                }

                SaveField field = new SaveField("runsetting", i, "Item2", type, min, max, null, RunLabel(name, meta), options);
                if (field.Resolve(root) != null) _rows.Add(field);
            }

            // 存档级的局级标量（cheatedSave / isMercRun / runTime / character …）
            AddRows(root, SaveSchema.Run, -1);
        }

        private void BuildRecipeRows()
        {
            if (_file == null) return;
            _rows.Clear();
            EnsureRecipeTable();

            _madeCount = 0;
            _totalRecipes = _file.RecipeCount;

            for (int i = 0; i < _file.RecipeCount; i++)
            {
                SaveField field = new SaveField("recipe", i, "Item1", SaveFieldType.Bool, double.NaN, double.NaN, null, RecipeLabel(i));
                SaveNode node = field.Resolve(_file.Root);
                if (node == null) continue;

                bool made = string.Equals(node.Raw, "true", StringComparison.Ordinal);
                if (made) _madeCount++;
                if (_recipeFilter == 1 && made) continue;
                if (_recipeFilter == 2 && !made) continue;
                _rows.Add(field);
            }
        }

        /// <summary>配方名：Recipes.recipes[i].result.id → 物品表里的显示名（ItemDatabase 已剥富文本）。</summary>
        private string RecipeLabel(int index)
        {
            try
            {
                List<Recipe> list = Recipes.recipes;
                if (list == null || index < 0 || index >= list.Count) return "#" + index;

                Recipe recipe = list[index];
                string id = recipe != null && recipe.result != null ? recipe.result.id : null;
                if (string.IsNullOrEmpty(id)) return "#" + index;

                string name;
                if (ItemNames.TryGetValue(id, out name) && !string.IsNullOrEmpty(name)) return name;

                string local = Locale.GetItem(id);
                return string.IsNullOrEmpty(local) || string.Equals(local, id, StringComparison.Ordinal) ? id : Strip(local);
            }
            catch (Exception)
            {
                return "#" + index;
            }
        }

        /// <summary>去掉 TMP 富文本标签（物品/设置名里带 &lt;color&gt;/&lt;sprite&gt;）。</summary>
        private static string Strip(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('<') < 0) return text;
            StringBuilder sb = new StringBuilder(text.Length);
            bool tag = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '<') { tag = true; continue; }
                if (c == '>') { tag = false; continue; }
                if (!tag) sb.Append(c);
            }
            return sb.ToString();
        }

        private string FilterLabel()
        {
            if (_recipeFilter == 1) return L.K("saveeditor_recipe_unmade");
            if (_recipeFilter == 2) return L.K("saveeditor_recipe_made");
            return L.K("saveeditor_recipe_all");
        }

        /// <summary>
        /// 配方表按需初始化：主菜单没有 WorldGeneration::Awake，所以 Recipes.recipes 是空的。
        /// SetUpRecipes 第一条 IL 就是 new List 覆盖静态字段（IL_0000-0005），重复调用幂等；
        /// 进档后 Awake 会再整份重建，不会冲突。
        /// </summary>
        internal static void EnsureRecipeTable()
        {
            EnsureItemCatalog();   // 换语言时先让 ItemNames 跟着重建（配方名来自它）
            if (_recipeReady) return;
            try
            {
                if (Recipes.recipes == null || Recipes.recipes.Count == 0)
                {
                    Recipes.SetUpRecipes();
                    WorldLog.Info("配方表已按需初始化（主菜单除了 Item::SetupItems 没有别处建表；一次性，进档后 WorldGeneration::Awake 会整份重建）");
                }
                _recipeReady = Recipes.recipes != null && Recipes.recipes.Count > 0;
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveEditor.Recipes", e);
            }
        }

        // ───────────────────────────── 存档槽列表 ─────────────────────────────

        /// <summary>存档槽列表：一行一个槽（名字 / 层数 / 角色 / 时长 / 修改时间），点一行选中并载入该槽。</summary>
        private void DrawSlotList(Rect area)
        {
            GD.Fill(area, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            float rowHeight = Theme.OptionRowHeight;
            if (_slots.Count == 0)
            {
                GD.TextScrolled(new Rect(area.x + Theme.Padding, area.y,
                        Mathf.Max(0f, area.width - Theme.Padding * 2f), rowHeight),
                    L.K("saveeditor_no_save_explained"), GuiStyles.Left, Theme.TextDim,
                    "SaveEditor.slots.empty", area.Contains(_mouse));
                return;
            }

            int maxScroll = Mathf.Max(0, _slots.Count - ListRows);
            _slotScroll = Mathf.Clamp(_slotScroll, 0, maxScroll);

            for (int i = 0; i < ListRows; i++)
            {
                int index = _slotScroll + i;
                if (index >= _slots.Count) break;

                SaveSlotInfo slot = _slots[index];
                Rect rect = new Rect(area.x, area.y + i * rowHeight, area.width, rowHeight);
                bool hot = rect.Contains(_mouse);
                bool selected = index == _slotIndex;

                if (selected) GD.Fill(rect, Theme.WithAlpha(Theme.Accent, 0.3f));
                else if (hot) GD.Fill(rect, Theme.WithAlpha(Color.white, 0.1f));

                GD.TextScrolled(new Rect(rect.x + Theme.Padding, rect.y,
                        Mathf.Max(0f, rect.width - Theme.Padding * 2f), rect.height),
                    SlotLine(slot, index), GuiStyles.Left,
                    selected ? Theme.Enabled : (slot.Readable ? Theme.Text : Theme.Disabled),
                    "SaveEditor.slot/" + slot.Path, hot);

                if (Clicked(rect)) SelectSlot(index);
            }

            HandleWheel(area, ref _slotScroll, maxScroll);
        }

        /// <summary>
        /// 槽摘要行：与主菜单 PreRunScript::RefreshSaves 渲染的字段同源（biome+1 的层数、character、cId、runTime、
        /// totalTraveled、cheatedSave），再补上文件名与修改时间（枚举顺序就是按它倒序排的）。
        /// </summary>
        private string SlotLine(SaveSlotInfo slot, int index)
        {
            string name = string.IsNullOrEmpty(slot.Key) ? slot.FileName : slot.Key;
            if (name.Length > 8) name = name.Substring(0, 8);

            string head = (index + 1) + ". " + name;
            if (!slot.Readable) return head + "  " + L.K("saveeditor_slot_corrupt");

            string line = head
                + "  " + L.K("saveeditor_slot_layer") + " " + (slot.Biome + 1)
                + "  " + L.K("saveeditor_slot_character") + " " + slot.Character
                + "  " + L.K("saveeditor_slot_time") + " " + FormatTime(slot.RunTime)
                + "  " + slot.Modified.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

            if (slot.Cheated) line += "  " + L.K("saveeditor_slot_cheated");
            return line;
        }

        private static string FormatTime(float seconds)
        {
            if (seconds < 0f || float.IsNaN(seconds) || float.IsInfinity(seconds)) seconds = 0f;
            int total = (int)seconds;
            return (total / 3600).ToString("00", CultureInfo.InvariantCulture) + ":"
                + ((total / 60) % 60).ToString("00", CultureInfo.InvariantCulture) + ":"
                + (total % 60).ToString("00", CultureInfo.InvariantCulture);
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
                    L.K(string.IsNullOrEmpty(_missing) ? "saveeditor_hint_select" : _missing),
                    GuiStyles.Left, Theme.TextDim);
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
                    field.LabelText, GuiStyles.Left, selected ? Theme.Enabled : Theme.Text,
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
            if (_page == Page.Slots)
            {
                GD.Fill(area, Theme.WithAlpha(Color.black, 0.3f));
                GD.TextScrolled(new Rect(area.x + Theme.Padding, area.y,
                        Mathf.Max(0f, area.width - Theme.Padding * 2f), area.height),
                    _slots.Count == 0 ? L.K("saveeditor_no_save_explained")
                        : SlotCounter() + (string.IsNullOrEmpty(_path) ? "" : "   " + _path),
                    GuiStyles.Left, Theme.Text, "SaveEditor.slot.detail", area.Contains(_mouse));
                return;
            }

            if (_page == Page.Add)
            {
                GD.Fill(area, Theme.WithAlpha(Color.black, 0.3f));
                GD.TextScrolled(new Rect(area.x + Theme.Padding, area.y,
                        Mathf.Max(0f, area.width - Theme.Padding * 2f), area.height),
                    AddSummary(), GuiStyles.Left, Theme.Text, "SaveEditor.add", false);
                return;
            }

            if (_selected == null || _file == null)
            {
                GD.Fill(area, Theme.WithAlpha(Color.black, 0.3f));
                GD.Text(new Rect(area.x + Theme.Padding, area.y,
                        Mathf.Max(0f, area.width - Theme.Padding * 2f), area.height),
                    L.K(_file == null && !string.IsNullOrEmpty(_missing) ? _missing : "saveeditor_hint_select"),
                    GuiStyles.Left, Theme.TextDim);
                return;
            }

            SaveField field = _selected;
            SaveNode node = field.Resolve(_file.Root);
            float labelWidth = Mathf.Max(70f * Theme.Scale, area.width * 0.36f);

            string label = field.LabelText;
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
            Rect textRect = new Rect(box.x + Theme.Padding, box.y,
                Mathf.Max(0f, box.width - Theme.Padding * 2f), box.height);

            if (_edit.Focus && ImeTextInput.Available)
            {
                // IMGUI 原生 TextField（中文输入法）：文本/数字都交给 Unity 接收，返回串写回 _edit.Text；
                // 提交仍走 ApplySelected → SaveField.Apply 的解析/钳制逻辑（见 HandleKeys 的 Enter 与「应用」按钮）。
                string next = ImeTextInput.Field("Live.SaveEditor.edit", box, _edit.Text, true,
                    ref _editFocusPending, MaxEditLength);
                if (!string.Equals(next, _edit.Text, StringComparison.Ordinal))
                    _edit.Text = next ?? "";
            }
            else
            {
                ImeTextInput.Blur("Live.SaveEditor.edit");
                GD.TextScrolled(textRect, _edit.Text, GuiStyles.Left, Theme.Text, "SaveEditor.edit",
                    !_edit.Focus && box.Contains(_mouse));

                // 兜底：旧自绘路径的闪烁 caret（IMGUI 不可用）
                if (_edit.Focus && Event.current != null && Event.current.type == EventType.Repaint)
                {
                    float caretX = box.x + Theme.Padding + GD.Measure(_edit.Text ?? "", GuiStyles.Left).x;
                    caretX = Mathf.Min(caretX, box.xMax - Mathf.Max(1f, Theme.OutlineWidth));
                    GD.Caret(new Rect(caretX, box.y + Theme.TextInset,
                        Mathf.Max(1f, Theme.OutlineWidth), Mathf.Max(1f, box.height - Theme.TextInset * 2f)), Theme.Enabled);
                }
            }

            if (!_edit.Focus && Clicked(box))
            {
                _edit.Focus = true;
                _editFocusPending = ImeTextInput.Available;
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
                _editFocusPending = false;
                ImeTextInput.Release();
                _edit.Text = "";
                ToggleBool(field, node);
                return;
            }

            _edit.Text = field.Display(node);
            _edit.Focus = true;   // 点一行就能直接改：不必再点一次输入框
            _editFocusPending = ImeTextInput.Available;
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

            // 配方页有筛选：勾/取消后要按新状态重建，否则「只看未制作」里会留着一行已经做过的。
            if (_page == Page.Recipes) BuildRows();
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
                case SaveEditError.Clamped:
                    _file.Dirty = true;
                    _edit.Text = _selected.Display(node);
                    _hint = L.K("saveeditor_clamped_field") + " " + _selected.RangeText() + " → " + _edit.Text;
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
                if (_page == Page.Recipes) text = L.K("saveeditor_recipe_made") + " " + _madeCount + " / " + _totalRecipes;
                else text = _selected == null ? L.K("saveeditor_hint_select") : L.K("saveeditor_hint_edit");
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

        private bool Button(Rect area, string label) => Button(area, label, true);

        /// <summary>enabled = false 时只画不发：置灰、不参与命中，也绝不触发动作（写回/还原在没有存档或备份时必须点不动）。</summary>
        private bool Button(Rect area, string label, bool enabled)
        {
            if (!enabled)
            {
                GD.Fill(area, Theme.WithAlpha(Color.black, 0.25f));
                GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.3f), Theme.OutlineWidth);
                GD.Text(area, label, GuiStyles.Center, Theme.WithAlpha(Theme.TextDim, 0.55f));
                return false;
            }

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

            // 输入法组合中（Input.compositionString 非空）的 Esc/Enter 属于候选窗，不能拿来取消聚焦/应用。
            bool composing = ImeTextInput.IsComposing();

            if (!guiVisible && Input.GetKeyDown(KeyCode.Escape) && !composing)
            {
                _escFrame = Time.frameCount;
                if (_edit.Focus)
                {
                    _edit.Focus = false;
                    _editFocusPending = false;
                    ImeTextInput.Release();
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
            if (composing) return;

            // IMGUI 路径下字符/数字/退格/光标全由 TextField 自己处理（返回串已写回 _edit.Text）；
            // 只有 IMGUI 不可用时才走旧的 Input.inputString 兜底通道。
            if (!ImeTextInput.Available)
            {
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
            }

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
