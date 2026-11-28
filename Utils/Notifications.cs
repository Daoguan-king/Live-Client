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
    /// 契约（不得更改）：Show(string text, bool enabled) / Draw()。
    /// </summary>
    public static class Notifications
    {
        private const int MaxEntries = 5;
        private const float Lifetime = 3f;
        private const float FadeOutTime = 0.5f;
        private const float EntryHeight = 26f;
        private const float EntryGap = 4f;
        private const float EntryWidth = 260f;
        private const float Margin = 12f;
        private const float AccentWidth = 3f;
        private const int FontSize = 13;

        private static readonly Color EnabledColor = new Color(0.24f, 0.78f, 0.35f, 1f);
        private static readonly Color DisabledColor = new Color(0.90f, 0.30f, 0.26f, 1f);
        private static readonly Color BackColor = new Color(0.06f, 0.06f, 0.07f, 0.82f);

        private static readonly List<Entry> Entries = new List<Entry>();

        private static Texture2D _pixel;
        private static GUIStyle _label;
        private static int _lastFrame = -1;
        private static bool _errorLogged;

        private sealed class Entry
        {
            public string Text;
            public bool Enabled;
            public bool Neutral;
            public float Born;
        }

        private static float Now => Time.realtimeSinceStartup;

        /// <summary>弹出一条提示（不带开/关前缀，强调色条）：用于「语言已切换」这类状态说明。</summary>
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
                // 只在 Repaint 阶段真正绘制，避免 Layout 阶段重复创建控件/字体。
                if (Event.current != null && Event.current.type != EventType.Repaint) return;

                EnsureResources();

                float now = Now;
                float baseY = Screen.height - Margin - EntryHeight;
                float x = Screen.width - Margin - EntryWidth;

                // 最新的在最下方（贴着右下角），旧的依次向上堆叠。
                for (int i = Entries.Count - 1, slot = 0; i >= 0; i--, slot++)
                {
                    Entry entry = Entries[i];
                    float alpha = Mathf.Clamp01((Lifetime - (now - entry.Born)) / FadeOutTime);
                    Rect rect = new Rect(x, baseY - slot * (EntryHeight + EntryGap), EntryWidth, EntryHeight);

                    Color accent = entry.Enabled ? EnabledColor : DisabledColor;

                    UnityEngine.GUI.color = new Color(BackColor.r, BackColor.g, BackColor.b, BackColor.a * alpha);
                    UnityEngine.GUI.DrawTexture(rect, _pixel);
                    UnityEngine.GUI.color = new Color(accent.r, accent.g, accent.b, alpha);
                    UnityEngine.GUI.DrawTexture(new Rect(rect.x, rect.y, AccentWidth, rect.height), _pixel);
                    UnityEngine.GUI.color = Color.white;

                    _label.normal.textColor = new Color(1f, 1f, 1f, alpha);
                    UnityEngine.GUI.Label(new Rect(rect.x + AccentWidth, rect.y, rect.width - AccentWidth, rect.height),
                        (entry.Neutral
                            ? string.Empty
                            : entry.Enabled ? Live.Core.L.T("[ 开启 ] ", "[ ON ] ") : Live.Core.L.T("[ 关闭 ] ", "[ OFF ]")) + entry.Text, _label);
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
                _label = new GUIStyle(UnityEngine.GUI.skin.label)
                {
                    fontSize = FontSize,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleLeft,
                    wordWrap = false,
                    clipping = TextClipping.Clip,
                    richText = false,
                    padding = new RectOffset(9, 6, 0, 0)
                };

                // 默认 skin 字体不含中文；用系统字体保证中文可显示。
                Font font = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Segoe UI" }, FontSize);
                if (font != null)
                {
                    font.hideFlags = HideFlags.HideAndDontSave;
                    _label.font = font;
                }
            }
        }
    }
}
