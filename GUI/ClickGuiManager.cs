using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using Live.Core;
using Live.GUI.Hud;
using Live.Utils;
using UnityEngine;
using UGUI = UnityEngine.GUI;

namespace Live.GUI
{
    /// <summary>
    /// Wurst7 风格的 IMGUI ClickGUI：每个 ModuleCategory 一个可拖拽窗口，外加一个「界面设置」窗口。
    ///
    /// 对外契约（Plugin.cs 依赖，签名不得更改）：
    ///   ctor(ModuleManager, ConfigFile) / bool Visible / bool CapturingKey /
    ///   Toggle() / HandleInput() / Render() / LoadState() / SaveState()
    ///
    /// 职责划分：本类只管帧循环、输入路由、光标、外观设置与持久化；几何与绘制在 GuiWindow /
    /// ModuleRow / SettingsPopup，绘制原语在 Draw / GuiStyles（全部手绘，无外部资源）。
    /// 所有模块开关都走 ModuleManager.Toggle → StateChanged（持久化 + toast）。
    ///
    /// 外观（缩放/不透明度/强调色）直接写 Theme 的静态属性，几何全部由 Theme 派生，
    /// 因此改动当帧即对全部窗口、命中判定与字号生效。
    /// </summary>
    public sealed class ClickGuiManager
    {
        private const string Section = "LiveGUI";
        private const int Columns = 3;

        private const string InterfaceWindowId = "Interface";

        /// <summary>连续异常帧数上限：达到后永久停绘（任意一帧成功即清零）。</summary>
        private const int MaxConsecutiveRenderFailures = 3;

        /// <summary>渲染异常日志总条数上限（含停绘提示），避免刷屏。</summary>
        private const int MaxRenderErrorLogs = 3;

        /// <summary>缩放滑条步进。</summary>
        private const float ScaleStep = 0.05f;

        private sealed class WindowState
        {
            internal ConfigEntry<float> X;
            internal ConfigEntry<float> Y;
            internal ConfigEntry<bool> Collapsed;
            internal ConfigEntry<float> Scroll;
        }

        private readonly ModuleManager _modules;
        private readonly ConfigFile _config;
        private readonly List<GuiWindow> _windows = new List<GuiWindow>();
        private readonly Dictionary<string, WindowState> _states = new Dictionary<string, WindowState>();
        private readonly GuiContext _ctx = new GuiContext();

        private GuiWindow _interfaceWindow;

        private ConfigEntry<int> _openKeyEntry;
        private KeyCode _openKey = KeyCode.RightShift;

        private SliderSetting _scaleSetting;
        private SliderSetting _opacitySetting;
        private ColorSetting _accentSetting;
        private BoolSetting _scrollInvertSetting;
        private EnumSetting _languageSetting;
        private BepInEx.Configuration.ConfigEntry<int> _languageEntry;
        private BoolSetting _hideHudSetting;
        private ConfigEntry<float> _scaleEntry;
        private ConfigEntry<float> _opacityEntry;
        private ConfigEntry<string> _accentEntry;
        private ConfigEntry<bool> _scrollInvertEntry;
        private ConfigEntry<bool> _hideHudEntry;
        private bool _appearanceDirty;
        private bool _appearanceLocked;

        private CursorLockMode _savedLockState;
        private bool _savedCursorVisible;
        private bool _cursorSaved;

        private GuiWindow _pendingTop;
        private bool _broken;
        private int _renderFailures;
        private int _renderErrorLogs;
        private bool _inputErrorLogged;

        public ClickGuiManager(ModuleManager modules, ConfigFile config)
        {
            _modules = modules;
            _config = config;
            _ctx.Modules = modules;

            if (_config != null)
                _openKeyEntry = _config.Bind(Section, "OpenKey", (int)KeyCode.RightShift, "ClickGUI 开关键（KeyCode 整数）");

            BindAppearance();

            for (int i = 0; i < ModuleCategory.All.Count; i++)
            {
                ModuleCategory category = ModuleCategory.All[i];
                Vector2 position = DefaultPosition(category);
                _windows.Add(new GuiWindow(category, position.x, position.y));
                _states[category.Id] = BindState(category.Id, position.x, position.y);
            }

            Vector2 interfacePosition = DefaultInterfacePosition();
            _interfaceWindow = new GuiWindow(InterfaceWindowId, L.T("界面设置", "Interface"),
                AppearanceSettings(), AppearanceActions(), interfacePosition.x, interfacePosition.y);
            _windows.Add(_interfaceWindow);
            _states[InterfaceWindowId] = BindState(InterfaceWindowId, interfacePosition.x, interfacePosition.y);
        }

        public bool Visible { get; private set; }

        /// <summary>true 时 Plugin.Update() 跳过模块快捷键派发（键位/文本编辑期间）。</summary>
        public bool CapturingKey => _ctx.Capture != CaptureKind.None || _ctx.EditingText != null;

        /// <summary>
        /// 正在编辑的文本框处于「Ctrl+A 全选」状态：下一次输入/退格整体替换缓冲区，
        /// 由 SettingsPopup 画整行强调色底。文本编辑是全局唯一焦点，所以状态静态即可。
        /// </summary>
        internal static bool SelectAll { get; set; }

        // ───────────────────────────── 生命周期 ─────────────────────────────

        public void Toggle()
        {
            Visible = !Visible;
            if (Visible)
            {
                // 上一次渲染异常把 _broken 留下了，这里必须复位，否则打开后依然一帧都不画。
                _broken = false;
                _renderFailures = 0;
                _renderErrorLogs = 0;
                _savedLockState = Cursor.lockState;
                _savedCursorVisible = Cursor.visible;
                _cursorSaved = true;
                ApplyCursor();
                return;
            }

            CommitText(); // 关闭时提交正在编辑的文本框，避免输入被静默丢弃
            _ctx.ClearTransient();
            _ctx.MouseTarget = null;
            _pendingTop = null;
            for (int i = 0; i < _windows.Count; i++) _windows[i].ReleaseDrag(); // 拖拽中途关闭时收不到 MouseUp，必须主动解锁
            SaveState();
            RestoreCursor();
        }

        public void HandleInput()
        {
            try
            {
                if (Visible) ApplyCursor();

                // 键位捕获期间的按键交给 OnGUI 处理（缩进 HandleKeyboard），这里不抢。
                if (_ctx.Capture != CaptureKind.None) return;

                // 开关键始终生效——包括文本编辑期间，否则输入框会把玩家困在 GUI 里。
                if (_openKey != KeyCode.None && Input.GetKeyDown(_openKey)) Toggle();
            }
            catch (Exception exception)
            {
                if (_inputErrorLogged) return;
                _inputErrorLogged = true;
                LogError("ClickGUI 输入处理异常: " + exception);
            }
        }

        public void Render()
        {
            // 自愈兜底：任何路径把 _broken 留下而 Visible 仍为真，都在这里收敛。
            // 「界面不画但 Visible=true」会让 Plugin 持续把 GameInputBlocker.Blocked 置真，
            // 游戏侧输入被整条 return false 掉 —— 玩家看到画面在动、键鼠全无反应。
            if (_broken)
            {
                if (Visible) BreakDown();
                return;
            }

            if (!Visible) return;

            try
            {
                RenderFrame();
                _renderFailures = 0; // 任意一帧成功即清零，只有「连续」异常才停绘
                _broken = false;     // 异常恢复后回到可用状态，避免一次抖动永久停绘
            }
            catch (Exception exception)
            {
                _renderFailures++;
                _ctx.ClearTransient();
                _ctx.E = null;

                if (_renderErrorLogs < MaxRenderErrorLogs)
                {
                    _renderErrorLogs++;
                    if (_renderFailures >= MaxConsecutiveRenderFailures)
                        LogError("ClickGUI 渲染连续 " + _renderFailures + " 次异常，已停止绘制: " + exception);
                    else
                        LogError("ClickGUI 渲染异常(" + _renderFailures + "/" + MaxConsecutiveRenderFailures + "): " + exception);
                }

                if (_renderFailures >= MaxConsecutiveRenderFailures) BreakDown();
            }
        }

        /// <summary>
        /// 连续渲染异常后把状态收敛：停绘的同时关闭 GUI、提交编辑、释放拖拽并恢复光标。
        /// 只是置 _broken 而不关 Visible，就会留下「界面不画但游戏输入被封死」的假死态。
        /// </summary>
        private void BreakDown()
        {
            _broken = true;
            bool wasVisible = Visible;
            Visible = false;

            try
            {
                CommitText();
                _ctx.ClearTransient();
                _ctx.MouseTarget = null;
                _pendingTop = null;
                for (int i = 0; i < _windows.Count; i++) _windows[i].ReleaseDrag();
                SaveState();
            }
            catch (Exception inner)
            {
                LogError("ClickGUI 收敛状态时再次异常: " + inner);
            }
            finally
            {
                RestoreCursor();
            }

            if (!wasVisible) return;

            try
            {
                Notifications.Show(L.T("界面渲染异常，GUI 已自动关闭（操作已恢复）",
                    "GUI render error: closed, controls restored"), false);
            }
            catch (Exception inner)
            {
                LogError("ClickGUI 通知失败: " + inner);
            }
        }

        // ───────────────────────────── 持久化 ─────────────────────────────

        public void LoadState()
        {
            if (_config == null) return;
            try
            {
                LoadAppearance();

                for (int i = 0; i < _windows.Count; i++)
                {
                    GuiWindow window = _windows[i];
                    WindowState state;
                    if (!_states.TryGetValue(window.Id, out state) || state.X == null) continue;
                    window.X = state.X.Value;
                    window.Y = state.Y.Value;
                    window.Collapsed = state.Collapsed.Value;
                    window.Scroll = Mathf.Max(0f, state.Scroll.Value);
                }

                if (_openKeyEntry != null)
                {
                    int raw = _openKeyEntry.Value;
                    _openKey = Enum.IsDefined(typeof(KeyCode), raw) ? (KeyCode)raw : KeyCode.RightShift;
                }
            }
            catch (Exception exception)
            {
                LogWarning("ClickGUI 状态载入失败: " + exception);
            }
        }

        public void SaveState()
        {
            if (_config == null) return;
            try
            {
                FlushAppearance();

                for (int i = 0; i < _windows.Count; i++)
                {
                    GuiWindow window = _windows[i];
                    WindowState state;
                    if (!_states.TryGetValue(window.Id, out state) || state.X == null) continue;
                    state.X.Value = window.X;
                    state.Y.Value = window.Y;
                    state.Collapsed.Value = window.Collapsed;
                    state.Scroll.Value = window.Scroll;
                }

                if (_openKeyEntry != null) _openKeyEntry.Value = (int)_openKey;
                _config.Save();
            }
            catch (Exception exception)
            {
                LogWarning("ClickGUI 状态保存失败: " + exception);
            }
        }

        // ───────────────────────────── 外观（缩放/不透明度/强调色）─────────────────────────────

        private void BindAppearance()
        {
            if (_config != null)
            {
                _scaleEntry = _config.Bind(Section, "Scale", 1f, "全局 GUI 缩放（0.5–2.0）");
                _opacityEntry = _config.Bind(Section, "Opacity", 0.85f, "窗口不透明度（0.3–1.0）");
                _accentEntry = _config.Bind(Section, "Accent", "#00D900", "强调色（#RRGGBB）");
                _scrollInvertEntry = _config.Bind(Section, "ScrollInvert", false, "滚轮反转（勾选后滚轮方向与列表滚动方向相反）");
                _hideHudEntry = _config.Bind(Section, "HideHudOutsideGame", true,
                    "非游戏界面隐藏 HUD（暂停/主菜单/世界生成时不画，默认开）");
            }

            _scaleSetting = new SliderSetting("Scale", L.T("缩放", "Scale"),
                Theme.Scale, Theme.MinScale, Theme.MaxScale, 2, "x");
            _opacitySetting = new SliderSetting("Opacity", L.T("不透明度", "Opacity"),
                Theme.Opacity, Theme.MinOpacity, Theme.MaxOpacity, 2);
            _accentSetting = new ColorSetting("Accent", L.T("强调色", "Accent"), Theme.Accent);
            _languageEntry = LivePlugin.LanguageEntry;
            _languageSetting = new EnumSetting("Language", L.T("界面语言（设置项需重启）", "Language (restart for labels)"),
                new[] { "中文", "English" });
            _languageSetting.Index = _languageEntry != null && _languageEntry.Value == 1 ? 1 : 0;
            _scrollInvertSetting = new BoolSetting("ScrollInvert", L.T("滚轮反转", "Invert scroll wheel"), false);
            _hideHudSetting = new BoolSetting("HideHudOutsideGame",
                L.T("非游戏界面隐藏 HUD", "Hide HUD outside game"), HudLayer.HideOutsideGame);

            _scaleSetting.Changed += OnScaleChanged;
            _opacitySetting.Changed += OnOpacityChanged;
            _accentSetting.Changed += OnAccentChanged;
            _languageSetting.Changed += OnLanguageChanged;
            _scrollInvertSetting.Changed += OnScrollInvertChanged;
            _hideHudSetting.Changed += OnHideHudChanged;
        }

        private IReadOnlyList<Live.Core.Setting> AppearanceSettings()
        {
            return new Live.Core.Setting[]
            {
                _scaleSetting, _opacitySetting, _accentSetting, _scrollInvertSetting, _hideHudSetting, _languageSetting
            };
        }

        private IReadOnlyList<GuiAction> AppearanceActions()
        {
            return new[]
            {
                new GuiAction(() => L.T("重置所有窗口位置", "Reset window positions"), ResetWindowPositions),
                new GuiAction(() => L.T("全部折叠", "Collapse all"), () => SetCollapsedAll(true)),
                new GuiAction(() => L.T("全部展开", "Expand all"), () => SetCollapsedAll(false))
            };
        }

        private void OnScaleChanged()
        {
            float value = _scaleSetting.ValueF;
            float snapped = Mathf.Clamp(Mathf.Round(value / ScaleStep) * ScaleStep, Theme.MinScale, Theme.MaxScale);
            if (Mathf.Abs(snapped - value) > 1e-4f) _scaleSetting.Value = snapped; // 触发一次 Changed 后稳定

            Theme.Scale = snapped;
            MarkAppearanceDirty();
        }

        private void OnOpacityChanged()
        {
            Theme.Opacity = _opacitySetting.ValueF;
            MarkAppearanceDirty();
        }

        private void OnAccentChanged()
        {
            Theme.Accent = _accentSetting.Value;
            MarkAppearanceDirty();
        }

        private void OnScrollInvertChanged()
        {
            MarkAppearanceDirty();
        }

        /// <summary>唯一写入点：界面设置的开关 → HudLayer.HideOutsideGame（HUD 元素自己决定是否遵守）。</summary>
        private void OnLanguageChanged()
        {
            bool english = _languageSetting.Index == 1;
            bool changed = (L.Language == L.Lang.English) != english;
            L.SetLanguage(english ? L.Lang.English : L.Lang.Chinese);
            if (_languageEntry != null)
            {
                _languageEntry.Value = english ? 1 : 0;
                if (_config != null) _config.Save();
            }
            // 模块的设置项标签是在构造函数里写死的，切换后要重启才能全部更新。
            if (changed) Live.Utils.Notifications.ShowInfo(L.T("界面语言已切换（模块设置项需重启游戏）", "Language switched (restart for setting labels)"));
        }

        private void OnHideHudChanged()
        {
            HudLayer.HideOutsideGame = _hideHudSetting.Value;
            MarkAppearanceDirty();
        }

        private void MarkAppearanceDirty()
        {
            if (_appearanceLocked) return;
            _appearanceDirty = true;
        }

        /// <summary>把当前 Theme 外观写回 ConfigFile 段 LiveGUI（IO 异常不外泄到渲染容错计数）。</summary>
        private void FlushAppearance()
        {
            if (!_appearanceDirty || _config == null) return;
            _appearanceDirty = false;
            try
            {
                if (_scaleEntry != null) _scaleEntry.Value = Theme.Scale;
                if (_opacityEntry != null) _opacityEntry.Value = Theme.Opacity;
                if (_accentEntry != null) _accentEntry.Value = "#" + ColorUtility.ToHtmlStringRGB(Theme.Accent);
                if (_scrollInvertEntry != null) _scrollInvertEntry.Value = _scrollInvertSetting.Value;
                if (_hideHudEntry != null) _hideHudEntry.Value = _hideHudSetting.Value;
                _config.Save();
            }
            catch (Exception exception)
            {
                LogWarning("ClickGUI 外观设置保存失败: " + exception);
            }
        }

        private void LoadAppearance()
        {
            _appearanceLocked = true;
            try
            {
                if (_scaleEntry != null) Theme.Scale = _scaleEntry.Value;
                if (_opacityEntry != null) Theme.Opacity = _opacityEntry.Value;
                if (_accentEntry != null && ColorUtility.TryParseHtmlString(_accentEntry.Value, out Color accent))
                    Theme.Accent = accent;

                if (_scrollInvertEntry != null) _scrollInvertSetting.Value = _scrollInvertEntry.Value;

                if (_hideHudEntry != null)
                {
                    // 值相同时 Changed 不触发，所以这里再显式同步一次 HudLayer 的静态开关。
                    _hideHudSetting.Value = _hideHudEntry.Value;
                    HudLayer.HideOutsideGame = _hideHudEntry.Value;
                }

                _scaleSetting.Value = Theme.Scale;
                _opacitySetting.Value = Theme.Opacity;
                _accentSetting.Value = Theme.Accent;
            }
            finally
            {
                _appearanceLocked = false;
            }
            _appearanceDirty = false;
        }

        private void ResetWindowPositions()
        {
            for (int i = 0; i < _windows.Count; i++)
            {
                GuiWindow window = _windows[i];
                Vector2 position = window.IsCategory ? DefaultPosition(window.Category) : DefaultInterfacePosition();
                window.X = position.x;
                window.Y = position.y;
                window.Scroll = 0f;
            }
        }

        /// <summary>「全部折叠/全部展开」只作用于分类窗口，否则设置窗口自身收起后就点不到展开了。</summary>
        private void SetCollapsedAll(bool collapsed)
        {
            for (int i = 0; i < _windows.Count; i++)
            {
                if (!_windows[i].IsCategory) continue;
                _windows[i].Collapsed = collapsed;
            }
        }

        // ───────────────────────────── 每帧绘制 ─────────────────────────────

        private void RenderFrame()
        {
            Event e = Event.current;
            if (e == null) return;
            if (e.type == EventType.Layout) return;

            GuiContext ctx = _ctx;
            ctx.E = e;
            ctx.Mouse = e.mousePosition;
            ctx.MouseConsumed = e.type == EventType.Used;
            ctx.Current = null;
            ctx.InvertScroll = _scrollInvertSetting.Value; // 滚轮方向的唯一写入点（Window.cs 里唯一读取点）

            // 兜底：滑条被折叠/滚动出界时收不到 MouseUp，全局在 MouseUp 处释放拖拽锁。
            if (e.type == EventType.MouseUp)
            {
                ctx.DragSlider = null;
                ctx.DragWindow = null;
                FlushAppearance(); // 拖完滑条再落盘，避免拖动过程每帧写文件
            }

            try
            {
                PromotePendingTop();
                HandleKeyboard(e);
                HandleClickAway(e);

                for (int i = 0; i < _windows.Count; i++) _windows[i].Layout(ctx);

                ctx.MouseTarget = FindTarget(ctx);
                if (ctx.MouseTarget != null && e.type == EventType.MouseDown) _pendingTop = ctx.MouseTarget;

                for (int i = 0; i < _windows.Count; i++)
                {
                    ctx.Current = _windows[i];
                    _windows[i].Render(ctx);
                }
                ctx.Current = null;

                DrawFooter(ctx);
                ModuleTooltips.Draw(ctx);
            }
            finally
            {
                UGUI.color = Color.white;
                UGUI.contentColor = Color.white;
                ctx.Current = null;
                ctx.E = null;
            }
        }

        /// <summary>鼠标命中的窗口：拖拽滑条期间锁定在拖拽窗口，否则取最上层窗口。</summary>
        private GuiWindow FindTarget(GuiContext ctx)
        {
            if (ctx.DragSlider != null && ctx.DragWindow != null) return ctx.DragWindow;
            for (int i = _windows.Count - 1; i >= 0; i--)
                if (_windows[i].Contains(ctx.Mouse)) return _windows[i];
            return null;
        }

        /// <summary>被点击的窗口在下一帧移到绘制顺序末尾（置顶）。</summary>
        private void PromotePendingTop()
        {
            if (_pendingTop == null) return;
            _windows.Remove(_pendingTop);
            _windows.Add(_pendingTop);
            _pendingTop = null;
        }

        // ───────────────────────────── 键盘 ─────────────────────────────

        private void HandleKeyboard(Event e)
        {
            if (e.type != EventType.KeyDown) return;

            if (_ctx.Capture != CaptureKind.None)
            {
                KeyCode key = e.keyCode;
                if (key == KeyCode.None) return;

                e.Use();

                if (_ctx.Capture == CaptureKind.OpenKey)
                {
                    // 开关键捕获：ESC 仍是「取消」——开关键一旦设成 None，GUI 就再也打不开（仓库里没有第二个入口）。
                    if (key == KeyCode.Escape)
                    {
                        _ctx.Capture = CaptureKind.None;
                        _ctx.CaptureTarget = null;
                        return;
                    }

                    _openKey = key;
                    if (_openKeyEntry != null)
                    {
                        _openKeyEntry.Value = (int)key;
                        if (_config != null) _config.Save();
                    }
                }
                else if (_ctx.CaptureTarget != null)
                {
                    // 模块键位捕获：ESC = 解绑（KeybindSetting.Value 本来就允许 KeyCode.None）。
                    _ctx.CaptureTarget.Value = key == KeyCode.Escape ? KeyCode.None : key;
                }

                _ctx.Capture = CaptureKind.None;
                _ctx.CaptureTarget = null;
                return;
            }

            TextSetting editing = _ctx.EditingText;
            if (editing == null)
            {
                // 没有捕获、也不在编辑：ESC 直接关掉 GUI（与开关键等价）。
                // 捕获态（上方）与编辑态（下方）都各自消费 ESC，不会被这里截走。
                if (e.keyCode == KeyCode.Escape)
                {
                    e.Use();
                    Toggle();
                }
                return;
            }

            if (e.control || e.command)
            {
                // IMGUI 的 char 事件带不来中文，粘贴必须走系统剪贴板这条独立通道。
                if (e.keyCode == KeyCode.A)
                {
                    SelectAll = true;
                    e.Use();
                    return;
                }
                if (e.keyCode == KeyCode.V)
                {
                    PasteClipboard();
                    e.Use();
                    return;
                }
            }

            // 光标索引：0..EditBuffer.Length。插入/删除都发生在 caret 处，方向键在这里移动它。
            string buffer = _ctx.EditBuffer ?? string.Empty;
            int caret = Mathf.Clamp(_ctx.EditCaret, 0, buffer.Length);

            switch (e.keyCode)
            {
                case KeyCode.Escape:
                    // 取消编辑：丢弃缓冲区，不写回 Setting.Value。
                    _ctx.EditingText = null;
                    _ctx.EditBuffer = string.Empty;
                    _ctx.EditCaret = 0;
                    SelectAll = false;
                    e.Use();
                    return;
                case KeyCode.Return:
                case KeyCode.KeypadEnter:
                    CommitText();
                    e.Use();
                    return;
                case KeyCode.LeftArrow:
                    // 全选时按方向键 = 收拢选区（左=行首、右=行尾），与系统输入框一致。
                    _ctx.EditCaret = SelectAll ? 0 : Mathf.Max(0, caret - 1);
                    SelectAll = false;
                    e.Use();
                    return;
                case KeyCode.RightArrow:
                    _ctx.EditCaret = SelectAll ? buffer.Length : Mathf.Min(buffer.Length, caret + 1);
                    SelectAll = false;
                    e.Use();
                    return;
                case KeyCode.Home:
                    _ctx.EditCaret = 0;
                    SelectAll = false;
                    e.Use();
                    return;
                case KeyCode.End:
                    _ctx.EditCaret = buffer.Length;
                    SelectAll = false;
                    e.Use();
                    return;
                case KeyCode.Delete:
                    // Delete 删光标右侧那个字；全选时等同清空。
                    if (SelectAll)
                    {
                        _ctx.EditBuffer = string.Empty;
                        _ctx.EditCaret = 0;
                        SelectAll = false;
                    }
                    else if (caret < buffer.Length)
                    {
                        _ctx.EditBuffer = buffer.Remove(caret, 1);
                    }
                    e.Use();
                    return;
                case KeyCode.Backspace:
                    // 全选状态下第一次退格 = 清空整行。
                    if (SelectAll)
                    {
                        _ctx.EditBuffer = string.Empty;
                        _ctx.EditCaret = 0;
                        SelectAll = false;
                    }
                    else if (caret > 0)
                    {
                        _ctx.EditBuffer = buffer.Remove(caret - 1, 1);
                        _ctx.EditCaret = caret - 1;
                    }
                    e.Use();
                    return;
            }

            char c = e.character;
            if (c == '\0' || char.IsControl(c)) return;
            InsertText(c.ToString());
            e.Use();
        }

        /// <summary>编辑态插入：全选先清空，然后插在光标处并把光标右移（粘贴也走这里）。</summary>
        private void InsertText(string insert)
        {
            if (string.IsNullOrEmpty(insert)) return;
            string buffer = _ctx.EditBuffer ?? string.Empty;
            int caret = Mathf.Clamp(_ctx.EditCaret, 0, buffer.Length);
            if (SelectAll)
            {
                buffer = string.Empty;
                caret = 0;
                SelectAll = false;
            }
            _ctx.EditBuffer = buffer.Substring(0, caret) + insert + buffer.Substring(caret);
            _ctx.EditCaret = caret + insert.Length;
        }

        /// <summary>点击到别处：提交文本输入、取消未完成的键位捕获。</summary>
        private void HandleClickAway(Event e)
        {
            if (e.type != EventType.MouseDown) return;
            if (Time.frameCount == _ctx.EditFrame && Time.frameCount == _ctx.CaptureFrame) return;

            if (_ctx.EditingText != null && Time.frameCount != _ctx.EditFrame) CommitText();
            if (_ctx.Capture != CaptureKind.None && Time.frameCount != _ctx.CaptureFrame)
            {
                _ctx.Capture = CaptureKind.None;
                _ctx.CaptureTarget = null;
            }
        }

        private void CommitText()
        {
            TextSetting editing = _ctx.EditingText;
            if (editing != null) editing.Value = _ctx.EditBuffer ?? string.Empty;
            _ctx.EditingText = null;
            _ctx.EditBuffer = string.Empty;
            _ctx.EditCaret = 0;
            SelectAll = false;
        }

        /// <summary>
        /// 粘贴系统剪贴板（Live 的输入框是单行，所以丢弃换行/制表符/控制字符）。
        /// GUIUtility.systemCopyBuffer 可能在特殊平台抛异常，这里只吞掉异常不写日志噪声。
        /// </summary>
        private void PasteClipboard()
        {
            string clip;
            try
            {
                clip = UnityEngine.GUIUtility.systemCopyBuffer;
            }
            catch (Exception)
            {
                return;
            }
            if (string.IsNullOrEmpty(clip)) return;

            char[] buffer = new char[clip.Length];
            int length = 0;
            for (int i = 0; i < clip.Length; i++)
            {
                char ch = clip[i];
                if (ch == '\r' || ch == '\n' || ch == '\t') continue;
                if (char.IsControl(ch)) continue;
                buffer[length++] = ch;
            }
            if (length == 0) return;

            // 粘贴落在光标处（全选时先清空），与 InsertText 同一套规则。
            InsertText(new string(buffer, 0, length));
        }

        // ───────────────────────────── 底部提示条（开关键改绑）─────────────────────────────

        private void DrawFooter(GuiContext ctx)
        {
            Event e = ctx.E;
            if (e == null) return;

            bool capturing = ctx.Capture == CaptureKind.OpenKey;
            string text = capturing
                ? L.T("按下新开关键…（Esc 取消）", "Press new key... (Esc to cancel)")
                : L.T("开关键 [", "Open key [") + KeybindSetting.KeyName(_openKey) + L.T("] · 点击改绑", "] click to rebind");

            // 尺寸全部由 Theme 派生：缩放时提示条高度/字号/边距同步变化。
            float height = Theme.FooterHeight;
            float available = Mathf.Max(1f, Screen.width - Theme.FooterMargin * 2f);
            float width = Mathf.Min(available,
                Mathf.Max(Theme.FooterWidth, Draw.Measure(text, GuiStyles.Left).x + Theme.Padding * 4f));
            Rect rect = new Rect(Theme.FooterMargin,
                Mathf.Max(0f, Screen.height - height - Theme.FooterMargin), width, height);

            Draw.Fill(rect, Theme.WindowBody);
            Draw.Border(rect, Theme.WindowOutline, Theme.OutlineWidth);
            Draw.Text(new Rect(rect.x + Theme.Padding * 2f, rect.y,
                    Mathf.Max(0f, rect.width - Theme.Padding * 4f), rect.height),
                text, GuiStyles.Left, capturing ? Theme.Enabled : Theme.TextDim);

            if (ctx.MouseConsumed || ctx.MouseTarget != null) return;
            if (e.type != EventType.MouseDown || e.button != 0 || !rect.Contains(ctx.Mouse)) return;

            ctx.MouseConsumed = true;
            e.Use();
            ctx.Capture = CaptureKind.OpenKey;
            ctx.CaptureTarget = null;
            ctx.CaptureFrame = Time.frameCount;
        }

        // ───────────────────────────── 杂项 ─────────────────────────────

        /// <summary>分类窗口的默认位置（网格排列，随缩放重算）。</summary>
        private static Vector2 DefaultPosition(ModuleCategory category)
        {
            int index = 0;
            for (int i = 0; i < ModuleCategory.All.Count; i++)
            {
                if (!ReferenceEquals(ModuleCategory.All[i], category)) continue;
                index = i;
                break;
            }

            float x = Theme.LayoutMargin + (index % Columns) * (Theme.WindowWidth + Theme.WindowGap);
            float y = Theme.LayoutTop + (index / Columns) * Theme.ColumnPitch;
            return new Vector2(x, y);
        }

        /// <summary>界面设置窗口默认停在右上角。</summary>
        private static Vector2 DefaultInterfacePosition()
        {
            float x = Mathf.Max(0f, Screen.width - Theme.WindowWidth - Theme.LayoutMargin);
            return new Vector2(x, Theme.LayoutTop);
        }

        private WindowState BindState(string id, float x, float y)
        {
            WindowState state = new WindowState();
            if (_config == null) return state;

            string prefix = id + ".";
            state.X = _config.Bind(Section, prefix + "X", x, "窗口左上角 X（像素）");
            state.Y = _config.Bind(Section, prefix + "Y", y, "窗口左上角 Y（像素）");
            state.Collapsed = _config.Bind(Section, prefix + "Collapsed", false, "标题栏是否折叠");
            state.Scroll = _config.Bind(Section, prefix + "Scroll", 0f, "内容滚动位置（像素）");
            return state;
        }

        private static void ApplyCursor()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        private void RestoreCursor()
        {
            if (!_cursorSaved) return;
            _cursorSaved = false;
            Cursor.lockState = _savedLockState;
            Cursor.visible = _savedCursorVisible;
        }

        private static void LogError(string message)
        {
            if (LivePlugin.Log != null) LivePlugin.Log.LogError(message);
        }

        private static void LogWarning(string message)
        {
            if (LivePlugin.Log != null) LivePlugin.Log.LogWarning(message);
        }
    }
}
