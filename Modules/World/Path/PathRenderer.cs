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
    /// 路径绘制：PathService.Result.Cells / BreakCells → 屏幕折线 / 节点 / 目标标记 / 需要挖开的方块。
    ///
    /// 为什么单独一个 IHudElement 而不是塞进 Baritone.OnGui：
    ///   HudLayer 会给每个元素单独兜异常、按注册顺序绘制，并且 Plugin 只在 OnGUI 里调一次
    ///   HudLayer.Render；模块自己的 OnGui 没有这层隔离，一个坏格子就会把整个 HUD 带黑。
    ///
    /// 数据来源只有两份，不新增任何每帧场景扫描：
    ///   · PathService.Result.Cells / BreakCells（格坐标；搜索期间为空，终态一次性填好：found = 完整路径，false = 部分）；
    ///   · IPathWorld.CellCenter（格心世界坐标，GamePathWorld 自己带缓存）。
    ///   投影统一走 WorldProject.TryProject（全仓唯一 WorldToScreenPoint 实现，含 z&lt;=0 丢弃与 y 翻转）。
    ///
    /// 旧实现在屏幕边界处没有「裁」，只有「丢」，所以长路径在屏幕上常常只剩贴着玩家的一小段：
    ///   · 相邻两点任一投影失败就 continue —— 那一段连同两侧的连接一起消失，折线被撕成两截；
    ///   · 整段包围盒不与屏幕相交就 return（这一条本身是对的，是性能约束）；
    ///   · 其余「一端在屏幕外」的段完全不裁，直接把世界距离当屏幕长度画。一格 = 1 世界单位，
    ///     近视角下一格就是几十到几百像素，几十格外的端点轻易到几万像素：画出来是一个被旋转过的
    ///     巨大矩形，它在屏幕里的可见部分就完全交给 IMGUI 的裁剪去决定 —— 要么整块丢掉（于是只剩
    ///     近处那一小段），要么白填几万像素。两种情况都不是我们能推理、也不是我们能控制的。
    /// 现在：先裁再画（算法见 ClipToScreen），一段都不丢；投影失败的点用直线接过去（见 DrawPath）。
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

            /// <summary>
            /// 需要挖开的方块（BreakCells）的颜色。设置 key 由 Baritone 模块声明（breakColor，默认 #FF7A00）；
            /// 在它接上之前这里恒为 default(Color)（alpha = 0），绘制时由 BreakColorOrDefault 翻译成缺省色 ——
            /// 于是「模块还没设置」不会被误当成「用户选了全透明」。
            /// 用自动属性而不是裸字段：字段没有任何写入点会触发 CS0649 警告（"从未赋值"），
            /// 而那正是「B 端还没接上」这个合法状态的常态。
            /// </summary>
            public Color BreakColor { get; set; }

            /// <summary>线宽（逻辑像素，绘制时再乘 Theme.Scale）。</summary>
            public float LineWidth;
        }

        /// <summary>BreakCells 的缺省颜色 #FF7A00（B 端模块还没有 breakColor 设置项时的兜底，与设置项同名同值）。</summary>
        private static readonly Color BreakDefault = Theme.Hex("#FF7A00");

        /// <summary>节点小方框边长基准（逻辑像素）。</summary>
        private const float NodeBase = 3f;

        /// <summary>目标十字半臂长基准（逻辑像素）。</summary>
        private const float GoalArmBase = 9f;

        /// <summary>虚线节拍基准：实线段 / 间隔（逻辑像素）。</summary>
        private const float DashBase = 6f;
        private const float GapBase = 4f;

        /// <summary>每帧最多画多少个路径点：超出按「起点在前」截断（玩家看的就是脚下这几格，终点另有目标标记）。</summary>
        private const int MaxPathPoints = 2048;

        /// <summary>每帧最多画多少个挖开方块（远超一格一画的合理量，纯粹防病态数据）。</summary>
        private const int MaxBreakCells = 256;

        /// <summary>断口最多跨多少格仍然接一条直线：更长说明整段都拿不到屏幕坐标，硬接等于编造路径。</summary>
        private const int BridgeMaxCells = 32;

        /// <summary>挖开方块的可选半透明填充不透明度：设成 0 就只剩边框。</summary>
        private const float BreakFillAlpha = 0.18f;

        private Look _look;

        /// <summary>本帧画布矩形：Draw 开头取一次（Screen.width/height 是原生属性，不放进逐点循环）。</summary>
        private Rect _view;

        /// <summary>已投影的屏幕点与「该点是否可画」；两个表同长并保持与格下标一一对应。</summary>
        private readonly List<Vector2> _screen = new List<Vector2>(256);
        private readonly List<bool> _ok = new List<bool>(256);

        /// <summary>预算截断只记一次日志：超标的那一帧可能每帧都超，日志不能跟着刷。</summary>
        private bool _budgetLogged;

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
                PathResult result = PathService.Result;
                return result.Cells.Count > 0 || result.BreakCells.Count > 0 || PathService.Goal != null;
            }
        }

        public void Draw()
        {
            Camera cam = Camera.main;
            if (cam == null) return;

            _view = new Rect(0f, 0f, Screen.width, Screen.height);

            PathResult result = PathService.Result;

            // 折线与方块各自兜一次：这两块出任何异常都只丢它们自己。目标标记是「没有路径」时唯一的反馈，
            // 不能被一次坏投影带走（旧实现里 DrawGoal 排在最后，前面抛异常它就一起没了）。
            try
            {
                if (result.Cells.Count > 0) DrawPath(cam, result);
                if (result.BreakCells.Count > 0) DrawBreaks(cam, result.BreakCells);
            }
            catch (Exception e)
            {
                WorldLog.Once("PathRenderer.Draw", e);
            }

            DrawGoal(cam);
        }

        // ───────────────────────── 折线 ─────────────────────────

        private void DrawPath(Camera cam, PathResult result)
        {
            List<Vector2Int> cells = result.Cells;
            int count = cells.Count;
            if (count > MaxPathPoints)
            {
                count = MaxPathPoints;
                NoticeBudget("Cells", count, MaxPathPoints);
            }

            float scale = Theme.Scale;
            float width = Mathf.Max(1f, _look.LineWidth * scale);

            // 「只找到这里」= 搜索还没成功但已经有部分路径（被预算/超时截断）。用半透明 + 虚线表达，
            // 不把它画成一条能走的实线：Found 是唯一「这条路径完整」的判据。
            bool partial = !result.Found;
            Color color = partial ? Theme.WithAlpha(_look.PathColor, 0.45f) : _look.PathColor;

            Project(cam, cells, count);

            // 每个「可投影点」只与上一个可投影点连一条线：
            //   · 中间有点取不到屏幕坐标时，直线从前一个可投影点直接接到后一个，折线不会断成两截
            //     （旧实现按 i-1/i 成对判定，一个坏点就吃掉它两侧两条段，且后续仍从原下标继续，视觉上就是断口）；
            //   · 断口超过 BridgeMaxCells 格就不再接：那说明整片都投影不出来，硬接等于替算法编一条路。
            int last = -1;
            for (int i = 0; i < count; i++)
            {
                if (!_ok[i]) continue;
                if (last >= 0 && i - last <= BridgeMaxCells)
                {
                    if (partial) DrawDashed(_screen[last], _screen[i], width, color, scale);
                    else DrawSegment(_screen[last], _screen[i], width, color);
                }
                last = i;
            }

            if (_look.ShowNodes) DrawNodes(count, scale);
        }

        /// <summary>
        /// 把前 count 个格子投影成屏幕点；失败的点在 _ok 里记 false 并保留下标位置。
        /// 失败有两种：相机背后（WorldProject 的 z&lt;=0）与世界重生成时 CellCenter 抛异常（GamePathWorld 取不到网格）。
        /// </summary>
        private void Project(Camera cam, List<Vector2Int> cells, int count)
        {
            _screen.Clear();
            _ok.Clear();
            for (int i = 0; i < count; i++)
            {
                Vector2 world;
                try
                {
                    world = PathWorldSeam.CellCenter(cells[i]);
                }
                catch (Exception e)
                {
                    // 世界正在重生成时 GamePathWorld 可能取不到网格：记一次，本帧该点不画（但不影响后续点）。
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

        private void DrawNodes(int count, float scale)
        {
            float size = Mathf.Max(2f, NodeBase * scale);
            Color color = _look.NodeColor;
            for (int i = 0; i < count; i++)
            {
                if (!_ok[i]) continue;
                Vector2 p = _screen[i];
                if (!Inside(p, size)) continue;
                GD.Fill(new Rect(p.x - size * 0.5f, p.y - size * 0.5f, size, size), color);
            }
        }

        // ───────────────────────── 需要挖开的方块 ─────────────────────────

        /// <summary>
        /// 需要挖开的方块：格心投影 + 半格像素边长画方框（可选半透明填充）。
        /// 只读 Result.BreakCells —— 「这格可不可挖」是 A 端寻路时用 IPathWorld.IsBreakable 判的，
        /// 这里不重判、也不扫场景，绘制层只负责把已经算出来的格子画出来。
        /// </summary>
        private void DrawBreaks(Camera cam, List<Vector2Int> cells)
        {
            int count = cells.Count;
            if (count > MaxBreakCells)
            {
                count = MaxBreakCells;
                NoticeBudget("BreakCells", count, MaxBreakCells);
            }

            Color border = BreakColorOrDefault(_look.BreakColor);
            Color fill = Theme.WithAlpha(border, BreakFillAlpha);
            float thickness = Mathf.Max(1f, Theme.Scale);

            for (int i = 0; i < count; i++)
            {
                Vector2 world;
                try
                {
                    world = PathWorldSeam.CellCenter(cells[i]);
                }
                catch (Exception e)
                {
                    WorldLog.Once("PathRenderer.BreakCell", e);
                    continue;
                }

                if (!WorldProject.TryProject(cam, world, out Vector2 center)) continue;

                // 半格像素长：HalfCellPixels = |格心 → 中心 + ½ 格| 的投影差（含 0.5px 下限），
                // 与 Xray 画方块同一套换算，所以缩放变化时方框仍正好盖住一格。
                float half = WorldProject.HalfCellPixels(cam, world);
                Rect box = new Rect(center.x - half, center.y - half, half * 2f, half * 2f);
                if (!TouchesScreen(box)) continue;

                if (BreakFillAlpha > 0f) GD.Fill(box, fill);
                GD.Border(box, border, thickness);
            }
        }

        // ───────────────────────── 目标标记 ─────────────────────────

        /// <summary>
        /// 目标格：GoalCell/GoalNear 用锚点格；GoalRow/GoalColumn 的锚点是 (0,Y)/(X,0)，
        /// 直接投影会指到世界左缘/底缘，所以换成「玩家所在列/行的那个格」，十字才落在看得见的地方。
        /// 有没有路径都画：failed 时这是唯一能告诉用户「目标登记成功了」的反馈。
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

            // 相机背后连方向都没有，画十字只会指到反方向。
            if (!WorldProject.TryProject(cam, world, out Vector2 screen)) return;

            float arm = Mathf.Max(3f, GoalArmBase * Theme.Scale);
            float width = Mathf.Max(1f, Theme.Scale);
            Color color = _look.GoalColor;

            // 两臂各是一条普通线段：碰到屏幕边缘时由 ClipToScreen 裁掉越界的一半，而不是整条消失。
            DrawSegment(new Vector2(screen.x - arm, screen.y), new Vector2(screen.x + arm, screen.y), width, color);
            DrawSegment(new Vector2(screen.x, screen.y - arm), new Vector2(screen.x, screen.y + arm), width, color);
        }

        // ───────────────────────── 线段 ─────────────────────────

        /// <summary>
        /// 屏幕像素坐标（IMGUI，y 向下）下的一条线：先裁到画布内，再把裁剩的那一截画成旋转矩形
        /// （与 Trajectories.DrawScreenSegment 同一手法）。裁剪后长度 ≤ 屏幕对角线，绘制代价有硬上界。
        /// </summary>
        private void DrawSegment(Vector2 a, Vector2 b, float width, Color color)
        {
            if (!ClipToScreen(ref a, ref b)) return;

            Vector2 delta = b - a;
            float len = delta.magnitude;
            if (len < 0.5f) return;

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

        /// <summary>
        /// 虚线：先裁到画布内，再沿裁剩的屏幕线段按「实线段 / 间隔」步进。
        /// 先裁的好处是节拍只花在看得见的部分（屏幕外的段不再空转），节拍固定为逻辑像素，缩放后视觉密度不变。
        /// </summary>
        private void DrawDashed(Vector2 a, Vector2 b, float width, Color color, float scale)
        {
            if (!ClipToScreen(ref a, ref b)) return;

            Vector2 delta = b - a;
            float len = delta.magnitude;
            if (len < 0.5f) return;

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
        /// 把屏幕线段裁到本帧画布内（Liang–Barsky 参数裁剪）：四条边界各算一次「进入 / 离开」参数 t0/t1，
        /// 区间为空就整段丢弃，否则用 t0/t1 插值出两个新端点。
        /// 只解四条不等式：无分配、无除零（平行边走 p == 0 分支），单次 10 条左右的浮点运算。
        /// </summary>
        private bool ClipToScreen(ref Vector2 a, ref Vector2 b)
        {
            float dx = b.x - a.x;
            float dy = b.y - a.y;
            float t0 = 0f;
            float t1 = 1f;

            if (!ClipEdge(-dx, a.x - _view.xMin, ref t0, ref t1)) return false;
            if (!ClipEdge(dx, _view.xMax - a.x, ref t0, ref t1)) return false;
            if (!ClipEdge(-dy, a.y - _view.yMin, ref t0, ref t1)) return false;
            if (!ClipEdge(dy, _view.yMax - a.y, ref t0, ref t1)) return false;
            if (t1 <= t0) return false;

            Vector2 start = new Vector2(a.x + dx * t0, a.y + dy * t0);
            Vector2 end = new Vector2(a.x + dx * t1, a.y + dy * t1);
            a = start;
            b = end;
            return true;
        }

        /// <summary>Liang–Barsky 的单条边界：p 是方向分量取反、q 是边到起点的距离。</summary>
        private static bool ClipEdge(float p, float q, ref float t0, ref float t1)
        {
            if (p == 0f) return q >= 0f;    // 与该边界平行：整条都在界内才保留
            float t = q / p;
            if (p < 0f)
            {
                if (t > t1) return false;
                if (t > t0) t0 = t;
            }
            else
            {
                if (t < t0) return false;
                if (t < t1) t1 = t;
            }
            return true;
        }

        /// <summary>矩形是否与画布相交（外扩 1px）：只用于跳过完全在屏幕外的方块，判定偏保守（宁可多画）。</summary>
        private bool TouchesScreen(Rect r)
        {
            return r.xMax >= -1f && r.xMin <= _view.xMax + 1f
                && r.yMax >= -1f && r.yMin <= _view.yMax + 1f;
        }

        private bool Inside(Vector2 p, float size)
        {
            return p.x + size >= 0f && p.x - size <= _view.xMax
                && p.y + size >= 0f && p.y - size <= _view.yMax;
        }

        // ───────────────────────── 杂项 ─────────────────────────

        /// <summary>
        /// 挖开方块的颜色：模块还没设置时 Look.BreakColor 是 default(Color)（alpha = 0）。
        /// 直接把 alpha = 0 当成「用户要全透明」会让方框永远画不出来，所以这里翻译成缺省 #FF7A00；
        /// 设置项接上之后传进来的颜色 alpha &gt; 0，原样使用。
        /// </summary>
        private static Color BreakColorOrDefault(Color color)
        {
            return color.a > 0f ? color : BreakDefault;
        }

        /// <summary>预算截断的一次性日志：超标的可能是每帧，只记第一次。</summary>
        private void NoticeBudget(string what, int drawn, int cap)
        {
            if (_budgetLogged) return;
            _budgetLogged = true;
            WorldLog.Info("[Path] 绘制预算：只画前 " + drawn + " 个 " + what + "（上限 " + cap + "）");
        }
    }
}
