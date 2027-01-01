using System;
using System.Globalization;
using System.Text;
using Live.Core;
using Live.GUI.Hud;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    /// <summary>
    /// 「世界种子」提示窗口（HUD 元素，模态；由 Live/Modules/World/WorldSeed.cs 的驱动协程打开）。
    ///
    /// 为什么是 HUD 元素：与 DebugPanel / LifeEditorWindow 共用同一条通路 —— HudLayer.Register + RequestInput
    /// 让 Plugin.SyncInputLock 打开 GameInputBlocker；Draw 在 OnGUI 里由 HudLayer.Render 调度。
    /// 不放进 ClickGUI：它必须在世界生成被拦下的那一刻弹出来，且不能依赖 ClickGUI 的窗口生命周期。
    ///
    /// 与 ClickGUI 的关系：HudLayer.Render 在 ClickGuiManager.Render 之前（Plugin.OnGUI），ClickGUI 若还开着
    /// 会画在弹窗之上。做法照 DebugPanel/LifeEditorWindow 的 _closeGuiPending：打开时记下要收起 ClickGUI，
    /// Draw 里发现 ClickGUI 可见就 Toggle 掉（本窗口是模态，期间不让 ClickGUI 叠在上面抢鼠标）。
    ///
    /// 默认全选：优先走 ImeTextInput（Unity 原生 GUI.TextField）。单行 TextField 拿到 keyboardControl 的那趟
    /// 由 Unity 自己 OnFocus → SelectAll（ImeTextInput.cs:95-97 的既有结论，ClickGUI 的数值/文本编辑同一套），
    /// 因此默认种子在打开时整体选中，用户第一次输入/退格就是整体替换或整体清空。ImeTextInput 不可用或焦点
    /// 没交接成功时退回自绘路径（Event.character + 显式 _selectAll，与 CustomRulesWindow 同一套降级）：
    /// _selectAll 为真时首次输入/退格/Delete 同样整体替换。
    ///
    /// 倒计时：由 WorldSeed.OnUpdate 与驱动协程每帧调 Tick()，用 Time.unscaledTime（不受 Timer 模块的
    /// timeScale 影响）。用户一改文本就停表（_edited=true），按钮从「确认（n）」变成「确认」；「随机种子」
    /// 重新洗一个默认值、重置倒计时并重新全选。到点自动确认。
    ///
    /// 确认语义：文本解析成 int（允许前导负号，int 范围）；空 / 非法（如只剩一个 '-'、溢出）时回退到当前默认种子，
    /// 不拒绝、不阻塞。Esc = 取消：关闭弹窗、不调用 InitState，驱动协程保持当前随机状态继续生成。
    /// 异常：Draw 内任何异常都 Close()（幂等）+ 记日志；驱动协程看到非 Confirmed 的结果仍会继续生成，
    /// 所以即使窗口中途出错也不会把世界卡住。
    /// </summary>
    internal sealed class WorldSeedPrompt : IHudElement
    {
        internal enum Outcome
        {
            None,
            Confirmed,
            Cancelled
        }

        internal static readonly WorldSeedPrompt Instance = new WorldSeedPrompt();

        /// <summary>窗口宽基准（× Theme.Scale，与 DebugPanel/PathNav 同一约定）。</summary>
        private const float WidthBase = 420f;

        /// <summary>int 极值含负号共 11 个字符：输入框上限。</summary>
        private const int MaxDigits = 11;

        private const string ControlId = "Live.WorldSeedPrompt.field";
        private const string LogKey = "WorldSeedPrompt";

        private static bool _errorLogged;

        private bool _open;
        private string _text = string.Empty;
        private int _defaultSeed;
        private bool _edited;
        private float _countdownSeconds = 5f;
        private float _deadline;
        private Outcome _result;
        private int _confirmedSeed;

        // 全选状态：原生 TextField 靠 Unity 的 OnFocus→SelectAll；_selectAll 同时给自绘降级路径用。
        private bool _selectAll;
        private bool _focusPending;
        private int _caret;

        // 倒计时按钮文字按「秒数变化」缓存，不在每帧重建字符串。
        private int _labelSecond = int.MinValue;
        private string _confirmLabel;

        private int _clickFrame = -1;
        private int _tickFrame = -1;
        private int _escFrame = -1;
        private Vector2 _mouse;
        private bool _closeGuiPending;

        private WorldSeedPrompt() { }

        public bool Visible => _open;

        internal bool IsOpen => _open;

        internal Outcome Result => _result;

        internal int ConfirmedSeed => _confirmedSeed;

        // ───────────────────────────── 生命周期 ─────────────────────────────

        /// <summary>
        /// 打开弹窗：填入默认种子并全选，倒计时从 countdownSeconds 开始（unscaled）。
        /// 已经开着时直接返回（驱动层保证一次换层只问一次）。
        /// </summary>
        internal void Open(int defaultSeed, float countdownSeconds)
        {
            if (_open) return;
            try
            {
                _defaultSeed = defaultSeed;
                _text = defaultSeed.ToString(CultureInfo.InvariantCulture);
                _edited = false;
                _countdownSeconds = Mathf.Max(0.1f, countdownSeconds);
                _deadline = Time.unscaledTime + _countdownSeconds;
                _result = Outcome.None;
                _confirmedSeed = 0;
                _selectAll = true;
                _caret = _text.Length;
                _focusPending = ImeTextInput.Available;
                _labelSecond = int.MinValue;
                _confirmLabel = null;
                _tickFrame = -1;
                _clickFrame = -1;
                _escFrame = -1;
                _open = true;

                HudLayer.Register(this);
                HudLayer.RequestInput(this);

                // 按钮通常就在 ClickGUI 里：收起它才知道弹窗画在哪（实际收起在 Draw 里做）。
                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                _closeGuiPending = gui != null && gui.Visible;
            }
            catch (Exception exception)
            {
                // 打开到一半失败：注册与输入闩一起回滚，否则游戏键鼠会被永久吃掉。
                Close();
                LogOnce(exception);
            }
        }

        /// <summary>取消（Esc / 模块被禁用 / 世界销毁）：关窗，驱动协程以当前随机状态继续生成。</summary>
        internal void Cancel()
        {
            Finish(Outcome.Cancelled, 0);
        }

        /// <summary>关闭并释放输入闩；重复调用无副作用（按钮 / 自动确认 / 异常都走这里）。</summary>
        private void Close()
        {
            _open = false;
            _selectAll = false;
            _focusPending = false;
            _closeGuiPending = false;
            ImeTextInput.Release();
            HudLayer.Unregister(this);
            HudLayer.ReleaseInput(this);
        }

        private void Finish(Outcome outcome, int seed)
        {
            if (!_open) return;
            _result = outcome;
            _confirmedSeed = seed;
            Close();
        }

        // ───────────────────────────── 每帧驱动（Update 阶段）─────────────────────────────

        /// <summary>
        /// 推进倒计时。由驱动协程与模块 OnUpdate 每帧调用（帧内去重）。
        /// 用户还没改过文本、且 unscaled 时间到点 → 自动确认。
        /// </summary>
        internal void Tick()
        {
            if (!_open) return;
            int frame = Time.frameCount;
            if (_tickFrame == frame) return;
            _tickFrame = frame;
            if (_edited) return;
            if (Time.unscaledTime >= _deadline) Confirm();
        }

        // ───────────────────────────── 绘制 ─────────────────────────────

        public void Draw()
        {
            if (!_open) return;

            try
            {
                DrawCore();
            }
            catch (Exception exception)
            {
                Close();
                LogOnce(exception);
            }
        }

        private void DrawCore()
        {
            // ClickGUI 画在 HUD 之后：本窗口是模态，只要它在就收起 ClickGUI，保证弹窗永远在最上层可操作。
            if (_closeGuiPending || (LivePlugin.Instance != null && LivePlugin.Instance.ClickGui != null
                    && LivePlugin.Instance.ClickGui.Visible))
                HideClickGui();

            _mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);

            // 先处理 Esc：后面任何一行绘制抛异常也不影响取消。输入法组合期间 Esc 属于输入法，不抢。
            Event ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown && ev.keyCode == KeyCode.Escape
                && _escFrame != Time.frameCount && !ImeTextInput.IsComposing())
            {
                _escFrame = Time.frameCount;
                ev.Use();
                Cancel();
                return;
            }

            float pad = Theme.Padding * 4f;
            float width = Mathf.Min(WidthBase * Theme.Scale,
                Mathf.Max(160f * Theme.Scale, Screen.width - Theme.LayoutMargin * 2f));
            float height = Theme.TitleBarHeight + pad
                         + Theme.OptionRowHeight + Theme.Padding
                         + Theme.TextBoxHeight + Theme.Padding * 2f
                         + Theme.OptionRowHeight + Theme.Padding * 2f
                         + Theme.ButtonHeight + pad;
            Rect panel = new Rect((Screen.width - width) * 0.5f,
                Mathf.Max(0f, (Screen.height - height) * 0.5f), width, height);

            GD.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Max(0.88f, Theme.Opacity)));
            GD.Border(panel, Theme.WindowOutline, Theme.OutlineWidth);
            GD.Fill(new Rect(panel.x, panel.y, panel.width, Theme.TitleBarHeight), Theme.TitleBackground);
            GD.Text(new Rect(panel.x + Theme.Padding, panel.y,
                    Mathf.Max(0f, panel.width - Theme.Padding * 2f), Theme.TitleBarHeight),
                L.K("seed_prompt_title"), GuiStyles.Center, Theme.Text);

            float left = panel.x + pad;
            float inner = Mathf.Max(1f, panel.width - pad * 2f);
            float y = panel.y + Theme.TitleBarHeight + pad;

            // 标签「世界种子：」
            GD.Text(new Rect(left, y, inner, Theme.OptionRowHeight), L.K("seed_label"), GuiStyles.Left, Theme.Text);
            y += Theme.OptionRowHeight + Theme.Padding;

            // 种子输入框
            Rect field = new Rect(left, y, inner, Theme.TextBoxHeight);
            bool hot = field.Contains(_mouse);
            GD.Fill(field, Theme.WithAlpha(Color.black, 0.6f));
            GD.Border(field, _edited || hot ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            DrawField(field);
            if (!_open) return;   // Enter 确认已在 DrawField 内关窗
            y = field.yMax + Theme.Padding * 2f;

            // 说明
            GD.Text(new Rect(left, y, inner, Theme.OptionRowHeight), L.K("seed_hint"), GuiStyles.Left, Theme.TextDim);
            y += Theme.OptionRowHeight + Theme.Padding * 2f;

            // 两个按钮：确认 / 随机种子
            float gap = Theme.Padding * 2f;
            float buttonWidth = Mathf.Max(1f, (inner - gap) * 0.5f);
            Rect confirmRect = new Rect(left, y, buttonWidth, Theme.ButtonHeight);
            Rect randomRect = new Rect(left + buttonWidth + gap, y, buttonWidth, Theme.ButtonHeight);

            if (Button(confirmRect, ConfirmLabel()))
            {
                Confirm();
                return;
            }
            if (Button(randomRect, L.K("seed_random")))
                Randomize();
        }

        private void HideClickGui()
        {
            _closeGuiPending = false;
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.Visible) gui.Toggle();
        }

        // ───────────────────────────── 输入框 ─────────────────────────────

        private void DrawField(Rect field)
        {
            if (ImeTextInput.Available)
            {
                // 原生 TextField（中文输入法/选区/光标/IME 预编辑都由 Unity 画）。
                // Enter 提交 / Esc 取消在 Field 调用前先记下来（TextField 可能把 KeyDown 事件 e.Use() 掉）。
                Event ke = Event.current;
                // 点进输入框 = 用户自己摆光标，清掉全选态（之后即使退回自绘按键路径也不会整体替换）。
                if (ke != null && ke.type == EventType.MouseDown && field.Contains(_mouse)) _selectAll = false;
                bool enter = ke != null && ke.type == EventType.KeyDown
                    && (ke.keyCode == KeyCode.Return || ke.keyCode == KeyCode.KeypadEnter);

                string next = ImeTextInput.Field(ControlId, field, _text, true, ref _focusPending);
                if (!string.Equals(next, _text, StringComparison.Ordinal))
                    MarkEdited(Sanitize(next));   // 任何文本变化都停表（非数字也会被清洗掉，但已经算「动过」）

                if (!ImeTextInput.IsComposing())
                {
                    if (enter)
                    {
                        if (ke != null) ke.Use();
                        Confirm();
                        return;
                    }
                    // 焦点没交接成功时兜底：DoTextField 没拿到 keyboardControl 就不会消费按键，
                    // 由自绘键盘路径接管；焦点正常时按键已被消费成 Used，HandleFallbackKeys 直接返回。
                    if (!ImeTextInput.HasFocus(ControlId)) HandleFallbackKeys();
                }
                return;
            }

            // 兜底：IMGUI 不可用时的自绘路径（与 CustomRulesWindow 的降级同一套）。
            Rect textRect = new Rect(field.x + Theme.Padding, field.y,
                Mathf.Max(1f, field.width - Theme.Padding * 2f), field.height);
            if (_selectAll && _text.Length > 0)
                GD.Fill(textRect, Theme.WithAlpha(Theme.Accent, 0.35f));

            int caret = Mathf.Clamp(_caret, 0, _text.Length);
            float caretX = GD.Measure(_text.Substring(0, caret), GuiStyles.Left).x;
            float viewWidth = Mathf.Max(1f, textRect.width - Theme.OutlineWidth * 2f);
            float scroll = Mathf.Max(0f, caretX + Theme.OutlineWidth * 2f - viewWidth);

            GD.TextOffset(textRect, _text, GuiStyles.Left, Theme.Text, scroll);
            GD.Caret(new Rect(textRect.x + caretX - scroll + Theme.OutlineWidth,
                textRect.y + textRect.height * 0.15f, Mathf.Max(1f, Theme.OutlineWidth),
                Mathf.Max(1f, textRect.height * 0.7f)), Theme.Enabled);

            HandleFallbackKeys();
        }

        /// <summary>只处理按键（字符/退格/方向键），不负责绘制：原生路径焦点没交接成功时也复用它。</summary>
        private void HandleFallbackKeys()
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.KeyDown) return;
            if (ImeTextInput.IsComposing()) return;

            switch (e.keyCode)
            {
                case KeyCode.Return:
                case KeyCode.KeypadEnter:
                    e.Use();
                    Confirm();
                    return;
                case KeyCode.LeftArrow:
                    _caret = _selectAll ? 0 : Mathf.Max(0, _caret - 1);
                    _selectAll = false;
                    e.Use();
                    return;
                case KeyCode.RightArrow:
                    _caret = _selectAll ? _text.Length : Mathf.Min(_text.Length, _caret + 1);
                    _selectAll = false;
                    e.Use();
                    return;
                case KeyCode.Home:
                    _caret = 0;
                    _selectAll = false;
                    e.Use();
                    return;
                case KeyCode.End:
                    _caret = _text.Length;
                    _selectAll = false;
                    e.Use();
                    return;
                case KeyCode.Backspace:
                    if (_selectAll) { MarkEdited(string.Empty); _caret = 0; }
                    else if (_text.Length > 0 && _caret > 0)
                    {
                        int at = Mathf.Clamp(_caret, 1, _text.Length);
                        MarkEdited(_text.Remove(at - 1, 1));
                        _caret = at - 1;
                    }
                    e.Use();
                    return;
                case KeyCode.Delete:
                    if (_selectAll) { MarkEdited(string.Empty); _caret = 0; }
                    else if (_caret < _text.Length)
                    {
                        int at = Mathf.Clamp(_caret, 0, _text.Length - 1);
                        MarkEdited(_text.Remove(at, 1));
                        _caret = Mathf.Min(at, _text.Length);
                    }
                    e.Use();
                    return;
            }

            char c = e.character;
            if (c == '\0' || char.IsControl(c)) return;

            string baseText = _selectAll ? string.Empty : _text;
            int insertAt = _selectAll ? 0 : Mathf.Clamp(_caret, 0, baseText.Length);
            if (!IsAllowedChar(c, insertAt) || baseText.Length >= MaxDigits) { e.Use(); return; }

            MarkEdited(baseText.Insert(insertAt, c.ToString()));
            _caret = insertAt + 1;
            e.Use();
        }

        /// <summary>只接受整数字符：数字随意，负号只能放在第 0 位。</summary>
        private static bool IsAllowedChar(char c, int insertAt)
        {
            if (c >= '0' && c <= '9') return true;
            return c == '-' && insertAt == 0;
        }

        /// <summary>清洗成「可选前导负号 + 数字」，丢弃其它字符并截到 11 字符。</summary>
        private static string Sanitize(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            StringBuilder sb = new StringBuilder(Mathf.Min(raw.Length, MaxDigits));
            for (int i = 0; i < raw.Length && sb.Length < MaxDigits; i++)
            {
                char c = raw[i];
                if (c >= '0' && c <= '9') sb.Append(c);
                else if (c == '-' && sb.Length == 0) sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>文本被改过：更新文本、停表、清全选。</summary>
        private void MarkEdited(string sanitized)
        {
            _text = sanitized ?? string.Empty;
            _edited = true;
            _selectAll = false;
            _focusPending = false;
            _caret = _text.Length;
            _confirmLabel = null;
            _labelSecond = int.MinValue;
        }

        // ───────────────────────────── 动作 ─────────────────────────────

        /// <summary>确认：解析文本为 int；空/非法回退到当前默认种子（_defaultSeed）。</summary>
        private void Confirm()
        {
            if (!_open) return;
            Finish(Outcome.Confirmed, ParseSeed(_text, _defaultSeed));
        }

        private static int ParseSeed(string text, int fallback)
        {
            string trimmed = text == null ? string.Empty : text.Trim();
            if (trimmed.Length > 0
                && int.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int seed))
                return seed;
            return fallback;
        }

        /// <summary>
        /// 随机种子：洗一个新默认值、填入并重新全选，重置倒计时（当作一个新的「未修改的默认种子」）。
        /// 先释放 IMGUI 焦点再请求一次：原生 TextField 重新聚焦时会 OnFocus→SelectAll。
        /// </summary>
        private void Randomize()
        {
            int seed = UnityEngine.Random.Range(1, 1000000000);
            _defaultSeed = seed;
            _text = seed.ToString(CultureInfo.InvariantCulture);
            _edited = false;
            _selectAll = true;
            _caret = _text.Length;
            _deadline = Time.unscaledTime + _countdownSeconds;
            _labelSecond = int.MinValue;
            _confirmLabel = null;
            ImeTextInput.Release();
            _focusPending = ImeTextInput.Available;
        }

        /// <summary>确认按钮文字：未修改时「确认（n）」随秒数缓存重建；修改后固定「确认」。</summary>
        private string ConfirmLabel()
        {
            if (_edited) return L.K("seed_confirm");
            int secs = Mathf.Max(0, Mathf.CeilToInt(_deadline - Time.unscaledTime));
            if (_confirmLabel == null || _labelSecond != secs)
            {
                _labelSecond = secs;
                _confirmLabel = L.Kf("seed_confirm_countdown", secs);
            }
            return _confirmLabel;
        }

        // ───────────────────────────── 鼠标/按钮 ─────────────────────────────

        private bool Clicked(Rect area)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return false;
            if (!area.Contains(_mouse)) return false;
            // OnGUI 一帧多趟：一次点击只允许触发一次动作。
            if (_clickFrame == Time.frameCount) return false;
            _clickFrame = Time.frameCount;
            e.Use();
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

        private static void LogOnce(Exception exception)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            LivePlugin.Log?.LogError("[" + LogKey + "] " + exception);
        }
    }
}
