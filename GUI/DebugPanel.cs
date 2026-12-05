using System;
using Live.Core;
using Live.GUI.Hud;
using Live.Modules.World.Path;
using Live.Utils;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    /// <summary>
    /// 调试面板（HUD 元素，「界面设置」的「调试」按钮打开）：最近日志 + 运行状态摘要。
    ///
    /// 为什么是 HUD 元素而不是 ClickGUI 窗口：需求要的是与「快速导航」同一套输入闩与视觉，
    /// 而 HUD 层正是那条既有通路（HudLayer.Render 每帧调度、Plugin.SyncInputLock 认 WantsInput）。
    /// 因此这里只复用既有设施：
    ///   · 视觉 = Theme 尺寸 + Draw 原语 + GuiStyles（与 PathNav 完全同一套，没有新样式）；
    ///   · 滚动 = 列表只画可见行（LogRows 行）+ 滚轮，方向读 ClickGuiManager.ScrollInverted（全仓同一份语义）；
    ///   · 输入 = Open() 置 HudLayer.WantsInput、Close() 复位，Plugin 随即阻断游戏输入。
    ///
    /// 与 ClickGUI 的关系：按钮点下去时 ClickGUI 仍然可见，若面板与窗口重叠，窗口会压在面板上抢鼠标。
    /// 所以打开时只登记一个「下一帧收起 ClickGUI」的意图，由 HUD 层（在 ClickGUI 之前绘制）执行，
    /// 绝不在 ClickGUI 自己的 Render 过程中改建表/改可见性。
    ///
    /// 异常：Draw 内任何异常都走 Close()（幂等）并只记一条日志 —— 面板出错不允许把输入闩留在 true。
    /// </summary>
    internal sealed class DebugPanel : IHudElement
    {
        /// <summary>面板宽基准（× Theme.Scale，与 PathNav 的 WidthBase 同一约定）。</summary>
        private const float WidthBase = 520f;

        /// <summary>列表可见行数：只画这么多行，其余靠滚轮。</summary>
        private const int LogRows = 12;

        /// <summary>状态摘要行数（模块 / 语言 / 版本 / FPS / 坐标 / 缓冲）。</summary>
        private const int StatusRows = 6;

        /// <summary>唯一实例：ClickGuiManager 只拿它做 Toggle，不构造第二份状态。</summary>
        internal static readonly DebugPanel Instance = new DebugPanel();

        /// <summary>BepInEx 版本只在第一次读，之后就是常量字符串。</summary>
        private static readonly string BepInExVersionText = ReadBepInExVersion();

        private static bool _errorLogged;

        private bool _open;
        private int _scroll;
        private bool _closeGuiPending;

        private int _clickFrame = -1;
        private int _wheelFrame = -1;
        private int _escFrame = -1;

        private Vector2 _mouse;

        // 状态摘要的行文本每帧只拼一次（OnGUI 一帧会来多趟：Layout / Repaint / 鼠标事件）。
        private int _statusFrame = -1;
        private float _fps;
        private string _lineModules = string.Empty;
        private string _lineLanguage = string.Empty;
        private string _lineVersion = string.Empty;
        private string _lineFps = string.Empty;
        private string _lineCell = string.Empty;
        private string _lineBuffer = string.Empty;

        public bool Visible => _open;

        internal static void Toggle()
        {
            if (Instance._open) Instance.Close();
            else Instance.Open();
        }

        internal void Open()
        {
            if (_open) return;

            try
            {
                DebugBuffer.EnsureHooked();
                _open = true;
                _scroll = 0;
                _statusFrame = -1;
                HudLayer.Register(this);
                HudLayer.WantsInput = true;

                // 按钮就在 ClickGUI 里：收起它才知道面板画在哪。实际收起发生在下一帧 HUD 绘制时。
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

        /// <summary>关闭并复位输入闩；重复调用无副作用（按钮 / Esc / 绘制异常都走这里）。</summary>
        internal void Close()
        {
            _open = false;
            _scroll = 0;
            _closeGuiPending = false;
            HudLayer.Unregister(this);
            HudLayer.WantsInput = false;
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
                LogOnce(exception);
            }
        }

        /// <summary>把 ClickGUI 收起来（只做一次）。在 HUD 绘制阶段执行，ClickGUI 本帧就不会再画。</summary>
        private void HideClickGui()
        {
            _closeGuiPending = false;
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.Visible) gui.Toggle();
        }

        // ───────────────────────────── 绘制 ─────────────────────────────

        private void DrawCore()
        {
            float width = WidthBase * Theme.Scale;
            float height = PanelHeight();
            Rect panel = new Rect((Screen.width - width) * 0.5f, Mathf.Max(0f, Screen.height * 0.1f), width, height);
            _mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);

            HandleKeys();   // 先处理 Esc：后面任何一行绘制抛异常也不影响关闭

            GD.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Max(0.85f, Theme.Opacity)));
            GD.Border(panel, Theme.WindowOutline, Theme.OutlineWidth);
            GD.Fill(new Rect(panel.x, panel.y, panel.width, Theme.TitleBarHeight), Theme.TitleBackground);
            GD.Text(new Rect(panel.x + Theme.Padding, panel.y,
                    Mathf.Max(0f, panel.width - Theme.Padding * 2f), Theme.TitleBarHeight),
                L.T("调试", "Debug"), GuiStyles.Center, Theme.Text);

            float left = panel.x + Theme.Padding;
            float inner = Mathf.Max(1f, panel.width - Theme.Padding * 2f);
            float cursor = panel.y + Theme.TitleBarHeight + Theme.Padding;

            DrawStatus(new Rect(left, cursor, inner, StatusRows * Theme.OptionRowHeight));
            cursor += StatusRows * Theme.OptionRowHeight + Theme.Padding * 2f;

            float gap = Theme.Padding;
            float buttonWidth = Mathf.Max(1f, (inner - gap * 2f) / 3f);
            if (Button(new Rect(left, cursor, buttonWidth, Theme.ButtonHeight), L.T("复制全部", "Copy all"))) CopyAll();
            if (Button(new Rect(left + buttonWidth + gap, cursor, buttonWidth, Theme.ButtonHeight), L.T("清空", "Clear")))
                DebugBuffer.Clear();
            if (Button(new Rect(left + (buttonWidth + gap) * 2f, cursor, buttonWidth, Theme.ButtonHeight),
                    L.T("关闭", "Close"))) Close();
            cursor += Theme.ButtonHeight + Theme.Padding;

            DrawLogList(new Rect(left, cursor, inner, LogRows * Theme.OptionRowHeight));
        }

        private float PanelHeight()
        {
            return Theme.TitleBarHeight + Theme.Padding
                 + StatusRows * Theme.OptionRowHeight + Theme.Padding * 2f
                 + Theme.ButtonHeight + Theme.Padding
                 + LogRows * Theme.OptionRowHeight + Theme.Padding;
        }

        private void DrawStatus(Rect area)
        {
            GD.Fill(area, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            RefreshStatus();
            DrawStatusRow(area, 0, _lineModules, Theme.Text);
            DrawStatusRow(area, 1, _lineLanguage, Theme.TextDim);
            DrawStatusRow(area, 2, _lineVersion, Theme.TextDim);
            DrawStatusRow(area, 3, _lineFps, Theme.TextDim);
            DrawStatusRow(area, 4, _lineCell, Theme.TextDim);
            DrawStatusRow(area, 5, _lineBuffer, Theme.TextDim);
        }

        private void DrawStatusRow(Rect area, int index, string text, Color color)
        {
            float row = Theme.OptionRowHeight;
            GD.Text(new Rect(area.x + Theme.Padding, area.y + index * row,
                    Mathf.Max(0f, area.width - Theme.Padding * 2f), row), text, GuiStyles.Left, color);
        }

        private void DrawLogList(Rect area)
        {
            GD.Fill(area, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(area, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            float rowHeight = Theme.OptionRowHeight;
            int count = DebugBuffer.Count;
            int maxScroll = Mathf.Max(0, count - LogRows);
            _scroll = Mathf.Clamp(_scroll, 0, maxScroll);

            if (count == 0)
            {
                GD.Text(new Rect(area.x + Theme.Padding, area.y,
                        Mathf.Max(0f, area.width - Theme.Padding * 2f), rowHeight),
                    L.T("（暂无日志）", "(no log entries)"), GuiStyles.Left, Theme.TextDim);
            }
            else
            {
                // 只画可见行：滚动位置只是起点索引，不搬列表、不复制数组。
                for (int i = 0; i < LogRows; i++)
                {
                    int index = _scroll + i;
                    if (index >= count) break;

                    string text;
                    DebugBuffer.Severity severity;
                    if (!DebugBuffer.TryRead(index, out text, out severity)) continue;

                    Rect row = new Rect(area.x, area.y + i * rowHeight, area.width, rowHeight);
                    bool hot = row.Contains(_mouse);
                    if (hot) GD.Fill(row, Theme.WithAlpha(Color.white, 0.08f));

                    GD.TextScrolled(new Rect(row.x + Theme.Padding, row.y,
                            Mathf.Max(0f, row.width - Theme.Padding * 2f), row.height),
                        text, GuiStyles.Left, SeverityColor(severity), "DebugPanel/" + text, hot);
                }
            }

            // 滚轮方向与 ClickGUI / 快速导航共用同一个设置，否则同一个滚轮三处三个方向。
            Event e = Event.current;
            if (e != null && e.type == EventType.ScrollWheel && area.Contains(_mouse) && _wheelFrame != Time.frameCount)
            {
                _wheelFrame = Time.frameCount;
                int dir = e.delta.y > 0f ? -1 : 1;
                if (ClickGuiManager.ScrollInverted) dir = -dir;
                _scroll = Mathf.Clamp(_scroll + dir, 0, maxScroll);
                e.Use();
            }
        }

        private static Color SeverityColor(DebugBuffer.Severity severity)
        {
            switch (severity)
            {
                case DebugBuffer.Severity.Error: return Theme.Disabled;
                case DebugBuffer.Severity.Warning: return Theme.Text;
                case DebugBuffer.Severity.Debug: return Theme.WithAlpha(Theme.TextDim, 0.6f);
                default: return Theme.TextDim;
            }
        }

        // ───────────────────────────── 状态摘要 ─────────────────────────────

        /// <summary>每帧只重建一次行文本：一帧内 OnGUI 会来多趟（Layout/Repaint/鼠标），没必要重拼。</summary>
        private void RefreshStatus()
        {
            if (_statusFrame == Time.frameCount) return;
            _statusFrame = Time.frameCount;

            ModuleManager modules = LivePlugin.Instance == null ? null : LivePlugin.Instance.Modules;
            int total = 0;
            int enabled = 0;
            if (modules != null && modules.Modules != null)
            {
                var list = modules.Modules;
                total = list.Count;
                for (int i = 0; i < total; i++)
                {
                    if (list[i] != null && list[i].Enabled) enabled++;
                }
            }
            _lineModules = L.T("模块 ", "Modules ") + enabled + " / " + total + " " + L.T("已启用", "enabled");

            _lineLanguage = L.T("语言 ", "Language ") + (L.Language == L.Lang.Chinese ? "中文" : "English");

            _lineVersion = L.T("版本 ", "Version ") + "BepInEx " + BepInExVersionText + " · Live " + LivePlugin.Version;

            float dt = Time.unscaledDeltaTime;
            if (dt > 1e-4f)
            {
                float instant = 1f / dt;
                _fps = _fps <= 0.01f ? instant : Mathf.Lerp(_fps, instant, 0.15f);
            }
            _lineFps = L.T("FPS ", "FPS ") + Mathf.RoundToInt(_fps) + "  (" + (dt * 1000f).ToString("0.0") + " ms)";

            Vector2Int cell;
            _lineCell = HudLayer.InGame && PathWorldSeam.TryPlayerCell(out cell)
                ? L.T("坐标 ", "Cell ") + "(" + cell.x + ", " + cell.y + ")"
                : L.T("坐标 —（世界未就绪）", "Cell — (world not ready)");

            _lineBuffer = L.T("日志 ", "Log ") + DebugBuffer.Count + " / " + DebugBuffer.Capacity + L.T(" 条", "");
        }

        private static string ReadBepInExVersion()
        {
            try
            {
                Version version = typeof(BepInEx.Logging.ManualLogSource).Assembly.GetName().Version;
                return version == null ? "?" : version.ToString();
            }
            catch (Exception)
            {
                return "?";
            }
        }

        // ───────────────────────────── 输入 ─────────────────────────────

        private bool Clicked(Rect area)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return false;
            if (!area.Contains(_mouse)) return false;
            // 一帧多趟 OnGUI：一次点击只允许触发一次动作。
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

        /// <summary>
        /// Esc 关闭。ClickGUI 可见时 Esc 归它（它自己会关 GUI），这里让开，避免一次按键关掉两层。
        /// 走 Input 而不是 IMGUI 焦点：面板打开时游戏键位已被阻断，要的是「一定能收到」。
        /// </summary>
        private void HandleKeys()
        {
            if (_escFrame == Time.frameCount) return;

            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.Visible) return;
            if (!Input.GetKeyDown(KeyCode.Escape)) return;

            _escFrame = Time.frameCount;
            Close();
        }

        // ───────────────────────────── 动作 ─────────────────────────────

        private void CopyAll()
        {
            string text = DebugBuffer.DumpText();
            try
            {
                UnityEngine.GUIUtility.systemCopyBuffer = text;
            }
            catch (Exception exception)
            {
                LogOnce(exception);
                Notifications.Show(L.T("复制失败（剪贴板不可用）", "copy failed (clipboard unavailable)"), false);
                return;
            }

            Notifications.Show(L.T("调试日志已复制（", "debug log copied (") + DebugBuffer.Count +
                              L.T(" 条）", " entries)"), true);
        }

        private static void LogOnce(Exception exception)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            LivePlugin.Log?.LogError("[DebugPanel] " + exception);
        }
    }
}
