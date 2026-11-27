namespace Live.GUI.Hud
{
    /// <summary>
    /// HUD 元素：由 HudLayer 统一调度绘制。
    /// 坐标一律为屏幕像素（GUI 空间，原点左上、y 向下），缩放由元素自己从 Theme.Scale 派生。
    /// </summary>
    public interface IHudElement
    {
        /// <summary>为 false 时 HudLayer 直接跳过，元素连布局都不做。</summary>
        bool Visible { get; }

        /// <summary>仅在 OnGUI 事件中被调用。</summary>
        void Draw();
    }
}
