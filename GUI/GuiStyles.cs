using System.Collections.Generic;
using UnityEngine;
using UGUI = UnityEngine.GUI;

namespace Live.GUI
{
    /// <summary>
    /// 缓存的手绘 GUIStyle。默认 skin 字体不含中文，所以每次创建样式都挂
    /// Font.CreateDynamicFontFromOSFont 的系统字体；失败才退回 skin 字体。
    /// </summary>
    internal static class GuiStyles
    {
        private static readonly string[] FontCandidates =
        {
            "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Segoe UI"
        };

        /// <summary>字号下限（pt）：缩放到底时仍低于行高，避免纵向裁字。</summary>
        private const int MinFontSize = 6;

        // 三个缓存都以「字号」为键：Theme.Scale 变化 → BaseSize 变化 → 命中不同条目，
        // 因此缩放后自然取到新尺寸的字体与样式，无需手动失效。
        // StyleCache 键 = (anchor << 16) | size 的整数（M44：旧实现每次 Get 都拼一次 "anchor:size" 字符串）。
        private static readonly Dictionary<int, Font> FontCache = new Dictionary<int, Font>();
        private static readonly Dictionary<int, GUIStyle> StyleCache = new Dictionary<int, GUIStyle>();
        private static readonly Dictionary<int, float> LineHeightCache = new Dictionary<int, float>();

        /// <summary>行高度量探针：中日韩全角字形（最高）+ 拉丁升部/降部，取最坏情况。</summary>
        private const string ProbeText = "国龙永Mgy";

        internal static int BaseSize
        {
            get { return Mathf.Max(MinFontSize, Mathf.RoundToInt(Theme.FontSize)); }
        }

        /// <summary>当前字号下的真实字体行高（像素，向上取整）。</summary>
        internal static float LineHeight => LineHeightFor(BaseSize);

        /// <summary>
        /// 指定字号下的真实字体行高：按字号缓存，字号变化即换条目重算。
        /// 取值顺序 = max(Font.lineHeight, GUIStyle.CalcSize/CalcHeight 单行高度)，
        /// 因此汉字字形（比字号高）不会被固定比例低估。
        /// </summary>
        internal static float LineHeightFor(int size)
        {
            size = Mathf.Max(MinFontSize, size);
            float cached;
            if (LineHeightCache.TryGetValue(size, out cached) && cached > 0f) return cached;

            float measured = MeasureLineHeight(size);
            if (measured <= 0f) return Mathf.Ceil(size * 1.35f);   // 极早期/字体创建失败：保守估计，不缓存

            // 向上取整：半像素行高会让最后一行字形掉进裁切区。
            float rounded = Mathf.Ceil(measured);
            // 只有拿到完整排版度量（OnGUI 内，含 CalcSize）的结果才进缓存；
            // 事件上下文之外只能读到 font.lineHeight，留到下一帧重测。
            if (Event.current != null) LineHeightCache[size] = rounded;
            return rounded;
        }

        private static float MeasureLineHeight(int size)
        {
            float best = 0f;

            Font font = GetFont(size);
            if (font != null)
            {
                try
                {
                    if (font.lineHeight > best) best = font.lineHeight;
                }
                catch (System.Exception)
                {
                    // 动态字体尚未烘焙时取不到，退回 CalcSize。
                }
            }

            // CalcSize/CalcHeight 只能在 OnGUI 事件内调用（GUIUtility.CheckOnGUI），
            // 否则 Unity 会刷错误日志；因此仅在事件上下文存在时才做排版度量。
            if (Event.current == null) return best;

            try
            {
                GUIStyle style = Get(TextAnchor.MiddleLeft, size);
                if (style == null) return best;

                GUIContent content = new GUIContent(ProbeText);
                float sizeHeight = style.CalcSize(content).y;
                if (sizeHeight > best) best = sizeHeight;

                float calcHeight = style.CalcHeight(content, 4096f);
                if (calcHeight > best) best = calcHeight;
            }
            catch (System.Exception)
            {
                // 度量失败就沿用 font.lineHeight 的结果。
            }

            return best;
        }

        internal static Font GetFont(int size)
        {
            size = Mathf.Max(MinFontSize, size);
            Font font;
            if (FontCache.TryGetValue(size, out font) && font != null) return font;

            try
            {
                font = Font.CreateDynamicFontFromOSFont(FontCandidates, size);
                if (font != null) font.hideFlags = HideFlags.HideAndDontSave;
            }
            catch (System.Exception)
            {
                font = null;
            }

            FontCache[size] = font;
            return font;
        }

        internal static GUIStyle Left => Get(TextAnchor.MiddleLeft);

        internal static GUIStyle Right => Get(TextAnchor.MiddleRight);

        internal static GUIStyle Center => Get(TextAnchor.MiddleCenter);

        internal static GUIStyle Get(TextAnchor anchor)
        {
            return Get(anchor, BaseSize);
        }

        internal static GUIStyle Get(TextAnchor anchor, int size)
        {
            size = Mathf.Max(MinFontSize, size);
            int key = ((int)anchor << 16) | (size & 0xFFFF);
            GUIStyle cached;
            if (StyleCache.TryGetValue(key, out cached) && cached != null) return cached;

            cached = Build(anchor, size);
            StyleCache[key] = cached;
            return cached;
        }

        private static GUIStyle Build(TextAnchor anchor, int size)
        {
            GUIStyle style;
            try
            {
                style = new GUIStyle(UGUI.skin.label);
            }
            catch (System.Exception)
            {
                style = new GUIStyle();
            }

            style.alignment = anchor;
            style.fontSize = size;
            style.wordWrap = false;
            style.richText = false;
            // 运行时的 TextClipping 只有 Clip/Overflow 两档（本程序集无 Ellipsis 定义），
            // 因此一律 Clip：超出矩形的部分由 Draw.Text 的组剪切 + 手动省略号兜住。
            style.clipping = TextClipping.Clip;
            style.padding = new RectOffset(0, 0, 0, 0);
            style.margin = new RectOffset(0, 0, 0, 0);
            style.border = new RectOffset(0, 0, 0, 0);

            Font font = GetFont(size);
            if (font != null) style.font = font;

            GUIStyleState normal = style.normal;
            normal.textColor = Color.white;
            GUIStyleState hover = style.hover;
            hover.textColor = Color.white;
            GUIStyleState active = style.active;
            active.textColor = Color.white;
            return style;
        }
    }
}
