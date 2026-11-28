using UnityEngine;

namespace Live.GUI.Hud
{
    /// <summary>
    /// 世界坐标 → IMGUI 屏幕坐标（原点左上、y 向下）的唯一实现：全仓只有这里调用 Camera.WorldToScreenPoint。
    ///
    /// 基础投影（11 个调用点：Esp / LockHighlight / Trajectories / Freecam / ExplosiveTimer / Search / Xray / Flight）：
    ///   Vector3 s = cam.WorldToScreenPoint(world);
    ///   if (s.z &lt;= 0f) &lt;丢弃&gt;;                              // 相机平面之后
    ///   Vector2 p = new Vector2(s.x, Screen.height - s.y);      // Unity 原点左下 → IMGUI 原点左上
    /// z 判定就是 Unity 的「相机前方距离 ≤ 0」（先丢弃再翻转，顺序不影响结果）；y 翻转固定 Screen.height - s.y，
    /// 没有任何一处用 Screen.height - 1 - y；IsOnScreen 沿用 Esp.DrawAt 的比较：严格越界才算屏外，压边界仍算屏内。
    /// 由投影派生的两个能力原先手写在 Search.cs 的 HudArrow 里（查找 / 矿透共用），现同样只此一份：
    ///   · ArrowDirection —— 屏幕外指示方向，只用摄像机局部 XY（y 取反）：相机背后的目标被 Unity 的投影镜像过，
    ///     用投影数值会指反；
    ///   · 钳到屏幕内 —— EdgePoint 把方向射线压到 margin 内缩的边缘（箭头尖端），ClampToScreen 把矩形左上角
    ///     钳进屏幕（箭头旁的距离文字）。
    /// 全是纯算术，无状态、不扫场景；HudArrow 只剩三角与文字绘制。
    /// </summary>
    internal static class WorldProject
    {
        /// <summary>
        /// 单个世界点 → IMGUI 像素坐标；相机背后（z ≤ 0）返回 false，等价于原代码的「丢这一段」。
        /// cam 为 null 时返回 false：调用前都已判过相机，这条只是不给 NRE 留口子，不改变任何可见行为。
        /// </summary>
        internal static bool TryProject(Camera cam, Vector3 world, out Vector2 screen)
        {
            screen = default(Vector2);
            if (cam == null) return false;

            Vector3 p = cam.WorldToScreenPoint(world);
            if (p.z <= 0f) return false;

            screen = new Vector2(p.x, Screen.height - p.y);
            return true;
        }

        /// <summary>
        /// 两个点一起投影：任一点在相机背后就返回 false，等价于原代码的「两个 WorldToScreenPoint +
        /// if (a.z &lt;= 0f || b.z &lt;= 0f) continue;」（Freecam.RenderTrail / Trajectories.DrawSegment /
        /// Trajectories.FillFan / Flight 轨迹的端点）。
        /// </summary>
        internal static bool TryProjectPair(Camera cam, Vector3 from, Vector3 to,
                                            out Vector2 screenFrom, out Vector2 screenTo)
        {
            screenFrom = default(Vector2);
            screenTo = default(Vector2);
            if (!TryProject(cam, from, out screenFrom)) return false;
            return TryProject(cam, to, out screenTo);
        }

        /// <summary>
        /// 已投影的 IMGUI 坐标是否落在屏幕矩形内（含边界），与 Esp.DrawAt 改前的
        /// 「sx &lt; 0f || sx &gt; Screen.width || sy &lt; 0f || sy &gt; Screen.height」逐项等价。
        /// </summary>
        internal static bool IsOnScreen(Vector2 screen)
        {
            return screen.x >= 0f && screen.x <= Screen.width &&
                   screen.y >= 0f && screen.y <= Screen.height;
        }

        /// <summary>
        /// 屏幕外目标的指示方向（单位向量，GUI 坐标 y 向下）：摄像机局部空间的 XY 就是「要往哪边转」，y 取反
        /// 换到 GUI 空间；目标在正后方时 XY 退化为 0，固定指下缘。逐字等价于原 HudArrow.Direction。
        /// </summary>
        internal static Vector2 ArrowDirection(Camera cam, Vector3 world)
        {
            Vector3 local = cam.transform.InverseTransformPoint(world);
            Vector2 dir = new Vector2(local.x, -local.y);
            if (dir.sqrMagnitude < 1e-4f) dir = new Vector2(0f, 1f);
            return dir.normalized;
        }

        /// <summary>
        /// 方向射线与「屏幕矩形内缩 margin」的交点（箭头尖端）：横向到边、纵向到边，取先到的那条。
        /// 逐字等价于原 HudArrow.Draw 的 halfWidth / halfHeight 与 Mathf.Min(kx, ky) 缩放。
        /// </summary>
        internal static Vector2 EdgePoint(Vector2 dir, Vector2 center, float margin)
        {
            float halfWidth = Mathf.Max(1f, center.x - margin);
            float halfHeight = Mathf.Max(1f, center.y - margin);
            float kx = Mathf.Abs(dir.x) > 1e-4f ? halfWidth / Mathf.Abs(dir.x) : float.MaxValue;
            float ky = Mathf.Abs(dir.y) > 1e-4f ? halfHeight / Mathf.Abs(dir.y) : float.MaxValue;
            return center + dir * Mathf.Min(kx, ky);
        }

        /// <summary>
        /// 把 size 大小的矩形左上角钳进屏幕，clamped 报告是否移动过：逐字等价于原 HudArrow.Draw 的
        /// 「Mathf.Clamp(x, 0f, Mathf.Max(0f, screenWidth - width))」两行（矩形比屏幕大时贴左上角）。
        /// </summary>
        internal static Vector2 ClampToScreen(Vector2 position, Vector2 size, out bool clamped)
        {
            Vector2 max = new Vector2(Mathf.Max(0f, Screen.width - size.x),
                                      Mathf.Max(0f, Screen.height - size.y));
            Vector2 p = new Vector2(Mathf.Clamp(position.x, 0f, max.x),
                                    Mathf.Clamp(position.y, 0f, max.y));
            clamped = p.x != position.x || p.y != position.y;
            return p;
        }

        /// <summary>屏幕线段 → GUIUtility.RotateAroundPivot 的角度（度）= Mathf.Atan2(delta.y, delta.x) * Rad2Deg。</summary>
        internal static float ScreenAngle(Vector2 from, Vector2 to)
        {
            return Mathf.Atan2(to.y - from.y, to.x - from.x) * Mathf.Rad2Deg;
        }

        /// <summary>
        /// 方块中心（BlockToWorldPos，一格 = 1 世界单位）到「中心 + ½ 格」的像素长度，包含 0.5 像素下限。
        /// 逐字等价于 Xray 改前的两次原始投影 + 差量取模：改前不判 z（半格点的深度可能与中心反号），这里也不判。
        /// </summary>
        internal static float HalfCellPixels(Camera cam, Vector3 world)
        {
            Vector3 center = cam.WorldToScreenPoint(world);
            Vector3 edge = cam.WorldToScreenPoint(new Vector3(world.x + 0.5f, world.y, 0f));
            return Mathf.Max(0.5f, new Vector2(edge.x - center.x, edge.y - center.y).magnitude);
        }
    }
}
