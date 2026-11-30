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

        /// <summary>重建前的收尾：提交编辑、释放拖拽、保存窗口状态并恢复光标，但不弹通知。</summary>
        internal void ShutdownForReload()
        {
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
    }
}
