// ClickGuiManager 分部：帧循环与绘制（Render/RenderFrame）、异常自愈（BreakDown）、渲染异常计数、
// 底部提示条、逐窗口 Layout/Render pass 与工具提示绘制、语言重建前收尾。

using System;
using Live.Core;
using Live.Utils;
using UnityEngine;
using UGUI = UnityEngine.GUI;

namespace Live.GUI
{
    public sealed partial class ClickGuiManager
    {
        public void Render()
        {
            // 上一次编辑可能是在 OnGUI 之外（Update 里按开关键关界面）结束的：这里补做 IMGUI 失焦。
            ImeTextInput.Flush();

            // 自愈兜底：任何路径把 _broken 留下而 Visible 仍为真，都在这里收敛。
            // 「界面不画但 Visible=true」会让 Plugin 持续把 GameInputBlocker.Blocked 置真，
            // 游戏侧输入被整条 return false 掉 —— 玩家看到画面在动、键鼠全无反应。
            if (_broken)
            {
                if (Visible) BreakDown();
                return;
            }

            if (!Visible)
            {
                // 初次启动提示：首帧渲染时若 FirstRunNotice 为 false/缺失，自动打开界面承载模态弹窗。
                // 只尝试一次（_welcomeChecked），主线程 OnGUI 内执行；Plugin 依 Visible 阻断游戏输入。
                if (_welcomeChecked) return;
                _welcomeChecked = true;
                if (!_firstRunNoticePending) return;
                Toggle();
                if (!Visible) return;
            }
            else
            {
                _welcomeChecked = true;
            }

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
                CommitEdit();
                _ctx.ClearTransient();
                _ctx.MouseTarget = null;
                _pendingTop = null;
                for (int i = 0; i < _windows.Count; i++) _windows[i].ReleaseDrag();
                if (_moduleDebug != null) _moduleDebug.ReleaseDrag();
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
                Notifications.Show(L.K("gui_render_error_closed_controls_restored"), false);
            }
            catch (Exception inner)
            {
                LogError("ClickGUI 通知失败: " + inner);
            }
        }

        /// <summary>重建前的收尾：提交编辑、释放拖拽、保存窗口状态并恢复光标，但不弹通知。</summary>
        internal void ShutdownForReload()
        {
            bool wasVisible = Visible;
            Visible = false;
            try
            {
                CommitEdit();
                _ctx.ClearTransient();
                _ctx.MouseTarget = null;
                _pendingTop = null;
                for (int i = 0; i < _windows.Count; i++) _windows[i].ReleaseDrag();
                if (_moduleDebug != null) _moduleDebug.ReleaseDrag();
                // 语言切换会重建全部模块实例：先关掉彩虹叠加层，避免模块构造时把轮换色当作 ColorSetting 默认值。
                Theme.SetRainbow(false);
                SaveState();
            }
            catch (Exception exception)
            {
                LogError("ClickGUI 语言切换收尾异常: " + exception);
            }
            finally
            {
                if (wasVisible) RestoreCursor();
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
            // 滚轮方向的唯一写入点（Window.cs 里唯一读取点）；同步一份给 HUD 面板读。
            bool invert = _scrollInvertSetting.Value;
            ctx.InvertScroll = invert;
            ScrollInverted = invert;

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
                bool welcome = _firstRunNoticePending;
                if (!welcome)
                {
                    HandleKeyboard(e);
                    HandleClickAway(e);
                }

                for (int i = 0; i < _windows.Count; i++) _windows[i].Layout(ctx);
                ReserveInterfaceVersionRow(); // 界面设置窗口在动作按钮列表之后为版号预留独占一行（窗口同步加高）
                if (_moduleDebug != null) _moduleDebug.Layout(ctx);

                // 模态提示期间所有普通窗口都不可交互（照常绘制）；「模块调试」浮窗在最上层，悬停时不让下层窗口抢输入。
                ctx.MouseTarget = welcome ? null : FindTarget(ctx);
                if (!welcome && ctx.DragSlider == null && _moduleDebug != null && _moduleDebug.Contains(ctx.Mouse))
                    ctx.MouseTarget = null;
                if (!welcome && ctx.MouseTarget != null && e.type == EventType.MouseDown) _pendingTop = ctx.MouseTarget;

                if (!welcome) TryHandleVersionClick(ctx);
                if (welcome) ctx.MouseConsumed = true;

                for (int i = 0; i < _windows.Count; i++)
                {
                    ctx.Current = _windows[i];
                    _windows[i].Render(ctx);
                }
                ctx.Current = null;

                // 版号属于界面设置窗口内容：紧跟窗口循环绘制（在「模块调试」浮窗之下，浮窗重叠时仍压住它）。
                DrawVersionBadge(ctx);

                if (_moduleDebug != null) _moduleDebug.Render(ctx);

                DrawFooter(ctx);

                SeasonalTheme.DrawOverlay(ctx, _windows);

                if (welcome)
                {
                    if (WelcomeNotice.Render(ctx)) AcknowledgeFirstRunNotice();
                    ctx.MouseConsumed = true;
                    if (e.type != EventType.Repaint && e.type != EventType.Layout) e.Use();
                }
                else
                {
                    ModuleTooltips.Draw(ctx);
                }
            }
            finally
            {
                UGUI.color = Color.white;
                UGUI.contentColor = Color.white;
                ctx.Current = null;
                ctx.E = null;
            }
        }

        // ───────────────────────────── 版本小字 + 5 连击彩虹 ─────────────────────────────

        /// <summary>
        /// 为界面设置窗口的版号预留独占一行（在所有窗口 Layout 之后调用）：
        /// Window.Layout 每趟都按「设置项 + 动作按钮」重算 ContentHeight / ViewHeight / Bounds，
        /// 这里把三者各加一行 Theme.RowHeight —— 窗口高度随之加高，版号行排在最后一个动作按钮下方；
        /// 若加高后底部压到页脚保留带，则把窗口整体上移回安全区（与 Window.ClampPosition 同语义）。
        /// 不改 Window.cs；每趟 Layout 之后调用一次，Layout 每趟都会重算原始值，不会累加。
        /// </summary>
        private void ReserveInterfaceVersionRow()
        {
            GuiWindow window = _interfaceWindow;
            if (window == null || window.Collapsed) return;

            float row = Theme.RowHeight;
            window.ContentHeight += row;
            window.ViewHeight += row;

            Rect bounds = window.Bounds;
            float height = bounds.height + row;
            float maxY = Mathf.Max(0f, Screen.height - height - Theme.FooterReserve);
            float y = Mathf.Min(bounds.y, maxY);
            if (y != window.Y) window.Y = y;
            window.Bounds = new Rect(bounds.x, y, bounds.width, height);
        }

        /// <summary>
        /// 版号独占行的完整屏幕矩形：位于内容末尾（设置项 + 全部动作按钮之后）、随 Scroll 移动。
        /// 行高 = Theme.RowHeight；行顶 = Bounds.y + TitleBarHeight + (ContentHeight - RowHeight - Scroll)，
        /// 恰等于最后一个动作按钮的底边（同一 Scroll 偏移），因此永不与任何按钮重叠。窗口折叠时为空矩形。
        /// </summary>
        private Rect VersionRowRect()
        {
            GuiWindow window = _interfaceWindow;
            if (window == null || window.Collapsed) return new Rect(0f, 0f, 0f, 0f);

            float row = Theme.RowHeight;
            float localTop = window.ContentHeight - row - Mathf.Max(0f, window.Scroll);
            return new Rect(window.Bounds.x, window.Bounds.y + Theme.TitleBarHeight + localTop,
                window.Bounds.width, row);
        }

        /// <summary>版号行的可见部分（5 连击命中矩形）：与内容视口求交，完全滚出视口时返回空矩形。</summary>
        private Rect VersionBadgeRect()
        {
            GuiWindow window = _interfaceWindow;
            if (window == null || window.Collapsed) return new Rect(0f, 0f, 0f, 0f);

            Rect row = VersionRowRect();
            float bodyTop = window.Bounds.y + Theme.TitleBarHeight;
            float bodyBottom = window.Bounds.y + Theme.TitleBarHeight + window.ViewHeight;
            float top = Mathf.Max(row.y, bodyTop);
            float bottom = Mathf.Min(row.yMax, bodyBottom);
            if (bottom - top <= 0.5f) return new Rect(0f, 0f, 0f, 0f);

            // 命中矩形 = 版号独占行在视口内的可见部分（整行宽，不缩小到文字本身）。
            return new Rect(row.x, top, row.width, bottom - top);
        }

        private void DrawVersionBadge(GuiContext ctx)
        {
            GuiWindow window = _interfaceWindow;
            if (window == null || window.Collapsed) return;

            Rect row = VersionRowRect();
            Rect visible = VersionBadgeRect();
            if (row.width <= 0f || visible.width <= 0f || visible.height <= 0f) return;

            int fontSize = Mathf.Max(6, GuiStyles.BaseSize - 2);
            GUIStyle style = GuiStyles.Get(TextAnchor.MiddleRight, fontSize);
            bool hovered = visible.Contains(ctx.Mouse) && !ctx.MouseConsumed
                && (_moduleDebug == null || !_moduleDebug.Contains(ctx.Mouse));
            // 可滚动时右侧让出滚动条轨道宽度（版号不压滚动条）；不可滚动时为 0。
            float scrollbar = window.ContentHeight > window.ViewHeight + 0.5f ? Theme.ScrollBarWidth : 0f;

            // 用窗口内容视口做组剪切：行只露出一部分（滚动中）时不会画到窗口外。
            Rect bodyRect = new Rect(window.Bounds.x, window.Bounds.y + Theme.TitleBarHeight,
                window.Bounds.width, window.ViewHeight);
            UGUI.BeginGroup(bodyRect);
            try
            {
                float localTop = row.y - bodyRect.y;
                float textWidth = Mathf.Max(1f, bodyRect.width - Theme.Padding * 3f - scrollbar);
                Draw.Text(new Rect(Theme.Padding, localTop, textWidth, row.height),
                    "v" + LivePlugin.Version, style, hovered ? Theme.Text : Theme.WithAlpha(Theme.TextDim, 0.9f));
            }
            finally
            {
                UGUI.EndGroup();
            }
        }

        /// <summary>第 1–4 次点击的逐次提示语言键（第 5 次见 RainbowEggKey）。</summary>
        private static string VersionClickHintKey(int count)
        {
            switch (count)
            {
                case 1: return "uiextras_click_hint_1";
                case 2: return "uiextras_click_hint_2";
                case 3: return "uiextras_click_hint_3";
                default: return "uiextras_click_hint_4";
            }
        }

        /// <summary>
        /// 第 5 次点击（切换彩虹）的提示键：节日彩蛋生效日期显示节日版问候（圣诞/新年/万圣节），
        /// 其余日期显示「哈哈哈！你发现彩蛋了！」。节日当天前 4 次仍显示逐次提示（方案一）。
        /// </summary>
        private static string RainbowEggKey()
        {
            switch (SeasonalTheme.Current)
            {
                case SeasonalTheme.Festival.Christmas: return "uiextras_festival_christmas";
                case SeasonalTheme.Festival.NewYear: return "uiextras_festival_newyear";
                case SeasonalTheme.Festival.Halloween: return "uiextras_festival_halloween";
                default: return "uiextras_click_hint_5";
            }
        }

        /// <summary>
        /// 版号行点击（命中矩形就是版号独占行 VersionBadgeRect，不经过任何按钮）：
        ///   · 彩虹已开启（Theme.RainbowMode == true）→ 这一次点击直接关闭彩虹，计数/计时清零，
        ///     不弹任何 toast、不更新提示（用户要求静默关闭，再点一次即可）；
        ///   · 彩虹未开启 → 5 连击（相邻两次间隔 &lt; 1.5 秒，超时重新从第 1 次计；满 5 次计数归零）：
        ///     第 1–4 次弹逐次提示，第 5 次开启彩虹并弹第 5 条提示（节日日期弹节日问候）。
        /// toast 走 Notifications.ShowInfo（右下角）。不写配置。
        /// </summary>
        private void TryHandleVersionClick(GuiContext ctx)
        {
            Event e = ctx.E;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return;
            if (_versionClickFrame == Time.frameCount || ctx.MouseConsumed) return;
            if (!ReferenceEquals(ctx.MouseTarget, _interfaceWindow)) return;

            Rect rect = VersionBadgeRect();
            if (rect.width <= 0f || !rect.Contains(ctx.Mouse)) return;

            _versionClickFrame = Time.frameCount;
            ctx.MouseConsumed = true;
            e.Use();

            // 彩虹已开：再点一次直接关（静默）。计数与上次点击时间一起清零，
            // 关闭后的下一次点击重新按「第 1 次」起算（_versionLastClickTime=-10f 保证不会接上旧连击）。
            if (Theme.RainbowMode)
            {
                _versionClickCount = 0;
                _versionLastClickTime = -10f;
                Theme.SetRainbow(false);
                return;
            }

            float now = Time.unscaledTime;
            if (now - _versionLastClickTime < 1.5f) _versionClickCount++;
            else _versionClickCount = 1;
            _versionLastClickTime = now;

            if (_versionClickCount >= 5)
            {
                _versionClickCount = 0;
                _versionLastClickTime = -10f;
                Theme.SetRainbow(true);
                Notifications.ShowInfo(L.K(RainbowEggKey()));
            }
            else
            {
                Notifications.ShowInfo(L.K(VersionClickHintKey(_versionClickCount)));
            }
        }

        /// <summary>「我知道了 / Got it」：把 [LiveGUI] FirstRunNotice 写 true 并保存（只在主线程调用）。</summary>
        private void AcknowledgeFirstRunNotice()
        {
            _firstRunNoticePending = false;
            if (_firstRunNoticeEntry == null || _firstRunNoticeEntry.Value) return;
            try
            {
                _firstRunNoticeEntry.Value = true;
                if (_config != null) _config.Save();
            }
            catch (Exception exception)
            {
                LogWarning("首次启动提示写入配置失败: " + exception);
            }
        }

        // ───────────────────────────── 底部提示条（开关键改绑）─────────────────────────────

        private void DrawFooter(GuiContext ctx)
        {
            Event e = ctx.E;
            if (e == null) return;

            bool capturing = ctx.Capture == CaptureKind.OpenKey;
            string text = capturing
                ? L.K("press_new_key_esc_to_cancel")
                : L.K("open_key") + KeybindSetting.KeyName(_openKey) + L.K("click_to_rebind");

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
    }
}
