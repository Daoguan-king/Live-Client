using System.Collections.Generic;
using Live.Core;
using UnityEngine;

namespace Live.GUI
{
    /// <summary>
    /// 初次启动的模态提示（开源免费声明）：由 ClickGuiManager 在首帧自动打开 GUI 后绘制，
    /// 四行文案全部来自语言表 welcome_* 键（中文/英文随当前语言）。
    /// 模态期间 ClickGuiManager.RenderFrame 跳过键盘/鼠标路由并强制 ctx.MouseConsumed，
    /// 其它窗口照常绘制但不接收任何输入；ClickGuiManager.CapturingKey 同时为 true，模块快捷键也不会穿透。
    /// 文案按面板宽度自动折行（中文逐字、英文按空格/符号断行），结果按 语言+宽度+字号 缓存。
    /// 本类只负责绘制与命中「我知道了 / Got it」按钮；写 FirstRunNotice=true 与 Config.Save() 由调用方执行。
    /// </summary>
    internal static class WelcomeNotice
    {
        private const float PanelWidthBase = 600f;
        private const float PanelMinWidth = 240f;
        private const float PanelMaxWidth = 720f;

        private static readonly List<string> WrappedLines = new List<string>();
        private static int _sigLang = -1;
        private static int _sigWidth = -1;
        private static int _sigSize = -1;
        private static string _sigText = null;
        private static int _clickFrame = -1;

        /// <summary>绘制模态弹窗；返回 true 表示本事件点击了确认按钮（调用方负责写配置）。</summary>
        internal static bool Render(GuiContext ctx)
        {
            Event e = ctx == null ? null : ctx.E;
            if (e == null) return false;

            float scale = Theme.Scale;
            float pad = Mathf.Max(6f, Theme.RowHeight * 0.65f);
            float titleH = Mathf.Max(Theme.TitleBarHeight, Theme.RowHeight * 1.25f);
            float rowH = Theme.RowHeight;
            float buttonH = Mathf.Max(Theme.ButtonHeight, Theme.RowHeight * 1.05f);

            float maxWidth = Mathf.Max(160f, Screen.width - 32f);
            float width = Mathf.Clamp(PanelWidthBase * scale, PanelMinWidth, PanelMaxWidth);
            width = Mathf.Min(width, maxWidth);
            float innerWidth = Mathf.Max(60f, width - pad * 2f);

            string freeText = L.K("welcome_open_source");
            string author = L.K("welcome_author");
            string modUrl = L.K("welcome_mod_url");
            string github = L.K("welcome_github");
            string title = L.K("welcome_title");
            string ok = L.K("welcome_ok");

            GUIStyle bodyStyle = GuiStyles.Left;
            EnsureWrapped(freeText, author, modUrl, github, innerWidth, bodyStyle.fontSize);

            float bodyHeight = WrappedLines.Count * rowH;
            float height = titleH + pad + bodyHeight + pad * 0.9f + buttonH + pad;

            float x = (Screen.width - width) * 0.5f;
            float y = Mathf.Max(0f, (Screen.height - height) * 0.5f);
            Rect panel = new Rect(x, y, width, height);
            Rect titleRect = new Rect(x, y, width, titleH);

            Draw.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Max(0.95f, Theme.Opacity)));
            Draw.Fill(titleRect, Theme.TitleBackground);
            Draw.Border(panel, Theme.Accent, Theme.OutlineWidth);
            Draw.Text(titleRect, title, GuiStyles.Center, Theme.WithAlpha(Color.black, 0.85f));

            float cursor = y + titleH + pad;
            for (int i = 0; i < WrappedLines.Count; i++)
            {
                Draw.Text(new Rect(x + pad, cursor, innerWidth, rowH), WrappedLines[i], bodyStyle, Theme.Text);
                cursor += rowH;
            }
            cursor += pad * 0.9f;

            float buttonWidth = Mathf.Clamp(150f * scale, 96f, Mathf.Max(96f, innerWidth));
            Rect button = new Rect(x + (width - buttonWidth) * 0.5f, cursor, buttonWidth, buttonH);
            bool hot = button.Contains(ctx.Mouse);
            Draw.Fill(button, hot ? Theme.WithAlpha(Theme.Accent, 0.45f) : Theme.WithAlpha(Color.black, 0.5f));
            Draw.Border(button, hot ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            Draw.Text(button, ok, GuiStyles.Center, Theme.Text);

            if (e.type != EventType.MouseDown || e.button != 0) return false;
            if (_clickFrame == Time.frameCount) return false;
            if (!button.Contains(ctx.Mouse)) return false;

            _clickFrame = Time.frameCount;
            ctx.MouseConsumed = true;
            e.Use();
            return true;
        }

        // ───────────────────────────── 文案折行（按 语言+宽度+字号 缓存）─────────────────────────────

        private static void EnsureWrapped(string freeText, string author, string modUrl, string github,
            float maxWidth, int fontSize)
        {
            int widthKey = Mathf.RoundToInt(maxWidth);
            string sig = (freeText ?? "") + "\u0001" + (author ?? "") + "\u0001" + (modUrl ?? "") + "\u0001" + (github ?? "");
            if (_sigLang == (int)L.Language && _sigWidth == widthKey && _sigSize == fontSize && _sigText == sig)
                return;

            _sigLang = (int)L.Language;
            _sigWidth = widthKey;
            _sigSize = fontSize;
            _sigText = sig;

            WrappedLines.Clear();
            WrapParagraph(freeText, maxWidth);
            WrapParagraph(author, maxWidth);
            WrapParagraph(modUrl, maxWidth);
            WrapParagraph(github, maxWidth);
        }

        private static void WrapParagraph(string text, float maxWidth)
        {
            if (string.IsNullOrEmpty(text)) return;
            int start = 0;
            for (int i = 0; i <= text.Length; i++)
            {
                if (i < text.Length && text[i] != '\n') continue;
                WrapSegment(text.Substring(start, i - start), maxWidth);
                start = i + 1;
            }
        }

        private static void WrapSegment(string segment, float maxWidth)
        {
            if (string.IsNullOrEmpty(segment)) return;
            GUIStyle style = GuiStyles.Left;
            if (!(Draw.Measure(segment, style).x > maxWidth))
            {
                WrappedLines.Add(segment);
                return;
            }

            int lineStart = 0;
            int lastBreak = -1;
            int i = 0;
            while (i < segment.Length)
            {
                string candidate = segment.Substring(lineStart, i - lineStart + 1);
                if (Draw.Measure(candidate, style).x > maxWidth && i > lineStart)
                {
                    int breakAt = lastBreak > lineStart ? lastBreak : i;
                    string line = segment.Substring(lineStart, breakAt - lineStart).TrimEnd();
                    if (line.Length == 0)
                    {
                        breakAt = i;
                        line = segment.Substring(lineStart, i - lineStart);
                    }
                    WrappedLines.Add(line);
                    lineStart = breakAt;
                    while (lineStart < segment.Length && segment[lineStart] == ' ') lineStart++;
                    i = lineStart;
                    lastBreak = -1;
                    continue;
                }

                char c = segment[i];
                if (c == ' ' || c == '/' || c == ':' || c == '-' || c == ',' || c == '.') lastBreak = i + 1;
                i++;
            }
            if (lineStart < segment.Length) WrappedLines.Add(segment.Substring(lineStart));
        }
    }
}
