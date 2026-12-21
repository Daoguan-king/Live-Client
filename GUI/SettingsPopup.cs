using System;
using Live.Core;
using UnityEngine;

namespace Live.GUI
{
    /// <summary>
    /// 模块设置弹层（Wurst 的 Popup）：在展开的模块行下方绘制该模块全部 Setting。
    /// 六种设置各自的手绘控件：
    ///   BoolSetting   绿/红开关方块，点整行切换
    ///   SliderSetting 标签+当前值，滑条支持拖动与点击定位；点右侧数值文本进入手动输入（Enter 提交 / Esc 取消）
    ///   EnumSetting   下拉框，展开后逐项点选
    ///   TextSetting   输入框，点击进入编辑（Esc 取消 / Enter 提交）
    ///   KeybindSetting 按钮，点击后捕获任意键（Esc 解绑为该键位空）
    ///   ColorSetting  色块（默认只有标签+色块+十六进制，点色块才展开/收起 R/G/B 三条滑条）
    ///   ActionSetting 整行按钮（点一次执行一次，不持久化）
    /// 所有修改都直接写 setting.Value，从而触发 Setting.Changed（自动保存）。
    /// 所有尺寸都从 Theme.RowHeight / Theme.Padding（即随 Theme.Scale）派生，
    /// 缩放后绘制与命中判定同步变化。
    /// </summary>
    internal static class SettingsPopup
    {
        private const float LabelFraction = 0.5f;

        private static readonly Color ChannelR = new Color(0.9f, 0.3f, 0.3f, 0.85f);
        private static readonly Color ChannelG = new Color(0.3f, 0.85f, 0.35f, 0.85f);
        private static readonly Color ChannelB = new Color(0.35f, 0.5f, 0.95f, 0.85f);
        private static readonly string[] ChannelNames = { "R", "G", "B" };

        private static float Pad => Theme.SettingPad;

        private static float Rh => Theme.RowHeight;

        /// <summary>开关/色块左侧状态文字的宽度（随行高缩放）。</summary>
        private static float TagWidth => Rh * 2.8f;

        private static bool IsVisible(Live.Core.Setting s)
        {
            return s != null && s.IsVisible();
        }

        internal static float Measure(GuiContext ctx, string owner, System.Collections.Generic.IReadOnlyList<Live.Core.Setting> settings)
        {
            if (settings == null) return 0f;
            float height = Theme.Padding * 2f;
            for (int i = 0; i < settings.Count; i++)
            {
                Live.Core.Setting s = settings[i];
                if (!IsVisible(s)) continue;
                height += Height(ctx, owner, s);
            }
            return height;
        }

        /// <summary>每个设置项占用的高度（标签行 + 控件/展开的下拉选项），全部由 Theme 的字体派生高度相加。</summary>
        private static float Height(GuiContext ctx, string owner, Live.Core.Setting s)
        {
            if (s is SliderSetting) return Rh * 1.95f;                        // 标签行 + 滑轨行（无文字）
            ColorSetting colorSetting = s as ColorSetting;
            if (colorSetting != null)                                        // 标签行（+ 展开的 R/G/B 三行）
                return Rh + (ctx.IsColorOpen(owner, colorSetting.Key) ? Theme.ColorRowHeight * 3f : 0f);
            EnumSetting enumSetting = s as EnumSetting;
            if (enumSetting != null)
            {
                float extra = ctx.IsEnumOpen(owner, s.Key) ? enumSetting.Options.Length * Theme.OptionRowHeight : 0f;
                return Rh + extra;
            }
            return Rh;
        }

        internal static void Render(GuiContext ctx, Rect block, string owner,
            System.Collections.Generic.IReadOnlyList<Live.Core.Setting> settings, Vector2 localMouse, bool interactive)
        {
            if (settings == null || ctx.E == null) return;

            Draw.Fill(block, Theme.WithAlpha(Color.black, 0.3f));
            Draw.Fill(new Rect(block.x, block.y, Mathf.Max(1f, Theme.OutlineWidth), block.height),
                Theme.WithAlpha(Theme.Accent, 0.55f));

            float y = block.y + Theme.Padding;
            for (int i = 0; i < settings.Count; i++)
            {
                Live.Core.Setting s = settings[i];
                if (!IsVisible(s)) continue;
                float height = Height(ctx, owner, s);
                DrawOne(ctx, owner, s, new Rect(block.x, y, block.width, height), localMouse, interactive);
                y += height;
            }
        }

        /// <summary>整行按钮（界面设置窗口里的「重置窗口位置」「全部折叠」等动作）。</summary>
        internal static bool Button(GuiContext ctx, Rect area, GuiAction action, Vector2 mouse, bool interactive)
        {
            if (action == null) return false;

            float height = Mathf.Min(area.height, Theme.ButtonHeight);
            Rect button = new Rect(area.x + Pad, area.y + (area.height - height) * 0.5f,
                Mathf.Max(1f, area.width - Pad * 2f), height);
            bool hovered = interactive && button.Contains(mouse);

            Draw.Fill(button, hovered ? Theme.WithAlpha(Theme.Accent, 0.35f) : Theme.WithAlpha(Color.black, 0.5f));
            Draw.Border(button, hovered ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            Draw.Text(new Rect(button.x + Theme.Padding, button.y,
                    Mathf.Max(0f, button.width - Theme.Padding * 2f), button.height),
                action.Text, GuiStyles.Center, Theme.Text);

            return Hit(ctx, button, mouse, interactive);
        }

        private static void DrawOne(GuiContext ctx, string owner, Live.Core.Setting s, Rect area, Vector2 mouse, bool interactive)
        {
            Rect labelRect = new Rect(area.x + Pad, area.y,
                Mathf.Max(0f, area.width * LabelFraction - Pad), Rh);
            Rect valueRect = new Rect(area.x + area.width * LabelFraction, area.y,
                Mathf.Max(0f, area.width * (1f - LabelFraction) - Pad), Rh);

            // 动作按钮整行就是按钮，不再画左侧标签（否则会把内部 key 名漏成文字）。
            if (s is ActionSetting) { DrawAction(ctx, (ActionSetting)s, area, mouse, interactive); return; }

            string label = string.IsNullOrEmpty(s.Label) ? s.Key : s.Label;
            Draw.TextScrolled(labelRect, label, GuiStyles.Left, Theme.TextDim,
                owner + "/" + s.Key + "/label", interactive && labelRect.Contains(mouse));

            if (s is BoolSetting) { DrawBool(ctx, (BoolSetting)s, area, valueRect, mouse, interactive); return; }
            if (s is SliderSetting) { DrawSlider(ctx, (SliderSetting)s, owner, area, valueRect, mouse, interactive); return; }
            if (s is EnumSetting) { DrawEnum(ctx, (EnumSetting)s, owner, area, labelRect, valueRect, mouse, interactive); return; }
            if (s is TextSetting) { DrawText(ctx, owner, (TextSetting)s, area, valueRect, mouse, interactive); return; }
            if (s is KeybindSetting) { DrawKeybind(ctx, owner, (KeybindSetting)s, area, valueRect, mouse, interactive); return; }
            if (s is ColorSetting) { DrawColor(ctx, (ColorSetting)s, owner, area, valueRect, mouse, interactive); return; }

            Draw.TextScrolled(valueRect, s.Serialize(), GuiStyles.Right, Theme.TextDim,
                owner + "/" + s.Key + "/raw", interactive && area.Contains(mouse));
        }

        /// <summary>整行按钮：标签即按钮文字，点一次执行一次。</summary>
        private static void DrawAction(GuiContext ctx, ActionSetting setting, Rect area, Vector2 mouse, bool interactive)
        {
            Rect box = new Rect(area.x + Pad, area.y + Rh * 0.08f,
                Mathf.Max(1f, area.width - Pad * 2f), Mathf.Max(1f, Rh * 0.84f));
            bool hovered = interactive && box.Contains(mouse);

            Draw.Fill(box, hovered ? Theme.WithAlpha(Theme.Accent, 0.35f) : Theme.WithAlpha(Color.black, 0.5f));
            Draw.Border(box, hovered ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            Draw.Text(box, setting.Text, GuiStyles.Center, Theme.Text);

            if (Hit(ctx, box, mouse, interactive)) setting.Invoke?.Invoke();
        }

        private static void DrawBool(GuiContext ctx, BoolSetting setting, Rect area, Rect valueRect,
            Vector2 mouse, bool interactive)
        {
            float size = Mathf.Min(Rh * 0.62f, valueRect.height);
            Rect box = new Rect(valueRect.xMax - size, area.y + (Rh - size) * 0.5f, size, size);
            Draw.Fill(box, setting.Value ? Theme.Enabled : Theme.Disabled);
            Draw.Border(box, Theme.WithAlpha(Color.black, 0.55f), Theme.OutlineWidth);

            float tagWidth = Mathf.Min(TagWidth, Mathf.Max(0f, box.x - area.x - Pad));
            Draw.Text(new Rect(box.x - tagWidth - Theme.Padding, area.y, tagWidth, Rh),
                setting.Value ? L.K("on") : L.K("off"), GuiStyles.Right, Theme.TextDim);

            if (Hit(ctx, area, mouse, interactive)) setting.Value = !setting.Value;
        }

        /// <summary>
        /// 滑条 + 右侧数值。拖动/点击滑轨照旧；点数值文本进入手动输入——复用 GuiContext 的编辑态
        /// （与 TextSetting 同一套 Enter 提交/Esc 取消/点别处提交），起始文本是裸数字并全选，
        /// 因此「点 + 直接打字」即可精确到任意值。编辑期间 ClickGuiManager.CapturingKey 为真，
        /// 模块热键整段被吞掉（Plugin.cs:105）。
        /// </summary>
        private static void DrawSlider(GuiContext ctx, SliderSetting setting, string owner, Rect area,
            Rect valueRect, Vector2 mouse, bool interactive)
        {
            bool editing = ctx.IsEditing(setting);
            float fieldHeight = Theme.TextBoxHeight;
            Rect field = new Rect(valueRect.x, area.y + (Rh - fieldHeight) * 0.5f, valueRect.width, fieldHeight);

            float caretScroll = 0f;
            if (editing)
            {
                caretScroll = DrawEditField(ctx, owner, setting, field, mouse);
            }
            else
            {
                bool hovered = interactive && valueRect.Contains(mouse);
                Draw.TextScrolled(valueRect, setting.DisplayValue, GuiStyles.Right,
                    hovered ? Theme.Enabled : Theme.Text,
                    owner + "/" + setting.Key + "/value", hovered);

                if (Hit(ctx, valueRect, mouse, interactive))
                {
                    ctx.EditTarget = setting;
                    ctx.EditBuffer = setting.EditText;
                    ctx.EditCaret = ctx.EditBuffer.Length;
                    ctx.EditFrame = Time.frameCount;
                    ctx.EditIme = ImeTextInput.Available;
                    ctx.EditFocusPending = ctx.EditIme;
                    ClickGuiManager.SelectAll = true; // 全选：第一次输入即替换旧值
                    editing = true;
                }
            }

            // 编辑中再点一下数值框：收拢选区并把光标落到点击处（不重置缓冲区）。
            if (editing && Hit(ctx, field, mouse, interactive))
            {
                ctx.EditCaret = CaretFromMouse(ctx.EditBuffer ?? string.Empty, GuiStyles.Left,
                    mouse.x - ValueTextRect(field).x + caretScroll);
                ctx.EditFrame = Time.frameCount;
                ClickGuiManager.SelectAll = false;
            }

            float trackHeight = Mathf.Max(Theme.OutlineWidth * 2f, Rh * 0.42f);
            Rect track = new Rect(area.x + Pad, area.y + Rh + (Rh * 0.95f - trackHeight) * 0.5f,
                Mathf.Max(1f, area.width - Pad * 2f), trackHeight);

            float t = Slider(ctx, owner + "/" + setting.Key, track, currentT(setting), Theme.WithAlpha(Theme.Accent, 0.85f),
                mouse, interactive);
            if (!Mathf.Approximately(t, -1f))
                setting.Value = Mathf.Lerp((float)setting.Min, (float)setting.Max, t);
        }

        private static float currentT(SliderSetting setting)
        {
            float span = (float)(setting.Max - setting.Min);
            if (span <= 1e-6f) return 0f;
            return Mathf.Clamp01((setting.ValueF - (float)setting.Min) / span);
        }

        private static void DrawEnum(GuiContext ctx, EnumSetting setting, string owner, Rect area,
            Rect labelRect, Rect valueRect, Vector2 mouse, bool interactive)
        {
            bool open = ctx.IsEnumOpen(owner, setting.Key);
            float boxHeight = Theme.TextBoxHeight;
            Rect box = new Rect(valueRect.x, area.y + (Rh - boxHeight) * 0.5f, valueRect.width, boxHeight);
            Draw.Fill(box, Theme.WithAlpha(Color.black, 0.55f));
            Draw.Border(box, open ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);

            float arrowSize = Mathf.Max(Theme.OutlineWidth * 3f, Rh * 0.45f);
            float arrowInset = arrowSize + Theme.Padding * 2f;
            Draw.TextScrolled(new Rect(box.x + Theme.Padding, box.y, Mathf.Max(0f, box.width - arrowInset - Theme.Padding), box.height),
                setting.Value, GuiStyles.Left, Theme.Text,
                owner + "/" + setting.Key + "/value", interactive && box.Contains(mouse));
            Draw.Arrow(new Rect(box.xMax - arrowInset + Theme.Padding, box.y + (box.height - arrowSize) * 0.5f, arrowSize, arrowSize),
                true, open ? Theme.Accent : Theme.TextDim);

            if (Hit(ctx, box, mouse, interactive) || Hit(ctx, labelRect, mouse, interactive))
                ctx.OpenEnum = open ? null : ctx.EnumKey(owner, setting.Key);

            if (!open) return;

            float rowHeight = Theme.OptionRowHeight;
            for (int i = 0; i < setting.Options.Length; i++)
            {
                Rect optionRect = new Rect(area.x + Pad, area.y + Rh + i * rowHeight,
                    Mathf.Max(1f, area.width - Pad * 2f), rowHeight);
                bool hovered = interactive && optionRect.Contains(mouse);

                Color background = i == setting.Index
                    ? Theme.WithAlpha(Theme.Accent, 0.3f)
                    : (hovered ? Theme.WithAlpha(Color.white, 0.12f) : Theme.WithAlpha(Color.black, 0.3f));
                Draw.Fill(optionRect, background);
                Draw.TextScrolled(new Rect(optionRect.x + Theme.Padding, optionRect.y,
                        Mathf.Max(0f, optionRect.width - Theme.Padding * 2f), optionRect.height),
                    setting.Options[i], GuiStyles.Left, i == setting.Index ? Theme.Enabled : Theme.Text,
                    owner + "/" + setting.Key + "/opt" + i, hovered);

                if (!Hit(ctx, optionRect, mouse, interactive)) continue;
                setting.Index = i;
                ctx.OpenEnum = null;
            }
        }

        private static void DrawText(GuiContext ctx, string owner, TextSetting setting, Rect area, Rect valueRect,
            Vector2 mouse, bool interactive)
        {
            bool editing = ctx.IsEditing(setting);
            float fieldHeight = Theme.TextBoxHeight;
            Rect field = new Rect(valueRect.x, area.y + (Rh - fieldHeight) * 0.5f, valueRect.width, fieldHeight);

            float caretScroll = 0f;
            if (editing)
            {
                caretScroll = DrawEditField(ctx, owner, setting, field, mouse);
            }
            else
            {
                Draw.Fill(field, Theme.WithAlpha(Color.black, 0.6f));
                Draw.Border(field, Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
                Draw.TextScrolled(ValueTextRect(field), setting.Value, GuiStyles.Left, Theme.Text,
                    owner + "/" + setting.Key + "/field", interactive && field.Contains(mouse));
            }

            if (!Hit(ctx, field, mouse, interactive) &&
                !Hit(ctx, new Rect(area.x + Pad, area.y, area.width - Pad * 2f, Rh), mouse, interactive))
                return;

            // 已经在编辑这一项：单击只挪光标，绝不把缓冲区重置回已存值（旧版点一下就吞掉已输入内容）。
            if (!editing)
            {
                ctx.EditTarget = setting;
                ctx.EditBuffer = setting.Value ?? string.Empty;
                ctx.EditCaret = ctx.EditBuffer.Length;
                ctx.EditFrame = Time.frameCount;
                ctx.EditIme = ImeTextInput.Available;
                ctx.EditFocusPending = ctx.EditIme;
                ClickGuiManager.SelectAll = false;
                caretScroll = 0f;
            }
            ctx.EditCaret = CaretFromMouse(ctx.EditBuffer ?? string.Empty, GuiStyles.Left,
                mouse.x - ValueTextRect(field).x + caretScroll);
            ctx.EditFrame = Time.frameCount;
            ClickGuiManager.SelectAll = false;
        }

        /// <summary>输入框里可写文字的矩形（左右各留边距，caret 不会压描边）。</summary>
        private static Rect ValueTextRect(Rect field)
        {
            return new Rect(field.x + Theme.Padding, field.y,
                Mathf.Max(0f, field.width - Theme.Padding * 3f), field.height);
        }

        /// <summary>
        /// 编辑态输入框的绘制（TextSetting 与滑条数值共用）：底色 + 强调描边 + 文本。
        /// 正常走 IMGUI 原生 GUI.TextField（中文输入法）：文字、选区、光标、IME 预编辑/候选窗都由 Unity 画，
        /// 返回的字符串写回 ctx.EditBuffer；只有 IMGUI 不可用时才退回旧的 Event.character 自绘路径（闪烁 caret）。
        /// 返回 caret 的横向滚动量（IMGUI 路径恒为 0，只供旧自绘路径的「编辑中点击定位」用）。
        /// </summary>
        private static float DrawEditField(GuiContext ctx, string owner, Live.Core.Setting setting, Rect field, Vector2 mouse)
        {
            // 记录输入框在 GUI 屏幕坐标下的矩形（mouse 是组内局部坐标，ctx.Mouse 是屏幕 GUI 坐标，
            // 两者之差就是当前组的原点）：ClickGuiManager.HandleClickAway 用它判断「点在自己身上」，
            // 点在框内时不提交、交给 IMGUI 定位光标。
            Vector2 origin = ctx.Mouse - mouse;
            ctx.EditFieldScreen = new Rect(field.x + origin.x, field.y + origin.y, field.width, field.height);

            Draw.Fill(field, Theme.WithAlpha(Color.black, 0.6f));
            Draw.Border(field, Theme.Accent, Theme.OutlineWidth);

            string text = ctx.EditBuffer ?? string.Empty;
            Rect textRect = ValueTextRect(field);

            if (ctx.EditIme && ImeTextInput.Available)
            {
                string id = "Live.Settings." + owner + "/" + setting.Key;
                string next = ImeTextInput.Field(id, field, text, true, ref ctx.EditFocusPending);
                // TextField 画完后才知道焦点有没有交接成功：成功则 HandleKeyboard 把按键全让给 IMGUI，
                // 失败（例如该 Game 的 IMGUI 焦点机制异常）则退回旧的 Event.character 键盘路径。
                ctx.EditImeFocused = ImeTextInput.HasFocus(id);
                if (!string.Equals(next, text, StringComparison.Ordinal))
                {
                    ctx.EditBuffer = next ?? string.Empty;
                    ctx.EditCaret = ctx.EditBuffer.Length;
                    ClickGuiManager.SelectAll = false;
                }
                return 0f;
            }

            if (ctx.EditIme)
            {
                // IMGUI 在本趟抛过异常被禁用：退回旧的键盘路径（HandleKeyboard 同样看 ImeTextInput.Available）。
                ctx.EditIme = false;
                ctx.EditFocusPending = false;
                ctx.EditImeFocused = false;
            }

            // ── 兜底：旧的 Event.character 自绘路径（IMGUI 不可用） ──
            // 编辑中：Ctrl+A 全选时整行铺强调色底，文字仍静态绘制（滚动会和光标打架）。
            if (ClickGuiManager.SelectAll)
                Draw.Fill(textRect, Theme.WithAlpha(Theme.Accent, 0.35f));

            // 编辑态自己维护光标：caret 落在 EditCaret 处，超出可见宽度时整行左移（滚动由 caret 驱动）。
            int caret = Mathf.Clamp(ctx.EditCaret, 0, text.Length);
            float caretX = Draw.Measure(text.Substring(0, caret), GuiStyles.Left).x;
            float viewWidth = Mathf.Max(1f, textRect.width - Theme.OutlineWidth * 2f);
            float caretScroll = Mathf.Max(0f, caretX + Theme.OutlineWidth * 2f - viewWidth);

            Draw.TextOffset(textRect, text, GuiStyles.Left, Theme.Text, caretScroll);
            Draw.Caret(new Rect(textRect.x + caretX - caretScroll + Theme.OutlineWidth, textRect.y + Rh * 0.12f,
                Mathf.Max(1f, Theme.OutlineWidth), Mathf.Max(1f, textRect.height - Rh * 0.24f)), Theme.Enabled);
            return caretScroll;
        }

        /// <summary>把框内 x 坐标换成最近的字符边界索引（单击定位光标；空串/越界自然落在 0 或末尾）。</summary>
        private static int CaretFromMouse(string text, GUIStyle style, float localX)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            int best = 0;
            float bestDistance = Mathf.Abs(localX);
            for (int i = 1; i <= text.Length; i++)
            {
                float distance = Mathf.Abs(localX - Draw.Measure(text.Substring(0, i), style).x);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = i;
                }
            }
            return best;
        }

        private static void DrawKeybind(GuiContext ctx, string owner, KeybindSetting setting, Rect area, Rect valueRect,
            Vector2 mouse, bool interactive)
        {
            bool capturing = ctx.Capture == CaptureKind.ModuleKey && ReferenceEquals(ctx.CaptureTarget, setting);
            float buttonHeight = Theme.TextBoxHeight;
            Rect button = new Rect(valueRect.x, area.y + (Rh - buttonHeight) * 0.5f, valueRect.width, buttonHeight);

            Draw.Fill(button, capturing ? Theme.WithAlpha(Theme.Accent, 0.75f) : Theme.WithAlpha(Color.black, 0.55f));
            Draw.Border(button, capturing ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            // 左右各留 Padding：键名（LEFT SHIFT 等）再长也碰不到按钮描边。
            Draw.TextScrolled(new Rect(button.x + Theme.Padding, button.y,
                    Mathf.Max(0f, button.width - Theme.Padding * 2f), button.height),
                capturing ? L.K("press_a_key_esc_clears") : setting.DisplayValue,
                GuiStyles.Center, capturing ? Theme.WithAlpha(Color.black, 0.85f) : Theme.Text,
                owner + "/" + setting.Key + "/key", interactive && button.Contains(mouse));

            if (!Hit(ctx, button, mouse, interactive)) return;
            ctx.Capture = CaptureKind.ModuleKey;
            ctx.CaptureTarget = setting;
            ctx.CaptureFrame = Time.frameCount;
        }

        private static void DrawColor(GuiContext ctx, ColorSetting setting, string owner, Rect area,
            Rect valueRect, Vector2 mouse, bool interactive)
        {
            bool open = ctx.IsColorOpen(owner, setting.Key);

            // 点色块以外的地方收起（不要求 interactive：点别的窗口/游戏画面也要收）。
            // 判定用整块区域（展开时含 R/G/B 三行），所以点通道滑条、点同一行的十六进制文字
            // 都不会误收起；同一帧后续趟 OnGUI 直接从 Context 读到新状态。
            if (open && ctx.E != null && ctx.E.type == EventType.MouseDown &&
                ctx.E.button == 0 && !area.Contains(mouse))
            {
                ctx.SetColorOpen(owner, setting.Key, false);
                open = false;
            }

            float swatchHeight = Mathf.Min(Rh * 0.62f, valueRect.height);
            float swatchWidth = Rh * 1.2f;
            Rect swatch = new Rect(valueRect.xMax - swatchWidth, area.y + (Rh - swatchHeight) * 0.5f,
                swatchWidth, swatchHeight);
            Draw.Fill(swatch, setting.Value);
            Draw.Border(swatch, open ? Theme.Accent : Theme.WithAlpha(Color.black, 0.6f), Theme.OutlineWidth);

            float tagWidth = Mathf.Min(TagWidth * 1.4f, Mathf.Max(0f, swatch.x - area.x - Pad));
            Draw.TextScrolled(new Rect(swatch.x - tagWidth - Theme.Padding, area.y, tagWidth, Rh),
                ColorHex(setting.Value), GuiStyles.Right, Theme.TextDim,
                owner + "/" + setting.Key + "/hex", interactive && swatch.Contains(mouse));

            // 色块即开关：点击展开/收起本项的三条通道滑条（默认收起，界面不再一片滑条）。
            if (Hit(ctx, swatch, mouse, interactive))
            {
                open = !open;
                ctx.SetColorOpen(owner, setting.Key, open);
            }

            if (!open) return;

            Color value = setting.Value;
            Color[] channelColors = { ChannelR, ChannelG, ChannelB };
            float rowHeight = Theme.ColorRowHeight;
            float trackHeight = Mathf.Max(Theme.OutlineWidth * 2f, rowHeight * 0.4f);
            float channelLabelWidth = Mathf.Max(Rh * 0.7f, Draw.Measure("R", GuiStyles.Get(TextAnchor.MiddleLeft, GuiStyles.BaseSize - 2)).x);

            for (int i = 0; i < 3; i++)
            {
                Rect labelRect = new Rect(area.x + Pad, area.y + Rh + i * rowHeight, channelLabelWidth, rowHeight);
                Draw.Text(labelRect, ChannelNames[i], GuiStyles.Get(TextAnchor.MiddleLeft, GuiStyles.BaseSize - 2),
                    Theme.TextDim);

                float trackX = labelRect.xMax + Theme.Padding;
                Rect track = new Rect(trackX, area.y + Rh + i * rowHeight + (rowHeight - trackHeight) * 0.5f,
                    Mathf.Max(1f, area.xMax - Pad - trackX), trackHeight);

                float component = i == 0 ? value.r : (i == 1 ? value.g : value.b);
                float t = Slider(ctx, owner + "/" + setting.Key + "/" + i, track, Mathf.Clamp01(component),
                    channelColors[i], mouse, interactive);
                if (Mathf.Approximately(t, -1f)) continue;

                Color next = value;
                if (i == 0) next.r = t;
                else if (i == 1) next.g = t;
                else next.b = t;
                setting.Value = next;
                value = next;
            }
        }

        private static string ColorHex(Color color)
        {
            return "#" + ColorUtility.ToHtmlStringRGB(color);
        }

        /// <summary>点击命中：仅左键按下、未被消费、命中矩形时返回 true 并消费事件。</summary>
        private static bool Hit(GuiContext ctx, Rect rect, Vector2 mouse, bool interactive)
        {
            if (!interactive || ctx.MouseConsumed || ctx.E == null) return false;
            if (ctx.E.type != EventType.MouseDown || ctx.E.button != 0) return false;
            if (!rect.Contains(mouse)) return false;
            ctx.MouseConsumed = true;
            ctx.E.Use();
            return true;
        }

        // ───────────────────────── 滑条拖拽状态（跨帧）─────────────────────────
        //
        // 为什么续拖不认 EventType.MouseDrag / MouseUp：这两个事件在本游戏里并不可靠（用户多次反馈滑条点不动、
        // 拖不动，而同一套键鼠的按钮/数值输入只有 MouseDown 却一切正常）。若续拖押在 MouseDrag 上，事件不来就
        // 只能按下那一帧跳一下、指针不再跟手；松手时若 MouseUp 也不来，ctx.DragSlider 还会一直挂着。
        // 现在只把 MouseDown 当作「开始拖」，之后每个 OnGUI 趟（MouseDown/MouseDrag/Repaint 都算）自己轮询
        // Input.GetMouseButton(0)（还按着吗）与 Input.mousePosition（现在在哪），不依赖任何鼠标事件投递。
        //
        // ctx.DragSlider / ctx.DragWindow 仍是「对外可见」的拖拽锁（FindTarget 用它把窗口在指针移出后继续当作
        // 鼠标目标；Toggle/ClearTransient 关界面时统一清掉）。本类的静态字段只在同一时刻拖一条滑条。
        private static string _dragId;
        private static float _dragOffsetX;      // 内容组坐标的鼠标 x − Input.mousePosition.x（把 Input 换算进组坐标）
        private static int _dragStartFrame = -1; // 开始拖的那一帧：该帧内不判「已松手」，保护极快的点按

        private static void EndSliderDrag(GuiContext ctx)
        {
            _dragId = null;
            _dragStartFrame = -1;
            if (ctx == null) return;
            ctx.DragSlider = null;
            ctx.DragWindow = null;
        }

        /// <summary>
        /// 手绘滑条：拖动中返回新的 0..1 比例，否则返回 -1。
        ///
        /// 按下（MouseDown）→ 立刻跳到该位置并进入拖拽；按住期间每个 OnGUI 趟都按 Input.mousePosition 续拖
        /// （指针移出窗口、甚至移出游戏窗口也继续跟随，直到松开左键）；松开 → 结束。ctx.DragSlider 被清
        /// （关界面 / 异常复位 / 全局 MouseUp 兜底）时本类状态一并收尾。
        /// </summary>
        private static float Slider(GuiContext ctx, string id, Rect track, float t, Color fill,
            Vector2 mouse, bool interactive)
        {
            Event e = ctx.E;

            // 外部把拖拽锁清了（关界面 ClearTransient、渲染异常复位、RenderFrame 的 MouseUp 兜底）→ 一并结束。
            if (_dragId != null && ctx.DragSlider == null) _dragId = null;

            bool dragging = _dragId != null && _dragId == id;
            Rect hitArea = new Rect(track.x, track.y - track.height, track.width, track.height * 3f);

            t = Mathf.Clamp01(t);
            Draw.Fill(track, Theme.WithAlpha(Color.black, 0.55f));
            Draw.Fill(new Rect(track.x, track.y, track.width * t, track.height), fill);

            float knobWidth = Theme.ScrollTrackWidth;
            float knobX = track.x + track.width * t;
            Draw.Fill(new Rect(knobX - knobWidth * 0.5f, track.y - track.height * 0.4f, knobWidth, track.height * 1.8f),
                Color.white);

            if (dragging)
            {
                if (e != null && e.type == EventType.MouseUp)
                {
                    EndSliderDrag(ctx);
                    return -1f;
                }

                // 续拖：按住与否只认 Input 轮询（不认 MouseDrag 事件）。起点那一帧不判松手。
                if (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0))
                {
                    EndSliderDrag(ctx);
                    return -1f;
                }

                // 保持 ctx 镜像：这一趟渲染前 FindTarget 已经读过一次，这里给下一趟铺路（指针移出窗口后
                // 窗口仍是 interactive，DragWindow 也仍是它本身）。
                ctx.DragSlider = id;
                ctx.DragWindow = ctx.Current;
                ctx.MouseConsumed = true;

                float localX = Input.mousePosition.x + _dragOffsetX;
                return Mathf.Clamp01((localX - track.x) / Mathf.Max(1f, track.width));
            }

            if (!interactive || ctx.MouseConsumed || e == null) return -1f;
            if (e.type != EventType.MouseDown || e.button != 0 || !hitArea.Contains(mouse)) return -1f;

            _dragId = id;
            _dragStartFrame = Time.frameCount;
            _dragOffsetX = mouse.x - Input.mousePosition.x;
            ctx.DragSlider = id;
            ctx.DragWindow = ctx.Current;
            ctx.MouseConsumed = true;
            e.Use();
            return Mathf.Clamp01((mouse.x - track.x) / Mathf.Max(1f, track.width));
        }
    }
}
