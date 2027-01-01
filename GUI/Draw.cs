using System;
using System.Collections.Generic;
using UnityEngine;
using UGUI = UnityEngine.GUI;

namespace Live.GUI
{
    /// <summary>
    /// 纯 IMGUI 绘制原语：1x1 白色纹理 + 手绘矩形/描边/文本/箭头。
    /// 纹理与 GUIStyle 都在首次使用时创建并缓存，绝不可能每帧 new Texture2D。
    /// 注意：命名空间 Live.GUI 内的简单名 "GUI" 会优先解析成这个命名空间本身，
    /// 因此这里一律用别名 UGUI 指向 UnityEngine.GUI（与 Live/Utils/Notifications.cs 同一坑）。
    /// </summary>
    internal static class Draw
    {
        private static Texture2D _white;

        internal static Texture2D White
        {
            get
            {
                if (_white == null)
                {
                    _white = new Texture2D(1, 1, TextureFormat.RGBA32, false)
                    {
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp,
                        hideFlags = HideFlags.HideAndDontSave
                    };
                    _white.SetPixel(0, 0, Color.white);
                    _white.Apply();
                }
                return _white;
            }
        }

        /// <summary>实心矩形（用 GUI.color 染色纯白纹理）。</summary>
        internal static void Fill(Rect r, Color c)
        {
            if (r.width <= 0f || r.height <= 0f || c.a <= 0f) return;
            Color prev = UGUI.color;
            UGUI.color = c;
            UGUI.DrawTexture(r, White);
            UGUI.color = prev;
        }

        /// <summary>画一张贴图（等比缩放由调用方算好矩形后 StretchToFill 进去）；颜色走 GUI.color 染色。</summary>
        internal static void Texture(Rect r, Texture tex, Color c)
        {
            if (tex == null || r.width <= 0f || r.height <= 0f || c.a <= 0f) return;
            Color prev = UGUI.color;
            UGUI.color = c;
            try { UGUI.DrawTexture(r, tex, ScaleMode.StretchToFill, true); }
            finally { UGUI.color = prev; }
        }

        /// <summary>四边描边（Wurst 的窗口 1px 强调色边框）。</summary>
        internal static void Border(Rect r, Color c, float w)
        {
            w = Mathf.Max(1f, w);
            Fill(new Rect(r.x, r.y, r.width, w), c);
            Fill(new Rect(r.x, r.yMax - w, r.width, w), c);
            Fill(new Rect(r.x, r.y + w, w, Mathf.Max(0f, r.height - w * 2f)), c);
            Fill(new Rect(r.xMax - w, r.y + w, w, Mathf.Max(0f, r.height - w * 2f)), c);
        }

        /// <summary>
        /// 文本（用 GUI.contentColor 染色，样式本身保持白色）。
        ///
        /// 三道约束保证字形永远不出文本框：
        ///   1. 纵向内缩 Theme.TextInset（≥1px），字形不贴描边；行高 ≥ 真实行高 + 2*Padding，
        ///      所以内缩后剩余高度仍整行容纳字形。
        ///   2. 样式本身只允许 TextClipping.Clip（见 GuiStyles），永远不 Overflow。
        ///   3. 文本画进自己的组矩形：组剪切是硬裁切，即使字体度量与预期不符也不越界
        ///      （横向同理，缩放三档都成立）。每组文字一次 BeginGroup，开销可忽略。
        /// </summary>
        internal static void Text(Rect r, string text, GUIStyle style, Color c)
        {
            if (style == null || string.IsNullOrEmpty(text)) return;
            if (r.width <= 0f || r.height <= 0f || c.a <= 0f) return;

            float inset = Theme.TextInset;
            Rect box = r.height > inset * 2f
                ? new Rect(r.x, r.y + inset, r.width, r.height - inset * 2f)
                : r;
            if (box.width <= 0f || box.height <= 0f) return;

            string shown = Fit(text, style, box.width);
            if (string.IsNullOrEmpty(shown)) return;

            Color prev = UGUI.contentColor;
            UGUI.BeginGroup(box);
            try
            {
                UGUI.contentColor = c;
                UGUI.Label(new Rect(0f, 0f, box.width, box.height), shown, style);
            }
            finally
            {
                UGUI.EndGroup();
                UGUI.contentColor = prev;
            }
        }

        /// <summary>
        /// 与 Text 同样的裁剪组，但整行文字额外左移 offsetX：编辑态靠它把光标滚进框内
        /// （textRect 宽度就是可见窗口，组剪切保证滚出去的字形不会越界）。
        /// 这里不做省略号——编辑中的文本必须逐字可见，且光标 x 要与 Measure(前缀) 一一对应。
        /// </summary>
        internal static void TextOffset(Rect r, string text, GUIStyle style, Color c, float offsetX)
        {
            if (style == null || string.IsNullOrEmpty(text)) return;
            if (r.width <= 0f || r.height <= 0f || c.a <= 0f) return;

            float inset = Theme.TextInset;
            Rect box = r.height > inset * 2f
                ? new Rect(r.x, r.y + inset, r.width, r.height - inset * 2f)
                : r;
            if (box.width <= 0f || box.height <= 0f) return;

            float textWidth = Measure(text, style).x;
            Color prev = UGUI.contentColor;
            UGUI.BeginGroup(box);
            try
            {
                UGUI.contentColor = c;
                UGUI.Label(new Rect(-offsetX, 0f, Mathf.Max(box.width + offsetX, textWidth + 2f), box.height), text, style);
            }
            finally
            {
                UGUI.EndGroup();
                UGUI.contentColor = prev;
            }
        }

        // ───────────────── 悬停横向滚动（超宽单行文本的完整显示）─────────────────
        // 未悬停时与 Text 完全一致（省略号硬裁切）；悬停且超宽时 ping-pong 滚动。
        // 滚动位置按 key 跨帧保存，两端各停 MarqueePause 秒；状态表有上限，超了整体清空。

        private const float MarqueeSpeed = 42f;     // 逻辑像素/秒（再乘 Theme.Scale）
        private const float MarqueePause = 0.8f;    // 滚到两端各停顿多久
        private const int MarqueeLimit = 96;

        private sealed class MarqueeState
        {
            internal float Offset;
            internal float Dir = 1f;
            internal float Wait;
            internal int Frame = -1;   // OnGUI 每帧可能来多趟（Layout/Repaint），位移只在第一趟推进
            internal long LastUsed;    // L40：淘汰用的命中序号（越大越新），满表时只淘汰最旧的一批而不是整体 Clear
        }

        private static readonly Dictionary<string, MarqueeState> MarqueeCache =
            new Dictionary<string, MarqueeState>();
        private static long _marqueeClock;

        /// <summary>
        /// 单行文本：放得下或未悬停时绘制结果与 Text 完全相同；悬停且超宽时横向滚动显示整行。
        /// key 标识「同一行」（同一块界面里跨帧稳定），key 为空则直接退化为 Text。
        /// </summary>
        internal static void TextScrolled(Rect r, string text, GUIStyle style, Color c, string key, bool hovered)
        {
            if (style == null || string.IsNullOrEmpty(text)) return;
            if (r.width <= 0f || r.height <= 0f || c.a <= 0f) return;

            float inset = Theme.TextInset;
            Rect box = r.height > inset * 2f
                ? new Rect(r.x, r.y + inset, r.width, r.height - inset * 2f)
                : r;
            if (box.width <= 0f || box.height <= 0f) return;

            float width = Measure(text, style).x;
            if (!hovered || key == null || width <= box.width)
            {
                ResetMarquee(key);
                Text(r, text, style, c);
                return;
            }

            float offset = AdvanceMarquee(key, width - box.width);
            Color prev = UGUI.contentColor;
            UGUI.BeginGroup(box);
            try
            {
                UGUI.contentColor = c;
                // 单行文本画进「宽度恰好等于度量宽」的矩形时按列排行，TextAnchor 不再影响起点，
                // 于是负偏移平移整块文字、由组剪切裁出当前窗口，即可保持与未悬停时同样的起点。
                UGUI.Label(new Rect(-offset, 0f, width, box.height), text, style);
            }
            finally
            {
                UGUI.EndGroup();
                UGUI.contentColor = prev;
            }
        }

        private static void ResetMarquee(string key)
        {
            if (key == null) return;
            MarqueeState state;
            if (!MarqueeCache.TryGetValue(key, out state)) return;
            state.LastUsed = ++_marqueeClock;
            state.Offset = 0f;
            state.Dir = 1f;
            state.Wait = 0f;
        }

        private static float AdvanceMarquee(string key, float span)
        {
            if (span <= 0.5f) return 0f;

            MarqueeState state;
            if (!MarqueeCache.TryGetValue(key, out state))
            {
                // L40：满表不再整体 Clear（会把仍在滚动的热行也一起丢掉、下一趟全部重建）；淘汰最久未用的 1/4。
                if (MarqueeCache.Count >= MarqueeLimit) TrimMarqueeCache();
                state = new MarqueeState();
                MarqueeCache[key] = state;
            }
            state.LastUsed = ++_marqueeClock;

            if (state.Frame == Time.frameCount) return state.Offset;
            state.Frame = Time.frameCount;

            float dt = Time.unscaledDeltaTime;
            if (state.Wait > 0f)
            {
                state.Wait -= dt;
                return state.Offset;
            }

            state.Offset += state.Dir * MarqueeSpeed * Mathf.Max(0.5f, Theme.Scale) * dt;
            if (state.Offset >= span)
            {
                state.Offset = span;
                state.Dir = -1f;
                state.Wait = MarqueePause;
            }
            else if (state.Offset <= 0f)
            {
                state.Offset = 0f;
                state.Dir = 1f;
                state.Wait = MarqueePause;
            }
            return state.Offset;
        }

        /// <summary>淘汰最久未用的 1/4（按 LastUsed 升序）。只在插入且缓存已满时调用。</summary>
        private static void TrimMarqueeCache()
        {
            int drop = MarqueeCache.Count / 4;
            if (drop <= 0) drop = 1;

            string[] keys = new string[MarqueeCache.Count];
            MarqueeCache.Keys.CopyTo(keys, 0);
            long[] used = new long[keys.Length];
            for (int i = 0; i < keys.Length; i++) used[i] = MarqueeCache[keys[i]].LastUsed;
            Array.Sort(used, keys);
            for (int i = 0; i < drop && i < keys.Length; i++) MarqueeCache.Remove(keys[i]);
        }

        /// <summary>手绘三角箭头：down=true 为 ▼（已展开），false 为 ▶（已折叠）。</summary>
        internal static void Arrow(Rect r, bool down, Color c)
        {
            int size = Mathf.Max(3, Mathf.RoundToInt(Mathf.Min(r.width, r.height)));
            float cx = r.x + r.width * 0.5f;
            float cy = r.y + r.height * 0.5f;
            float originX = r.x + (r.width - size) * 0.5f;
            float originY = r.y + (r.height - size) * 0.5f;
            for (int i = 0; i < size; i++)
            {
                float half = (size - i) * 0.5f;
                float thick = Mathf.Max(1f, half * 2f);
                if (down) Fill(new Rect(cx - half, originY + i, thick, 1f), c);
                else Fill(new Rect(originX + i, cy - half, 1f, thick), c);
            }
        }

        /// <summary>文本输入光标。</summary>
        internal static void Caret(Rect r, Color c) => Fill(r, c);

        /// <summary>
        /// 以 pivot 为圆心、角度为「数学角」（y 向上、逆时针为正，与 LockpingMinigame.HandAngle 同量纲）
        /// 画一根**沿半径方向**的短棒：径向长 outer-inner（从 inner 到 outer），切向厚 width，绕圆心旋到 angleDeg。
        /// 调用方按弧长步进连续多次调用即拼成环形扇带：每根棒的径向长 = 环带宽度，切向厚 = 一个弧段。
        /// （旧实现把两者对调了：长 outer-inner 当了切向长度、width 当了径向厚度，于是 52px 的环带被画成
        ///   一条贴圆的细线，correctAngle≈90° 时正好是一条横线；见 LockHighlight.DrawSector。）
        /// IMGUI 的 y 向下，所以矩阵按 -angleDeg 旋转（与 Freecam 轨迹的 RotateAroundPivot 同一约定）。
        /// </summary>
        internal static void Ray(Vector2 pivot, float angleDeg, float inner, float outer, float width, Color c)
        {
            if (outer <= inner || width <= 0f || c.a <= 0f) return;

            float length = outer - inner;
            float halfThick = width * 0.5f;
            Matrix4x4 saved = UGUI.matrix;
            try
            {
                GUIUtility.RotateAroundPivot(-angleDeg, pivot);
                // 旋转前先落在 +x 轴上：x ∈ [inner, outer] 是径向，y 居中、厚 width 是切向。
                Fill(new Rect(pivot.x + inner, pivot.y - halfThick, length, width), c);
            }
            finally
            {
                UGUI.matrix = saved;
            }
        }

        // M44：Measure 每次调用都 new GUIContent(text) 是 ClickGUI 打开期间持续的 GC 来源；复用一个静态 GUIContent。
        // CalcSize 是同步调用，只读取当前 text，不存在重入问题（全部调用都在主线程 OnGUI 内）。
        private static readonly GUIContent MeasureContent = new GUIContent();

        internal static Vector2 Measure(string text, GUIStyle style)
        {
            if (style == null || string.IsNullOrEmpty(text)) return Vector2.zero;
            MeasureContent.text = text;
            return style.CalcSize(MeasureContent);
        }

        // ───────────────────── 横向放不下时的手动省略号 ─────────────────────
        // 运行时 UnityEngine.TextClipping 只有 Overflow/Clip 两档（无 Ellipsis），
        // 所以省略号自己做：先量宽度，放不下就二分截断后补「…」。结果按
        // 「字号|可用宽度|原文」缓存，字符串不变时每帧只是一次字典命中。

        private const string Ellipsis = "…";
        private const int FitCacheLimit = 512;

        /// <summary>M44：Fit 缓存键改成值类型（字号 + 取整宽度 + 原文），不再每次调用拼三段字符串。</summary>
        private struct FitKey : IEquatable<FitKey>
        {
            private readonly int _size;
            private readonly int _width;
            private readonly string _text;

            internal FitKey(int size, int width, string text)
            {
                _size = size;
                _width = width;
                _text = text;
            }

            public bool Equals(FitKey other)
            {
                return _size == other._size && _width == other._width
                    && string.Equals(_text, other._text, StringComparison.Ordinal);
            }

            public override bool Equals(object obj) { return obj is FitKey && Equals((FitKey)obj); }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = _size * 397 ^ _width;
                    return hash * 397 ^ (_text != null ? _text.GetHashCode() : 0);
                }
            }
        }

        /// <summary>缓存项：LastUsed 是单调递增的命中序号（越大越新），用于淘汰最久未使用的一批。</summary>
        private struct FitEntry
        {
            internal string Value;
            internal long LastUsed;
        }

        private static readonly Dictionary<FitKey, FitEntry> FitCache = new Dictionary<FitKey, FitEntry>();
        private static long _fitClock;

        /// <summary>
        /// 把 text 装进 maxWidth：放得下原样返回，放不下截断并补省略号。
        ///
        /// 缓存满了不再整体 Clear()：那会把仍然每帧在用的热键也一起丢掉，下一帧全部重算（二分 + 多次
        /// CalcSize），此后每 512 次插入就再来一次。改成按最近命中时间淘汰最旧的 1/4：热键留下，
        /// 条目数仍然硬上界 512（淘汰到 384 后才会再增长），内存不会无界。
        /// </summary>
        internal static string Fit(string text, GUIStyle style, float maxWidth)
        {
            if (string.IsNullOrEmpty(text) || style == null || maxWidth <= 0f) return text;

            FitKey key = new FitKey(style.fontSize, Mathf.FloorToInt(maxWidth), text);
            FitEntry cached;
            if (FitCache.TryGetValue(key, out cached))
            {
                cached.LastUsed = ++_fitClock;
                FitCache[key] = cached;
                return cached.Value;
            }

            string result = Measure(text, style).x <= maxWidth ? text : Truncate(text, style, maxWidth);
            if (FitCache.Count >= FitCacheLimit) TrimFitCache();
            FitCache[key] = new FitEntry { Value = result, LastUsed = ++_fitClock };
            return result;
        }

        /// <summary>淘汰最久未使用的 1/4（按 LastUsed 升序）。只在插入且缓存已满时调用。</summary>
        private static void TrimFitCache()
        {
            int drop = FitCache.Count / 4;
            if (drop <= 0) drop = 1;

            FitKey[] keys = new FitKey[FitCache.Count];
            FitCache.Keys.CopyTo(keys, 0);
            long[] used = new long[keys.Length];
            for (int i = 0; i < keys.Length; i++) used[i] = FitCache[keys[i]].LastUsed;

            System.Array.Sort(used, keys);      // used 升序 → keys 同步重排，最久未用的排在前面
            for (int i = 0; i < drop && i < keys.Length; i++) FitCache.Remove(keys[i]);
        }

        private static string Truncate(string text, GUIStyle style, float maxWidth)
        {
            string best = Ellipsis;                      // 连一个字符都放不下时只剩「…」
            int lo = 0;
            int hi = text.Length - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (mid > 0 && char.IsLowSurrogate(text[mid])) mid--;   // 不劈开代理对

                string candidate = text.Substring(0, mid) + Ellipsis;
                if (Measure(candidate, style).x <= maxWidth)
                {
                    best = candidate;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return best;
        }
    }
}
