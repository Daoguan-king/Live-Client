// 「输入法测试」调试窗口（HUD 元素，与 DebugPanel / PickerWindow 同一套打开方式）。
//
// 目的：用户反馈中文输入法一直无法调用。本窗口并列多种「可能让中文输入法工作」的输入方案，
// 每项一个输入框 + 「收到: <文本>」+ 状态行，用户逐项试中文输入后把结果告诉作者。
//
// 方案：
//   a) 自绘编辑框：Event.current.character + Input.inputString（ClickGUI 现有输入框的同一套，基线）
//   b) Unity IMGUI 原生 GUI.TextField（按 Event.current 每趟画，Windows 上内置支持 IME）
//   c) uGUI UnityEngine.UI.InputField：运行时反射建临时 Canvas + GraphicRaycaster + EventSystem。
//      GameInputBlocker 在本插件要鼠标时会停掉游戏 EventSystem；而 uGUI 的 EventSystem.Update 在
//      current != this 时直接 return（UnityEngine.UI EventSystem::Update IL_0000-000d）。所以 uGUI 方案
//      必须显式「启用」：启用期间把输入闩从 HudLayer 临时释放（Plugin.SyncInputLock 随即将
//      GameInputBlocker.Blocked 置 false，RestoreEventSystem 会把游戏 EventSystem 启用），必要时自建一个
//      临时 EventSystem 并把它设为 EventSystem.current；停用/关窗销毁临时对象、把输入闩还回去。
//   d) Input.imeCompositionMode（On/Off 切换）+ Input.compositionString / Input.imeIsSelected 观察
//   e) Win32 IMM32：ImmGetContext / ImmGetCompositionStringW(GCS_COMPSTR) 读合成串，
//      ImmSetCompositionWindow 把候选窗定位到本项测试框，可把读到的合成串提交进本项缓冲
//   f) Win32 原生 EDIT 子窗口：CreateWindowExW("EDIT") 挂在游戏 HWND 下、覆盖在本项测试框位置上，
//      原生控件自带完整 IME；WM_GETTEXT 轮询读取文本；「覆盖到测试框上」重新贴合并聚焦
//   g) 剪贴板兜底：GUIUtility.systemCopyBuffer 粘贴按钮 + Ctrl+V
//   h) TouchScreenKeyboard.Open（桌面多半无效，写了无害）
//
// 约束：所有外部调用（IMGUI/uGUI 反射/Win32/剪贴板/键盘）各自 try/catch，只记一次日志，绝不抛到 OnGUI。
// 窗口是 HudLayer 的 IHudElement：从 ClickGUI 的「界面设置 → 输入法测试」打开时先收起 ClickGUI（同 DebugPanel），
// 之后在 HudLayer.Render（ClickGui.Render 之前）每趟 OnGUI（含 Layout）绘制，鼠标优先级高于 ClickGUI 窗口。

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Live.Core;
using Live.GUI.Hud;
using UnityEngine;
using UGUI = UnityEngine.GUI;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    internal static class ImeTestWindow
    {
        // ───────────────────────── 常量 ─────────────────────────
        private const float WidthBase = 760f;
        private const int MaxText = 400;

        // Win32 常量
        private const uint WS_CHILD = 0x40000000u;
        private const uint WS_VISIBLE = 0x10000000u;
        private const uint WS_BORDER = 0x00800000u;
        private const uint WS_TABSTOP = 0x00010000u;
        private const uint ES_AUTOHSCROLL = 0x0080u;
        private const uint WM_SETFONT = 0x0030u;
        private const uint WM_GETTEXT = 0x000Du;
        private const uint WM_GETTEXTLENGTH = 0x000Eu;
        private const uint SWP_NOZORDER = 0x0004u;
        private const uint SWP_NOACTIVATE = 0x0010u;
        private const int SW_SHOW = 5;
        private const int DEFAULT_GUI_FONT = 17;
        private const int GCS_COMPSTR = 0x0008;
        private const int CFS_POINT = 0x0002;

        // ───────────────────────── 窗口状态 ─────────────────────────
        private static bool _open;
        private static bool _closeGuiPending;
        private static float _x = float.NaN;
        private static float _y = float.NaN;
        private static float _scroll;
        private static float _contentHeight;
        private static bool _dragging;
        private static Vector2 _dragOffset;
        private static int _clickFrame = -1;
        private static int _wheelFrame = -1;
        private static bool _scrollDragging;
        private static float _scrollGrab;
        private static int _scrollStartFrame = -1;
        private static bool _cursorSaved;
        private static CursorLockMode _savedLock;
        private static bool _savedVisible;

        private static readonly List<string> Lines = new List<string>(8);
        private static readonly HashSet<string> LoggedErrors = new HashSet<string>();
        private static readonly HashSet<string> LoggedTexts = new HashSet<string>();

        private sealed class HudProxy : IHudElement
        {
            public bool Visible { get { return _open; } }
            public void Draw() { DrawCore(true); }
        }

        private static readonly HudProxy Proxy = new HudProxy();

        // ───────────────────────── 各方案状态 ─────────────────────────
        private static int _focus;                 // 0=无，1=a，7=g（自绘输入框的键盘焦点）
        private static string _bufA = string.Empty;
        private static int _aCharCount;
        private static int _aInputCount;
        private static int _aCharFrame = -1;
        private static int _aInputFrame = -1;
        private static string _imguiText = string.Empty;
        private static GUIStyle _imguiStyle;
        private static string _compString = string.Empty;
        private static string _bufD = string.Empty;
        private static string _immComp = string.Empty;
        private static string _bufE = string.Empty;
        private static string _immStatus = string.Empty;
        private static int _immFrame = -1;
        private static int _immTick;
        private static Rect _eRectScreen;
        private static IntPtr _editHwnd = IntPtr.Zero;
        private static bool _editFailed;
        private static string _editText = string.Empty;
        private static string _editStatus = string.Empty;
        private static int _editX = int.MinValue;
        private static int _editY = int.MinValue;
        private static int _editW = int.MinValue;
        private static int _editH = int.MinValue;
        private static int _editFrame = -1;
        private static string _bufG = string.Empty;
        private static TouchScreenKeyboard _tsk;
        private static string _tskText = string.Empty;
        private static string _tskStatus = string.Empty;

        // uGUI（方案 c）：全部反射访问（Live.csproj 不引用 UnityEngine.UI / UIModule）
        private static bool _uguiArmed;
        private static bool _uguiFailed;
        private static string _uguiStatus = string.Empty;
        private static string _uguiText = string.Empty;
        private static GameObject _uguiCanvasGo;
        private static GameObject _uguiFieldGo;
        private static object _uguiField;
        private static PropertyInfo _uguiFieldText;
        private static GameObject _uguiEventSystemGo;
        private static object _uguiEventSystem;
        private static Type _uguiEsType;
        private static PropertyInfo _uguiEsCurrent;
        private static Rect _uguiRect;
        private static bool _uguiShown = true;
        private static bool _editShown = true;

        // ───────────────────────── 入口 ─────────────────────────

        internal static bool IsOpen { get { return _open; } }

        internal static void Toggle()
        {
            if (_open) Close();
            else Open();
        }

        /// <summary>供 ClickGuiManager.RenderFrame 调用：ClickGUI 仍可见的这一趟先跳过（窗口循环已先吃过鼠标），
        /// 下一趟 HUD 阶段由 Proxy 收起 ClickGUI 后绘制。与 Draw(GuiContext) 等价。</summary>
        internal static void Draw()
        {
            if (!_open || _closeGuiPending) return;
            DrawCore(false);
        }

        /// <summary>带 GuiContext 的重载（Lead 接入时可用）：本窗口不依赖 GuiContext，等价于 Draw()。</summary>
        internal static void Draw(GuiContext ctx)
        {
            Draw();
        }

        internal static void Render(GuiContext ctx)
        {
            Draw();
        }

        internal static void Open()
        {
            if (_open) return;
            try
            {
                _open = true;
                _closeGuiPending = false;
                _scroll = 0f;
                _dragging = false;
                _scrollDragging = false;
                _focus = 0;
                _x = float.NaN;
                _y = float.NaN;
                _cursorSaved = true;
                _savedLock = Cursor.lockState;
                _savedVisible = Cursor.visible;
                HudLayer.Register(Proxy);
                HudLayer.RequestInput(Proxy);

                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                _closeGuiPending = gui != null && gui.Visible;
            }
            catch (Exception exception)
            {
                Close();
                LogOnce("open", exception);
            }
        }

        internal static void Close()
        {
            _open = false;
            _closeGuiPending = false;
            _dragging = false;
            _scroll = 0f;
            _scrollDragging = false;
            _focus = 0;
            _uguiArmed = false;
            try { HudLayer.Unregister(Proxy); } catch (Exception exception) { LogOnce("unregister", exception); }
            try { HudLayer.ReleaseInput(Proxy); } catch (Exception exception) { LogOnce("release-input", exception); }
            try { DisableUgui(); } catch (Exception exception) { LogOnce("ugui-close", exception); }
            try { DestroyEdit(); } catch (Exception exception) { LogOnce("edit-close", exception); }
            try { if (_tsk != null) _tsk.active = false; } catch (Exception exception) { LogOnce("tsk-close", exception); }
            _tsk = null;
            _tskStatus = string.Empty;
            _tskText = string.Empty;
            try
            {
                if (_cursorSaved)
                {
                    _cursorSaved = false;
                    Cursor.lockState = _savedLock;
                    Cursor.visible = _savedVisible;
                }
            }
            catch (Exception exception) { LogOnce("cursor-restore", exception); }
        }

        private static void DrawCore(bool fromHud)
        {
            if (!_open) return;
            Event e = Event.current;
            if (e == null) return;

            if (fromHud)
            {
                if (_closeGuiPending)
                {
                    _closeGuiPending = false;
                    HideClickGui();
                }
                else if (ClickGuiVisible())
                {
                    Close();   // 玩家重新打开了 ClickGUI：让它接管（同 PickerWindow / MusicWindow）
                    return;
                }
            }
            else if (ClickGuiVisible())
            {
                return;
            }

            try
            {
                DrawFrame(e);
            }
            catch (Exception exception)
            {
                LogOnce("draw", exception);
            }
        }

        private static bool ClickGuiVisible()
        {
            try
            {
                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                return gui != null && gui.Visible;
            }
            catch (Exception) { return false; }
        }

        private static void HideClickGui()
        {
            try
            {
                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                if (gui != null && gui.Visible) gui.Toggle();
            }
            catch (Exception exception) { LogOnce("hide-gui", exception); }
        }

        // ───────────────────────── 绘制主帧 ─────────────────────────

        private static void DrawFrame(Event e)
        {
            float scale = Mathf.Max(0.5f, Theme.Scale);
            float pad = Mathf.Max(4f, Theme.Padding * 2f);
            float titleH = Theme.TitleBarHeight;
            float rowH = Theme.OptionRowHeight;
            float boxH = Theme.TextBoxHeight;
            float gap = Mathf.Max(3f, Theme.Padding * 1.5f);

            float width = Mathf.Min(WidthBase * scale, Mathf.Max(260f, Screen.width - 16f));
            float inner = Mathf.Max(40f, width - pad * 2f);

            // 顶部提示行数（与 DrawBody 用同一套换行，行数一致）
            int hintLines = 1;
            try
            {
                Wrap(L.K("ime_hint"), GuiStyles.Left, inner);
                hintLines = Mathf.Max(1, Lines.Count);
            }
            catch (Exception exception) { LogOnce("hint-wrap", exception); }

            // 8 个方案块：标题行 + 输入行 + 结果行 + 间隔；c 额外一行警告（始终占位）
            float block = rowH + boxH + gap + rowH + pad;
            _contentHeight = 8f + hintLines * rowH + pad + 8f * block + rowH + pad;

            float maxHeight = Mathf.Max(titleH + rowH * 6f, Screen.height * 0.94f);
            float height = Mathf.Min(titleH + _contentHeight + pad, maxHeight);
            float bodyH = Mathf.Max(1f, height - titleH - pad);
            float maxScroll = Mathf.Max(0f, _contentHeight - bodyH);
            _scroll = Mathf.Clamp(_scroll, 0f, maxScroll);

            if (float.IsNaN(_x) || float.IsNaN(_y))
            {
                _x = Mathf.Max(4f, (Screen.width - width) * 0.5f);
                _y = Mathf.Max(4f, (Screen.height - height) * 0.5f);
            }
            _x = Mathf.Clamp(_x, 0f, Mathf.Max(0f, Screen.width - width));
            _y = Mathf.Clamp(_y, 0f, Mathf.Max(0f, Screen.height - height));

            Rect panel = new Rect(_x, _y, width, height);
            Vector2 mouse = Pointer();

            // 光标：窗口开着就保证可见/不锁定（关窗恢复）
            try
            {
                if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
                if (!Cursor.visible) Cursor.visible = true;
            }
            catch (Exception exception) { LogOnce("cursor-live", exception); }

            Rect title = new Rect(panel.x, panel.y, panel.width, titleH);
            float closeSize = titleH;
            Rect close = new Rect(title.xMax - closeSize, title.y, closeSize, closeSize);

            // 标题栏 / 关闭按钮（先处理点击，再处理拖动）
            if (Clicked(close, mouse))
            {
                Close();
                return;
            }
            HandleTitleDrag(e, title, panel, mouse, close);

            Rect body = new Rect(panel.x + pad, panel.y + titleH, inner, bodyH);
            if (e.type == EventType.ScrollWheel && body.Contains(mouse) && maxScroll > 0f && _wheelFrame != Time.frameCount)
            {
                _wheelFrame = Time.frameCount;
                // 与 Window.cs 的滚轮方向同一语义：滚轮向上 = 内容上移（_scroll 减小），反转时取反。
                float dir = e.delta.y > 0f ? -1f : 1f;
                if (ClickGuiManager.ScrollInverted) dir = -dir;
                _scroll = Mathf.Clamp(_scroll + dir * rowH * 2f, 0f, maxScroll);
                e.Use();
            }

            // 滚动条交互先于 DrawBody 里的控件：抓取带贴内容区右缘，先命中并 e.Use()/占 _clickFrame，不点穿到下层。
            HandleScrollBar(e, body, mouse, maxScroll, rowH);

            GD.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Max(0.92f, Theme.Opacity)));
            GD.Border(panel, Theme.WindowOutline, Theme.OutlineWidth);
            GD.Fill(title, Theme.TitleBackground);
            GD.Text(new Rect(title.x + Theme.Padding * 2f, title.y,
                    Mathf.Max(0f, title.width - closeSize - Theme.Padding * 4f), title.height),
                L.K("ime_test"), GuiStyles.Center, Theme.WithAlpha(Color.black, 0.85f));

            bool closeHot = close.Contains(mouse);
            if (closeHot) GD.Fill(close, Theme.WithAlpha(Color.black, 0.25f));
            GD.Text(close, "×", GuiStyles.Center, Theme.WithAlpha(Color.black, 0.9f));

            HandleTyping(e);
            if (!_open) return;   // Esc 在无焦点时关掉了窗口（Close 里已经清掉资源，不再继续画这一趟）

            Vector2 localMouse = mouse - new Vector2(body.x, body.y);
            UGUI.BeginGroup(body);
            try
            {
                DrawBody(body, localMouse, e);
            }
            finally
            {
                UGUI.EndGroup();
            }

            // 细滚动条（仅当内容超出可见区）
            if (maxScroll > 0f && bodyH > rowH)
            {
                float tw = Theme.ScrollTrackWidth;
                float thumbH, span;
                ScrollGeometry(body, rowH, out thumbH, out span);
                float t = Mathf.Clamp01(_scroll / maxScroll);
                GD.Fill(new Rect(body.xMax - tw, body.y, tw, bodyH), Theme.WithAlpha(Color.black, 0.35f));
                GD.Fill(new Rect(body.xMax - tw, body.y + span * t, tw, thumbH),
                    Theme.WithAlpha(Theme.Accent, _scrollDragging ? 1f : 0.85f));
            }
        }

        /// <summary>滚动条几何（屏幕坐标）：滑块高按可见比例、至少 rowH*0.8，并夹在内容区高度内；span 为滑块行程。</summary>
        private static void ScrollGeometry(Rect body, float rowH, out float thumbH, out float span)
        {
            float ratio = Mathf.Clamp01(body.height / Mathf.Max(1f, _contentHeight));
            thumbH = Mathf.Min(body.height, Mathf.Max(rowH * 0.8f, body.height * ratio));
            span = Mathf.Max(1f, body.height - thumbH);
        }

        /// <summary>
        /// 内容区垂直滚动条交互：抓取带 = max(轨道宽, 8*Scale)，先于 DrawBody 里的控件命中。
        /// 滑块：MouseDown 抓住，之后每趟用 Input.GetMouseButton(0)/Pointer() 轮询续拖（本游戏 OnGUI 的
        /// MouseDrag/MouseUp 事件不可靠，理由同 SettingsPopup.Slider），指针移出窗口也继续跟随，松手结束。
        /// 轨道空白：翻一页（page = max(rowH, bodyH - rowH)），方向由点击在滑块上方/下方决定。
        /// </summary>
        private static void HandleScrollBar(Event e, Rect body, Vector2 mouse, float maxScroll, float rowH)
        {
            if (e == null) return;

            float thumbH, span;
            ScrollGeometry(body, rowH, out thumbH, out span);
            float t = maxScroll <= 0f ? 0f : Mathf.Clamp01(_scroll / maxScroll);
            float thumbY = body.y + span * t;

            if (_scrollDragging)
            {
                if (e.type == EventType.MouseUp || (Time.frameCount != _scrollStartFrame && !Input.GetMouseButton(0)))
                {
                    _scrollDragging = false;
                    _scrollStartFrame = -1;
                    return;
                }
                if (maxScroll <= 0f)
                {
                    _scrollDragging = false;
                    return;
                }
                float nt = Mathf.Clamp01((Pointer().y - _scrollGrab - body.y) / span);
                _scroll = Mathf.Clamp(nt * maxScroll, 0f, maxScroll);
                return;
            }

            if (maxScroll <= 0f) return;
            if (e.type != EventType.MouseDown || e.button != 0) return;
            if (_clickFrame == Time.frameCount) return;

            float zone = Mathf.Max(Theme.ScrollTrackWidth, 8f * Theme.Scale);
            Rect zoneHit = new Rect(body.xMax - zone, body.y, zone, body.height);
            if (!zoneHit.Contains(mouse)) return;

            Rect thumbHit = new Rect(body.xMax - zone, thumbY, zone, thumbH);
            _clickFrame = Time.frameCount;
            if (thumbHit.Contains(mouse))
            {
                _scrollDragging = true;
                _scrollStartFrame = Time.frameCount;
                _scrollGrab = Pointer().y - thumbY;
            }
            else
            {
                float page = Mathf.Max(rowH, body.height - rowH);
                _scroll = Mathf.Clamp(_scroll + (mouse.y < thumbY ? -page : page), 0f, maxScroll);
            }
            e.Use();
        }

        private static void HandleTitleDrag(Event e, Rect title, Rect panel, Vector2 mouse, Rect close)
        {
            if (_dragging)
            {
                if (!Input.GetMouseButton(0))
                {
                    _dragging = false;
                }
                else
                {
                    Vector2 p = Pointer();
                    _x = Mathf.Clamp(p.x - _dragOffset.x, 0f, Mathf.Max(0f, Screen.width - panel.width));
                    _y = Mathf.Clamp(p.y - _dragOffset.y, 0f, Mathf.Max(0f, Screen.height - panel.height));
                    return;
                }
            }

            if (e.type == EventType.MouseDown && e.button == 0 && title.Contains(mouse) && !close.Contains(mouse))
            {
                _dragging = true;
                _dragOffset = mouse - new Vector2(_x, _y);
            }
        }

        // ───────────────────────── 内容绘制 ─────────────────────────

        private static void DrawBody(Rect view, Vector2 mouse, Event e)
        {
            float scale = Mathf.Max(0.5f, Theme.Scale);
            float pad = Mathf.Max(4f, Theme.Padding * 2f);
            float rowH = Theme.OptionRowHeight;
            float boxH = Theme.TextBoxHeight;
            float gap = Mathf.Max(3f, Theme.Padding * 1.5f);
            float bw = Mathf.Max(56f, 74f * scale);
            float inner = view.width;
            Vector2 screenOrigin = new Vector2(view.x, view.y);
            float y = 8f - _scroll;

            // ── 顶部提示 ──
            string hint = L.K("ime_hint");
            Wrap(hint, GuiStyles.Left, inner);
            for (int i = 0; i < Lines.Count; i++)
            {
                GD.Text(new Rect(0f, y, inner, rowH), Lines[i], GuiStyles.Left, Theme.Text);
                y += rowH;
            }
            y += pad;

            // ══════════ a) 自绘编辑框 ══════════
            {
                string state = L.K("ime_focus") + (_focus == 1 ? L.K("ime_yes") : L.K("ime_no"))
                    + " · char=" + _aCharCount + " inputString=" + _aInputCount;
                y = BlockHeader(y, inner, L.K("ime_scheme_a"), state);
                Rect box = new Rect(0f, y, inner, boxH);
                DrawBox(box, _bufA, _focus == 1);
                if (Clicked(box, mouse)) _focus = 1;
                y += boxH + gap;
                DrawResult(y, inner, _bufA, rowH);
                y += rowH + pad;
            }

            // ══════════ b) Unity IMGUI 原生 TextField ══════════
            {
                string state = "keyboardControl=" + SafeKeyboardControl();
                y = BlockHeader(y, inner, L.K("ime_scheme_b"), state);
                Rect box = new Rect(0f, y, Mathf.Max(1f, inner - bw - gap), boxH);
                try
                {
                    GUIStyle style = ImguiStyle();
                    UGUI.SetNextControlName("LiveImeTestB");
                    string next = style != null ? UGUI.TextField(box, _imguiText, style) : UGUI.TextField(box, _imguiText);
                    if (next != null && !string.Equals(next, _imguiText, StringComparison.Ordinal))
                    {
                        _imguiText = next;
                        LogResultOnce("b", next);
                    }
                }
                catch (Exception exception) { LogOnce("imgui-field", exception); }
                Rect focusBtn = new Rect(inner - bw, y + (boxH - Theme.ButtonHeight) * 0.5f, bw, Theme.ButtonHeight);
                if (Button(focusBtn, L.K("ime_btn_focus"), mouse))
                {
                    try { UGUI.FocusControl("LiveImeTestB"); } catch (Exception exception) { LogOnce("imgui-focus", exception); }
                }
                y += boxH + gap;
                DrawResult(y, inner, _imguiText, rowH);
                y += rowH + pad;
            }

            // ══════════ c) uGUI InputField ══════════
            {
                float bw2 = Mathf.Max(84f, 118f * scale);
                string state = _uguiArmed ? ("On · " + _uguiStatus) : (_uguiFailed ? _uguiStatus : L.K("ime_off"));
                y = BlockHeader(y, inner, L.K("ime_scheme_c"), state);
                Rect box = new Rect(0f, y, Mathf.Max(1f, inner - bw2 - gap), boxH);
                DrawBox(box, _uguiArmed ? _uguiText : L.K("ime_empty"), false);
                _uguiRect = new Rect(screenOrigin.x + box.x, screenOrigin.y + box.y, box.width, box.height);
                if (Button(new Rect(inner - bw2, y + (boxH - Theme.ButtonHeight) * 0.5f, bw2, Theme.ButtonHeight),
                        _uguiArmed ? L.K("ime_btn_disable_ugui") : L.K("ime_btn_enable_ugui"), mouse))
                {
                    if (_uguiArmed) DisarmUgui();
                    else ArmUgui();
                }
                if (_uguiArmed) PollUgui(box.y + box.height > 0f && box.y < view.height);
                y += boxH + gap;
                DrawResult(y, inner, _uguiArmed ? _uguiText : string.Empty, rowH);
                y += rowH;
                GD.Text(new Rect(0f, y, inner, rowH), L.K("ime_ugui_warn"), GuiStyles.Left,
                    _uguiArmed ? Theme.Disabled : Theme.TextDim);
                y += rowH + pad;
            }

            // ══════════ d) Input.imeCompositionMode / compositionString / imeIsSelected ══════════
            {
                string comp = string.Empty;
                bool selected = false;
                IMECompositionMode mode = IMECompositionMode.Auto;
                try { comp = Input.compositionString ?? string.Empty; } catch (Exception exception) { LogOnce("ime-comp", exception); }
                try { selected = Input.imeIsSelected; } catch (Exception exception) { LogOnce("ime-selected", exception); }
                try { mode = Input.imeCompositionMode; } catch (Exception exception) { LogOnce("ime-mode", exception); }
                _compString = comp;
                string state = "mode=" + mode + " · selected=" + selected;
                y = BlockHeader(y, inner, L.K("ime_scheme_d"), state);
                float bwOn = Mathf.Max(42f, 52f * scale);
                float bwApply = Mathf.Max(84f, 100f * scale);
                float buttonsW = bwOn * 2f + bwApply + gap * 3f;
                Rect box = new Rect(0f, y, Mathf.Max(1f, inner - buttonsW), boxH);
                DrawBox(box, string.IsNullOrEmpty(comp) ? L.K("ime_empty") : comp, false);
                float bx = box.xMax + gap;
                float by = y + (boxH - Theme.ButtonHeight) * 0.5f;
                if (Button(new Rect(bx, by, bwOn, Theme.ButtonHeight), L.K("ime_btn_ime_on"), mouse))
                {
                    try { Input.imeCompositionMode = IMECompositionMode.On; } catch (Exception exception) { LogOnce("ime-on", exception); }
                }
                bx += bwOn + gap;
                if (Button(new Rect(bx, by, bwOn, Theme.ButtonHeight), L.K("ime_btn_ime_off"), mouse))
                {
                    try { Input.imeCompositionMode = IMECompositionMode.Off; } catch (Exception exception) { LogOnce("ime-off", exception); }
                }
                bx += bwOn + gap;
                if (Button(new Rect(bx, by, bwApply, Theme.ButtonHeight), L.K("ime_btn_apply_comp"), mouse))
                {
                    _bufD = Append(_bufD, _compString);
                    LogResultOnce("d", _bufD);
                }
                y += boxH + gap;
                DrawResult(y, inner, _bufD, rowH);
                y += rowH + pad;
            }

            // ══════════ e) Win32 IMM32 ══════════
            {
                float bwApply = Mathf.Max(84f, 100f * scale);
                Rect box = new Rect(0f, y + rowH, Mathf.Max(1f, inner - bwApply - gap), boxH);
                _eRectScreen = new Rect(screenOrigin.x + box.x, screenOrigin.y + box.y, box.width, box.height);
                PollImm();
                y = BlockHeader(y, inner, L.K("ime_scheme_e"), _immStatus);
                box = new Rect(0f, y, Mathf.Max(1f, inner - bwApply - gap), boxH);
                DrawBox(box, string.IsNullOrEmpty(_immComp) ? L.K("ime_empty") : _immComp, false);
                if (Button(new Rect(inner - bwApply, y + (boxH - Theme.ButtonHeight) * 0.5f, bwApply, Theme.ButtonHeight),
                        L.K("ime_btn_apply_comp"), mouse))
                {
                    _bufE = Append(_bufE, _immComp);
                    LogResultOnce("e", _bufE);
                }
                y += boxH + gap;
                DrawResult(y, inner, _bufE, rowH);
                y += rowH + pad;
            }

            // ══════════ f) Win32 原生 EDIT 子窗口 ══════════
            {
                float bwApply = Mathf.Max(100f, 124f * scale);
                y = BlockHeader(y, inner, L.K("ime_scheme_f"), _editStatus);
                Rect box = new Rect(0f, y, Mathf.Max(1f, inner - bwApply - gap), boxH);
                Rect screenBox = new Rect(screenOrigin.x + box.x, screenOrigin.y + box.y, box.width, box.height);
                PollEdit(screenBox, box.y + box.height > 0f && box.y < view.height);
                DrawBox(box, _editHwnd != IntPtr.Zero ? string.Empty : L.K("ime_scheme_f_box"), false);
                if (Button(new Rect(inner - bwApply, y + (boxH - Theme.ButtonHeight) * 0.5f, bwApply, Theme.ButtonHeight),
                        L.K("ime_btn_over_testbox"), mouse))
                {
                    FocusEdit(screenBox);
                }
                y += boxH + gap;
                DrawResult(y, inner, _editText, rowH);
                y += rowH + pad;
            }

            // ══════════ g) 剪贴板兜底 ══════════
            {
                float bwPaste = Mathf.Max(84f, 104f * scale);
                y = BlockHeader(y, inner, L.K("ime_scheme_g"), L.K("ime_clipboard_hint"));
                Rect box = new Rect(0f, y, Mathf.Max(1f, inner - bwPaste - gap), boxH);
                DrawBox(box, _bufG, _focus == 7);
                if (Clicked(box, mouse)) _focus = 7;
                if (Button(new Rect(inner - bwPaste, y + (boxH - Theme.ButtonHeight) * 0.5f, bwPaste, Theme.ButtonHeight),
                        L.K("ime_btn_paste"), mouse))
                {
                    _focus = 7;
                    PasteInto(ref _bufG);
                    LogResultOnce("g", _bufG);
                }
                y += boxH + gap;
                DrawResult(y, inner, _bufG, rowH);
                y += rowH + pad;
            }

            // ══════════ h) TouchScreenKeyboard ══════════
            {
                PollTsk();
                float bwTsk = Mathf.Max(100f, 122f * scale);
                y = BlockHeader(y, inner, L.K("ime_scheme_h"), _tskStatus);
                Rect box = new Rect(0f, y, Mathf.Max(1f, inner - bwTsk - gap), boxH);
                DrawBox(box, _tskText, false);
                if (Button(new Rect(inner - bwTsk, y + (boxH - Theme.ButtonHeight) * 0.5f, bwTsk, Theme.ButtonHeight),
                        L.K("ime_btn_tsk"), mouse))
                {
                    OpenTsk();
                }
                y += boxH + gap;
                DrawResult(y, inner, _tskText, rowH);
                y += rowH + pad;
            }
        }

        private static float BlockHeader(float y, float inner, string title, string state)
        {
            float rowH = Theme.OptionRowHeight;
            float stateWidth = Mathf.Min(inner * 0.45f, 280f * Mathf.Max(0.5f, Theme.Scale));
            GD.Text(new Rect(0f, y, Mathf.Max(0f, inner - stateWidth - Theme.Padding * 2f), rowH), title,
                GuiStyles.Left, Theme.Accent);
            if (!string.IsNullOrEmpty(state))
                GD.Text(new Rect(inner - stateWidth, y, stateWidth, rowH), state, GuiStyles.Right, Theme.TextDim);
            return y + rowH;
        }

        private static void DrawBox(Rect r, string text, bool focused)
        {
            GD.Fill(r, Theme.WithAlpha(Color.black, 0.6f));
            GD.Border(r, focused ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            Rect inner = new Rect(r.x + Theme.Padding * 2f, r.y, Mathf.Max(0f, r.width - Theme.Padding * 4f), r.height);
            GD.Text(inner, text ?? string.Empty, GuiStyles.Left, Theme.Text);
        }

        private static void DrawResult(float y, float inner, string text, float rowH)
        {
            string shown = L.K("ime_received") + (string.IsNullOrEmpty(text) ? L.K("ime_empty") : text);
            GD.Text(new Rect(0f, y, inner, rowH), shown, GuiStyles.Left,
                string.IsNullOrEmpty(text) ? Theme.TextDim : Theme.Enabled);
        }

        private static bool Button(Rect area, string label, Vector2 mouse)
        {
            bool hot = area.Contains(mouse);
            GD.Fill(area, Theme.WithAlpha(hot ? Theme.Accent : Color.black, hot ? 0.55f : 0.45f));
            GD.Border(area, hot ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            GD.Text(area, label, GuiStyles.Center, Theme.Text);
            return Clicked(area, mouse);
        }

        private static bool Clicked(Rect area, Vector2 mouse)
        {
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return false;
            if (!area.Contains(mouse)) return false;
            if (_clickFrame == Time.frameCount) return false;   // 一帧多趟 OnGUI：一次点击只触发一次
            _clickFrame = Time.frameCount;
            e.Use();
            return true;
        }

        private static Vector2 Pointer()
        {
            Vector3 p = Input.mousePosition;
            return new Vector2(p.x, Screen.height - p.y);
        }

        private static string SafeKeyboardControl()
        {
            try { return UnityEngine.GUIUtility.keyboardControl.ToString(); } catch (Exception) { return "?"; }
        }

        // ───────────────────────── 自绘输入框的键盘（a / g）─────────────────────────

        private static void HandleTyping(Event e)
        {
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
            {
                if (_focus != 0) { _focus = 0; e.Use(); }
                else { e.Use(); Close(); }
                return;
            }

            if (e.type == EventType.KeyDown && (_focus == 1 || _focus == 7))
            {
                bool used = false;
                if ((e.control || e.command) && e.keyCode == KeyCode.V)
                {
                    if (_focus == 1) { PasteInto(ref _bufA); LogResultOnce("a", _bufA); }
                    else { PasteInto(ref _bufG); LogResultOnce("g", _bufG); }
                    used = true;
                }
                else if (e.keyCode == KeyCode.Backspace)
                {
                    if (_focus == 1) _bufA = TrimLast(_bufA);
                    else _bufG = TrimLast(_bufG);
                    used = true;
                }
                else
                {
                    char c = e.character;
                    if (c != '\0' && !char.IsControl(c))
                    {
                        if (_focus == 1)
                        {
                            _bufA = Append(_bufA, c.ToString());
                            _aCharCount++;
                            _aCharFrame = Time.frameCount;
                            LogResultOnce("a", _bufA);
                        }
                        else
                        {
                            _bufG = Append(_bufG, c.ToString());
                            LogResultOnce("g", _bufG);
                        }
                        used = true;
                    }
                }
                if (used) e.Use();
            }

            // Input.inputString 通道（只在 a 聚焦时）：同一帧只消费一次（一帧多趟 OnGUI 会重复读到同一个串）
            if (_focus == 1 && _aInputFrame != Time.frameCount && _aCharFrame != Time.frameCount)
            {
                string input = null;
                try { input = Input.inputString; } catch (Exception) { }
                if (!string.IsNullOrEmpty(input))
                {
                    _aInputFrame = Time.frameCount;
                    for (int i = 0; i < input.Length; i++)
                    {
                        char c = input[i];
                        if (char.IsControl(c)) continue;
                        _bufA = Append(_bufA, c.ToString());
                        _aInputCount++;
                    }
                    LogResultOnce("a", _bufA);
                }
            }
        }

        private static void PasteInto(ref string buffer)
        {
            string clip;
            try { clip = UnityEngine.GUIUtility.systemCopyBuffer; }
            catch (Exception exception) { LogOnce("clipboard", exception); return; }
            if (string.IsNullOrEmpty(clip)) return;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < clip.Length && sb.Length < MaxText; i++)
            {
                char c = clip[i];
                if (c == '\r' || c == '\n' || c == '\t') continue;
                if (char.IsControl(c)) continue;
                sb.Append(c);
            }
            if (sb.Length > 0) buffer = Append(buffer, sb.ToString());
        }

        private static string Append(string buffer, string insert)
        {
            if (string.IsNullOrEmpty(insert)) return buffer ?? string.Empty;
            string b = buffer ?? string.Empty;
            if (b.Length >= MaxText) return b;
            int room = MaxText - b.Length;
            return b + (insert.Length > room ? insert.Substring(0, room) : insert);
        }

        private static string TrimLast(string buffer)
        {
            if (string.IsNullOrEmpty(buffer)) return string.Empty;
            int cut = buffer.Length - 1;
            if (cut > 0 && char.IsLowSurrogate(buffer[cut]) && char.IsHighSurrogate(buffer[cut - 1])) cut--;
            return buffer.Substring(0, cut);
        }

        // ───────────────────────── b) IMGUI 原生 TextField 样式 ─────────────────────────

        private static GUIStyle ImguiStyle()
        {
            int size = GuiStyles.BaseSize;
            if (_imguiStyle != null && _imguiStyle.fontSize == size) return _imguiStyle;
            try
            {
                GUIStyle skin = UGUI.skin != null ? UGUI.skin.textField : null;
                GUIStyle style = skin != null ? new GUIStyle(skin) : new GUIStyle();
                style.fontSize = size;
                Font font = GuiStyles.GetFont(size);
                if (font != null) style.font = font;
                style.wordWrap = false;
                style.alignment = TextAnchor.MiddleLeft;
                style.richText = false;
                style.clipping = TextClipping.Clip;
                style.padding = new RectOffset(6, 6, 2, 2);
                style.normal.textColor = Color.white;
                _imguiStyle = style;
                return style;
            }
            catch (Exception exception)
            {
                LogOnce("imgui-style", exception);
                _imguiStyle = null;
                return null;
            }
        }

        // ───────────────────────── c) uGUI InputField（反射）─────────────────────────

        private static void ArmUgui()
        {
            if (_uguiArmed) return;
            _uguiFailed = false;
            _uguiArmed = true;
            // 1) 临时放开输入闩：Plugin.SyncInputLock 下一帧把 GameInputBlocker.Blocked 置 false，
            //    GameInputBlocker.RestoreEventSystem() 会把游戏自己的 EventSystem 重新启用。
            try { HudLayer.ReleaseInput(Proxy); } catch (Exception exception) { LogOnce("ugui-release", exception); }
            try
            {
                EnsureUgui();
                if (_uguiField == null)
                {
                    // 建不起来（缺类型/反射失败）：立刻把输入闩还回去，不能停在「armed 但没控件」的状态。
                    _uguiFailed = true;
                    if (string.IsNullOrEmpty(_uguiStatus)) _uguiStatus = "failed";
                    DisarmUgui();
                }
            }
            catch (Exception exception)
            {
                _uguiFailed = true;
                _uguiStatus = exception.GetType().Name;
                LogOnce("ugui-arm", exception);
                DisarmUgui();
            }
        }

        private static void DisarmUgui()
        {
            bool was = _uguiArmed;
            _uguiArmed = false;
            try { DisableUgui(); } catch (Exception exception) { LogOnce("ugui-disable", exception); }
            // 2) 把输入闩还回去（窗口还开着的话）：Plugin 下一帧把 Blocked 置 true，游戏 EventSystem 重新被管控。
            if (was && _open)
            {
                try { HudLayer.RequestInput(Proxy); } catch (Exception exception) { LogOnce("ugui-reacquire", exception); }
            }
        }

        private static Type FindType(string typeName, string assemblyName)
        {
            try
            {
                Type t = Type.GetType(typeName + ", " + assemblyName, false);
                if (t != null) return t;
                Assembly[] all = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < all.Length; i++)
                {
                    try
                    {
                        Assembly asm = all[i];
                        if (asm.GetName().Name != assemblyName) continue;
                        t = asm.GetType(typeName, false);
                        if (t != null) return t;
                    }
                    catch (Exception) { }
                }
                Assembly loaded = Assembly.Load(assemblyName);
                return loaded == null ? null : loaded.GetType(typeName, false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void SetProp(object target, string name, object value)
        {
            if (target == null) return;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (p == null || !p.CanWrite) return;
                object v = value;
                if (value != null && p.PropertyType.IsEnum && !(value.GetType() == p.PropertyType))
                    v = Enum.ToObject(p.PropertyType, value);
                p.SetValue(target, v, null);
            }
            catch (Exception exception)
            {
                LogOnce("setprop:" + name, exception);
            }
        }

        private static void EnsureUgui()
        {
            if (_uguiField != null)
            {
                EnsureEventSystem();
                PositionUgui();
                return;
            }

            Type canvasType = FindType("UnityEngine.Canvas", "UnityEngine.UIModule");
            Type raycasterType = FindType("UnityEngine.UI.GraphicRaycaster", "UnityEngine.UI");
            Type imageType = FindType("UnityEngine.UI.Image", "UnityEngine.UI");
            Type textType = FindType("UnityEngine.UI.Text", "UnityEngine.UI");
            Type inputFieldType = FindType("UnityEngine.UI.InputField", "UnityEngine.UI");
            if (canvasType == null || raycasterType == null || imageType == null || textType == null || inputFieldType == null)
            {
                _uguiStatus = "missing UnityEngine.UI types";
                _uguiFailed = true;
                return;
            }

            _uguiCanvasGo = new GameObject("Live.ImeTest.Canvas", typeof(RectTransform));
            UnityEngine.Object.DontDestroyOnLoad(_uguiCanvasGo);
            Component canvas = _uguiCanvasGo.AddComponent(canvasType);
            SetProp(canvas, "renderMode", 0);          // RenderMode.ScreenSpaceOverlay = 0
            SetProp(canvas, "sortingOrder", 32000);
            _uguiCanvasGo.AddComponent(raycasterType);

            _uguiFieldGo = new GameObject("Live.ImeTest.InputField", typeof(RectTransform));
            _uguiFieldGo.transform.SetParent(_uguiCanvasGo.transform, false);
            RectTransform frt = _uguiFieldGo.transform as RectTransform;
            if (frt != null)
            {
                frt.anchorMin = new Vector2(0f, 1f);
                frt.anchorMax = new Vector2(0f, 1f);
                frt.pivot = new Vector2(0f, 1f);
                frt.anchoredPosition = Vector2.zero;
                frt.sizeDelta = new Vector2(200f, 24f);
            }
            Component image = _uguiFieldGo.AddComponent(imageType);
            SetProp(image, "color", new Color(0.06f, 0.06f, 0.06f, 0.94f));
            SetProp(image, "raycastTarget", true);

            GameObject textGo = new GameObject("Text", typeof(RectTransform));
            textGo.transform.SetParent(_uguiFieldGo.transform, false);
            RectTransform trt = textGo.transform as RectTransform;
            if (trt != null)
            {
                trt.anchorMin = new Vector2(0f, 0f);
                trt.anchorMax = new Vector2(1f, 1f);
                trt.offsetMin = new Vector2(6f, 2f);
                trt.offsetMax = new Vector2(-6f, -2f);
            }
            Component text = textGo.AddComponent(textType);
            Font font = GuiStyles.GetFont(GuiStyles.BaseSize);
            if (font != null) SetProp(text, "font", font);
            SetProp(text, "fontSize", GuiStyles.BaseSize);
            SetProp(text, "color", Color.white);
            SetProp(text, "alignment", TextAnchor.MiddleLeft);
            SetProp(text, "supportRichText", false);
            SetProp(text, "raycastTarget", false);
            SetProp(text, "horizontalOverflow", HorizontalWrapMode.Overflow);
            SetProp(text, "verticalOverflow", VerticalWrapMode.Truncate);

            Component field = _uguiFieldGo.AddComponent(inputFieldType);
            _uguiField = field;
            SetProp(field, "textComponent", text);
            SetProp(field, "targetGraphic", image);
            SetProp(field, "characterLimit", 200);
            SetProp(field, "lineType", 0);             // InputField.LineType.SingleLine = 0
            SetProp(field, "text", string.Empty);
            _uguiFieldText = inputFieldType.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
            _uguiStatus = "ready";

            EnsureEventSystem();
            PositionUgui();
        }

        private static void EnsureEventSystem()
        {
            try
            {
                Type esType = _uguiEsType ?? FindType("UnityEngine.EventSystems.EventSystem", "UnityEngine.UI");
                if (esType == null) { _uguiStatus = "missing EventSystem"; return; }
                _uguiEsType = esType;
                PropertyInfo current = _uguiEsCurrent ?? esType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                _uguiEsCurrent = current;
                object cur = null;
                if (current != null) { try { cur = current.GetValue(null, null); } catch (Exception) { } }
                if (cur != null)
                {
                    // 已有启用的 EventSystem（游戏自己的，或上一趟建好的 ours）：直接复用它（我们的 Canvas 带 GraphicRaycaster）。
                    _uguiStatus = ReferenceEquals(cur, _uguiEventSystem) ? "es=ours" : "es=game";
                    return;
                }

                if (_uguiEventSystem == null)
                {
                    Type simType = FindType("UnityEngine.EventSystems.StandaloneInputModule", "UnityEngine.UI");
                    _uguiEventSystemGo = new GameObject("Live.ImeTest.EventSystem");
                    UnityEngine.Object.DontDestroyOnLoad(_uguiEventSystemGo);
                    _uguiEventSystem = _uguiEventSystemGo.AddComponent(esType);
                    if (simType != null) _uguiEventSystemGo.AddComponent(simType);
                    _uguiStatus = "es=ours";
                }
                if (current != null && current.CanWrite)
                {
                    // EventSystem.Update 在 current != this 时直接 return；OnEnable 只把它加到列表末尾，
                    // 所以这里显式设为 current（set_current 会把它挪到 m_EventSystems[0]）。
                    try { current.SetValue(null, _uguiEventSystem, null); } catch (Exception exception) { LogOnce("ugui-es-current", exception); }
                }
            }
            catch (Exception exception)
            {
                _uguiStatus = exception.GetType().Name;
                LogOnce("ugui-es", exception);
            }
        }

        private static void PositionUgui()
        {
            if (_uguiFieldGo == null) return;
            RectTransform rt = _uguiFieldGo.transform as RectTransform;
            if (rt == null) return;
            rt.anchoredPosition = new Vector2(Mathf.Round(_uguiRect.x), -Mathf.Round(_uguiRect.y));
            rt.sizeDelta = new Vector2(Mathf.Max(1f, Mathf.Round(_uguiRect.width)), Mathf.Max(1f, Mathf.Round(_uguiRect.height)));
        }

        private static void PollUgui(bool visible)
        {
            if (_uguiField == null) return;
            try
            {
                // 滚出可见区时把真实控件收起来（否则它会画在面板外/压到别的控件上）
                if (_uguiFieldGo != null && _uguiShown != visible)
                {
                    _uguiShown = visible;
                    _uguiFieldGo.SetActive(visible);
                }
                if (!visible) return;
                EnsureEventSystem();
                PositionUgui();
                if (_uguiFieldText != null)
                {
                    string t = _uguiFieldText.GetValue(_uguiField, null) as string;
                    if (!string.Equals(t, _uguiText, StringComparison.Ordinal))
                    {
                        _uguiText = t ?? string.Empty;
                        LogResultOnce("c", _uguiText);
                    }
                }
            }
            catch (Exception exception)
            {
                _uguiStatus = exception.GetType().Name;
                LogOnce("ugui-poll", exception);
            }
        }

        private static void DisableUgui()
        {
            _uguiField = null;
            _uguiFieldText = null;
            _uguiText = string.Empty;
            _uguiStatus = string.Empty;
            if (_uguiEventSystemGo != null)
            {
                try { _uguiEventSystemGo.SetActive(false); } catch (Exception) { }
                try { UnityEngine.Object.Destroy(_uguiEventSystemGo); } catch (Exception) { }
                _uguiEventSystemGo = null;
                _uguiEventSystem = null;
            }
            if (_uguiCanvasGo != null)
            {
                try { _uguiCanvasGo.SetActive(false); } catch (Exception) { }
                try { UnityEngine.Object.Destroy(_uguiCanvasGo); } catch (Exception) { }
                _uguiCanvasGo = null;
            }
            _uguiFieldGo = null;
            _uguiShown = true;
        }

        // ───────────────────────── e) Win32 IMM32 ─────────────────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COMPOSITIONFORM
        {
            public int dwStyle;
            public POINT ptCurrentPos;
            public RECT rcArea;
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool ShowWindow(IntPtr hWnd, int cmd);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr SetFocus(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr GetStockObject(int index);

        [DllImport("imm32.dll", ExactSpelling = true)]
        private static extern IntPtr ImmGetContext(IntPtr hWnd);

        [DllImport("imm32.dll", ExactSpelling = true)]
        private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

        [DllImport("imm32.dll", ExactSpelling = true)]
        private static extern int ImmGetCompositionStringW(IntPtr hIMC, int index, byte[] buffer, int length);

        [DllImport("imm32.dll", ExactSpelling = true)]
        private static extern bool ImmSetCompositionWindow(IntPtr hIMC, ref COMPOSITIONFORM form);

        private static IntPtr GetGameWindow()
        {
            try
            {
                System.Diagnostics.Process p = System.Diagnostics.Process.GetCurrentProcess();
                if (p != null && p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle;
            }
            catch (Exception exception) { LogOnce("game-hwnd", exception); }
            try { return GetForegroundWindow(); } catch (Exception) { return IntPtr.Zero; }
        }

        private static void PollImm()
        {
            if (_immFrame == Time.frameCount) return;
            _immFrame = Time.frameCount;
            if ((_immTick++ % 3) != 0) return;    // 显示用，3 帧读一次足够
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) hwnd = GetGameWindow();
                if (hwnd == IntPtr.Zero) { _immStatus = "no hwnd"; return; }
                IntPtr himc = ImmGetContext(hwnd);
                if (himc == IntPtr.Zero) { _immStatus = "ImmGetContext=0"; return; }
                try
                {
                    int bytes = ImmGetCompositionStringW(himc, GCS_COMPSTR, null, 0);
                    if (bytes > 0)
                    {
                        byte[] buf = new byte[bytes];
                        int got = ImmGetCompositionStringW(himc, GCS_COMPSTR, buf, bytes);
                        _immComp = got > 0 ? Encoding.Unicode.GetString(buf, 0, Mathf.Min(got, bytes)) : string.Empty;
                    }
                    else
                    {
                        _immComp = string.Empty;
                    }
                    _immStatus = "ok";
                    if (_eRectScreen.width > 1f)
                    {
                        COMPOSITIONFORM form = new COMPOSITIONFORM();
                        form.dwStyle = CFS_POINT;
                        form.ptCurrentPos = new POINT
                        {
                            x = Mathf.RoundToInt(_eRectScreen.x),
                            y = Mathf.RoundToInt(_eRectScreen.y + _eRectScreen.height)
                        };
                        try { ImmSetCompositionWindow(himc, ref form); } catch (Exception) { }
                    }
                }
                finally
                {
                    ImmReleaseContext(hwnd, himc);
                }
            }
            catch (Exception exception)
            {
                _immStatus = exception.GetType().Name;
                LogOnce("imm", exception);
            }
        }

        // ───────────────────────── f) Win32 原生 EDIT 子窗口 ─────────────────────────

        private static void PollEdit(Rect screenRect, bool visible)
        {
            try
            {
                if (_editHwnd == IntPtr.Zero)
                {
                    if (_editFailed) return;
                    if (!visible) return;
                    IntPtr parent = GetGameWindow();
                    if (parent == IntPtr.Zero) { _editStatus = "no hwnd"; return; }
                    int cw = Mathf.Max(8, Mathf.RoundToInt(screenRect.width));
                    int ch = Mathf.Max(8, Mathf.RoundToInt(screenRect.height));
                    _editHwnd = CreateWindowExW(0u, "EDIT", string.Empty,
                        WS_CHILD | WS_VISIBLE | ES_AUTOHSCROLL | WS_BORDER | WS_TABSTOP,
                        Mathf.RoundToInt(screenRect.x), Mathf.RoundToInt(screenRect.y), cw, ch,
                        parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (_editHwnd == IntPtr.Zero)
                    {
                        _editFailed = true;
                        _editStatus = "CreateWindowEx failed (" + Marshal.GetLastWin32Error() + ")";
                        LogOnce("edit-create", new InvalidOperationException(_editStatus));
                        return;
                    }
                    try { SendMessageW(_editHwnd, WM_SETFONT, GetStockObject(DEFAULT_GUI_FONT), new IntPtr(1)); } catch (Exception) { }
                    _editStatus = "EDIT 0x" + _editHwnd.ToInt64().ToString("X");
                    _editShown = true;
                }

                // 原生子窗口不受 IMGUI 组裁剪约束：滚出可见区就隐藏，滚回来再显示（否则它会压在面板外）。
                if (!visible)
                {
                    if (_editShown)
                    {
                        _editShown = false;
                        ShowWindow(_editHwnd, 0);   // SW_HIDE
                    }
                    return;
                }
                if (!_editShown)
                {
                    _editShown = true;
                    ShowWindow(_editHwnd, SW_SHOW);
                }

                int x = Mathf.RoundToInt(screenRect.x);
                int yy = Mathf.RoundToInt(screenRect.y);
                int w = Mathf.Max(8, Mathf.RoundToInt(screenRect.width));
                int h = Mathf.Max(8, Mathf.RoundToInt(screenRect.height));
                if (x != _editX || yy != _editY || w != _editW || h != _editH)
                {
                    _editX = x; _editY = yy; _editW = w; _editH = h;
                    SetWindowPos(_editHwnd, IntPtr.Zero, x, yy, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
                }

                if (_editFrame != Time.frameCount)
                {
                    _editFrame = Time.frameCount;
                    int len = (int)SendMessageW(_editHwnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero);
                    if (len > 0)
                    {
                        StringBuilder sb = new StringBuilder(Mathf.Min(len, 1024) + 1);
                        SendMessageW(_editHwnd, WM_GETTEXT, new IntPtr(sb.Capacity), sb);
                        string text = sb.ToString();
                        if (!string.Equals(text, _editText, StringComparison.Ordinal))
                        {
                            _editText = text;
                            LogResultOnce("f", text);
                        }
                    }
                    else if (_editText.Length > 0)
                    {
                        _editText = string.Empty;
                    }
                }
            }
            catch (Exception exception)
            {
                _editFailed = true;
                _editStatus = exception.GetType().Name;
                LogOnce("edit", exception);
            }
        }

        private static void FocusEdit(Rect screenRect)
        {
            try
            {
                if (_editHwnd == IntPtr.Zero)
                {
                    _editFailed = false;
                    PollEdit(screenRect, true);
                }
                if (_editHwnd == IntPtr.Zero) return;
                _editX = int.MinValue;        // 强制下一次 PollEdit 重新定位
                _editShown = true;
                PollEdit(screenRect, true);
                ShowWindow(_editHwnd, SW_SHOW);
                SetFocus(_editHwnd);
                _editStatus = "focused";
            }
            catch (Exception exception)
            {
                LogOnce("edit-focus", exception);
            }
        }

        private static void DestroyEdit()
        {
            if (_editHwnd != IntPtr.Zero)
            {
                try { DestroyWindow(_editHwnd); } catch (Exception exception) { LogOnce("edit-destroy", exception); }
                _editHwnd = IntPtr.Zero;
            }
            _editFailed = false;
            _editText = string.Empty;
            _editStatus = string.Empty;
            _editX = int.MinValue;
            _editY = int.MinValue;
            _editW = int.MinValue;
            _editH = int.MinValue;
            _editFrame = -1;
            _editShown = true;
        }

        // ───────────────────────── h) TouchScreenKeyboard ─────────────────────────

        private static void OpenTsk()
        {
            try
            {
                _tsk = TouchScreenKeyboard.Open(string.Empty, TouchScreenKeyboardType.Default, false, false, true);
                _tskStatus = _tsk == null ? "Open=null" : ("status=" + _tsk.status);
                if (_tsk == null) LogOnce("tsk-null", new InvalidOperationException("TouchScreenKeyboard.Open returned null"));
            }
            catch (Exception exception)
            {
                _tskStatus = exception.GetType().Name;
                LogOnce("tsk-open", exception);
            }
        }

        private static void PollTsk()
        {
            if (_tsk == null)
            {
                if (_tskStatus.Length == 0) _tskStatus = "off";
                return;
            }
            try
            {
                string t = _tsk.text;
                if (t != null && !string.Equals(t, _tskText, StringComparison.Ordinal))
                {
                    _tskText = t;
                    LogResultOnce("h", t);
                }
                _tskStatus = "status=" + _tsk.status;
            }
            catch (Exception exception)
            {
                _tskStatus = exception.GetType().Name;
                LogOnce("tsk-poll", exception);
            }
        }

        // ───────────────────────── 工具 ─────────────────────────

        private static void Wrap(string text, GUIStyle style, float width)
        {
            Lines.Clear();
            if (text == null) text = string.Empty;
            if (style == null || width <= 1f || text.Length == 0)
            {
                Lines.Add(text);
                return;
            }
            string[] paragraphs = text.Split('\n');
            for (int p = 0; p < paragraphs.Length; p++)
            {
                string rest = paragraphs[p];
                if (rest.Length == 0) { Lines.Add(string.Empty); continue; }
                while (rest.Length > 0)
                {
                    if (GD.Measure(rest, style).x <= width) { Lines.Add(rest); break; }
                    int cut = 1;
                    int lastSpace = -1;
                    while (cut < rest.Length)
                    {
                        if (rest[cut] == ' ') lastSpace = cut;
                        string candidate = rest.Substring(0, cut + 1);
                        if (GD.Measure(candidate, style).x > width) break;
                        cut++;
                    }
                    int take = lastSpace > 2 ? lastSpace : cut;
                    take = Mathf.Clamp(take, 1, rest.Length);
                    Lines.Add(rest.Substring(0, take));
                    int next = Mathf.Min(take + (take == lastSpace ? 1 : 0), rest.Length);
                    rest = rest.Substring(next).TrimStart();
                }
            }
            if (Lines.Count == 0) Lines.Add(string.Empty);
        }

        private static void LogResultOnce(string scheme, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            string key = scheme + ":" + text;
            if (!LoggedTexts.Add(key)) return;
            if (LoggedTexts.Count > 64) LoggedTexts.Clear();
            try
            {
                BepInEx.Logging.ManualLogSource log = LivePlugin.Log;
                if (log != null) log.LogInfo("[输入法测试] " + scheme + " 收到: " + text);
            }
            catch (Exception) { }
        }

        private static void LogOnce(string key, Exception exception)
        {
            if (!LoggedErrors.Add(key)) return;
            try
            {
                BepInEx.Logging.ManualLogSource log = LivePlugin.Log;
                if (log != null) log.LogError("[输入法测试] " + key + " 失败: " + (exception == null ? "(null)" : exception.ToString()));
            }
            catch (Exception) { }
        }
    }
}
