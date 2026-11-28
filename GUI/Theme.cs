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

        /// <summary>
        /// 全局 GUI 缩放的只读视图。外观是 GUI 的所有物：任何模块只能读，不能改
        /// （过去是 public 可写字段，一次手滑的赋值就会把整屏缩放/配色带偏）。
        /// 唯一写入入口是 ApplyScale / ApplyOpacity / ApplyAccent，只由 ClickGuiManager 调用。
        /// </summary>
        public static float Scale => _scale;

        /// <summary>窗口不透明度的只读视图（写入走 ApplyOpacity，赋值即钳制）。</summary>
        public static float Opacity => _opacity;

        /// <summary>强调色（GUI 边框/标题栏）：只读视图，写入走 ApplyAccent。</summary>
        public static Color Accent { get; private set; } = Hex("#00D900");

        public static Color Background { get; private set; } = Hex("#1F1F1F");
        public static Color Text       { get; private set; } = Hex("#E6E6E6");
        public static Color TextDim    { get; private set; } = Hex("#A0A0A0");
        public static Color Enabled    { get; private set; } = Hex("#00D900");
        public static Color Disabled   { get; private set; } = Hex("#D90000");

        public static Color HoverOn    { get; private set; } = Hex("#00FF00");
        public static Color HoverOff   { get; private set; } = Hex("#FF0000");

        /// <summary>界面缩放的唯一写入点（GUI 外观设置 / 配置恢复）。</summary>
        internal static void ApplyScale(float value) => _scale = Mathf.Clamp(value, MinScale, MaxScale);

        /// <summary>不透明度的唯一写入点。</summary>
        internal static void ApplyOpacity(float value) => _opacity = Mathf.Clamp(value, MinOpacity, MaxOpacity);

        /// <summary>强调色的唯一写入点。</summary>
        internal static void ApplyAccent(Color value) => Accent = value;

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

        /// <summary>滚动条轨道宽度。</summary>
        public static float ScrollTrackWidth => Mathf.Max(2f, OutlineWidth * 2f);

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
