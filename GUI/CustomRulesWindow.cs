using System;
using System.Collections.Generic;
using System.Globalization;
using Live.Core;
using Live.GUI.Hud;
using Live.Modules.Misc;
using Live.Modules.Player;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    /// <summary>
    /// 宏规则编辑器（HUD 元素，骨架照 Live/GUI/DebugPanel.cs）：
    ///   · 打开/关闭 = HudLayer.Register/Unregister + HudLayer.WantsInput（Plugin.SyncInputLock 随即阻断游戏输入）；
    ///   · 视觉只用 Theme 尺寸 + Draw 原语 + GuiStyles，没有第二套控件库；
    ///   · 拖动标题栏移动，位置记忆写在 custom.json 的 ui 节点（模块设置区按需求只留一个入口按钮，不能放坐标项）；
    ///   · 左栏规则列表（增/删/复制/启用），右栏编辑选中规则；任何改动立即 CustomRuleStore.Save()。
    ///
    /// 异常策略同 DebugPanel：Draw 里任何异常 → Close()（幂等）+ 只记一条日志，绝不把输入闩留在 true。
    /// </summary>
    internal sealed class CustomRulesWindow : IHudElement
    {
        private const float WidthBase = 800f;
        private const float HeightBase = 520f;
        private const float LeftWidthBase = 250f;
        private const int DropdownRowsMax = 9;
        private const int PickerRows = 9;

        private static readonly CustomRulesWindow StaticInstance = new CustomRulesWindow();
        internal static CustomRulesWindow Instance => StaticInstance;

        private sealed class PendingDropdown
        {
            internal string Id;
            internal Rect Field;
            internal Rect List;
            internal string[] Options;
            internal int Current;
            internal Action<int> Pick;
        }

        private readonly List<PendingDropdown> _pending = new List<PendingDropdown>();

        private bool _open;
        private bool _closeGuiPending;
        private float _x = float.NaN;
        private float _y = float.NaN;
        private float _panelWidth;
        private float _panelHeight;

        private int _clickFrame = -1;
        private int _wheelFrame = -1;
        private int _escFrame = -1;
        private Vector2 _mouse;

        private int _selected = -1;
        private int _ruleScroll;
        private int _dropdownScroll;
        private string _openDropdown;
        private Rect _dropdownFieldsRect;
        private Rect _blockRect;

        private bool _itemPickerOpen;
        private Action<string> _itemPickerApply;
        private int _pickerCat;
        private int _pickerScroll;
        private Rect _pickerRect;

        private string _editId;
        private string _editBuffer = "";
        private int _editCaret;
        private Rect _editRect;
        private Action<string> _editApply;
        private bool _editSelectAll;
        private bool _editFocusPending;   // 进入编辑后首趟把 IMGUI 键盘焦点交给 TextField

        private bool _dragging;
        private Vector2 _dragOffset;

        // 上次落盘时的窗口位置：Close / 拖动结束只在位置真的变了（>0.5px）时才写 custom.json。
        private float _savedX = float.NaN;
        private float _savedY = float.NaN;

        // 软删除：规则先从内存列表移走，但直到下一次规则改动/落盘前不写文件；状态栏给「撤销删除」。
        private CustomRule _pendingDelete;
        private int _pendingDeleteIndex;

        // 模块下拉标签缓存：键 = (modules.Count, L.Language)，签名不变就不重建/不排序（M47）。
        private int _moduleLabelKey = int.MinValue;
        private string[] _moduleLabels = new string[0];
        private string[] _moduleNames = new string[0];

        private string _status = "";
        private bool _statusError;

        private static bool _errorLogged;

        public bool Visible => _open;

        internal void Open()
        {
            if (_open) return;

            try
            {
                CustomRuleStore store = CustomRuleStore.Instance;
                store.EnsureLoaded();

                if (float.IsNaN(_x))
                {
                    if (store.UiX >= 0f && store.UiY >= 0f) { _x = store.UiX; _y = store.UiY; }
                    else
                    {
                        _panelWidth = WidthBase * Theme.Scale;
                        _panelHeight = PanelHeight();
                        _x = Mathf.Max(0f, (Screen.width - _panelWidth) * 0.5f);
                        _y = Mathf.Max(0f, (Screen.height - _panelHeight) * 0.5f);
                    }
                }

                _open = true;
                _pendingDelete = null;
                _pendingDeleteIndex = 0;
                _savedX = _x;
                _savedY = _y;
                _selected = store.Rules.Count > 0 ? 0 : -1;
                _ruleScroll = 0;
                _dropdownScroll = 0;
                _openDropdown = null;
                _itemPickerOpen = false;
                _status = "";
                _statusError = false;
                _editId = null;
                _editFocusPending = false;
                ImeTextInput.Release();

                HudLayer.Register(this);
                HudLayer.RequestInput(this);

                // 按钮在 ClickGUI 里：收起它才知道编辑器画在哪。真正收起发生在下一帧 HUD 绘制阶段。
                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                _closeGuiPending = gui != null && gui.Visible;
            }
            catch (Exception e)
            {
                Close();
                LogOnce(e);
            }
        }

        internal void Close()
        {
            if (!_open) return;
            // 尚未落盘的删除：关窗即撤销（文件从没写过，内存也与文件对齐）。
            if (_pendingDelete != null) UndoRemove();
            _open = false;
            _dragging = false;
            _openDropdown = null;
            _itemPickerOpen = false;
            _editId = null;
            _editFocusPending = false;
            ImeTextInput.Release();
            HudLayer.Unregister(this);
            HudLayer.ReleaseInput(this);

            PersistPosition(true);
        }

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
                Close();
                LogOnce(e);
            }
        }

        private void HideClickGui()
        {
            _closeGuiPending = false;
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.Visible) gui.Toggle();
        }

        // ───────────────────────────── 主绘制 ─────────────────────────────

        private void DrawCore()
        {
            float scale = Theme.Scale;
            _panelWidth = WidthBase * scale;
            _panelHeight = PanelHeight();
            _mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            _blockRect = new Rect(0f, 0f, 0f, 0f);
            _dropdownFieldsRect = new Rect(0f, 0f, 0f, 0f);
            _pending.Clear();

            _x = Mathf.Clamp(_x, 0f, Mathf.Max(0f, Screen.width - _panelWidth));
            _y = Mathf.Clamp(_y, 0f, Mathf.Max(0f, Screen.height - _panelHeight));
            Rect panel = new Rect(Mathf.Round(_x), Mathf.Round(_y), _panelWidth, _panelHeight);

            HandleEditOutsideClick();
            HandleKeys();

            GD.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Clamp(Theme.Opacity + 0.1f, 0f, 1f)));
            GD.Border(panel, Theme.WindowOutline, Theme.OutlineWidth);

            Rect title = new Rect(panel.x, panel.y, panel.width, Theme.TitleBarHeight);
            GD.Fill(title, Theme.TitleBackground);
            float closeWidth = 70f * scale;
            GD.Text(new Rect(title.x + Theme.Padding * 2f, title.y,
                    Mathf.Max(0f, title.width - closeWidth - Theme.Padding * 3f), title.height),
                L.K("customrules_editor_title"), GuiStyles.Left, Theme.Text);
            if (Button(new Rect(title.xMax - closeWidth - Theme.Padding, title.y, closeWidth, title.height),
                    L.K("customrules_close"), true))
                Close();
            HandleDrag(title);

            float pad = Theme.Padding * 2f;
            float top = panel.y + Theme.TitleBarHeight + pad;
            float bottom = panel.yMax - pad;
            float leftWidth = LeftWidthBase * scale;
            Rect left = new Rect(panel.x + pad, top, leftWidth, Mathf.Max(1f, bottom - top));
            Rect right = new Rect(left.xMax + pad * 2f, top,
                Mathf.Max(1f, panel.width - pad * 3f - leftWidth), Mathf.Max(1f, bottom - top));

            if (_itemPickerOpen) _blockRect = Union(_blockRect, PickerRect(right));

            DrawLeft(left);
            DrawRight(right);

            DrawDropdowns(panel);
            if (_itemPickerOpen) DrawItemPicker(right);
            HandleOutsideClick(panel);
        }

        private float PanelHeight()
        {
            return Mathf.Min(HeightBase * Theme.Scale, Mathf.Max(220f * Theme.Scale, Screen.height - 20f * Theme.Scale));
        }

        // ───────────────────────────── 左栏：规则列表 ─────────────────────────────

        private void DrawLeft(Rect area)
        {
            CustomRuleStore store = CustomRuleStore.Instance;
            List<CustomRule> rules = store.Rules;
            float pad = Theme.Padding * 2f;
            float rowH = Theme.ButtonHeight;
            float buttonWidth = Mathf.Max(1f, (area.width - pad * 2f) / 3f);

            if (Button(new Rect(area.x, area.y, buttonWidth, rowH), L.K("customrules_add")))
                AddRule();
            if (Button(new Rect(area.x + buttonWidth + pad, area.y, buttonWidth, rowH), L.K("customrules_copy")))
                CopyRule();
            if (Button(new Rect(area.x + (buttonWidth + pad) * 2f, area.y, buttonWidth, rowH),
                    L.K("customrules_remove")))
                RemoveRule();

            float listTop = area.y + rowH + pad;
            float footer = Theme.RowHeight;
            Rect list = new Rect(area.x, listTop, area.width, Mathf.Max(1f, area.yMax - footer - pad - listTop));
            DrawRuleList(list, rules);

            GD.Text(new Rect(area.x, area.yMax - footer, area.width, footer),
                L.Kf("customrules_rules_count", rules.Count), GuiStyles.Left, Theme.TextDim);
        }

        private void DrawRuleList(Rect list, List<CustomRule> rules)
        {
            GD.Fill(list, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(list, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            float rowH = Theme.RowHeight;
            int visible = Mathf.Max(1, (int)(list.height / rowH));
            int maxScroll = Mathf.Max(0, rules.Count - visible);
            _ruleScroll = Mathf.Clamp(_ruleScroll, 0, maxScroll);

            for (int i = 0; i < visible; i++)
            {
                int index = _ruleScroll + i;
                if (index >= rules.Count) break;
                CustomRule rule = rules[index];
                Rect row = new Rect(list.x, list.y + i * rowH, list.width, rowH);
                bool hover = row.Contains(_mouse);
                bool selected = index == _selected;

                if (selected) GD.Fill(row, Theme.WithAlpha(Theme.Accent, 0.28f));
                else if (hover) GD.Fill(row, Theme.WithAlpha(Color.white, 0.07f));

                float box = Mathf.Min(rowH * 0.62f, rowH - 2f);
                Rect check = new Rect(row.x + Theme.Padding * 2f, row.y + (rowH - box) * 0.5f, box, box);
                GD.Fill(check, rule.Enabled ? Theme.Enabled : Theme.Disabled);
                GD.Border(check, Theme.WithAlpha(Color.black, 0.55f), Theme.OutlineWidth);

                string name = string.IsNullOrEmpty(rule.Name) ? L.K("customrules_untitled") : rule.Name;
                GD.Text(new Rect(check.xMax + Theme.Padding * 2f, row.y,
                        Mathf.Max(0f, row.xMax - check.xMax - Theme.Padding * 3f), rowH),
                    name, GuiStyles.Left, selected ? Theme.Text : Theme.TextDim);

                if (Clicked(check))
                {
                    CommitEdit();
                    rule.Enabled = !rule.Enabled;
                    Save();
                }
                else if (Clicked(row))
                {
                    CommitEdit();
                    _selected = index;
                    _openDropdown = null;
                    _itemPickerOpen = false;
                }
            }

            Wheel(list, ref _ruleScroll, maxScroll);
        }

        private void AddRule()
        {
            CustomRuleStore store = CustomRuleStore.Instance;
            CustomRule rule = new CustomRule
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = L.Kf("customrules_new_rule_name", store.Rules.Count + 1),
                Enabled = true,
                Trigger = "health",
                Op = "lt",
                Threshold = 30,
                Action = "use_item",
                ActionArg = "bandage",
                Cooldown = 0.5,
                Dose = 50,
                Limb = -1
            };
            CommitEdit();
            store.Rules.Add(rule);
            _selected = store.Rules.Count - 1;
            _ruleScroll = Mathf.Max(0, _selected - 4);
            Save();
        }

        private void CopyRule()
        {
            CustomRuleStore store = CustomRuleStore.Instance;
            CustomRule source = SelectedRule();
            if (source == null) return;
            CommitEdit();
            CustomRule copy = source.Clone();
            copy.Name = source.Name + L.K("customrules_copy_suffix");
            store.Rules.Insert(_selected + 1, copy);
            _selected++;
            Save();
        }

        /// <summary>
        /// 软删除：先从内存列表移走并给「撤销删除」，但这次改动不立即写 custom.json ——
        /// 下一次真正的规则改动（新增/复制/编辑/启用）才把删除一并落盘；关窗或点撤销则不落盘。
        /// </summary>
        private void RemoveRule()
        {
            CustomRuleStore store = CustomRuleStore.Instance;
            if (_selected < 0 || _selected >= store.Rules.Count) return;
            CommitEdit();

            // 上一次删除还没落盘：先把它写进文件，再删下一条（失败就不叠加第二次删除，保留撤销机会）。
            if (_pendingDelete != null)
            {
                Save();
                if (_pendingDelete != null) return;
            }

            int index = _selected;
            CustomRule removed = store.Rules[index];
            store.Rules.RemoveAt(index);
            _pendingDelete = removed;
            _pendingDeleteIndex = index;
            if (_selected >= store.Rules.Count) _selected = store.Rules.Count - 1;
            _openDropdown = null;
            _itemPickerOpen = false;
            SetStatus(L.K("customrules_removed_pending"), false);
        }

        private void UndoRemove()
        {
            if (_pendingDelete == null) return;
            CustomRuleStore store = CustomRuleStore.Instance;
            int index = Mathf.Clamp(_pendingDeleteIndex, 0, store.Rules.Count);
            store.Rules.Insert(index, _pendingDelete);
            _pendingDelete = null;
            _pendingDeleteIndex = 0;
            _selected = index;
            _openDropdown = null;
            SetStatus(L.K("customrules_undo_done"), false);
        }

        private CustomRule SelectedRule()
        {
            List<CustomRule> rules = CustomRuleStore.Instance.Rules;
            return _selected >= 0 && _selected < rules.Count ? rules[_selected] : null;
        }

        // ───────────────────────────── 右栏：规则编辑 ─────────────────────────────

        private void DrawRight(Rect area)
        {
            CustomRule rule = SelectedRule();
            if (rule == null)
            {
                GD.Text(new Rect(area.x, area.y, area.width, Theme.RowHeight),
                    L.K("customrules_select_hint"), GuiStyles.Left, Theme.TextDim);
                DrawStatus(area);   // 刚删掉最后一条时仍要画「撤销删除」
                return;
            }

            float scale = Theme.Scale;
            float pad = Theme.Padding;
            float rowH = Theme.RowHeight;
            float gap = Theme.Padding * 2f;
            float labelW = 92f * scale;
            float fieldW = Mathf.Max(1f, area.width - labelW);
            float y = area.y;

            GD.Text(new Rect(area.x, y, area.width, rowH),
                L.Kf("customrules_editing", _selected + 1, rule.Name), GuiStyles.Left, Theme.Accent);
            y += rowH + gap;

            // 名称
            Label(area, y, labelW, L.K("customrules_name"));
            TextField(new Rect(area.x + labelW, y, fieldW, rowH), "name", rule.Name, "",
                value => { rule.Name = value; Save(); });
            y += rowH + gap;

            // 触发条件
            CrTriggerDef trigger = CustomRuleStore.FindTrigger(rule.Trigger);
            Label(area, y, labelW, L.K("customrules_trigger"));
            Dropdown(new Rect(area.x + labelW, y, fieldW, rowH), "trigger", TriggerLabels(),
                IndexOfTrigger(rule.Trigger), index =>
                {
                    rule.Trigger = CustomRules.Triggers[index].Key;
                    rule.TriggerArg = DefaultTriggerArg(rule.Trigger);
                    if (rule.Trigger == "near_hostiles" || rule.Trigger == "near_traps")
                    {
                        rule.Op = "gt";
                        rule.Threshold = 0;
                    }
                    Save();
                });
            y += rowH + gap;

            if (trigger != null && trigger.Numeric)
            {
                Label(area, y, labelW, L.K("customrules_threshold"));
                float opWidth = 78f * scale;
                if (Button(new Rect(area.x + labelW, y, opWidth, rowH),
                        L.K(rule.Op == "gt" ? "cr_op_gt" : "cr_op_lt")))
                {
                    rule.Op = rule.Op == "gt" ? "lt" : "gt";
                    Save();
                }

                float unitWidth = 64f * scale;
                Rect numberRect = new Rect(area.x + labelW + opWidth + pad, y,
                    Mathf.Max(1f, fieldW - opWidth - pad * 2f - unitWidth), rowH);
                TextField(numberRect, "threshold", FormatNumber(rule.Threshold), "",
                    value => ApplyNumber(value, v => rule.Threshold = v));
                GD.Text(new Rect(numberRect.xMax + pad, y, unitWidth, rowH),
                    string.IsNullOrEmpty(trigger.UnitKey) ? "" : L.K(trigger.UnitKey), GuiStyles.Left, Theme.TextDim);
                y += rowH + gap;
            }

            if (trigger != null && !string.IsNullOrEmpty(trigger.ArgKey))
            {
                Label(area, y, labelW, L.K(trigger.ArgKey));
                float pickWidth = trigger.Key == "has_item" ? 40f * scale : 0f;
                Rect argRect = new Rect(area.x + labelW, y,
                    Mathf.Max(1f, fieldW - (pickWidth > 0f ? pickWidth + pad : 0f)), rowH);
                TextField(argRect, "triggerArg", rule.TriggerArg, L.K(trigger.ArgKey),
                    value => { rule.TriggerArg = value; Save(); });
                if (pickWidth > 0f)
                {
                    if (Button(new Rect(argRect.xMax + pad, y, pickWidth, rowH), "..."))
                        OpenItemPicker(value => { rule.TriggerArg = value; Save(); });
                }
                y += rowH + gap;
            }

            // 动作
            CrActionDef action = CustomRuleStore.FindAction(rule.Action);
            Label(area, y, labelW, L.K("customrules_action"));
            Dropdown(new Rect(area.x + labelW, y, fieldW, rowH), "action", ActionLabels(),
                IndexOfAction(rule.Action), index =>
                {
                    rule.Action = CustomRules.Actions[index].Key;
                    rule.ActionArg = DefaultActionArg(rule.Action);
                    Save();
                });
            y += rowH + gap;

            if (action != null && !string.IsNullOrEmpty(action.ArgKey))
            {
                Label(area, y, labelW, L.K(action.ArgKey));
                if (action.Key == "enable_module" || action.Key == "disable_module")
                {
                    ModuleDropdown(rule, new Rect(area.x + labelW, y, fieldW, rowH));
                }
                else
                {
                    float pickWidth = action.UsesItem ? 40f * scale : 0f;
                    Rect argRect = new Rect(area.x + labelW, y,
                        Mathf.Max(1f, fieldW - (pickWidth > 0f ? pickWidth + pad : 0f)), rowH);
                    TextField(argRect, "actionArg", rule.ActionArg, L.K(action.ArgKey),
                        value => { rule.ActionArg = value; Save(); });
                    if (pickWidth > 0f)
                    {
                        if (Button(new Rect(argRect.xMax + pad, y, pickWidth, rowH), "..."))
                            OpenItemPicker(value => { rule.ActionArg = value; Save(); });
                    }
                }
                y += rowH + gap;
            }

            if (action != null && action.UsesDose)
            {
                Label(area, y, labelW, L.K("customrules_dose"));
                TextField(new Rect(area.x + labelW, y, 110f * scale, rowH), "dose",
                    FormatNumber(rule.Dose), "",
                    value => ApplyNumber(value, v => rule.Dose = Mathf.Clamp((float)v, 0.1f, 500f)));
                y += rowH + gap;
            }

            if (action != null && action.UsesLimb)
            {
                Label(area, y, labelW, L.K("customrules_limb"));
                string[] limbOptions;
                int limbIndex;
                BuildLimbOptions(rule, out limbOptions, out limbIndex);
                Dropdown(new Rect(area.x + labelW, y, fieldW, rowH), "limb", limbOptions, limbIndex,
                    index => { rule.Limb = index - 1; Save(); });
                y += rowH + gap;
            }

            Label(area, y, labelW, L.K("customrules_cooldown"));
            TextField(new Rect(area.x + labelW, y, 110f * scale, rowH), "cooldown",
                FormatNumber(rule.Cooldown), "",
                value => ApplyNumber(value, v => rule.Cooldown = Mathf.Clamp((float)v, 0f, 60f)));
            y += rowH + gap * 2f;

            if (Button(new Rect(area.x, y, 130f * scale, Theme.ButtonHeight), L.K("customrules_test")))
            {
                CommitEdit();
                string message;
                bool ok = CustomRules.Test(rule, out message);
                SetStatus((ok ? L.K("customrules_test_ok") : L.K("customrules_test_fail")) + " · " + message, !ok);
            }

            DrawStatus(area);
        }

        /// <summary>右栏底部状态行：有待撤销的删除时，右侧留一个「撤销删除」按钮。</summary>
        private void DrawStatus(Rect area)
        {
            float rowH = Theme.RowHeight;
            Rect footer = new Rect(area.x, area.yMax - rowH, area.width, rowH);
            if (_pendingDelete != null)
            {
                float bw = 96f * Theme.Scale;
                if (Button(new Rect(footer.xMax - bw, footer.y, bw, rowH), L.K("customrules_undo_remove")))
                {
                    UndoRemove();
                    return;
                }
                footer.width = Mathf.Max(1f, footer.width - bw - Theme.Padding);
            }

            string footerText = string.IsNullOrEmpty(_status)
                ? L.K("customrules_auto_save") + " · " + CustomRuleStore.Instance.FilePath
                : _status;
            GD.TextScrolled(footer, footerText, GuiStyles.Left, _statusError ? Theme.Disabled : Theme.TextDim,
                "CustomRulesWindow/status", _statusError && footer.Contains(_mouse));
        }

        private void Label(Rect area, float y, float labelW, string text)
        {
            GD.Text(new Rect(area.x, y, Mathf.Max(1f, labelW - Theme.Padding * 2f), Theme.RowHeight),
                text, GuiStyles.Left, Theme.TextDim);
        }

        /// <summary>
        /// 模块选择：显示名取 ModuleBase.DisplayName（与主界面 ModuleRow 完全同一来源/L.K 键，
        /// 空则退回 internal Name）；按显示名不分大小写升序，同名的按 internal Name 稳定兜底。
        /// 写回 custom.json 的始终是 internal Name（如 "SoundPlayer"），旧规则文件不受影响。
        /// </summary>
        private void ModuleDropdown(CustomRule rule, Rect area)
        {
            Live.Core.ModuleManager manager = LivePlugin.Instance == null ? null : LivePlugin.Instance.Modules;
            IReadOnlyList<Live.Core.ModuleBase> modules = manager == null ? null : manager.Modules;
            if (modules == null || modules.Count == 0) return;

            // 标签缓存：键 = (modules.Count, L.Language)。DisplayName 会走 L.K，语言变了要重建；
            // 注册表增删模块时 Count 变，也重建。其余每趟直接复用上一份已排序的数组，不再 new 66 项 + 排序。
            int key = (modules.Count * 397) ^ (int)L.Language;
            if (key != _moduleLabelKey)
            {
                List<KeyValuePair<string, Live.Core.ModuleBase>> entries =
                    new List<KeyValuePair<string, Live.Core.ModuleBase>>(modules.Count);
                for (int i = 0; i < modules.Count; i++)
                {
                    Live.Core.ModuleBase module = modules[i];
                    if (module == null) continue;
                    string display = module.DisplayName;
                    string label = string.IsNullOrEmpty(display) ? module.Name : display;
                    entries.Add(new KeyValuePair<string, Live.Core.ModuleBase>(label, module));
                }
                if (entries.Count == 0) return;

                entries.Sort((a, b) =>
                {
                    int compare = StringComparer.CurrentCultureIgnoreCase.Compare(a.Key, b.Key);
                    if (compare != 0) return compare;
                    return string.CompareOrdinal(a.Value.Name, b.Value.Name);
                });

                string[] labels = new string[entries.Count];
                string[] names = new string[entries.Count];
                for (int i = 0; i < entries.Count; i++)
                {
                    labels[i] = entries[i].Key;
                    names[i] = entries[i].Value.Name;
                }
                _moduleLabels = labels;
                _moduleNames = names;
                _moduleLabelKey = key;
            }
            if (_moduleLabels.Length == 0) return;

            int index = 0;
            for (int i = 0; i < _moduleNames.Length; i++)
                if (string.Equals(_moduleNames[i], rule.ActionArg, StringComparison.OrdinalIgnoreCase)) { index = i; break; }

            string[] cachedNames = _moduleNames;
            Dropdown(area, "module", _moduleLabels, index, pick =>
            {
                rule.ActionArg = cachedNames[pick];
                Save();
            });
        }

        private void BuildLimbOptions(CustomRule rule, out string[] options, out int index)
        {
            Body body = PlayerUtil.PlayerBody;
            int count = CustomRules.LimbCount(body);
            options = new string[count + 1];
            options[0] = L.K("customrules_limb_auto");
            for (int i = 0; i < count; i++)
                options[i + 1] = CustomRules.LimbLabel(body, i);

            index = Mathf.Clamp(rule.Limb + 1, 0, options.Length - 1);
        }

        private static string[] TriggerLabels()
        {
            string[] labels = new string[CustomRules.Triggers.Length];
            for (int i = 0; i < labels.Length; i++) labels[i] = L.K(CustomRules.Triggers[i].LabelKey);
            return labels;
        }

        private static string[] ActionLabels()
        {
            string[] labels = new string[CustomRules.Actions.Length];
            for (int i = 0; i < labels.Length; i++) labels[i] = L.K(CustomRules.Actions[i].LabelKey);
            return labels;
        }

        private static int IndexOfTrigger(string key)
        {
            for (int i = 0; i < CustomRules.Triggers.Length; i++)
                if (CustomRules.Triggers[i].Key == key) return i;
            return 0;
        }

        private static int IndexOfAction(string key)
        {
            for (int i = 0; i < CustomRules.Actions.Length; i++)
                if (CustomRules.Actions[i].Key == key) return i;
            return 0;
        }

        private static string DefaultTriggerArg(string trigger)
        {
            switch (trigger)
            {
                case "near_hostiles":
                case "near_traps": return "15";
                case "key": return "F8";
                case "every": return "5";
                default: return "";
            }
        }

        private static string DefaultActionArg(string action)
        {
            switch (action)
            {
                case "use_item":
                case "bandage": return "bandage";
                case "eat_drink": return "waterbottle";
                case "inject": return "water";
                case "enable_module":
                case "disable_module": return "Flight";
                default: return "";
            }
        }

        // ───────────────────────────── 下拉框 ─────────────────────────────

        private void Dropdown(Rect area, string id, string[] options, int current, Action<int> pick)
        {
            if (options == null || options.Length == 0) return;
            current = Mathf.Clamp(current, 0, options.Length - 1);
            _dropdownFieldsRect = Union(_dropdownFieldsRect, area);

            bool open = _openDropdown == id;
            GD.Fill(area, Theme.WithAlpha(Color.black, 0.55f));
            GD.Border(area, open ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);

            float arrow = Mathf.Max(Theme.OutlineWidth * 3f, Theme.RowHeight * 0.42f);
            float arrowInset = arrow + Theme.Padding * 3f;
            GD.Text(new Rect(area.x + Theme.Padding * 2f, area.y,
                    Mathf.Max(0f, area.width - arrowInset - Theme.Padding), area.height),
                options[current], GuiStyles.Left, Theme.Text);
            GD.Arrow(new Rect(area.xMax - arrowInset + Theme.Padding,
                    area.y + (area.height - arrow) * 0.5f, arrow, arrow), true, open ? Theme.Accent : Theme.TextDim);

            if (Clicked(area))
            {
                _openDropdown = open ? null : id;
                _dropdownScroll = Mathf.Max(0, current - 4);
            }

            open = _openDropdown == id;
            if (!open) return;

            float rowH = Theme.OptionRowHeight;
            int rows = Mathf.Min(options.Length, DropdownRowsMax);
            float height = rows * rowH;
            float listY = area.yMax;
            if (listY + height > _y + _panelHeight - Theme.Padding)
                listY = Mathf.Max(_y + Theme.TitleBarHeight, area.y - height);
            Rect list = new Rect(area.x, listY, area.width, height);

            _blockRect = Union(_blockRect, list);
            _pending.Add(new PendingDropdown
            {
                Id = id,
                Field = area,
                List = list,
                Options = options,
                Current = current,
                Pick = pick
            });
        }

        private void DrawDropdowns(Rect panel)
        {
            if (_openDropdown == null) return;

            PendingDropdown target = null;
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].Id != _openDropdown) continue;
                target = _pending[i];
                break;
            }
            if (target == null) { _openDropdown = null; return; }

            Rect list = target.List;
            float rowH = Theme.OptionRowHeight;
            int rows = Mathf.Min(target.Options.Length, DropdownRowsMax);
            int maxScroll = Mathf.Max(0, target.Options.Length - rows);
            _dropdownScroll = Mathf.Clamp(_dropdownScroll, 0, maxScroll);

            GD.Fill(list, Theme.WithAlpha(Theme.Background, 0.98f));
            GD.Border(list, Theme.Accent, Theme.OutlineWidth);

            for (int i = 0; i < rows; i++)
            {
                int index = _dropdownScroll + i;
                if (index >= target.Options.Length) break;
                Rect row = new Rect(list.x, list.y + i * rowH, list.width, rowH);
                bool hover = row.Contains(_mouse);
                if (index == target.Current) GD.Fill(row, Theme.WithAlpha(Theme.Accent, 0.3f));
                else if (hover) GD.Fill(row, Theme.WithAlpha(Color.white, 0.12f));

                GD.Text(new Rect(row.x + Theme.Padding * 2f, row.y,
                        Mathf.Max(0f, row.width - Theme.Padding * 4f), row.height),
                    target.Options[index], GuiStyles.Left,
                    index == target.Current ? Theme.Enabled : Theme.Text);

                if (Clicked(row, true))
                {
                    target.Pick(index);
                    _openDropdown = null;
                }
            }

            Wheel(list, ref _dropdownScroll, maxScroll);
        }

        // ───────────────────────────── 物品库弹层 ─────────────────────────────

        private Rect PickerRect(Rect right)
        {
            float height = Mathf.Min(right.height, 320f * Theme.Scale);
            return new Rect(right.x, right.y, right.width, height);
        }

        private void OpenItemPicker(Action<string> apply)
        {
            ItemDatabase.Ensure();
            _itemPickerApply = apply;
            _itemPickerOpen = true;
            _openDropdown = null;
            _pickerScroll = 0;
            _pickerRect = new Rect(0f, 0f, 0f, 0f);
            _pickerCat = Mathf.Clamp(_pickerCat, 0, Mathf.Max(0, ItemDatabase.CategoryCount - 1));
            _blockRect = new Rect(0f, 0f, 0f, 0f);
        }

        private void DrawItemPicker(Rect right)
        {
            Rect box = PickerRect(right);
            _pickerRect = box;
            _blockRect = Union(_blockRect, box);

            float pad = Theme.Padding * 2f;
            float rowH = Theme.RowHeight;
            GD.Fill(box, Theme.WithAlpha(Theme.Background, 0.98f));
            GD.Border(box, Theme.Accent, Theme.OutlineWidth);

            GD.Text(new Rect(box.x + pad, box.y, box.width - 80f * Theme.Scale, rowH),
                L.K("customrules_item_pick_title"), GuiStyles.Left, Theme.Text);
            if (Button(new Rect(box.xMax - 70f * Theme.Scale - pad, box.y, 70f * Theme.Scale, rowH),
                    L.K("customrules_close"), true))
            {
                _itemPickerOpen = false;
                return;
            }

            float y = box.y + rowH + pad;
            int count = ItemDatabase.CategoryCount;
            if (count == 0)
            {
                GD.Text(new Rect(box.x + pad, y, box.width - pad * 2f, rowH),
                    L.K("customrules_item_db_empty"), GuiStyles.Left, Theme.TextDim);
                return;
            }

            _pickerCat = Mathf.Clamp(_pickerCat, 0, count - 1);
            string category = ItemDatabase.CategoryAt(_pickerCat);

            float arrowW = 34f * Theme.Scale;
            if (Button(new Rect(box.x + pad, y, arrowW, rowH), "<", true))
                _pickerCat = (_pickerCat + count - 1) % count;
            if (Button(new Rect(box.xMax - arrowW - pad, y, arrowW, rowH), ">", true))
                _pickerCat = (_pickerCat + 1) % count;

            GD.Text(new Rect(box.x + pad + arrowW + pad, y,
                    Mathf.Max(0f, box.width - (arrowW + pad) * 2f - pad * 2f), rowH),
                ItemDatabase.CategoryLabel(category), GuiStyles.Center, Theme.Text);
            y += rowH + pad;

            List<ItemDatabase.Entry> items = ItemDatabase.Items(category);
            int itemCount = items == null ? 0 : items.Count;
            float listHeight = Mathf.Max(1f, box.yMax - pad - y);
            int rows = Mathf.Min(Mathf.Max(1, (int)(listHeight / rowH)), PickerRows);
            Rect list = new Rect(box.x + pad, y, box.width - pad * 2f, rows * rowH);
            GD.Fill(list, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(list, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            int maxScroll = Mathf.Max(0, itemCount - rows);
            _pickerScroll = Mathf.Clamp(_pickerScroll, 0, maxScroll);
            for (int i = 0; i < rows; i++)
            {
                int index = _pickerScroll + i;
                if (index >= itemCount) break;
                ItemDatabase.Entry entry = items[index];
                Rect row = new Rect(list.x, list.y + i * rowH, list.width, rowH);
                bool hover = row.Contains(_mouse);
                if (hover) GD.Fill(row, Theme.WithAlpha(Theme.Accent, 0.25f));

                GD.TextScrolled(new Rect(row.x + pad, row.y, Mathf.Max(0f, row.width - pad * 2f), row.height),
                    entry.Display + "  (" + entry.Id + ")", GuiStyles.Left, Theme.Text,
                    "CustomRulesWindow/item/" + entry.Id, hover);

                if (Clicked(row, true))
                {
                    if (_itemPickerApply != null) _itemPickerApply(entry.Id);
                    _itemPickerOpen = false;
                    return;
                }
            }

            Wheel(list, ref _pickerScroll, maxScroll);
        }

        // ───────────────────────────── 文本编辑 ─────────────────────────────

        private void TextField(Rect area, string id, string value, string hint, Action<string> apply)
        {
            bool editing = _editId == id && _editApply != null;
            if (editing)
            {
                GD.Fill(area, Theme.WithAlpha(Color.black, 0.6f));
                GD.Border(area, Theme.Accent, Theme.OutlineWidth);

                Rect text = new Rect(area.x + Theme.Padding * 2f, area.y,
                    Mathf.Max(1f, area.width - Theme.Padding * 4f), area.height);

                if (ImeTextInput.Available)
                {
                    // IMGUI 原生 TextField（中文输入法）：字符/退格/方向键/Ctrl+A/V 都由 Unity 处理；
                    // Enter 提交 / Esc 取消在 TextField 调用前先记下来（TextField 可能把 Esc 这个 char==0
                    // 的 KeyDown 事件 e.Use() 掉），输入法组合期间不截这两个键。
                    Event ke = Event.current;
                    bool submit = ke != null && ke.type == EventType.KeyDown
                        && (ke.keyCode == KeyCode.Return || ke.keyCode == KeyCode.KeypadEnter);
                    bool cancel = ke != null && ke.type == EventType.KeyDown && ke.keyCode == KeyCode.Escape;

                    string controlId = "Live.CustomRules." + id;
                    string next = ImeTextInput.Field(controlId, area, _editBuffer, true, ref _editFocusPending);
                    if (!string.Equals(next, _editBuffer, StringComparison.Ordinal))
                    {
                        _editBuffer = next ?? "";
                        _editCaret = _editBuffer.Length;
                        _editSelectAll = false;
                    }

                    if (!ImeTextInput.IsComposing())
                    {
                        if (cancel)
                        {
                            _escFrame = Time.frameCount;   // 同一帧的后续 OnGUI 趟不再把 Esc 当成「关窗口」
                            CancelEdit();
                            if (ke != null) ke.Use();
                            return;
                        }
                        if (submit)
                        {
                            CommitEdit();
                            if (ke != null) ke.Use();
                            return;
                        }
                        // 焦点没交接成功时兜底：DoTextField 没拿到 keyboardControl 就不会消费按键（事件仍是
                        // KeyDown），旧的 Event.character 路径接管；焦点正常时字符/退格/方向键已被消费成 Used，
                        // HandleEditKeys 第一行就返回，不会重复输入。
                        if (!ImeTextInput.HasFocus(controlId)) HandleEditKeys(area);
                    }
                    return;
                }

                // 兜底：旧的 Event.character 自绘路径（IMGUI 不可用）
                float caretX = GD.Measure(_editBuffer.Substring(0, Mathf.Clamp(_editCaret, 0, _editBuffer.Length)),
                    GuiStyles.Left).x;
                float viewWidth = Mathf.Max(1f, area.width - Theme.Padding * 4f);
                float scroll = Mathf.Max(0f, caretX + Theme.OutlineWidth * 2f - viewWidth);
                GD.TextOffset(text, _editBuffer, GuiStyles.Left, Theme.Text, scroll);
                GD.Caret(new Rect(text.x + caretX - scroll, area.y + area.height * 0.15f,
                    Mathf.Max(1f, Theme.OutlineWidth), area.height * 0.7f), Theme.Enabled);
                HandleEditKeys(area);
                return;
            }

            GD.Fill(area, Theme.WithAlpha(Color.black, 0.5f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            string shown = string.IsNullOrEmpty(value) ? hint : value;
            GD.TextScrolled(new Rect(area.x + Theme.Padding * 2f, area.y,
                    Mathf.Max(0f, area.width - Theme.Padding * 4f), area.height),
                shown, GuiStyles.Left, string.IsNullOrEmpty(value) ? Theme.TextDim : Theme.Text,
                "CustomRulesWindow/field/" + id, area.Contains(_mouse));

            if (!Clicked(area)) return;
            BeginEdit(id, value, area, apply);
        }

        private void BeginEdit(string id, string value, Rect area, Action<string> apply)
        {
            _editId = id;
            _editBuffer = value ?? "";
            _editCaret = _editBuffer.Length;
            _editRect = area;
            _editApply = apply;
            _editSelectAll = true;
            _editFocusPending = ImeTextInput.Available;
        }

        private void HandleEditKeys(Rect area)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.KeyDown) return;

            switch (e.keyCode)
            {
                case KeyCode.Return:
                case KeyCode.KeypadEnter:
                    CommitEdit();
                    e.Use();
                    return;
                case KeyCode.Escape:
                    _escFrame = Time.frameCount;
                    CancelEdit();
                    e.Use();
                    return;
                case KeyCode.LeftArrow:
                    _editCaret = _editSelectAll ? 0 : Mathf.Max(0, _editCaret - 1);
                    _editSelectAll = false;
                    e.Use();
                    return;
                case KeyCode.RightArrow:
                    _editCaret = _editSelectAll ? _editBuffer.Length : Mathf.Min(_editBuffer.Length, _editCaret + 1);
                    _editSelectAll = false;
                    e.Use();
                    return;
                case KeyCode.Home:
                    _editCaret = 0;
                    _editSelectAll = false;
                    e.Use();
                    return;
                case KeyCode.End:
                    _editCaret = _editBuffer.Length;
                    _editSelectAll = false;
                    e.Use();
                    return;
                case KeyCode.Backspace:
                    if (_editSelectAll) { _editBuffer = ""; _editCaret = 0; _editSelectAll = false; }
                    else if (_editCaret > 0)
                    {
                        _editBuffer = _editBuffer.Remove(_editCaret - 1, 1);
                        _editCaret--;
                    }
                    e.Use();
                    return;
                case KeyCode.Delete:
                    if (_editSelectAll) { _editBuffer = ""; _editCaret = 0; _editSelectAll = false; }
                    else if (_editCaret < _editBuffer.Length) _editBuffer = _editBuffer.Remove(_editCaret, 1);
                    e.Use();
                    return;
            }

            char c = e.character;
            if (c == '\0' || char.IsControl(c)) return;
            if (_editSelectAll) { _editBuffer = ""; _editCaret = 0; _editSelectAll = false; }
            _editBuffer = _editBuffer.Insert(Mathf.Clamp(_editCaret, 0, _editBuffer.Length), c.ToString());
            _editCaret++;
            e.Use();
        }

        private void CommitEdit()
        {
            if (_editId == null || _editApply == null) { CancelEdit(); return; }
            Action<string> apply = _editApply;
            string value = _editBuffer;
            _editId = null;
            _editApply = null;
            _editBuffer = "";
            _editFocusPending = false;
            ImeTextInput.Release();
            apply(value);
        }

        private void CancelEdit()
        {
            _editId = null;
            _editApply = null;
            _editBuffer = "";
            _editSelectAll = false;
            _editFocusPending = false;
            ImeTextInput.Release();
        }

        private void HandleEditOutsideClick()
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return;
            if (_editId == null) return;
            if (_editRect.Contains(_mouse)) return;
            CommitEdit();
        }

        private void ApplyNumber(string text, Action<double> apply)
        {
            if (!double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                SetStatus(L.K("customrules_invalid_number"), true);
                return;
            }
            apply(value);
            Save();
        }

        private static string FormatNumber(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return "0";
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        // ───────────────────────────── 通用控件 / 输入 ─────────────────────────────

        private bool Button(Rect area, string label) => Button(area, label, false);

        private bool Button(Rect area, string label, bool ignoreBlock)
        {
            bool hot = area.Contains(_mouse);
            GD.Fill(area, Theme.WithAlpha(hot ? Theme.Accent : Color.black, hot ? 0.55f : 0.45f));
            GD.Border(area, hot ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            GD.Text(area, label, GuiStyles.Center, Theme.Text);
            return Clicked(area, ignoreBlock);
        }

        private bool Clicked(Rect area) => Clicked(area, false);

        private bool Clicked(Rect area, bool ignoreBlock)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return false;
            if (!area.Contains(_mouse)) return false;
            if (!ignoreBlock && _blockRect.width > 0f && _blockRect.Contains(_mouse)) return false;
            if (_clickFrame == Time.frameCount) return false;
            _clickFrame = Time.frameCount;
            e.Use();
            return true;
        }

        private void Wheel(Rect area, ref int scroll, int maxScroll)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.ScrollWheel || !area.Contains(_mouse)) return;
            if (_wheelFrame == Time.frameCount) return;
            _wheelFrame = Time.frameCount;

            int dir = e.delta.y > 0f ? -1 : 1;
            if (ClickGuiManager.ScrollInverted) dir = -dir;
            scroll = Mathf.Clamp(scroll + dir, 0, Mathf.Max(0, maxScroll));
            e.Use();
        }

        private void HandleKeys()
        {
            if (_escFrame == Time.frameCount) return;
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.Visible) return;
            if (!Input.GetKeyDown(KeyCode.Escape)) return;
            if (_editId != null) return;   // 编辑中的 Esc 由输入框取消
            _escFrame = Time.frameCount;

            if (_itemPickerOpen) { _itemPickerOpen = false; return; }
            if (_openDropdown != null) { _openDropdown = null; return; }
            Close();
        }

        private void HandleOutsideClick(Rect panel)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return;

            if (_openDropdown != null && !_blockRect.Contains(_mouse) && !_dropdownFieldsRect.Contains(_mouse))
                _openDropdown = null;

            if (_itemPickerOpen && !_pickerRect.Contains(_mouse))
            {
                // 弹层内的点击已经被 e.Use() 消费；走到这里的都是弹层外。
                _itemPickerOpen = false;
            }
        }

        private void HandleDrag(Rect title)
        {
            Event e = Event.current;
            if (!_dragging && e != null && e.type == EventType.MouseDown && e.button == 0 && title.Contains(_mouse))
            {
                _dragging = true;
                _dragOffset = _mouse - new Vector2(_x, _y);
                e.Use();
            }

            if (!_dragging) return;
            if (!Input.GetMouseButton(0))
            {
                _dragging = false;
                // 只有位置真的变了才写；有待撤销的删除时先只记在内存（SaveUiQuiet），等下一次改动一并落盘。
                PersistPosition(_pendingDelete == null);
                return;
            }

            Vector2 position = _mouse - _dragOffset;
            _x = Mathf.Clamp(position.x, 0f, Mathf.Max(0f, Screen.width - _panelWidth));
            _y = Mathf.Clamp(position.y, 0f, Mathf.Max(0f, Screen.height - _panelHeight));
        }

        /// <summary>
        /// 写入 custom.json：一次成功的保存会把「待撤销的删除」一并落盘（软删除的「下次改动前才落盘」）。
        /// 失败时保留 _pendingDelete，撤销机会还在。
        /// </summary>
        private void Save()
        {
            CustomRuleStore store = CustomRuleStore.Instance;
            bool ok = store.Save();
            if (ok)
            {
                _pendingDelete = null;
                _pendingDeleteIndex = 0;
            }
            SetStatus(ok ? L.K("customrules_saved")
                         : L.K("customrules_save_failed") + " · " + store.LastError, !ok);
        }

        /// <summary>位置记账：只有与上次落盘位置相差 &gt;0.5px 才调用 SaveUi；allowWrite=false 时只更新内存（SaveUiQuiet）。</summary>
        private void PersistPosition(bool allowWrite)
        {
            if (float.IsNaN(_x) || float.IsNaN(_y)) return;
            bool moved = float.IsNaN(_savedX) || float.IsNaN(_savedY)
                || Mathf.Abs(_x - _savedX) > 0.5f || Mathf.Abs(_y - _savedY) > 0.5f;
            if (!moved) return;

            try
            {
                if (allowWrite) CustomRuleStore.Instance.SaveUi(_x, _y);
                else CustomRuleStore.Instance.SaveUiQuiet(_x, _y);
            }
            catch (Exception e) { LogOnce(e); }
            _savedX = _x;
            _savedY = _y;
        }

        private void SetStatus(string text, bool error)
        {
            _status = text;
            _statusError = error;
        }

        private static Rect Union(Rect a, Rect b)
        {
            if (a.width <= 0f || a.height <= 0f) return b;
            if (b.width <= 0f || b.height <= 0f) return a;
            float xMin = Mathf.Min(a.xMin, b.xMin);
            float yMin = Mathf.Min(a.yMin, b.yMin);
            float xMax = Mathf.Max(a.xMax, b.xMax);
            float yMax = Mathf.Max(a.yMax, b.yMax);
            return Rect.MinMaxRect(xMin, yMin, xMax, yMax);
        }

        private static void LogOnce(Exception e)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            LivePlugin.Log?.LogError("[CustomRulesWindow] " + e);
        }
    }
}
