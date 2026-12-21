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

                if (_moduleDebug != null) _moduleDebug.Render(ctx);
                if (!welcome && ImeTestWindow.IsOpen) ImeTestWindow.Draw();

                DrawFooter(ctx);
                DrawVersionBadge(ctx);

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

        /// <summary>界面设置窗口右下角版本小字（v1.3.1）的命中矩形；窗口折叠或不显示时返回空矩形。</summary>
        private Rect VersionBadgeRect()
        {
            if (_interfaceWindow == null || _interfaceWindow.ViewHeight <= 0f) return new Rect(0f, 0f, 0f, 0f);
            Rect bounds = _interfaceWindow.Bounds;
            if (bounds.width <= 0f || bounds.height <= 0f) return new Rect(0f, 0f, 0f, 0f);

            int fontSize = Mathf.Max(6, GuiStyles.BaseSize - 2);
            GUIStyle style = GuiStyles.Get(TextAnchor.MiddleRight, fontSize);
            string text = "v" + LivePlugin.Version;
            Vector2 measured = Draw.Measure(text, style);
            float height = Mathf.Max(Theme.RowHeight, measured.y + Theme.TextInset * 2f);
            float width = Mathf.Max(measured.x + Theme.Padding * 4f, 40f * Theme.Scale);
            return new Rect(bounds.xMax - width - Theme.Padding, bounds.yMax - height, width, height);
        }

        private void DrawVersionBadge(GuiContext ctx)
        {
            Rect rect = VersionBadgeRect();
            if (rect.width <= 0f || rect.height <= 0f) return;

            int fontSize = Mathf.Max(6, GuiStyles.BaseSize - 2);
            GUIStyle style = GuiStyles.Get(TextAnchor.MiddleRight, fontSize);
            bool hovered = rect.Contains(ctx.Mouse) && !ctx.MouseConsumed;
            Draw.Text(new Rect(rect.x, rect.y, Mathf.Max(0f, rect.width - Theme.Padding * 2f), rect.height),
                "v" + LivePlugin.Version, style, hovered ? Theme.Text : Theme.WithAlpha(Theme.TextDim, 0.9f));
        }

        /// <summary>
        /// 版本小字 5 连击（相邻两次间隔 &lt; 1.5 秒）→ 切换彩虹界面模式（Theme.ToggleRainbow，不写配置）。
        /// 在任何窗口渲染之前消费这次点击，避免点穿到版本小字下面的「全部展开」按钮。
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

            float now = Time.unscaledTime;
            if (now - _versionLastClickTime < 1.5f) _versionClickCount++;
            else _versionClickCount = 1;
            _versionLastClickTime = now;

            if (_versionClickCount >= 5)
            {
                _versionClickCount = 0;
                _versionLastClickTime = -10f;
                Theme.ToggleRainbow();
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
