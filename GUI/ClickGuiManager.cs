// ClickGuiManager 主体（partial 之一）：常量与字段声明、构造函数、Visible/CapturingKey/SelectAll、Toggle、
// 公开持久化入口（LoadState/SaveState）、日志。
// 分部：ClickGuiManager.Input.cs（输入/键盘/文本/光标）、ClickGuiManager.Windows.cs（窗口与外观设置对象）、
//       ClickGuiManager.State.cs（外观绑定与写盘）、ClickGuiManager.Render.cs（帧循环与绘制）。

using System.Collections.Generic;
using BepInEx.Configuration;
using Live.Core;
using UnityEngine;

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
    public sealed partial class ClickGuiManager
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

        private readonly ModuleManager _modules;
        private readonly ConfigFile _config;
        private readonly List<GuiWindow> _windows = new List<GuiWindow>();
        private readonly Dictionary<string, WindowState> _states = new Dictionary<string, WindowState>();
        private readonly GuiContext _ctx = new GuiContext();

        private GuiWindow _interfaceWindow;

        private ConfigEntry<int> _openKeyEntry;
        private KeyCode _openKey = KeyCode.RightShift;

        // 初次启动提示（[LiveGUI] FirstRunNotice，默认 false）：false/缺失时显示模态提示，确认后写 true 并保存。
        private ConfigEntry<bool> _firstRunNoticeEntry;
        private bool _firstRunNoticePending;
        private bool _welcomeChecked;

        // 界面设置窗口的「模块调试」浮动窗口（内存状态，不持久化）。
        private ModuleDebugWindow _moduleDebug;

        // 版本小字 5 连击 → 彩虹模式（1.5 秒窗口内计时，运行期状态）。
        private int _versionClickCount;
        private float _versionLastClickTime = -10f;
        private int _versionClickFrame = -1;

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
        private bool _languageReloadPending;
        private bool _languageReloadEnglish;

        public ClickGuiManager(ModuleManager modules, ConfigFile config)
        {
            _modules = modules;
            _config = config;
            _ctx.Modules = modules;

            if (_config != null)
                _openKeyEntry = _config.Bind(Section, "OpenKey", (int)KeyCode.RightShift, "ClickGUI 开关键（KeyCode 整数）");

            _moduleDebug = new ModuleDebugWindow();
            BindAppearance();

            BuildWindows();
        }

        public bool Visible { get; private set; }

        /// <summary>
        /// true 时 Plugin.Update() 跳过模块快捷键派发：键位捕获/文本或滑条数值编辑期间，
        /// 以及初次启动的模态提示显示期间（按键不穿透到模块热键）。
        /// </summary>
        public bool CapturingKey => (Visible && _firstRunNoticePending) || _ctx.Capture != CaptureKind.None || _ctx.EditTarget != null;

        /// <summary>
        /// 正在编辑的文本框处于「Ctrl+A 全选」状态：下一次输入/退格整体替换缓冲区，
        /// 由 SettingsPopup 画整行强调色底。文本编辑是全局唯一焦点，所以状态静态即可。
        /// </summary>
        internal static bool SelectAll { get; set; }

        /// <summary>界面设置的「滚轮反转」当前值：HUD 面板（寻路快速导航）也要遵循同一份语义，
        /// 否则同一个手里滚轮，在 ClickGUI 里是反的、在 HUD 面板里是正的。</summary>
        internal static bool ScrollInverted { get; private set; }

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

            CommitEdit(); // 关闭时提交正在编辑的值，避免输入被静默丢弃
            _ctx.ClearTransient();
            _ctx.MouseTarget = null;
            _pendingTop = null;
            for (int i = 0; i < _windows.Count; i++) _windows[i].ReleaseDrag(); // 拖拽中途关闭时收不到 MouseUp，必须主动解锁
            if (_moduleDebug != null) _moduleDebug.ReleaseDrag();
            SaveState();
            RestoreCursor();
        }

        // ───────────────────────────── 公开持久化入口（实现见 ClickGuiManager.State.cs）─────────────────────────────

        public void LoadState()
        {
            LoadStateCore();
        }

        public void SaveState()
        {
            SaveStateCore();
        }

        // ───────────────────────────── 日志 ─────────────────────────────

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
