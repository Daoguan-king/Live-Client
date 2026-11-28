using System;
using Live.GUI;
using Live.GUI.Hud;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 屏幕边缘方向箭头 + 距离文字的唯一实现（查找 / 矿透共用，禁止复制第二份）。
    /// 渲染约定：Dir 是「要往哪边转」的屏幕方向（y 已翻转到 GUI 坐标），箭头沿 Dir 贴到屏幕边缘，
    /// 文字沿 Dir 反向挪进屏幕内；所有尺寸由调用方传进来的 Theme 缩放派生值决定。
    /// </summary>
    internal static class HudArrow
    {
        private const float LengthBase = 14f;
        private const float WidthBase = 10f;
        private const float MarginBase = 26f;

        internal struct Hit
        {
            public Vector2 Dir;
            public float Distance;
            public string Label;
        }

        internal static readonly Comparison<Hit> ByDistance = (a, b) => a.Distance.CompareTo(b.Distance);

        internal static string Text(string name, float distance)
        {
            string meters = distance.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "m";
            return string.IsNullOrEmpty(name) ? meters : name + "  " + meters;
        }

        /// <summary>箭头贴边 + 距离文字：箭头中心线指向目标，文字往屏幕中心方向挪，超界时夹回屏幕内。</summary>
        internal static void Draw(Hit hit, Vector2 center, Color color,
            GUIStyle style, float labelWidth, float labelHeight)
        {
            float scale = Theme.Scale;
            Vector2 dir = hit.Dir;
            // 贴边（EdgePoint）与夹回屏幕（ClampToScreen）的算术都在 WorldProject，这里只画。
            Vector2 tip = WorldProject.EdgePoint(dir, center, MarginBase * scale);

            float length = LengthBase * scale;
            Triangle(tip, dir, length, WidthBase * scale * 0.5f, color);

            float offset = length + labelHeight + 2f;
            Vector2 at = WorldProject.ClampToScreen(
                new Vector2(tip.x - dir.x * offset - labelWidth * 0.5f,
                            tip.y - dir.y * offset - labelHeight * 0.5f),
                new Vector2(labelWidth, labelHeight),
                out _);

            global::Live.GUI.Draw.Text(new Rect(at.x, at.y, labelWidth, labelHeight),
                Text(hit.Label, hit.Distance), style, color);
        }

        /// <summary>实心三角箭头（tip 朝外）：按屏幕行切片段落画，每行一次 DrawTexture，避免逐像素调用。</summary>
        private static void Triangle(Vector2 tip, Vector2 dir, float length, float halfWidth, Color color)
        {
            Vector2 back = tip - dir * length;
            Vector2 perp = new Vector2(-dir.y, dir.x);
            Vector2 a = back + perp * halfWidth;
            Vector2 b = back - perp * halfWidth;

            float minY = Mathf.Floor(Mathf.Min(tip.y, Mathf.Min(a.y, b.y)));
            float maxY = Mathf.Ceil(Mathf.Max(tip.y, Mathf.Max(a.y, b.y)));
            for (float y = minY; y <= maxY; y += 1f)
            {
                float row = y + 0.5f;
                float lo = float.MaxValue;
                float hi = float.MinValue;
                Span(row, tip, a, ref lo, ref hi);
                Span(row, a, b, ref lo, ref hi);
                Span(row, b, tip, ref lo, ref hi);
                if (hi > lo) global::Live.GUI.Draw.Fill(new Rect(lo, y, hi - lo, 1f), color);
            }
        }

        private static void Span(float y, Vector2 from, Vector2 to, ref float lo, ref float hi)
        {
            float dy = to.y - from.y;
            if (Mathf.Abs(dy) < 1e-5f) return;
            float t = (y - from.y) / dy;
            if (t < 0f || t > 1f) return;
            float x = from.x + (to.x - from.x) * t;
            if (x < lo) lo = x;
            if (x > hi) hi = x;
        }
    }
}
