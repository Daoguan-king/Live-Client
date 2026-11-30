using System;
using System.Collections.Generic;
using Live.GUI;
using GD = Live.GUI.Draw;
using Live.GUI.Hud;
using UnityEngine;
using UGUI = UnityEngine.GUI;

namespace Live.Modules.World.Path
{
    /// <summary>
    /// 路径绘制：PathService.Result.Cells → 屏幕折线 / 节点 / 目标标记。
    ///
    /// 为什么单独一个 IHudElement 而不是塞进 Baritone.OnGui：
    ///   HudLayer 会给每个元素单独兜异常、按注册顺序绘制，并且 Plugin 只在 OnGUI 里调一次
    ///   HudLayer.Render；模块自己的 OnGui 没有这层隔离，一个坏格子就会把整个 HUD 带黑。
    ///
    /// 数据来源只有两份，不新增任何每帧场景扫描：
    ///   · PathService.Result.Cells（格坐标；搜索期间为空，终态一次性填好：found = 完整路径，false = 部分）；
    ///   · IPathWorld.CellCenter（格心世界坐标，GamePathWorld 自己带缓存）。
    ///   投影统一走 WorldProject.TryProject（全仓唯一 WorldToScreenPoint 实现，含 z<=0 丢弃与 y 翻转）。
    ///
    /// 只画 visible 段：相邻两点任一投影失败（相机背后）就跳过该段；整段落在屏幕外的也跳过，
    /// 这样 300 格的长路径在缩小的视野里不会产生与像素数量成正比的绘制。
    /// </summary>
    internal sealed class PathRenderer : IHudElement
    {
        /// <summary>模块每帧推进来的一份绘制参数（颜色是 ColorSetting 的值，宽度已乘 Theme.Scale 前的基准）。</summary>
        internal struct Look
        {
            public bool ShowPath;
            public bool ShowNodes;
            public Color PathColor;
            public Color NodeColor;
            public Color GoalColor;

            /// <summary>线宽（逻辑像素，绘制时再乘 Theme.Scale）。</summary>
            public float LineWidth;
        }

        /// <summary>节点小方框边长基准（逻辑像素）。</summary>
        private const float NodeBase = 3f;

        /// <summary>目标十字半臂长基准（逻辑像素）。</summary>
        private const float GoalArmBase = 9f;

        /// <summary>虚线节拍基准：实线段 / 间隔（逻辑像素）。</summary>
        private const float DashBase = 6f;
        private const float GapBase = 4f;

        private Look _look;

        /// <summary>已投影的屏幕点与「该点是否可画」；两个表同长，避免每帧装箱/元组。</summary>
        private readonly List<Vector2> _screen = new List<Vector2>();
        private readonly List<bool> _ok = new List<bool>();

        internal void Apply(Look look) { _look = look; }

        /// <summary>
        /// 只有「显示路径 + 有东西可画 + 遵守 HideOutsideGame」三件事都成立时才 Visible；
        /// 目标标记单独存在（还没有结果）时也要画，用户才知道目标登记成功了。
        /// </summary>
        public bool Visible
        {
            get
            {
                if (!_look.ShowPath) return false;
                if (HudLayer.HideOutsideGame && !HudLayer.InGame) return false;
                return PathService.Result.Cells.Count > 0 || PathService.Goal != null;
            }
        }

        public void Draw()
        {
            Camera cam = Camera.main;
            if (cam == null) return;

            PathResult result = PathService.Result;
            List<Vector2Int> cells = result.Cells;

            // 没有结果但目标还在：只画目标标记（鼠标点了个到不了的地方也有反馈）。
            if (cells.Count == 0)
            {
                DrawGoal(cam);
                return;
            }

            float scale = Theme.Scale;
            float width = Mathf.Max(1f, _look.LineWidth * scale);

            Project(cam, cells);

            // 「只找到这里」= 搜索还没成功但已经有部分路径（被预算/超时截断）。用半透明 + 虚线表达，
            // 不把它画成一条能走的实线：Found 是唯一「这条路径完整」的判据。
            bool partial = !result.Found;
            Color color = partial ? Theme.WithAlpha(_look.PathColor, 0.45f) : _look.PathColor;

            for (int i = 1; i < _screen.Count; i++)
            {
                if (!_ok[i - 1] || !_ok[i]) continue;
                if (partial) DrawDashed(_screen[i - 1], _screen[i], width, color, scale);
                else DrawSegment(_screen[i - 1], _screen[i], width, color);
            }

            if (_look.ShowNodes) DrawNodes(scale);
            DrawGoal(cam);
        }

        // ───────────────────────── 投影 ─────────────────────────

        /// <summary>
        /// 把每个格子投影成屏幕点；失败的点在 _ok 里记 false（相邻两段都会被跳过），
        /// 保持下标与 cells 一一对应，绘制循环不需要额外判空。
        /// </summary>
        private void Project(Camera cam, List<Vector2Int> cells)
        {
            _screen.Clear();
            _ok.Clear();
            for (int i = 0; i < cells.Count; i++)
            {
                Vector2 world;
                try
                {
                    world = PathWorldSeam.CellCenter(cells[i]);
                }
                catch (Exception e)
                {
                    // 世界正在重生成时 GamePathWorld 可能取不到网格：记一次，本帧该点不画。
                    WorldLog.Once("PathRenderer.CellCenter", e);
                    _screen.Add(default(Vector2));
                    _ok.Add(false);
                    continue;
                }

                bool ok = WorldProject.TryProject(cam, world, out Vector2 screen);
                _screen.Add(screen);
                _ok.Add(ok);
            }
        }

        private void DrawNodes(float scale)
        {
            float size = Mathf.Max(2f, NodeBase * scale);
            Color color = _look.NodeColor;
            for (int i = 0; i < _screen.Count; i++)
            {
                if (!_ok[i]) continue;
                Vector2 p = _screen[i];
                if (!Inside(p, size)) continue;
                GD.Fill(new Rect(p.x - size * 0.5f, p.y - size * 0.5f, size, size), color);
            }
        }

        // ───────────────────────── 目标标记 ─────────────────────────

        /// <summary>
        /// 目标格：GoalCell/GoalNear 用锚点格；GoalRow/GoalColumn 的锚点是 (0,Y)/(X,0)，
        /// 直接投影会指到世界左缘/底缘，所以换成「玩家所在列/行的那个格」，十字才落在看得见的地方。
        /// </summary>
        private void DrawGoal(Camera cam)
        {
            PathGoal goal = PathService.Goal;
            if (goal == null) return;
            if (!PathWorldSeam.TryGoalCell(goal, out Vector2Int cell)) return;

            Vector2 world;
            try
            {
                world = PathWorldSeam.CellCenter(cell);
            }
            catch (Exception e)
            {
                WorldLog.Once("PathRenderer.GoalCell", e);
                return;
            }

            if (!WorldProject.TryProject(cam, world, out Vector2 screen)) return;

            float arm = Mathf.Max(3f, GoalArmBase * Theme.Scale);
            float width = Mathf.Max(1f, Theme.Scale);
            Color color = _look.GoalColor;

            DrawSegment(new Vector2(screen.x - arm, screen.y), new Vector2(screen.x + arm, screen.y), width, color);
            DrawSegment(new Vector2(screen.x, screen.y - arm), new Vector2(screen.x, screen.y + arm), width, color);
        }

        // ───────────────────────── 线段 ─────────────────────────

        /// <summary>屏幕像素坐标（IMGUI，y 向下）下的一条线：旋转矩形，与 Trajectories.DrawScreenSegment 同一手法。</summary>
        private static void DrawSegment(Vector2 a, Vector2 b, float width, Color color)
        {
            Vector2 delta = b - a;
            float len = delta.magnitude;
            if (len < 0.5f) return;
            if (!TouchesScreen(a, b, width)) return;

            Matrix4x4 saved = UGUI.matrix;
            try
            {
                GUIUtility.RotateAroundPivot(WorldProject.ScreenAngle(a, b), a);
                GD.Fill(new Rect(a.x, a.y - width * 0.5f, len, width), color);
            }
            finally
            {
                UGUI.matrix = saved;
            }
        }

        /// <summary>虚线：沿屏幕线段按「实线段 / 间隔」步进，节拍固定为逻辑像素，缩放后视觉密度不变。</summary>
        private static void DrawDashed(Vector2 a, Vector2 b, float width, Color color, float scale)
        {
            Vector2 delta = b - a;
            float len = delta.magnitude;
            if (len < 0.5f) return;
            if (!TouchesScreen(a, b, width)) return;

            float dash = Mathf.Max(2f, DashBase * scale);
            float gap = Mathf.Max(1f, GapBase * scale);
            Vector2 dir = delta / len;

            // 一段最多 DashLimit 节：极长的屏幕段按比例放大节拍，画出来仍是虚线，但绘制次数有硬上界。
            const int DashLimit = 128;
            if (len / (dash + gap) > DashLimit)
            {
                float step = len / DashLimit;
                dash = step * 0.6f;
                gap = step * 0.4f;
            }

            for (float t = 0f; t < len; t += dash + gap)
            {
                float t2 = Mathf.Min(len, t + dash);
                DrawSegment(a + dir * t, a + dir * t2, width, color);
            }
        }

        /// <summary>
        /// 线段包围盒与屏幕矩形是否相交（外扩线宽）：整段在屏幕外就直接不做旋转绘制。
        /// 只用于跳过，判定偏保守（宁可多画），不影响可见结果。
        /// </summary>
        private static bool TouchesScreen(Vector2 a, Vector2 b, float width)
        {
            float pad = width + 2f;
            float minX = Mathf.Min(a.x, b.x) - pad;
            float maxX = Mathf.Max(a.x, b.x) + pad;
            float minY = Mathf.Min(a.y, b.y) - pad;
            float maxY = Mathf.Max(a.y, b.y) + pad;
            return maxX >= 0f && minX <= Screen.width && maxY >= 0f && minY <= Screen.height;
        }

        private static bool Inside(Vector2 p, float size)
        {
            return p.x + size >= 0f && p.x - size <= Screen.width
                && p.y + size >= 0f && p.y - size <= Screen.height;
        }
    }
}
