using Live.GUI;
using Live.GUI.Hud;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 鼠标靠近 HUD 时整体淡出的共享实现（雷达 / 状态栏 HUD / 注射剂量 HUD 三个元素各自持有一个实例）。
    ///
    /// 判据与取证：
    ///   · 鼠标位置取 Input.mousePosition（原点在屏幕左下、y 向上），IMGUI 的 y 向下，所以
    ///     y = Screen.height - Input.mousePosition.y —— 与三个 HUD 自己的拖动命中判定（Radar.cs:222、
    ///     StatusHud.cs:291、InjectionHud.cs:343 的 new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y)）
    ///     完全同一套坐标，因此「靠近」和「可拖动」永远一致。
    ///   · 命中矩形 = HUD 自身矩形外扩 Pad（随 Theme.Scale 缩放），贴着边缘也算靠近。
    ///   · 目标不透明度 0.25（= 保留 25%），移开恢复 1.0，0.12s 线性过渡（MoveTowards）避免在矩形边缘抖动闪烁。
    ///   · HudLayer.EditMode（ClickGUI 可见 = 可拖动）期间强制 1.0：拖动时不允许因为半透明看不清落点。
    ///
    /// 为什么三个 HUD 共用一组常量、不做成各自可配：
    ///   三者都是同一块屏幕、同一只光标下的常驻信息，淡出语义完全相同；拆成三个滑条只会让设置面板
    ///   变吵，而且没有「这个 HUD 该比别人更淡」的真实需求。需要区分时改这里的三个常量即可。
    ///
    /// 绘制侧用法：Draw 里算矩形后取 fade，再把要画的每个颜色过一遍 Dim(color, fade)。
    /// 系数为 1.0 时 Dim 原样返回，不参与淡出时零额外开销。
    /// </summary>
    internal sealed class HudFade
    {
        /// <summary>鼠标贴上来时整体降到的不透明度。</summary>
        private const float TargetAlpha = 0.25f;

        /// <summary>淡入/淡出时长（秒）。</summary>
        private const float Transition = 0.12f;

        /// <summary>命中矩形外扩的基准像素（再乘 Theme.Scale）。</summary>
        private const float PadBase = 6f;

        /// <summary>当前淡出系数（1.0 = 不透明）。</summary>
        private float _alpha = 1f;

        /// <summary>上一帧的帧号：OnGUI 每帧来多趟（Layout/Repaint），过渡只推进一次。</summary>
        private int _frame = -1;

        /// <summary>每次 Draw 调用一次；返回要乘到颜色 alpha 上的系数。</summary>
        internal float Update(Rect area)
        {
            if (HudLayer.EditMode)
            {
                // GUI 可见即可拖动：直接恢复不透明并让出过渡，避免拖动时看不见自己拖到哪。
                _alpha = 1f;
                _frame = -1;
                return _alpha;
            }

            float goal = Near(area) ? TargetAlpha : 1f;
            int frame = Time.frameCount;
            if (frame != _frame)
            {
                _frame = frame;
                _alpha = Mathf.MoveTowards(_alpha, goal, Time.unscaledDeltaTime / Transition);
            }
            return _alpha;
        }

        /// <summary>把淡出系数乘进颜色 alpha；alpha ≥ 1 时原样返回。</summary>
        internal static Color Dim(Color c, float alpha)
        {
            if (alpha >= 0.999f) return c;
            c.a *= alpha;
            return c;
        }

        private static bool Near(Rect area)
        {
            float pad = Mathf.Max(2f, PadBase * Theme.Scale);   // Theme.Scale 已钳在 0.5–2.0
            float x = Input.mousePosition.x;
            float y = Screen.height - Input.mousePosition.y;
            return x >= area.x - pad && x <= area.xMax + pad
                && y >= area.y - pad && y <= area.yMax + pad;
        }
    }
}
