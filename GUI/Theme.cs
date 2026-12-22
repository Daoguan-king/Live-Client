using UnityEngine;

namespace Live.GUI
{
    /// <summary>
    /// Wurst7 风格配色（取自 Wurst ClickGui/ClickGuiIcons：窗口体=底色@opacity，
    /// 描边=强调色@0.5，标题栏=强调色@opacity，开关=绿 #00D900 / 红 #D90000）。
    /// 只放数据与颜色运算，绘制原语在 GUI/Draw.cs。
    ///
    /// 缩放约定：Scale 是唯一的几何来源。GUI 层任何矩形/字号/间距都必须由这里的
    /// 属性派生（尺寸 = 基准 * Scale），命中判定与绘制共用同一批属性，因此
    /// 鼠标屏幕像素坐标与绘制坐标永远一致；禁止在其它文件里写像素常量。
    /// </summary>
    public static class Theme
    {
        public const float MinScale = 0.5f;
        public const float MaxScale = 2f;

        public const float MinOpacity = 0.3f;
        public const float MaxOpacity = 1f;

        private static float _scale = 1f;
        private static float _opacity = 0.85f;

        // 用户自定义强调色（配置里存的那一份）：彩虹/节日只是叠加显示层，永远不写回这里。
        private static Color _userAccent = Hex("#00D900");

        // 默认配色（彩虹/节日关闭时使用；也是彩虹按色相旋转的基准）。
        private static readonly Color DefaultBackground = Hex("#1F1F1F");
        private static readonly Color DefaultText       = Hex("#E6E6E6");
        private static readonly Color DefaultTextDim    = Hex("#A0A0A0");
        private static readonly Color DefaultEnabled    = Hex("#00D900");
        private static readonly Color DefaultDisabled   = Hex("#D90000");
        private static readonly Color DefaultHoverOn    = Hex("#00FF00");
        private static readonly Color DefaultHoverOff   = Hex("#FF0000");

        // 彩虹色相轮换速度（圈/秒）：约 8 秒走完一圈。
        private const float RainbowCyclesPerSecond = 0.12f;

        // 当前帧有效配色缓存：属性被 GUI/模块每帧读取上百次，同一帧只算一次。
        private static int _paletteFrame = -1;
        private static Color _accentOut, _backgroundOut, _textOut, _textDimOut;
        private static Color _enabledOut, _disabledOut, _hoverOnOut, _hoverOffOut;

        /// <summary>
        /// 全局 GUI 缩放的只读视图。外观是 GUI 的所有物：任何模块只能读，不能改
        /// （过去是 public 可写字段，一次手滑的赋值就会把整屏缩放/配色带偏）。
        /// 唯一写入入口是 ApplyScale / ApplyOpacity / ApplyAccent，只由 ClickGuiManager 调用。
        /// </summary>
        public static float Scale => _scale;

        /// <summary>窗口不透明度的只读视图（写入走 ApplyOpacity，赋值即钳制）。</summary>
        public static float Opacity => _opacity;

        /// <summary>强调色（GUI 边框/标题栏）：只读有效视图，写入走 ApplyAccent（只记用户色）。</summary>
        public static Color Accent { get { EnsurePalette(); return _accentOut; } }

        public static Color Background { get { EnsurePalette(); return _backgroundOut; } }
        public static Color Text       { get { EnsurePalette(); return _textOut; } }
        public static Color TextDim    { get { EnsurePalette(); return _textDimOut; } }
        public static Color Enabled    { get { EnsurePalette(); return _enabledOut; } }
        public static Color Disabled   { get { EnsurePalette(); return _disabledOut; } }

        public static Color HoverOn    { get { EnsurePalette(); return _hoverOnOut; } }
        public static Color HoverOff   { get { EnsurePalette(); return _hoverOffOut; } }

        /// <summary>用户配置里存的强调色（原样，不受彩虹/节日叠加层影响）；配置读写只用它。</summary>
        public static Color UserAccent => _userAccent;

        /// <summary>彩虹界面模式开关（运行期状态，不写配置；关闭后立即恢复用户强调色）。</summary>
        public static bool RainbowMode { get; private set; }

        /// <summary>界面缩放的唯一写入点（GUI 外观设置 / 配置恢复）。</summary>
        internal static void ApplyScale(float value) => _scale = Mathf.Clamp(value, MinScale, MaxScale);

        /// <summary>不透明度的唯一写入点。</summary>
        internal static void ApplyOpacity(float value) => _opacity = Mathf.Clamp(value, MinOpacity, MaxOpacity);

        /// <summary>强调色的唯一写入点：只记录用户色；显示用 Accent 由 EnsurePalette 叠加彩虹/节日。</summary>
        internal static void ApplyAccent(Color value)
        {
            _userAccent = value;
            _paletteFrame = -1;
        }

        /// <summary>切换彩虹界面模式（5 连击版本号触发；不持久化）。</summary>
        internal static void ToggleRainbow()
        {
            RainbowMode = !RainbowMode;
            _paletteFrame = -1;
        }

        /// <summary>显式开/关彩虹模式（不持久化；关闭即恢复用户强调色）。</summary>
        internal static void SetRainbow(bool on)
        {
            RainbowMode = on;
            _paletteFrame = -1;
        }

        /// <summary>有效配色（按帧缓存）：彩虹优先；否则节日主题覆盖；最后回落到用户配色。</summary>
        private static void EnsurePalette()
        {
            int frame = Time.frameCount;
            if (frame == _paletteFrame) return;
            _paletteFrame = frame;

            Color accent = _userAccent;
            Color background = DefaultBackground;
            Color text = DefaultText;
            Color textDim = DefaultTextDim;
            Color enabled = DefaultEnabled;
            Color disabled = DefaultDisabled;
            Color hoverOn = DefaultHoverOn;
            Color hoverOff = DefaultHoverOff;

            SeasonalTheme.Festival festival = SeasonalTheme.Current;
            if (RainbowMode)
            {
                float phase = Mathf.Repeat(Time.unscaledTime * RainbowCyclesPerSecond, 1f);
                accent = RainbowShift(_userAccent, phase);
                enabled = RainbowShift(DefaultEnabled, phase);
                disabled = RainbowShift(DefaultDisabled, phase);
                hoverOn = RainbowShift(DefaultHoverOn, phase);
                hoverOff = RainbowShift(DefaultHoverOff, phase);
                // 背景/文字也带一点轮换色相：深色底保持可读，正文只染极淡的色温。
                background = Hsv(Mathf.Repeat(phase + 0.5f, 1f), 0.35f, 0.16f);
                text = Hsv(phase, 0.08f, 0.93f);
                textDim = Hsv(phase, 0.10f, 0.66f);
            }
            else if (festival != SeasonalTheme.Festival.None)
            {
                SeasonalTheme.ApplyPalette(festival, ref accent, ref enabled, ref disabled,
                    ref hoverOn, ref hoverOff, ref background, ref text, ref textDim);
            }

            _accentOut = accent;
            _backgroundOut = background;
            _textOut = text;
            _textDimOut = textDim;
            _enabledOut = enabled;
            _disabledOut = disabled;
            _hoverOnOut = hoverOn;
            _hoverOffOut = hoverOff;
        }

        /// <summary>把颜色的色相旋转 phase（0..1 圈）：保留用户色的饱和度/亮度倾向，低饱和色抬到可辨认的彩虹色。</summary>
        private static Color RainbowShift(Color c, float phase)
        {
            Color.RGBToHSV(c, out float h, out float s, out float v);
            Color shifted = Hsv(Mathf.Repeat(h + phase, 1f),
                Mathf.Clamp(s, 0.65f, 1f), Mathf.Clamp(v, 0.75f, 1f));
            shifted.a = c.a;
            return shifted;
        }

        private static Color Hsv(float h, float s, float v)
        {
            Color c = Color.HSVToRGB(h, s, v);
            c.a = 1f;
            return c;
        }

        // ───────────────────────── 基础尺寸（全部随 Scale 缩放）─────────────────────────

        public static float WindowWidth    => 210f * Scale;
        public static float Padding        => 2f * Scale;
        public static float OutlineWidth   => 1f * Scale;
        public static float FontSize       => 12f * Scale;

        // ───────────────────── 纵向度量（由真实字体行高派生）─────────────────────
        //
        // CJK 字形在动态字体下的实际行高大于字号，过去用 15/17 的固定比例会把中文字形
        // 纵向裁掉（标题栏尤其明显）。这里不再写死比例：行高/标题栏高取
        //   max(历史基准 * Scale, 真实行高 + 上下各一份 Padding)
        // 真实行高来自 GuiStyles 按字号缓存的度量（font.lineHeight / GUIStyle 排版高度）。
        // 不变量：RowHeight >= TextBoxHeight，因此任何单行文本盒放进行内都不会被裁。

        /// <summary>当前字号下的真实字体行高（像素，已向上取整；由 GuiStyles 按字号缓存）。</summary>
        public static float LineHeight => GuiStyles.LineHeight;

        /// <summary>小一号字（颜色通道 R/G/B 标签）的真实行高。</summary>
        public static float SmallLineHeight => GuiStyles.LineHeightFor(GuiStyles.BaseSize - 2);

        /// <summary>文本盒相对控件上下边缘的最小内缩（≥1px），保证字形不压到描边。</summary>
        public static float TextInset => Mathf.Max(1f, Padding * 0.5f);

        /// <summary>单行文本框/按钮/下拉框所需的最小高度：真实行高 + 上下各一份内缩。</summary>
        public static float TextBoxHeight => LineHeight + TextInset * 2f;

        /// <summary>行高：容纳「真实行高 + 上下 Padding」，且不小于历史基准 15*Scale。</summary>
        public static float RowHeight => Mathf.Max(15f * Scale, LineHeight + Padding * 2f);

        /// <summary>标题栏高：容纳「真实行高 + 上下 Padding」，且不小于历史基准 17*Scale。</summary>
        public static float TitleBarHeight => Mathf.Max(17f * Scale, LineHeight + Padding * 2f);

        /// <summary>下拉选项行高（含文字，故同样不得低于 TextBoxHeight）。</summary>
        public static float OptionRowHeight => Mathf.Max(RowHeight * 0.9f, TextBoxHeight);

        /// <summary>颜色通道行高（只有 R/G/B 小字标签）。</summary>
        public static float ColorRowHeight => Mathf.Max(RowHeight * 0.85f, SmallLineHeight + TextInset * 2f);

        /// <summary>整行动作按钮高度（含居中文字）。</summary>
        public static float ButtonHeight => Mathf.Max(RowHeight * 0.8f, TextBoxHeight);

        /// <summary>设置面板内标签/控件与容器边缘的额外留白。</summary>
        public static float SettingPad => Padding + 3f * Scale;

        /// <summary>滚动条轨道宽度（旧值；滑条旋钮、进度/音量/数量/耐久轨道等仍用这个，勿改滑条外观）。</summary>
        public static float ScrollTrackWidth => Mathf.Max(2f, OutlineWidth * 2f);

        /// <summary>
        /// 垂直滚动条可见轨道/滑块的宽度：Scale=1 时 5px（= OutlineWidth*5，下限 4px；随缩放 7.5px@1.5、10px@2）。
        /// 旧 ScrollTrackWidth 只有 2px，用户反馈太窄难点；只给滚动条用，不动 ScrollTrackWidth（滑条旋钮等仍在用它）。
        /// </summary>
        public static float ScrollBarWidth => Mathf.Max(4f, OutlineWidth * 5f);

        // ───────────────────────── 窗口布局 ─────────────────────────

        /// <summary>窗口之间的水平间隔。</summary>
        public static float WindowGap => 8f * Scale;

        /// <summary>窗口默认摆放的左边距。</summary>
        public static float LayoutMargin => 20f * Scale;

        /// <summary>窗口默认摆放的上边距。</summary>
        public static float LayoutTop => 30f * Scale;

        /// <summary>同一列上下两个窗口的间距（小屏时按屏幕高度自适应）。</summary>
        public static float ColumnPitch => Mathf.Max(240f * Scale, Screen.height * 0.45f);

        /// <summary>窗口内容区最大高度：超出即滚动。</summary>
        public static float MaxViewHeight => Mathf.Max(RowHeight * 4f, Screen.height * 0.55f - TitleBarHeight);

        // ───────────────────────── 底部开关键提示条 ─────────────────────────

        /// <summary>提示条高度：既要容纳真实行高（RowHeight 已保证），也不小于历史基准 16*Scale。</summary>
        public static float FooterHeight => Mathf.Max(RowHeight, 16f * Scale);
        public static float FooterWidth  => Mathf.Max(WindowWidth * 0.8f, 170f * Scale);
        public static float FooterMargin => 8f * Scale;

        /// <summary>提示条占用的屏幕底部高度：窗口位置钳制时预留，避免压住提示条。</summary>
        public static float FooterReserve => FooterHeight + FooterMargin * 2f;

        public static Color Hex(string hex)
        {
            ColorUtility.TryParseHtmlString(hex, out Color c);
            return c;
        }

        public static Color WithAlpha(Color c, float a)
        {
            c.a = a;
            return c;
        }

        public static Color Lighten(Color c, float amount) => new Color(
            Mathf.Clamp01(c.r + (1f - c.r) * amount),
            Mathf.Clamp01(c.g + (1f - c.g) * amount),
            Mathf.Clamp01(c.b + (1f - c.b) * amount),
            c.a);

        public static Color Darken(Color c, float amount)
        {
            c.r = Mathf.Clamp01(c.r * (1f - amount));
            c.g = Mathf.Clamp01(c.g * (1f - amount));
            c.b = Mathf.Clamp01(c.b * (1f - amount));
            return c;
        }

        public static Color WindowBody => WithAlpha(Background, Opacity);
        public static Color WindowOutline => WithAlpha(Accent, 0.5f);
        public static Color TitleBackground => WithAlpha(Accent, Opacity);
    }
}
