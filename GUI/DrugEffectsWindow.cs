using System;
using System.Collections.Generic;
using System.Globalization;
using Live.Core;
using Live.GUI.Hud;
using Live.Modules.Medical;
using Live.Modules.Player;
using Live.Modules.Render;
using Live.Utils;
using UnityEngine;
using UGUI = UnityEngine.GUI;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    /// <summary>
    /// 药物效果窗口（Medical 分类的 DrugEffects 模块）：当前计时效果列表 + 调整/冻结/停止/设值 +
    /// 自定义计时效果 + 常见药物组件 + 任意液体入口。
    ///
    /// 骨架照 DebugPanel / LifeEditorWindow：
    ///   · 视觉 = Theme 尺寸 + Draw 原语 + GuiStyles，没有第二套样式；
    ///   · 输入 = Open() 置 HudLayer.RequestInput、Close() 置 ReleaseInput，Plugin.SyncInputLock 随即阻断游戏键鼠；
    ///   · 打开时只登记「下一帧收起 ClickGUI」的意图，由 HUD 层执行（DebugPanel.cs:87-91 同一做法）；
    ///   · 绘制异常一律 Close() + 只记一条日志，绝不让输入闩停在 true；
    ///   · ClickGUI 可见时窗口不接输入（GuiVisible 门禁，同 LifeEditorWindow.Clicked）。
    ///
    /// 数据全部来自 DrugEffects 模块的只读快照（CoUtils.activeOps 反射）与公开方法，不直接改 activeOps 字典。
    /// 效果列表内的按钮在组坐标里命中（area 与 point 同为组内坐标，同 LifeEditorWindow.Clicked 的约定）；
    /// 文本输入框全部放在滚动组之外，用屏幕坐标（IME 原生 TextField 走 ImeTextInput，中文输入法可用）。
    /// </summary>
    internal sealed class DrugEffectsWindow : IHudElement
    {
        private const float WidthBase = 620f;
        /// <summary>窗口高度基准（× Theme.Scale，再受 Screen.height*0.9 限制）：620 → 680，把压缩当前效果列表省下的高度
        /// 连同新增的 60px 一起让给下方液体名单（可见行数从约 7 行提到 11 行以上）。</summary>
        private const float HeightBase = 680f;
        /// <summary>当前效果列表最多显示的行数（每行 = 行头 + 按钮行 + 间隔）；超出部分仍可滚轮滚动。</summary>
        private const int EffectListVisibleRows = 3;

        internal static readonly DrugEffectsWindow Instance = new DrugEffectsWindow();

        private static readonly ModuleLog Log = new ModuleLog("[DrugEffectsWindow]");

        private sealed class LiquidEntry
        {
            internal string Id;
            internal string Name;
            internal LiquidType Type;
            internal bool Dangerous;
            internal string MarqueeKey;
        }

        private bool _open;
        private bool _closeGuiPending;

        private float _x = -1f;
        private float _y = -1f;
        private bool _dragging;
        private Vector2 _grab;
        private int _dragStartFrame = -1;

        private int _clickFrame = -1;
        private int _wheelFrame = -1;
        private int _escFrame = -1;
        private Vector2 _mouse;

        private float _listScroll;
        private float _liquidScroll;

        // 当前正在编辑的文本框（全局同一时刻只有一个）：id / 缓冲 / 进入编辑前的原文 / 焦点请求标记 / 编辑框矩形。
        private string _editId;
        private string _editBuffer = string.Empty;
        private string _editOriginal = string.Empty;
        private bool _editFocusPending;
        private Rect _editRect;

        private string _customId = string.Empty;
        private string _customSeconds = "60";
        private string _setSeconds = "30";
        private string _liquidSearch = string.Empty;
        private string _liquidMl = "50";
        private int _limbIndex;

        private readonly List<DrugEffects.EffectInfo> _rows = new List<DrugEffects.EffectInfo>();
        private readonly List<LiquidEntry> _liquids = new List<LiquidEntry>();
        private readonly List<LiquidEntry> _liquidVisible = new List<LiquidEntry>();
        private string _liquidFilter;
        private bool _liquidsBuilt;

        public bool Visible => _open;

        // ───────────────────────────── 生命周期 ─────────────────────────────

        internal void Open()
        {
            if (_open) return;
            try
            {
                _open = true;
                _listScroll = 0f;
                _liquidScroll = 0f;
                _dragging = false;
                _dragStartFrame = -1;
                _closeGuiPending = false;
                EndEdit();
                ImeTextInput.Release();

                HudLayer.Register(this);
                HudLayer.RequestInput(this);

                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                _closeGuiPending = gui != null && gui.Visible;
            }
            catch (Exception exception)
            {
                Close();
                Log.Once("DrugEffectsWindow.Open", exception);
            }
        }

        internal void Toggle()
        {
            if (_open) Close();
            else Open();
        }

        /// <summary>关闭并复位输入闩（幂等）：关闭按钮 / Esc / 绘制异常 / 模块 OnDisable 都走这里。</summary>
        internal void Close()
        {
            _open = false;
            _dragging = false;
            _dragStartFrame = -1;
            _closeGuiPending = false;
            EndEdit();
            ImeTextInput.Release();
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
                Log.Once("DrugEffectsWindow.Draw", exception);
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
            float width = WidthBase * scale;
            float height = PanelHeight();
            if (_x < 0f) _x = Mathf.Max(0f, (Screen.width - width) * 0.5f);
            if (_y < 0f) _y = Mathf.Max(0f, (Screen.height - height) * 0.35f);
            ClampPosition();
            Rect panel = new Rect(_x, _y, width, height);
            _mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);

            DrugEffects module = DrugEffects.Instance;
            if (module != null)
            {
                module.ApplyFreeze();
                module.Snapshot(_rows);
            }
            else
            {
                _rows.Clear();
            }

            // 点在正在编辑的输入框之外：结束编辑（输入内容已实时写回各字段，不丢弃）。
            Event before = Event.current;
            if (_editId != null && before != null && before.type == EventType.MouseDown && before.button == 0
                && !_editRect.Contains(_mouse))
                EndEdit();

            HandleKeys();
            if (!_open) return;

            float pad = Theme.Padding;
            float rowH = Theme.OptionRowHeight;
            float btnH = Theme.ButtonHeight;
            float gap = pad * 2f;
            float left = panel.x + pad;
            float inner = Mathf.Max(1f, panel.width - pad * 2f);
            // 自定义计时区的提示用小号字（高度随真实行高），不再独占一个整行 —— 高度让给下方液体名单。
            int hintFont = Mathf.Max(6, GuiStyles.BaseSize - 2);
            float hintH = Mathf.Max(rowH * 0.75f, GuiStyles.LineHeightFor(hintFont) + Theme.TextInset * 2f);

            GD.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Max(0.88f, Theme.Opacity)));
            GD.Border(panel, Theme.WindowOutline, Theme.OutlineWidth);

            Rect title = new Rect(panel.x, panel.y, panel.width, Theme.TitleBarHeight);
            GD.Fill(title, Theme.TitleBackground);
            GD.Text(new Rect(panel.x + pad, panel.y, Mathf.Max(0f, panel.width - pad * 2f), Theme.TitleBarHeight),
                L.K("drug_effects"), GuiStyles.Center, Theme.Text);

            float y = panel.y + Theme.TitleBarHeight + pad;

            // ── 全局按钮：全部停止 / 全部 +60s / 全部冻结 / 全部解冻 / 关闭 ──
            float globalWidth = Mathf.Max(1f, (inner - gap * 4f) / 5f);
            Rect b = new Rect(left, y, globalWidth, btnH);
            if (Button(b, L.K("fx_stop_all"), _mouse))
            {
                int count = module != null ? module.StopAll() : 0;
                Notify(count > 0 ? L.K("fx_msg_stopped_all") : L.K("fx_msg_no_effects"), count > 0);
            }
            b.x += globalWidth + gap;
            if (Button(b, L.K("fx_add60_all"), _mouse))
            {
                int count = module != null ? module.AdjustAll(60f) : 0;
                Notify(count > 0 ? L.K("fx_msg_add60_all") : L.K("fx_msg_no_effects"), count > 0);
            }
            b.x += globalWidth + gap;
            if (Button(b, L.K("fx_freeze_all"), _mouse))
            {
                int count = module != null ? module.FreezeAll() : 0;
                Notify(count > 0 ? L.K("fx_msg_frozen_all") : L.K("fx_msg_no_effects"), count > 0);
            }
            b.x += globalWidth + gap;
            if (Button(b, L.K("fx_unfreeze_all"), _mouse))
            {
                int count = module != null ? module.UnfreezeAll() : 0;
                Notify(count > 0 ? L.K("fx_msg_unfrozen_all") : L.K("fx_msg_no_effects"), count > 0);
            }
            b.x += globalWidth + gap;
            if (Button(b, L.K("close"), _mouse))
            {
                Close();
                return;
            }
            y += btnH + pad;

            // ── 列表表头 + 统一的「设为目标秒数」输入框（行内「设值」按钮用它） ──
            float setFieldW = 66f * scale;
            float unitW = 12f * scale;
            string setLabel = L.K("fx_set_target");
            float setLabelW = Mathf.Min(inner * 0.4f, GD.Measure(setLabel, GuiStyles.Right).x + gap);
            float rightBlockW = setLabelW + gap + setFieldW + unitW;
            Rect setField = new Rect(left + inner - setFieldW - unitW, y, setFieldW, rowH);
            GD.Text(new Rect(setField.x - gap - setLabelW, y, setLabelW, rowH), setLabel, GuiStyles.Right, Theme.TextDim);
            TextField(setField, "set", ref _setSeconds, "30", 10);
            GD.Text(new Rect(setField.xMax, y, unitW, rowH), "s", GuiStyles.Left, Theme.TextDim);
            GD.Text(new Rect(left, y, Mathf.Max(0f, inner - rightBlockW - pad), rowH),
                L.Kf("fx_effects_header", _rows.Count), GuiStyles.Left, Theme.Accent);
            y += rowH + pad;

            // ── 当前效果列表（最多 EffectListVisibleRows 行高、内部滚动；空列表只留一行提示的高度） ──
            // 每块高度与 DrawEffectList 的 blockH 同式：行头 + 间隔 + 按钮行 + 间隔。
            float effectBlockH = rowH + gap + btnH + gap;
            float effectCap = _rows.Count == 0
                ? rowH + pad * 2f
                : EffectListVisibleRows * effectBlockH + pad;
            float listMin = _rows.Count == 0 ? rowH + pad * 2f : rowH * 3f;
            // 列表下方固定内容的预留高度（与下面的逐段 y 增量逐一对应）：
            //   列表后间隔 pad + 自定义标题行 + 提示 hintH + 自定义输入行(含间隔) + 药物标题行
            //   + 药物按钮行(含间隔) + 液体标题行 + 液体查询行(含间隔) + 液体列表最少 liquidMin。
            float liquidMin = rowH * 4f;
            float reserve = pad * 4f + rowH * 5f + hintH + btnH + liquidMin;
            float listH = Mathf.Max(listMin, Mathf.Min(effectCap, panel.yMax - pad - y - reserve));
            Rect listRect = new Rect(left, y, inner, listH);
            DrawEffectList(listRect, module);
            y = listRect.yMax + pad;

            // ── 自定义计时效果（标题 + 紧凑提示；提示用小号字） ──
            GD.Text(new Rect(left, y, inner, rowH), L.K("fx_custom_header"), GuiStyles.Left, Theme.Accent);
            y += rowH;
            GD.Text(new Rect(left, y, inner, hintH), L.K("fx_custom_hint"),
                GuiStyles.Get(TextAnchor.MiddleLeft, hintFont), Theme.TextDim);
            y += hintH;
            float addW = 72f * scale;
            float secW = 88f * scale;
            Rect idRect = new Rect(left, y, Mathf.Max(1f, inner - addW - secW - gap * 2f), rowH);
            Rect secRect = new Rect(idRect.xMax + gap, y, secW, rowH);
            Rect addRect = new Rect(secRect.xMax + gap, y, addW, rowH);
            TextField(idRect, "custom_id", ref _customId, L.K("fx_custom_id_hint"), 48);
            TextField(secRect, "custom_seconds", ref _customSeconds, L.K("fx_custom_seconds_hint"), 8);
            if (Button(addRect, L.K("fx_custom_add"), _mouse)) TryAddCustom(module);
            y += rowH + pad;

            // ── 常见药物效果（玩家身体上的药物组件） ──
            GD.Text(new Rect(left, y, inner, rowH), L.K("fx_drugs_header"), GuiStyles.Left, Theme.Accent);
            y += rowH;
            float drugW = Mathf.Max(1f, (inner - gap * 2f) / 3f);
            Rect d = new Rect(left, y, drugW, btnH);
            if (Button(d, L.K("fx_drug_opiates"), _mouse))
                AddDrug(module, DrugEffects.DrugKind.Opiates, "fx_drug_opiates");
            d.x += drugW + gap;
            if (Button(d, L.K("fx_drug_sleeping"), _mouse))
                AddDrug(module, DrugEffects.DrugKind.SleepingPills, "fx_drug_sleeping");
            d.x += drugW + gap;
            if (Button(d, L.K("fx_drug_antidep"), _mouse))
                AddDrug(module, DrugEffects.DrugKind.Antidepressants, "fx_drug_antidep");
            y += btnH + pad;

            // ── 使用任意液体 ──
            GD.Text(new Rect(left, y, inner, rowH), L.K("fx_liquids_header"), GuiStyles.Left, Theme.Accent);
            y += rowH;
            float mlW = 64f * scale;
            float arrowW = 24f * scale;
            float limbW = 96f * scale;
            float rightW = mlW + arrowW + limbW + arrowW + gap * 4f;
            float searchW = Mathf.Max(60f * scale, inner - rightW);
            Rect searchRect = new Rect(left, y, searchW, rowH);
            Rect mlRect = new Rect(searchRect.xMax + gap, y, mlW, rowH);
            Rect prevRect = new Rect(mlRect.xMax + gap, y, arrowW, rowH);
            Rect limbRect = new Rect(prevRect.xMax + gap, y, limbW, rowH);
            Rect nextRect = new Rect(limbRect.xMax + gap, y, arrowW, rowH);
            TextField(searchRect, "liquid_search", ref _liquidSearch, L.K("fx_liquid_search"), 48);
            TextField(mlRect, "liquid_ml", ref _liquidMl, "50", 6);

            Body body = PlayerUtil.PlayerBody;
            Limb[] limbs = body != null ? body.limbs : null;
            if (limbs != null && limbs.Length > 0)
                _limbIndex = Mathf.Clamp(_limbIndex, 0, limbs.Length - 1);
            else
                _limbIndex = 0;
            if (Button(prevRect, "<", _mouse)) _limbIndex = StepLimb(_limbIndex, limbs, -1);
            Dim(limbRect, LimbLabel(limbs, _limbIndex));
            if (Button(nextRect, ">", _mouse)) _limbIndex = StepLimb(_limbIndex, limbs, 1);
            y += rowH + pad;

            float liquidListH = Mathf.Max(rowH * 2f, panel.yMax - pad - y);
            Rect liquidArea = new Rect(left, y, inner, liquidListH);
            DrawLiquidList(liquidArea, rowH, btnH, gap, body, limbs);

            HandleDrag(title);
        }

        private static float PanelHeight()
        {
            return Mathf.Min(Screen.height * 0.9f, HeightBase * Theme.Scale);
        }

        // ───────────────────────────── 当前效果列表 ─────────────────────────────

        private void DrawEffectList(Rect area, DrugEffects module)
        {
            float rowH = Theme.OptionRowHeight;
            float btnH = Theme.ButtonHeight;
            float pad = Theme.Padding;
            float gap = pad * 2f;
            float blockH = rowH + gap + btnH + gap;

            GD.Fill(area, Theme.WithAlpha(Color.black, 0.25f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.35f), Theme.OutlineWidth);

            float maxScroll = Mathf.Max(0f, _rows.Count * blockH - area.height + pad);
            Event e = Event.current;
            if (e != null && !GuiVisible() && e.type == EventType.ScrollWheel && area.Contains(_mouse) && _wheelFrame != Time.frameCount)
            {
                _wheelFrame = Time.frameCount;
                int dir = e.delta.y > 0f ? -1 : 1;
                if (ClickGuiManager.ScrollInverted) dir = -dir;
                _listScroll = Mathf.Clamp(_listScroll + dir * blockH, 0f, maxScroll);
                e.Use();
            }
            _listScroll = Mathf.Clamp(_listScroll, 0f, maxScroll);

            UGUI.BeginGroup(area);
            try
            {
                Vector2 local = new Vector2(_mouse.x - area.x, _mouse.y - area.y);
                if (_rows.Count == 0)
                {
                    GD.Text(new Rect(pad * 2f, pad, Mathf.Max(0f, area.width - pad * 4f), rowH),
                        L.K("fx_empty"), GuiStyles.Left, Theme.TextDim);
                }
                else
                {
                    float y = -_listScroll + pad;
                    for (int i = 0; i < _rows.Count; i++)
                    {
                        Rect block = new Rect(pad, y, Mathf.Max(1f, area.width - pad * 2f), rowH + gap + btnH);
                        if (block.yMax >= 0f && block.y <= area.height)
                            DrawEffectRow(module, _rows[i], block, local, rowH, btnH, gap);
                        y += blockH;
                    }
                }
            }
            finally
            {
                UGUI.EndGroup();
            }
        }

        private void DrawEffectRow(DrugEffects module, DrugEffects.EffectInfo info, Rect block, Vector2 local,
            float rowH, float btnH, float gap)
        {
            string id = info.Id ?? string.Empty;
            bool frozen = info.Frozen;
            float remaining = Mathf.Max(0f, info.Remaining);
            float max = info.Max;

            // 行头：底色 + 进度条（剩余 / 上限），id 左、剩余/上限右。
            Rect head = new Rect(block.x, block.y, block.width, rowH);
            GD.Fill(head, Theme.WithAlpha(Color.black, 0.45f));
            if (max > 0f && remaining > 0f)
                GD.Fill(new Rect(head.x, head.y, head.width * Mathf.Clamp01(remaining / max), head.height),
                    Theme.WithAlpha(frozen ? Theme.Accent : Theme.Enabled, 0.28f));

            string time = One(remaining) + "s / " + One(max) + "s";
            if (frozen) time += "  " + L.K("fx_frozen_tag");
            float slack = Mathf.Ceil(2f * Mathf.Max(1f, Theme.Scale));
            float timeW = Mathf.Min(head.width * 0.55f, GD.Measure(time, GuiStyles.Right).x + slack);
            GD.Text(new Rect(head.x + gap, head.y, Mathf.Max(0f, head.width - timeW - gap * 2f), rowH),
                id, GuiStyles.Left, frozen ? Theme.Accent : Theme.Text);
            GD.Text(new Rect(head.xMax - timeW - gap, head.y, timeW, rowH), time, GuiStyles.Right,
                frozen ? Theme.Accent : Theme.TextDim);

            // 按钮行：-10s / +10s / +60s / 设值 / 冻结(解冻) / 停止。
            float bw = Mathf.Max(1f, (block.width - gap * 5f) / 6f);
            Rect b = new Rect(block.x, head.yMax + gap, bw, btnH);
            if (Button(b, L.K("fx_minus10"), local) && module != null) module.Adjust(id, -10f);
            b.x += bw + gap;
            if (Button(b, L.K("fx_plus10"), local) && module != null) module.Adjust(id, 10f);
            b.x += bw + gap;
            if (Button(b, L.K("fx_plus60"), local) && module != null) module.Adjust(id, 60f);
            b.x += bw + gap;
            if (Button(b, L.K("fx_set"), local)) ApplySetTo(module, id);
            b.x += bw + gap;
            if (Button(b, frozen ? L.K("fx_unfreeze") : L.K("fx_freeze"), local))
            {
                if (module != null)
                {
                    if (frozen) module.Unfreeze(id);
                    else if (!module.Freeze(id, remaining)) Notify(L.K("fx_msg_freeze_failed"), false);
                }
            }
            b.x += bw + gap;
            if (Button(b, L.K("stop"), local) && module != null) module.StopEffect(id);
        }

        // ───────────────────────────── 自定义 / 药物 / 液体 ─────────────────────────────

        private void ApplySetTo(DrugEffects module, string id)
        {
            if (module == null) return;
            if (!TryParseSeconds(_setSeconds, out float seconds))
            {
                Notify(L.K("fx_msg_bad_seconds"), false);
                return;
            }
            if (!module.SetRemaining(id, seconds)) Notify(L.K("fx_msg_missing_effect"), false);
        }

        private void TryAddCustom(DrugEffects module)
        {
            if (module == null) return;
            string id = (_customId ?? string.Empty).Trim();
            if (id.Length == 0)
            {
                Notify(L.K("fx_msg_need_id"), false);
                return;
            }
            if (!TryParsePositive(_customSeconds, DrugEffects.MaxCustomSeconds, out float seconds))
            {
                Notify(L.K("fx_msg_bad_seconds"), false);
                return;
            }
            bool ok = module.AddCustom(id, seconds);
            if (ok)
                Notifications.ShowInfo(L.Kf("fx_msg_added", id, One(seconds)));
            else
                Notify(L.K("fx_msg_add_failed"), false);
        }

        private void AddDrug(DrugEffects module, DrugEffects.DrugKind kind, string labelKey)
        {
            if (module == null) return;
            bool ok = module.AddDrug(kind);
            if (ok) Notifications.ShowInfo(L.Kf("fx_msg_drug_added", L.K(labelKey)));
            else Notify(L.K("fx_msg_drug_failed"), false);
        }

        private void EnsureLiquids()
        {
            if (_liquidsBuilt) return;
            _liquidsBuilt = true;
            _liquids.Clear();
            try
            {
                Dictionary<string, LiquidType> registry = Liquids.Registry;
                if (registry == null) return;
                foreach (KeyValuePair<string, LiquidType> pair in registry)
                {
                    if (string.IsNullOrEmpty(pair.Key)) continue;
                    _liquids.Add(new LiquidEntry
                    {
                        Id = pair.Key,
                        Name = LiquidName(pair.Key, pair.Value),
                        Type = pair.Value,
                        Dangerous = Liquids.DangerList != null && Liquids.DangerList.Contains(pair.Key),
                        MarqueeKey = "DrugEffectsWindow/liquid/" + pair.Key
                    });
                }
                _liquids.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            }
            catch (Exception e)
            {
                Log.Once("DrugEffectsWindow.Liquids", e);
            }
        }

        private static string LiquidName(string id, LiquidType type)
        {
            if (type != null)
            {
                try
                {
                    // 与 InjectionHud.NameOf 相同：localeFromItem 决定 Locale.GetItem(id) 或 Locale.GetOther(localeName)，
                    // 再过一遍 ItemNames.Strip 去富文本标签；游戏没给名字时退回 id。
                    string name = type.localeFromItem ? Locale.GetItem(id) : Locale.GetOther(type.localeName);
                    name = ItemNames.Strip(name);
                    if (!string.IsNullOrEmpty(name)) return name;
                }
                catch (Exception e)
                {
                    Log.Once("DrugEffectsWindow.LiquidName", e);
                }
            }
            return id;
        }

        private void RefilterLiquids()
        {
            string search = _liquidSearch ?? string.Empty;
            if (_liquidFilter != null && string.Equals(_liquidFilter, search, StringComparison.Ordinal)) return;
            _liquidFilter = search;
            _liquidVisible.Clear();
            _liquidScroll = 0f;
            string trimmed = search.Trim();
            for (int i = 0; i < _liquids.Count; i++)
            {
                LiquidEntry entry = _liquids[i];
                if (trimmed.Length > 0
                    && entry.Id.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) < 0
                    && (entry.Name ?? string.Empty).IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) < 0) continue;
                _liquidVisible.Add(entry);
            }
        }

        private void DrawLiquidList(Rect area, float rowH, float btnH, float gap, Body body, Limb[] limbs)
        {
            EnsureLiquids();
            RefilterLiquids();

            GD.Fill(area, Theme.WithAlpha(Color.black, 0.25f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.35f), Theme.OutlineWidth);

            float pad = Theme.Padding;
            float rowStep = rowH + pad;
            int count = _liquidVisible.Count;
            float maxScroll = Mathf.Max(0f, count * rowStep - area.height + pad);
            Event e = Event.current;
            if (e != null && !GuiVisible() && e.type == EventType.ScrollWheel && area.Contains(_mouse) && _wheelFrame != Time.frameCount)
            {
                _wheelFrame = Time.frameCount;
                int dir = e.delta.y > 0f ? -1 : 1;
                if (ClickGuiManager.ScrollInverted) dir = -dir;
                _liquidScroll = Mathf.Clamp(_liquidScroll + dir * rowStep * 2f, 0f, maxScroll);
                e.Use();
            }
            _liquidScroll = Mathf.Clamp(_liquidScroll, 0f, maxScroll);

            UGUI.BeginGroup(area);
            try
            {
                Vector2 local = new Vector2(_mouse.x - area.x, _mouse.y - area.y);
                if (count == 0)
                {
                    GD.Text(new Rect(pad * 2f, pad, Mathf.Max(0f, area.width - pad * 4f), rowH),
                        L.K("fx_liquids_empty"), GuiStyles.Left, Theme.TextDim);
                    return;
                }

                int first = Mathf.Max(0, Mathf.FloorToInt((_liquidScroll - pad) / rowStep));
                int visible = Mathf.CeilToInt(area.height / rowStep) + 1;
                float btnW = 62f * Theme.Scale;
                bool hasLimb = limbs != null && limbs.Length > 0;

                for (int i = first; i < count && i <= first + visible; i++)
                {
                    LiquidEntry entry = _liquidVisible[i];
                    Rect row = new Rect(pad, -_liquidScroll + pad + i * rowStep,
                        Mathf.Max(1f, area.width - pad * 2f), rowH);
                    if (row.yMax < 0f || row.y > area.height) continue;

                    LiquidType type = entry.Type;
                    bool canDrink = type != null && type.onDrink != null;
                    bool canHealth = type != null && type.onHealthUse != null;
                    float actionsW = (canDrink ? btnW : 0f) + (canHealth ? btnW : 0f) + (canDrink && canHealth ? gap : 0f);
                    string label = entry.Name + " [" + entry.Id + "]" + LiquidTags(entry);
                    GD.TextScrolled(new Rect(row.x, row.y, Mathf.Max(0f, row.width - actionsW - gap), rowH),
                        label, GuiStyles.Left, entry.Dangerous ? Theme.Disabled : Theme.Text,
                        entry.MarqueeKey, row.Contains(local));

                    float bx = row.xMax;
                    if (canHealth)
                    {
                        bx -= btnW;
                        bool enabled = body != null && hasLimb;
                        string action = type.injectable ? L.K("fx_inject") : L.K("fx_apply");
                        if (Button(new Rect(bx, row.y, btnW, rowH), action, local, enabled))
                            UseLiquidOnLimb(entry, body, limbs);
                    }
                    if (canDrink)
                    {
                        bx -= btnW + (canHealth ? gap : 0f);
                        if (Button(new Rect(bx, row.y, btnW, rowH), L.K("fx_drink"), local, body != null))
                            DrinkLiquid(entry, body);
                    }
                }
            }
            finally
            {
                UGUI.EndGroup();
            }
        }

        private static string LiquidTags(LiquidEntry entry)
        {
            string tags = string.Empty;
            if (entry.Type == null) return tags;
            if (entry.Type.onDrink != null) tags += "  " + L.K("fx_tag_drink");
            if (entry.Type.injectable) tags += "  " + L.K("fx_tag_inject");
            if (entry.Type.healthUsable) tags += "  " + L.K("fx_tag_topical");
            if (entry.Dangerous) tags += "  " + L.K("fx_tag_danger");
            return tags;
        }

        private void DrinkLiquid(LiquidEntry entry, Body body)
        {
            DrugEffects module = DrugEffects.Instance;
            if (module == null || entry == null || entry.Type == null || body == null)
            {
                Notify(L.K("fx_msg_liquid_failed"), false);
                return;
            }
            float ml = ParseMl();
            if (ml <= 0f)
            {
                Notify(L.K("fx_msg_liquid_bad_ml"), false);
                return;
            }
            if (module.DrinkLiquid(entry.Type, ml))
                Notifications.ShowInfo(L.Kf("fx_msg_drank", Ml(ml), entry.Name));
            else
                Notify(L.K("fx_msg_liquid_failed"), false);
        }

        private void UseLiquidOnLimb(LiquidEntry entry, Body body, Limb[] limbs)
        {
            DrugEffects module = DrugEffects.Instance;
            if (module == null || entry == null || entry.Type == null || body == null || limbs == null || limbs.Length == 0)
            {
                Notify(L.K("fx_msg_liquid_failed"), false);
                return;
            }
            float ml = ParseMl();
            if (ml <= 0f)
            {
                Notify(L.K("fx_msg_liquid_bad_ml"), false);
                return;
            }
            int idx = Mathf.Clamp(_limbIndex, 0, limbs.Length - 1);
            Limb limb = limbs[idx];
            if (limb == null)
            {
                Notify(L.K("fx_msg_liquid_failed"), false);
                return;
            }
            if (module.UseLiquidOnLimb(entry.Type, ml, limb))
                Notifications.ShowInfo(L.Kf("fx_msg_applied", Ml(ml), entry.Name, LimbLabel(limbs, idx)));
            else
                Notify(L.K("fx_msg_liquid_failed"), false);
        }

        // ───────────────────────────── 文本输入 ─────────────────────────────

        private static string FieldControlId(string id) => "Live.DrugEffects." + id;

        /// <summary>
        /// 单行文本输入框（屏幕坐标，不在滚动组内）：非编辑态画底框 + 文本/hint，点击进入编辑；
        /// 编辑态走 ImeTextInput 原生 TextField（中文输入法），不可用时退回自绘 + KeyDown 字符处理。
        /// 输入内容在编辑期间实时写回 ref 参数；Esc 取消并恢复原文（同帧不再触发关窗）；Enter 提交。
        /// </summary>
        private void TextField(Rect area, string id, ref string value, string hint, int maxLength)
        {
            if (_editId == id)
            {
                GD.Fill(area, Theme.WithAlpha(Color.black, 0.6f));
                GD.Border(area, Theme.Accent, Theme.OutlineWidth);

                if (ImeTextInput.Available)
                {
                    // Enter/Esc 在 TextField 调用前先记下（TextField 可能把 Esc 的 KeyDown 事件 Use 掉）；组合输入期间不截。
                    Event ke = Event.current;
                    bool submit = ke != null && ke.type == EventType.KeyDown
                        && (ke.keyCode == KeyCode.Return || ke.keyCode == KeyCode.KeypadEnter);
                    bool cancel = ke != null && ke.type == EventType.KeyDown && ke.keyCode == KeyCode.Escape;

                    string controlId = FieldControlId(id);
                    string next = ImeTextInput.Field(controlId, area, _editBuffer, true, ref _editFocusPending, maxLength);
                    if (!string.Equals(next, _editBuffer, StringComparison.Ordinal))
                        _editBuffer = next ?? string.Empty;
                    value = _editBuffer;

                    if (!ImeTextInput.IsComposing())
                    {
                        if (cancel)
                        {
                            _escFrame = Time.frameCount;
                            value = _editOriginal;
                            EndEdit();
                            if (ke != null) ke.Use();
                            return;
                        }
                        if (submit)
                        {
                            EndEdit();
                            if (ke != null) ke.Use();
                            return;
                        }
                        if (!ImeTextInput.HasFocus(controlId)) HandleFallbackKeys(ref value, maxLength);
                    }
                    return;
                }

                Rect inner = new Rect(area.x + Theme.Padding * 2f, area.y,
                    Mathf.Max(1f, area.width - Theme.Padding * 4f), area.height);
                GD.TextOffset(inner, _editBuffer, GuiStyles.Left, Theme.Text, 0f);
                HandleFallbackKeys(ref value, maxLength);
                return;
            }

            ImeTextInput.Blur(FieldControlId(id));

            GD.Fill(area, Theme.WithAlpha(Color.black, 0.5f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            Rect textRect = new Rect(area.x + Theme.Padding * 2f, area.y,
                Mathf.Max(0f, area.width - Theme.Padding * 4f), area.height);
            bool empty = string.IsNullOrEmpty(value);
            GD.Text(textRect, empty ? hint : value, GuiStyles.Left, empty ? Theme.TextDim : Theme.Text);

            if (Clicked(area, _mouse)) BeginEdit(id, value, area);
        }

        private void BeginEdit(string id, string value, Rect area)
        {
            if (_editId != null) EndEdit();
            _editId = id;
            _editOriginal = value ?? string.Empty;
            _editBuffer = _editOriginal;
            _editRect = area;
            _editFocusPending = ImeTextInput.Available;
        }

        private void EndEdit()
        {
            if (_editId == null) return;
            _editId = null;
            _editBuffer = string.Empty;
            _editOriginal = string.Empty;
            _editFocusPending = false;
            _editRect = new Rect(0f, 0f, 0f, 0f);
            ImeTextInput.Release();
        }

        /// <summary>回退路径（IMGUI 原生输入不可用，或原生控件没拿到键盘焦点）：逐键编辑。</summary>
        private void HandleFallbackKeys(ref string value, int maxLength)
        {
            Event ke = Event.current;
            if (ke == null || ke.type != EventType.KeyDown) return;

            switch (ke.keyCode)
            {
                case KeyCode.Return:
                case KeyCode.KeypadEnter:
                    EndEdit();
                    ke.Use();
                    return;
                case KeyCode.Escape:
                    _escFrame = Time.frameCount;
                    value = _editOriginal;
                    EndEdit();
                    ke.Use();
                    return;
                case KeyCode.Backspace:
                    if (_editBuffer.Length > 0)
                        _editBuffer = _editBuffer.Substring(0, _editBuffer.Length - 1);
                    value = _editBuffer;
                    ke.Use();
                    return;
                case KeyCode.Delete:
                    ke.Use();
                    return;
            }

            char c = ke.character;
            if (c == '\0' || char.IsControl(c)) return;
            if (maxLength > 0 && _editBuffer.Length >= maxLength) return;
            _editBuffer += c;
            value = _editBuffer;
            ke.Use();
        }

        // ───────────────────────────── 解析 / 格式化 ─────────────────────────────

        private static bool TryParsePositive(string text, float max, out float value)
        {
            value = 0f;
            if (string.IsNullOrEmpty(text)) return false;
            if (!float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v)) return false;
            if (float.IsNaN(v) || float.IsInfinity(v) || v <= 0f) return false;
            value = Mathf.Min(v, max);
            return true;
        }

        private static bool TryParseSeconds(string text, out float seconds)
        {
            seconds = 0f;
            if (string.IsNullOrEmpty(text)) return false;
            if (!float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v)) return false;
            if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) return false;
            seconds = Mathf.Min(v, DrugEffects.MaxCustomSeconds);
            return true;
        }

        private float ParseMl()
        {
            if (!TryParsePositive(_liquidMl, 1000f, out float ml)) return 0f;
            return Mathf.Max(1f, ml);
        }

        private static string One(float value) => value.ToString("0.0", CultureInfo.InvariantCulture);

        private static string Ml(float ml) => ml.ToString("0.#", CultureInfo.InvariantCulture);

        // ───────────────────────────── 肢体 ─────────────────────────────

        private static int StepLimb(int index, Limb[] limbs, int delta)
        {
            if (limbs == null || limbs.Length == 0) return 0;
            int count = limbs.Length;
            return ((index + delta) % count + count) % count;
        }

        private static string LimbLabel(Limb[] limbs, int index)
        {
            if (limbs == null || limbs.Length == 0) return L.K("fx_no_limb");
            Limb limb = limbs[Mathf.Clamp(index, 0, limbs.Length - 1)];
            if (limb == null) return "-";
            string name = ItemNames.Strip(limb.fullName);
            if (string.IsNullOrEmpty(name)) name = ItemNames.Strip(limb.shortName);
            if (string.IsNullOrEmpty(name)) name = limb.name ?? "-";
            return name;
        }

        // ───────────────────────────── 输入原语 ─────────────────────────────

        /// <summary>ClickGUI 画在本层之上：它可见时窗口只显示、不接输入，避免同一次点击被两层各吃一遍。</summary>
        private static bool GuiVisible()
        {
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            return gui != null && gui.Visible;
        }

        /// <summary>命中判定：area 与 point 必须来自同一坐标系（组内用组内坐标，组外用屏幕坐标）。</summary>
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

        private bool Button(Rect area, string label, Vector2 point, bool enabled = true)
        {
            if (!enabled)
            {
                Dim(area, label);
                return false;
            }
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

        /// <summary>标题栏拖动；位置记在 _x/_y（关闭再打开仍在原处），同 LifeEditorWindow.HandleDrag。</summary>
        private void HandleDrag(Rect title)
        {
            if (GuiVisible()) return;
            Event e = Event.current;
            if (e == null) return;

            if (_dragging)
            {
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

        /// <summary>Esc 关窗：编辑输入框时 Esc 归输入框（取消编辑）；ClickGUI 可见时让开（它自己会关 GUI）。</summary>
        private void HandleKeys()
        {
            if (GuiVisible()) return;
            if (_editId != null) return;
            if (_escFrame == Time.frameCount) return;
            if (!Input.GetKeyDown(KeyCode.Escape)) return;
            _escFrame = Time.frameCount;
            Close();
        }

        private static void Notify(string text, bool ok)
        {
            if (ok) Notifications.ShowInfo(text);
            else Notifications.Show(text, false);
        }
    }
}
