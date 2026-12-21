using System;
using System.Collections.Generic;
using UnityEngine;

namespace Live.GUI
{
    /// <summary>
    /// 节日彩蛋（公历日期自动生效，纯显示层、不写任何配置）：
    ///   · 圣诞节 12/24–12/26：红绿配色、窗标题雪花点、全屏飘雪；
    ///   · 新年 12/31–01/01：金色配色、烟花与彩带纸屑；
    ///   · 万圣节 10/31（可选）：橙紫配色、飘浮火星。
    /// 配色由 Theme.EnsurePalette 读取并覆盖显示用 Accent/Enabled/…（用户配置里的 Accent 原样保留）；
    /// 装饰层在 ClickGUI 的所有窗口之上绘制一次（仅 Repaint），全部由 Draw 原语手绘，无资源文件、无持久化。
    /// 与彩虹模式的关系：彩虹模式打开时配色以彩虹为准（SeasonalTheme.ApplyPalette 不会被 Theme 采用），
    /// 但节日装饰仍按日期显示。
    /// </summary>
    internal static class SeasonalTheme
    {
        internal enum Festival
        {
            None,
            Christmas,
            NewYear,
            Halloween
        }

        private static int _dateFrame = -1;
        private static Festival _festival = Festival.None;

        // 节日配色（静态只读，不触碰 Theme 的用户色存储）。
        private static readonly Color ChristmasAccent = new Color32(219, 42, 46, 255);
        private static readonly Color ChristmasEnabled = new Color32(46, 184, 82, 255);
        private static readonly Color ChristmasDisabled = new Color32(199, 51, 56, 255);
        private static readonly Color ChristmasHoverOn = new Color32(89, 230, 128, 255);
        private static readonly Color ChristmasHoverOff = new Color32(255, 97, 102, 255);
        private static readonly Color ChristmasBackground = new Color32(23, 36, 28, 255);
        private static readonly Color ChristmasText = new Color32(245, 242, 230, 255);
        private static readonly Color ChristmasTextDim = new Color32(184, 199, 181, 255);

        private static readonly Color NewYearAccent = new Color32(255, 209, 74, 255);
        private static readonly Color NewYearEnabled = new Color32(255, 219, 102, 255);
        private static readonly Color NewYearDisabled = new Color32(191, 122, 56, 255);
        private static readonly Color NewYearHoverOn = new Color32(255, 235, 153, 255);
        private static readonly Color NewYearHoverOff = new Color32(242, 153, 77, 255);
        private static readonly Color NewYearBackground = new Color32(31, 26, 15, 255);
        private static readonly Color NewYearText = new Color32(255, 245, 219, 255);
        private static readonly Color NewYearTextDim = new Color32(204, 186, 140, 255);

        private static readonly Color HalloweenAccent = new Color32(255, 133, 31, 255);
        private static readonly Color HalloweenEnabled = new Color32(173, 92, 230, 255);
        private static readonly Color HalloweenDisabled = new Color32(217, 64, 38, 255);
        private static readonly Color HalloweenHoverOn = new Color32(255, 173, 77, 255);
        private static readonly Color HalloweenHoverOff = new Color32(217, 115, 242, 255);
        private static readonly Color HalloweenBackground = new Color32(26, 15, 33, 255);
        private static readonly Color HalloweenText = new Color32(245, 235, 255, 255);
        private static readonly Color HalloweenTextDim = new Color32(184, 163, 204, 255);

        private static readonly Color[] ConfettiColors =
        {
            new Color32(255, 209, 74, 255), new Color32(255, 107, 107, 255),
            new Color32(102, 224, 138, 255), new Color32(102, 204, 255, 255),
            new Color32(255, 143, 209, 255), new Color32(255, 245, 219, 255)
        };

        private static readonly Color[] FireworkColors =
        {
            new Color32(255, 209, 74, 255), new Color32(255, 143, 209, 255),
            new Color32(140, 220, 255, 255), new Color32(255, 245, 219, 255)
        };

        /// <summary>当天应景的节日（每帧最多读一次系统时钟）。</summary>
        internal static Festival Current
        {
            get
            {
                int frame = Time.frameCount;
                if (frame == _dateFrame) return _festival;
                _dateFrame = frame;
                _festival = Compute(DateTime.Now);
                return _festival;
            }
        }

        /// <summary>按公历月/日判定节日（不依赖年份，不读配置）。</summary>
        internal static Festival Compute(DateTime now)
        {
            int month = now.Month;
            int day = now.Day;
            if (month == 12 && day >= 24 && day <= 26) return Festival.Christmas;
            if ((month == 12 && day == 31) || (month == 1 && day == 1)) return Festival.NewYear;
            if (month == 10 && day == 31) return Festival.Halloween;
            return Festival.None;
        }

        /// <summary>把节日配色叠加到 Theme 的有效颜色上；用户配色由调用方保留在 _userAccent。</summary>
        internal static void ApplyPalette(Festival festival, ref Color accent, ref Color enabled, ref Color disabled,
            ref Color hoverOn, ref Color hoverOff, ref Color background, ref Color text, ref Color textDim)
        {
            switch (festival)
            {
                case Festival.Christmas:
                    accent = ChristmasAccent; enabled = ChristmasEnabled; disabled = ChristmasDisabled;
                    hoverOn = ChristmasHoverOn; hoverOff = ChristmasHoverOff;
                    background = ChristmasBackground; text = ChristmasText; textDim = ChristmasTextDim;
                    break;
                case Festival.NewYear:
                    accent = NewYearAccent; enabled = NewYearEnabled; disabled = NewYearDisabled;
                    hoverOn = NewYearHoverOn; hoverOff = NewYearHoverOff;
                    background = NewYearBackground; text = NewYearText; textDim = NewYearTextDim;
                    break;
                case Festival.Halloween:
                    accent = HalloweenAccent; enabled = HalloweenEnabled; disabled = HalloweenDisabled;
                    hoverOn = HalloweenHoverOn; hoverOff = HalloweenHoverOff;
                    background = HalloweenBackground; text = HalloweenText; textDim = HalloweenTextDim;
                    break;
            }
        }

        /// <summary>
        /// 在 ClickGUI 窗口之上绘制节日装饰（仅 Repaint）。windows 用来在标题栏右侧点缀雪花。
        /// 所有位置/速度由固定种子哈希给出，因此每帧无分配、结果可复现。
        /// </summary>
        internal static void DrawOverlay(GuiContext ctx, IReadOnlyList<GuiWindow> windows)
        {
            if (ctx == null) return;
            Event e = ctx.E;
            if (e == null || e.type != EventType.Repaint) return;

            Festival festival = Current;
            if (festival == Festival.None) return;

            float t = Time.unscaledTime;
            float scale = Theme.Scale;
            float width = Screen.width;
            float height = Screen.height;
            if (width <= 0f || height <= 0f) return;

            if (festival == Festival.Christmas)
            {
                DrawTitleSnowflakes(windows, t, scale);
                DrawSnowfall(t, scale, width, height);
            }
            else if (festival == Festival.NewYear)
            {
                DrawFireworks(t, scale, width, height);
                DrawConfetti(t, scale, width, height);
            }
            else if (festival == Festival.Halloween)
            {
                DrawEmbers(t, scale, width, height);
            }
        }

        // ───────────────────────────── 圣诞：标题雪花 + 飘雪 ─────────────────────────────

        private static void DrawTitleSnowflakes(IReadOnlyList<GuiWindow> windows, float t, float scale)
        {
            if (windows == null) return;
            float titleH = Theme.TitleBarHeight;
            if (titleH <= 0f) return;

            for (int w = 0; w < windows.Count; w++)
            {
                GuiWindow window = windows[w];
                if (window == null) continue;
                Rect bounds = window.Bounds;
                if (bounds.width <= 0f || bounds.height <= 0f) continue;

                float cy = bounds.y + titleH * 0.5f;
                float arm = Mathf.Max(2f, 3.2f * scale);
                for (int i = 0; i < 3; i++)
                {
                    float fx = bounds.xMax - titleH * (0.32f + i * 0.24f);
                    float fy = cy + titleH * ((Hash(w * 7 + i * 3 + 1) - 0.5f) * 0.34f);
                    float twinkle = 0.55f + 0.35f * Mathf.Sin(t * 2.1f + w * 1.7f + i * 2.3f);
                    Color c = new Color(1f, 1f, 1f, Mathf.Clamp01(twinkle));
                    float thickness = Mathf.Max(1f, scale);
                    Draw.Fill(new Rect(fx - arm, fy - thickness * 0.5f, arm * 2f, thickness), c);
                    Draw.Fill(new Rect(fx - thickness * 0.5f, fy - arm, thickness, arm * 2f), c);
                }
            }
        }

        private static void DrawSnowfall(float t, float scale, float width, float height)
        {
            const int count = 64;
            for (int i = 0; i < count; i++)
            {
                float seedX = Hash(i * 2 + 11);
                float seedY = Hash(i * 2 + 12);
                float speed = 0.045f + 0.075f * Hash(i + 101);
                float sway = 0.015f * Mathf.Sin(t * 0.8f + i * 1.3f);
                float x = Mathf.Repeat(seedX + sway, 1f) * width;
                float y = Mathf.Repeat(seedY + t * speed, 1f) * height;
                float size = (1.5f + 2.5f * Hash(i + 202)) * scale;
                float alpha = 0.30f + 0.50f * Hash(i + 303);
                Draw.Fill(new Rect(x, y, size, size), new Color(1f, 1f, 1f, alpha));
            }
        }

        // ───────────────────────────── 新年：烟花 + 彩带 ─────────────────────────────

        private static void DrawFireworks(float t, float scale, float width, float height)
        {
            const int bursts = 3;
            const int rays = 14;
            for (int b = 0; b < bursts; b++)
            {
                float period = 3.6f + b * 0.9f;
                float phase = Mathf.Repeat(t / period + b * 0.31f, 1f);
                float radius = phase * 130f * scale;
                float fade = Mathf.Clamp01(1f - phase) * 0.82f;
                if (fade <= 0.02f) continue;

                Vector2 center = new Vector2(
                    width * (0.18f + 0.30f * b + 0.08f * Hash(b * 5 + 1)),
                    height * (0.16f + 0.07f * Hash(b * 5 + 2) + 0.05f * b));
                Color color = FireworkColors[b % FireworkColors.Length];
                color.a = fade;
                float size = Mathf.Max(1.5f, 3f * scale * (1f - phase * 0.45f));

                for (int j = 0; j < rays; j++)
                {
                    float angle = (j / (float)rays) * Mathf.PI * 2f + b * 0.6f;
                    float r = radius * (0.72f + 0.28f * Hash(b * 31 + j));
                    float x = center.x + Mathf.Cos(angle) * r;
                    float y = center.y + Mathf.Sin(angle) * r;
                    Draw.Fill(new Rect(x - size * 0.5f, y - size * 0.5f, size, size), color);
                }
            }
        }

        private static void DrawConfetti(float t, float scale, float width, float height)
        {
            const int count = 40;
            for (int i = 0; i < count; i++)
            {
                float seedX = Hash(i * 3 + 21);
                float seedY = Hash(i * 3 + 22);
                float speed = 0.03f + 0.05f * Hash(i + 404);
                float x = Mathf.Repeat(seedX + 0.025f * Mathf.Sin(t * 0.9f + i), 1f) * width;
                float y = Mathf.Repeat(seedY + t * speed, 1f) * height;
                float w = Mathf.Max(1.5f, 3f * scale);
                float h = Mathf.Max(3f, 6f * scale);
                Color c = ConfettiColors[i % ConfettiColors.Length];
                c.a = 0.55f + 0.30f * Hash(i + 505);
                Draw.Fill(new Rect(x, y, w, h), c);
            }
        }

        // ───────────────────────────── 万圣节（可选）：橙紫火星 ─────────────────────────────

        private static void DrawEmbers(float t, float scale, float width, float height)
        {
            const int count = 24;
            for (int i = 0; i < count; i++)
            {
                float seedX = Hash(i * 2 + 41);
                float seedY = Hash(i * 2 + 42);
                float speed = 0.015f + 0.02f * Hash(i + 606);
                float x = Mathf.Repeat(seedX + 0.03f * Mathf.Sin(t * 0.6f + i * 1.1f), 1f) * width;
                float y = Mathf.Repeat(seedY - t * speed, 1f) * height;
                float size = (2f + 2f * Hash(i + 707)) * scale;
                float alpha = 0.25f + 0.35f * (0.5f + 0.5f * Mathf.Sin(t * 1.7f + i));
                Color c = (i % 2 == 0)
                    ? new Color(1f, 0.52f, 0.12f, alpha)
                    : new Color(0.68f, 0.36f, 0.90f, alpha);
                Draw.Fill(new Rect(x, y, size, size), c);
            }
        }

        private static float Hash(int n)
        {
            float v = Mathf.Sin(n * 12.9898f + 78.233f) * 43758.5453f;
            return v - Mathf.Floor(v);
        }
    }
}
