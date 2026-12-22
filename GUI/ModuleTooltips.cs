using System.Collections.Generic;
using Live.Core;
using UnityEngine;

namespace Live.GUI
{
    /// <summary>
    /// 模块悬停说明气泡：模块行在 interactive 且鼠标停留超过阈值时把自身登记进来，
    /// 本类在 ClickGUI 全部窗口绘制完成后统一画在最上层（避免被其它窗口盖住）。
    /// 文案来自 ModuleTooltipText（中/英双语，逐模块一条）；缺键时回退模块自身的 Description（见 ModuleTooltipText.Of）。
    ///
    /// 观感约定：气泡宽度 = 360*Scale 与屏宽 34% 取小，内边距 = Padding*4；
    /// 正文与模块行同字号（可读性优先），标题大 1 号做层级，多行时额外给 1px 行距。
    /// </summary>
    internal static class ModuleTooltips
    {
        // 0.35s 与 Live/docs/GUI-API.md 的说明一致（该文档在边界外，改常量会让它失真）。
        private const float HoverDelay = 0.35f;
        private const float MaxWidthBase = 360f;
        private const float ScreenWidthShare = 0.34f;

        private static readonly List<string> Lines = new List<string>(8);

        private static ModuleBase _module;
        private static Rect _row;
        private static float _since;

        // M45：正文查表结果（模块实例 + 语言）与折行结果（文本 + 宽度 + 字号 + 语言）各缓存一份。
        // 旧实现每次 Draw 都调 ModuleTooltipText.Of（每趟 ToLowerInvariant + 查表）并整段 O(n²) 重新折行。
        private static ModuleBase _bodyModule;
        private static int _bodyLang = int.MinValue;
        private static string _bodyText;
        private static string _wrappedText;
        private static int _wrappedWidth = int.MinValue;
        private static int _wrappedSize = int.MinValue;
        private static int _wrappedLang = int.MinValue;
        private static bool _wrapValid;

        internal static void Hover(ModuleBase module, Rect row, bool hovered)
        {
            if (!hovered || module == null)
            {
                if (ReferenceEquals(_module, module)) Clear();
                return;
            }

            if (!ReferenceEquals(_module, module) || _row != row)
            {
                _module = module;
                _row = row;
                _since = Time.unscaledTime;
            }
        }

        internal static void Clear()
        {
            _module = null;
            _since = 0f;
        }

        internal static void Draw(GuiContext ctx)
        {
            if (_module == null || ctx == null || ctx.E == null) return;
            if (Time.unscaledTime - _since < HoverDelay) return;

            string title = string.IsNullOrEmpty(_module.DisplayName) ? _module.Name : _module.DisplayName;
            string body = BodyOf(_module);
            if (string.IsNullOrEmpty(body)) return;

            GUIStyle titleStyle = GuiStyles.Get(TextAnchor.MiddleLeft, GuiStyles.BaseSize + 1);
            GUIStyle bodyStyle = GuiStyles.Left;

            float pad = Theme.Padding * 4f;
            float gap = Theme.Padding * 1.5f;
            float maxWidth = Mathf.Min(MaxWidthBase * Theme.Scale, Screen.width * ScreenWidthShare);
            float bodyWidth = maxWidth - pad * 2f;
            float titleLine = Mathf.Max(GuiStyles.LineHeightFor(titleStyle.fontSize), titleStyle.fontSize);
            float bodyLine = Mathf.Max(GuiStyles.LineHeightFor(bodyStyle.fontSize), bodyStyle.fontSize) + 1f * Theme.Scale;

            EnsureWrapped(body, bodyStyle, bodyWidth);
            float height = pad * 2f + titleLine + gap + Lines.Count * bodyLine;

            Vector2 mouse = ctx.E.mousePosition;
            float x = mouse.x + 16f * Theme.Scale;
            float y = mouse.y + 18f * Theme.Scale;
            if (x + maxWidth > Screen.width - 4f) x = mouse.x - maxWidth - 12f * Theme.Scale;
            if (y + height > Screen.height - 4f) y = Screen.height - height - 4f;
            if (x < 4f) x = 4f;
            if (y < 4f) y = 4f;

            Rect box = new Rect(x, y, maxWidth, height);

            // 投影：雪地、探照灯这类亮背景上也能看清气泡边界。
            Live.GUI.Draw.Fill(new Rect(box.x + 2f * Theme.Scale, box.y + 2f * Theme.Scale, box.width, box.height),
                Theme.WithAlpha(Color.black, 0.35f));
            Live.GUI.Draw.Fill(box, Theme.WithAlpha(Theme.Background, 0.97f));
            Live.GUI.Draw.Border(box, Theme.WithAlpha(Theme.Accent, 0.85f), Theme.OutlineWidth);
            // 左侧强调条：纵向高度跟气泡一致，比顶部横条更不抢标题。
            Live.GUI.Draw.Fill(new Rect(box.x, box.y, Theme.OutlineWidth * 2f, box.height), Theme.WithAlpha(Theme.Accent, 0.9f));

            Live.GUI.Draw.Text(new Rect(box.x + pad, box.y + pad, bodyWidth, titleLine), title, titleStyle, Theme.Accent);
            float ly = box.y + pad + titleLine + gap;
            for (int i = 0; i < Lines.Count; i++)
            {
                Live.GUI.Draw.Text(new Rect(box.x + pad, ly, bodyWidth, bodyLine), Lines[i], bodyStyle, Theme.Text);
                ly += bodyLine;
            }

            // 吃掉鼠标，避免气泡下方的行同时被点击（气泡随光标、不参与交互）。
            if (ctx.E.type == EventType.MouseDown || ctx.E.type == EventType.MouseUp) ctx.E.Use();
        }

        /// <summary>M45：正文按「模块实例 + 语言」缓存；换模块或切语言才重新查表。</summary>
        private static string BodyOf(ModuleBase module)
        {
            int lang = (int)L.Language;
            if (ReferenceEquals(_bodyModule, module) && _bodyLang == lang) return _bodyText;
            _bodyModule = module;
            _bodyLang = lang;
            _bodyText = ModuleTooltipText.Of(module);
            return _bodyText;
        }

        /// <summary>M45：折行结果缓存（WelcomeNotice 同款签名缓存：文本 + 宽度 + 字号 + 语言），悬停期间 CalcSize 调用归零。</summary>
        private static void EnsureWrapped(string text, GUIStyle style, float width)
        {
            int widthKey = Mathf.RoundToInt(width);
            int size = style.fontSize;
            int lang = (int)L.Language;
            if (_wrapValid && _wrappedWidth == widthKey && _wrappedSize == size
                && _wrappedLang == lang && _wrappedText == text)
                return;

            Wrap(text, style, width);
            _wrappedText = text;
            _wrappedWidth = widthKey;
            _wrappedSize = size;
            _wrappedLang = lang;
            _wrapValid = true;
        }

        /// <summary>按像素宽度断行：CJK 逐字断，拉丁文优先在空格处断；结果写进 Lines。</summary>
        private static void Wrap(string text, GUIStyle style, float width)
        {
            Lines.Clear();
            if (string.IsNullOrEmpty(text)) return;

            string[] paragraphs = text.Split('\n');
            for (int p = 0; p < paragraphs.Length; p++)
            {
                string rest = paragraphs[p];
                while (rest.Length > 0)
                {
                    if (Live.GUI.Draw.Measure(rest, style).x <= width)
                    {
                        Lines.Add(rest);
                        break;
                    }

                    int cut = 1;
                    int lastSpace = -1;
                    while (cut < rest.Length)
                    {
                        if (rest[cut] == ' ') lastSpace = cut;
                        string candidate = rest.Substring(0, cut + 1);
                        if (Live.GUI.Draw.Measure(candidate, style).x > width) break;
                        cut++;
                    }

                    int take = lastSpace > 2 ? lastSpace : cut;
                    Lines.Add(rest.Substring(0, take));
                    rest = rest.Substring(Mathf.Min(take + (take == lastSpace ? 1 : 0), rest.Length)).TrimStart();
                }
            }
        }
    }
}
