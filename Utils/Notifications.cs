using System;
using System.Collections.Generic;
using UnityEngine;
// Live.Utils 内的简单名 "GUI" 会优先解析成 Live.GUI 命名空间，故一律全限定 UnityEngine.GUI。

namespace Live.Utils
{
    /// <summary>
    /// 自绘 Toast 通知（Wurst 风格，右下角自下向上堆叠）。
    /// 完全自包含：自带 1x1 纯色纹理与 GUIStyle（含中文 OS 字体），
    /// 不依赖 Live.GUI 下的任何绘图工具，可独立编译、独立渲染。
    /// 契约（不得更改）：Show(string text, bool enabled) / ShowInfo(string text) / Draw()。
    ///
    /// 自动折行：宽度上限 320px（并被 屏宽-2*Margin 钳制），按像素逐行折行
    /// （中文等无空格文本逐字断行；英文优先在空格/标点处断词），每条 toast 的高度按实际行数动态计算，
    /// 堆叠时从右下角自下而上按各自高度 + EntryGap 累加；极端长文本最多 MaxLines 行并以「…」收尾。
    /// 折行结果按（完整文本 + 折行宽度）缓存在 Entry 上，只在首次/语言/宽度变化时测量一次。
    /// </summary>
    public static class Notifications
    {
        private const int MaxEntries = 5;
        private const float Lifetime = 3f;
        private const float FadeOutTime = 0.5f;
        private const float EntryGap = 4f;
        private const float EntryWidthCap = 320f;
        private const float Margin = 12f;
        private const float AccentWidth = 3f;
        private const float PadLeft = 9f;
        private const float PadRight = 8f;
        private const float PadTop = 4f;
        private const float PadBottom = 4f;
        private const float MinEntryHeight = 26f;
        private const int MaxLines = 6;
        private const int FontSize = 13;

        private static readonly Color EnabledColor = new Color(0.24f, 0.78f, 0.35f, 1f);
        private static readonly Color DisabledColor = new Color(0.90f, 0.30f, 0.26f, 1f);
        private static readonly Color BackColor = new Color(0.06f, 0.06f, 0.07f, 0.82f);

        private static readonly List<Entry> Entries = new List<Entry>();

        private static Texture2D _pixel;
        private static GUIStyle _label;
        private static float _lineHeight = 16f;
        private static int _lastFrame = -1;
        private static bool _errorLogged;

        private sealed class Entry
        {
            public string Text;
            public bool Enabled;
            public bool Neutral;
            public float Born;

            // 折行缓存（Draw 内刷新）：完整文本（含开/关前缀）+ 折行宽度 + 折行结果 + 行数。
            public string Source;
            public int WrapWidthKey = -1;
            public string Wrapped;
            public int LineCount = 1;
        }

        private static float Now => Time.realtimeSinceStartup;

        /// <summary>弹出一条提示（不带开/关前缀，强调色条）：用于「语言已切换」「彩蛋提示」这类状态说明。</summary>
        public static void ShowInfo(string text)
        {
            if (Entries.Count >= MaxEntries) Entries.RemoveRange(0, Entries.Count - MaxEntries + 1);

            Entries.Add(new Entry
            {
                Text = text ?? string.Empty,
                Enabled = true,
                Neutral = true,
                Born = Now
            });
        }

        /// <summary>弹出一条通知：enabled = true 绿色（启用），false 红色（禁用）。</summary>
        public static void Show(string text, bool enabled)
        {
            if (Entries.Count >= MaxEntries) Entries.RemoveRange(0, Entries.Count - MaxEntries + 1);

            Entries.Add(new Entry
            {
                Text = text ?? string.Empty,
                Enabled = enabled,
                Born = Now
            });
        }

        /// <summary>Plugin.OnGUI() 每帧调用；任何异常都被吞掉并记录一次，绝不向 IMGUI 调用链抛出。</summary>
        public static void Draw()
        {
            if (Entries.Count == 0) return;

            try
            {
                Age();

                if (Entries.Count == 0) return;
                // 只在 Repaint 阶段真正绘制（文本测量也只在 OnGUI 上下文里做）。
                if (Event.current != null && Event.current.type != EventType.Repaint) return;

                EnsureResources();

                float now = Now;
                // 宽度上限 320；屏幕更窄时钳到 屏宽-2*Margin（至少 80），保证不出屏。
                float width = Mathf.Min(EntryWidthCap, Mathf.Max(80f, Screen.width - Margin * 2f));
                float textWidth = Mathf.Max(24f, width - AccentWidth - PadLeft - PadRight);
                float x = Screen.width - Margin - width;
                float bottom = Screen.height - Margin;

                // 最新的在最下方（贴着右下角），旧的按各自高度依次向上堆叠。
                for (int i = Entries.Count - 1; i >= 0; i--)
                {
                    Entry entry = Entries[i];
                    string source = (entry.Neutral
                        ? string.Empty
                        : entry.Enabled ? Live.Core.L.K("on_2") : Live.Core.L.K("off_2")) + (entry.Text ?? string.Empty);
                    EnsureWrapped(entry, source, textWidth);

                    float height = Mathf.Max(MinEntryHeight, entry.LineCount * _lineHeight + PadTop + PadBottom);
                    Rect rect = new Rect(x, bottom - height, width, height);
                    bottom -= height + EntryGap;

                    float alpha = Mathf.Clamp01((Lifetime - (now - entry.Born)) / FadeOutTime);
                    Color accent = entry.Enabled ? EnabledColor : DisabledColor;

                    UnityEngine.GUI.color = new Color(BackColor.r, BackColor.g, BackColor.b, BackColor.a * alpha);
                    UnityEngine.GUI.DrawTexture(rect, _pixel);
                    UnityEngine.GUI.color = new Color(accent.r, accent.g, accent.b, alpha);
                    UnityEngine.GUI.DrawTexture(new Rect(rect.x, rect.y, AccentWidth, rect.height), _pixel);
                    UnityEngine.GUI.color = Color.white;

                    _label.normal.textColor = new Color(1f, 1f, 1f, alpha);
                    Rect textRect = new Rect(rect.x + AccentWidth + PadLeft, rect.y + PadTop,
                        textWidth, Mathf.Max(1f, rect.height - PadTop - PadBottom));
                    UnityEngine.GUI.Label(textRect, entry.Wrapped ?? string.Empty, _label);
                }

                _errorLogged = false;
            }
            catch (Exception e)
            {
                if (!_errorLogged)
                {
                    _errorLogged = true;
                    LivePlugin.Log?.LogError("通知绘制失败: " + e);
                }
            }
            finally
            {
                // 中途抛异常也要恢复全局着色，避免污染其它 GUI。
                UnityEngine.GUI.color = Color.white;
            }
        }

        // ───────────────────────────── 折行（按像素；结果缓存在 Entry 上）─────────────────────────────

        /// <summary>按（完整文本 + 宽度）缓存折行结果：同一 toast 每帧只测一次，语言切换/宽度变化自动重算。</summary>
        private static void EnsureWrapped(Entry entry, string source, float textWidth)
        {
            int widthKey = Mathf.Max(1, Mathf.RoundToInt(textWidth));
            if (entry.Wrapped != null && entry.WrapWidthKey == widthKey && entry.Source == source) return;

            entry.Source = source;
            entry.WrapWidthKey = widthKey;
            int lines;
            entry.Wrapped = WrapText(source, textWidth, MaxLines, out lines);
            entry.LineCount = Mathf.Max(1, lines);
        }

        /// <summary>
        /// 把文本折成长度 &lt;= maxWidth 像素的多行（用 \n 连接，交给关闭了 wordWrap 的 GUIStyle 逐行绘制）：
        /// 中文等无空格文本逐字断行；英文在空格与常用标点（/ \ : - , . ? ! ; ) ]）处优先断词，找不到断点才硬切。
        /// 最多 maxLines 行，超出时在最后一行末尾加「…」（必要时裁字使省略号也放得下）。空文本返回 1 个空行。
        /// </summary>
        private static string WrapText(string text, float maxWidth, int maxLines, out int lineCount)
        {
            lineCount = 1;
            if (string.IsNullOrEmpty(text)) return string.Empty;

            List<string> lines = new List<string>();
            bool truncated = false;
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] paragraphs = normalized.Split('\n');

            for (int p = 0; p < paragraphs.Length; p++)
            {
                string para = paragraphs[p];
                if (para.Length == 0)
                {
                    if (lines.Count >= maxLines) { truncated = true; break; }
                    lines.Add(string.Empty);
                    continue;
                }

                int lineStart = 0;
                while (lineStart < para.Length)
                {
                    if (lines.Count >= maxLines) { truncated = true; break; }

                    int i = lineStart;
                    int lastBreak = -1;
                    while (i < para.Length)
                    {
                        string candidate = para.Substring(lineStart, i - lineStart + 1);
                        if (MeasureWidth(candidate) > maxWidth && i > lineStart) break;
                        char c = para[i];
                        if (IsBreakChar(c)) lastBreak = i + 1;
                        i++;
                    }

                    if (i >= para.Length)
                    {
                        lines.Add(para.Substring(lineStart));
                        lineStart = para.Length;
                        break;
                    }

                    int breakAt = (lastBreak > lineStart && lastBreak <= i) ? lastBreak : i;
                    if (breakAt <= lineStart) breakAt = i;
                    string line = para.Substring(lineStart, breakAt - lineStart).TrimEnd();
                    if (line.Length == 0)
                    {
                        breakAt = i;
                        line = para.Substring(lineStart, breakAt - lineStart);
                    }
                    lines.Add(line);
                    lineStart = breakAt;
                    while (lineStart < para.Length && para[lineStart] == ' ') lineStart++;
                }
                if (truncated) break;
            }

            if (lines.Count == 0) lines.Add(string.Empty);
            if (truncated)
                lines[lines.Count - 1] = AddEllipsis(lines[lines.Count - 1], maxWidth);

            lineCount = lines.Count;
            return string.Join("\n", lines.ToArray());
        }

        private static bool IsBreakChar(char c)
        {
            return c == ' ' || c == '/' || c == '\\' || c == ':' || c == '-' || c == ','
                || c == '.' || c == '?' || c == '!' || c == ';' || c == ')' || c == ']';
        }

        private static float MeasureWidth(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0f;
            return _label.CalcSize(new GUIContent(s)).x;
        }

        /// <summary>给超长截断的最后一行补「…」：放得下就直接加，放不下就裁掉尾部字符直到放得下。</summary>
        private static string AddEllipsis(string line, float maxWidth)
        {
            const string ellipsis = "…";
            if (MeasureWidth(line + ellipsis) <= maxWidth) return line + ellipsis;
            int n = line.Length;
            while (n > 0 && MeasureWidth(line.Substring(0, n) + ellipsis) > maxWidth) n--;
            return line.Substring(0, n) + ellipsis;
        }

        /// <summary>每帧只老化一次（OnGUI 每帧可能被调用多次）。</summary>
        private static void Age()
        {
            int frame = Time.frameCount;
            if (frame == _lastFrame) return;
            _lastFrame = frame;

            float now = Now;
            for (int i = Entries.Count - 1; i >= 0; i--)
                if (now - Entries[i].Born >= Lifetime) Entries.RemoveAt(i);
        }

        private static void EnsureResources()
        {
            if (_pixel == null)
            {
                _pixel = new Texture2D(1, 1, TextureFormat.RGBA32, false)
                {
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
                _pixel.SetPixel(0, 0, Color.white);
                _pixel.Apply();
            }

            if (_label == null)
            {
                // 自己按像素折行并写入 \n，所以样式关闭 wordWrap；padding 由 Draw 的文本矩形显式留白。
                _label = new GUIStyle(UnityEngine.GUI.skin.label)
                {
                    fontSize = FontSize,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.UpperLeft,
                    wordWrap = false,
                    clipping = TextClipping.Clip,
                    richText = false,
                    padding = new RectOffset(0, 0, 0, 0)
                };

                // 默认 skin 字体不含中文；用系统字体保证中文可显示。
                Font font = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Segoe UI" }, FontSize);
                if (font != null)
                {
                    font.hideFlags = HideFlags.HideAndDontSave;
                    _label.font = font;
                }

                // 单行文字高度（中文全角 + 拉丁升降部探针取最坏情况）；字体烘焙早期给保守下限。
                // 多行 Label 的行距取 max(CalcSize 单行高, font.lineHeight) 再 +1px 余量，防止最后一行被裁。
                float measured = _label.CalcSize(new GUIContent("国Ag")).y;
                try
                {
                    if (font != null && font.lineHeight > measured) measured = font.lineHeight;
                }
                catch (Exception)
                {
                    // 动态字体尚未烘焙时取不到 lineHeight，沿用 CalcSize 结果。
                }
                _lineHeight = Mathf.Max(FontSize + 3f, Mathf.Ceil(measured) + 1f);
            }
        }
    }
}
