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
    ///   · PathService.Result.Cells / BreakCells（格坐标；searching 期间是实时预览路径（F1，Found=false，
    ///     每 0.15s 更新），终态一次性填好：found = 完整路径，false = 部分）；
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
    ///
    /// 断崖/爬升标记（见 EnsureMarks / DrawMarks）：MoveKind 只活在 AStar 的节点里（AStar.cs:58），
    /// PathResult 里没有逐段动作（PathTypes.cs:232-253），所以绘制层用「相邻两格的竖直位移」反推语义：
    /// 路径上每一段要么水平（走/游）、要么向上（跳上 1-2 格 / 蹬墙跳 / 攀爬）、要么向下（坠落 / 贴墙下滑）。
    /// 向上的三种移动在 MoveSet 里都只在 kind 上有差别（MoveSet.cs:403 / 467 / 419），形状与视觉一致；
    /// 向下的两种同理（MoveSet.cs:488）。唯一要排掉的是「向下挖穿地板」（MoveSet.cs:613，落点仍在实心格里），
    /// 它不是坠落 —— 落点出现在 Result.BreakCells 里，按这个集合排除。
    /// 只在「转折点」标一次（水平段之后的第一格 / 方向翻转处），所以一串连续的跳上不会刷屏；
    /// 水里向上（SwimUp）不标。颜色是 PathColor 的 0.6 透明度，尺寸随 Theme.Scale，数量受 MaxMarks 约束。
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

        /// <summary>F2 跟随裁剪：玩家离路径最近格超过这么多格（Chebyshev）就不裁 —— 别把远路径藏了。</summary>
        private const int FollowTrimMaxCells = 8;

        /// <summary>每帧最多画多少个挖开方块（远超一格一画的合理量，纯粹防病态数据）。</summary>
        private const int MaxBreakCells = 256;

        /// <summary>断口最多跨多少格仍然接一条直线：更长说明整段都拿不到屏幕坐标，硬接等于编造路径。</summary>
        private const int BridgeMaxCells = 32;

        /// <summary>挖开方块的可选半透明填充不透明度：设成 0 就只剩边框。</summary>
        private const float BreakFillAlpha = 0.18f;

        /// <summary>每份路径最多画多少个断崖/爬升标记（与 MaxPathPoints 同一套预算思路，纯粹防病态数据刷屏）。</summary>
        private const int MaxMarks = 256;

        /// <summary>标记三角的底边半宽 / 高（逻辑像素，绘制时乘 Theme.Scale）。</summary>
        private const float MarkHalfBase = 4f;
        private const float MarkHeightBase = 7f;

        /// <summary>标记的不透明度：淡色，压不住虚线、橙框与节点。</summary>
        private const float MarkAlpha = 0.6f;

        private Look _look;

        /// <summary>本帧画布矩形：Draw 开头取一次（Screen.width/height 是原生属性，不放进逐点循环）。</summary>
        private Rect _view;

        /// <summary>已投影的屏幕点与「该点是否可画」；两个表同长并保持与格下标一一对应。</summary>
        private readonly List<Vector2> _screen = new List<Vector2>(256);
        private readonly List<bool> _ok = new List<bool>(256);

        /// <summary>预算截断只记一次日志：超标的那一帧可能每帧都超，日志不能跟着刷。</summary>
        private bool _budgetLogged;

        /// <summary>路径上的一处转折点标记：格下标（那一段的起点格）+ 方向（Down = 要往下落）。</summary>
        private struct Mark
        {
            public int Index;
            public bool Down;
        }

        /// <summary>本份路径的标记；只在路径换掉时重建一次（见 EnsureMarks）。</summary>
        private readonly List<Mark> _marks = new List<Mark>(32);

        /// <summary>Result.BreakCells 的格键集合：用来把「向下挖穿地板」从坠落里排掉。</summary>
        private readonly HashSet<long> _dugCells = new HashSet<long>();

        // _marks 对应哪一份路径：格数 / Found / 代价 / 首尾格。路径只在新一次搜索收尾时整份换掉（AStar.FillResult）。
        private int _markCount = -1;
        private bool _markFound;
        private float _markCost = float.NaN;
        private long _markFirst;
        private long _markLast;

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
            // H12：本元素只画不读输入 —— 非 Repaint 趟直接返回，
            // 避免每帧多趟（Layout/输入事件）全量重投影 + 数万 GUI 图元。
            Event evt = Event.current;
            if (evt != null && evt.type != EventType.Repaint) return;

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
            // F3 预览态视觉区分：Running（searching）期间细线 + 半透明（alpha 0.5），终态恢复原风格
            // （found 实线 / partial 虚线 0.45）。只用现有 GD 图元，不引新依赖；橙色挖框预览期照常画。
            bool preview = PathService.Running;
            float width = Mathf.Max(1f, _look.LineWidth * scale * (preview ? 0.6f : 1f));

            // 「只找到这里」= 搜索还没成功但已经有部分路径（被预算/超时截断）。用半透明 + 虚线表达，
            // 不把它画成一条能走的实线：Found 是唯一「这条路径完整」的判据。
            bool partial = !result.Found;
            Color color = partial ? Theme.WithAlpha(_look.PathColor, preview ? 0.5f : 0.45f) : _look.PathColor;

            // F2 跟随裁剪：从离玩家最近的路径格下标起画（预览与终态都裁），身后的路径不再画。
            // 只改绘制起点下标，不动 Result 数据（OnPath/AutoReplan 语义不受影响）；
            // 玩家离路径 >8 格时不裁（别把远路径藏了）。节点绘制/坠落排除逻辑不动，挖框照画。
            int startIndex = 0;
            if (PathWorldSeam.TryPlayerCell(out Vector2Int here))
            {
                int bestIdx = -1;
                int bestD = int.MaxValue;
                for (int i = 0; i < count; i++)
                {
                    int d = Mathf.Max(Mathf.Abs(cells[i].x - here.x), Mathf.Abs(cells[i].y - here.y));
                    if (d < bestD) { bestD = d; bestIdx = i; }
                }
                if (bestIdx > 0 && bestD <= FollowTrimMaxCells) startIndex = bestIdx;
            }

            Project(cam, cells, count);

            // 每个「可投影点」只与上一个可投影点连一条线：
            //   · 中间有点取不到屏幕坐标时，直线从前一个可投影点直接接到后一个，折线不会断成两截
            //     （旧实现按 i-1/i 成对判定，一个坏点就吃掉它两侧两条段，且后续仍从原下标继续，视觉上就是断口）；
            //   · 断口超过 BridgeMaxCells 格就不再接：那说明整片都投影不出来，硬接等于替算法编一条路。
            int last = -1;
            // H12：预览态折线每 2 格取 1 点（GUI 图元减半），终态仍逐格。
            int stride = preview ? 2 : 1;
            for (int i = startIndex; i < count; i += stride)
            {
                if (!_ok[i]) continue;
                if (last >= 0 && i - last <= BridgeMaxCells * stride)
                {
                    if (partial) DrawDashed(_screen[last], _screen[i], width, color, scale);
                    else DrawSegment(_screen[last], _screen[i], width, color);
                }
                last = i;
            }

            // 采样跳过了末点：补一段到终点，预览折线仍指到搜索前沿。
            if (stride > 1 && last >= 0 && last != count - 1 && _ok[count - 1]
                && count - 1 - last <= BridgeMaxCells * stride)
            {
                if (partial) DrawDashed(_screen[last], _screen[count - 1], width, color, scale);
                else DrawSegment(_screen[last], _screen[count - 1], width, color);
            }

            // H12：预览态跳过节点逐格绘制（搜索期已有预览折线 + 橙色挖框，节点是额外数千图元）。
            if (_look.ShowNodes && !preview) DrawNodes(count, scale);

            EnsureMarks(result);
            DrawMarks(count, scale);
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

        // ───────────────────────── 断崖 / 爬升标记 ─────────────────────────

        /// <summary>
        /// 按当前 Result.Cells 重建标记表，只在路径真的换了才重算：
        /// 签名 = 格数 + Found + 代价 + 首尾格。逐帧重扫 2048 格不会错，只会白烧 CPU，而路径本来
        /// 只在新一次搜索收尾时整份换掉（AStar.FillResult 先 Clear 再逐格 Add）。
        /// </summary>
        private void EnsureMarks(PathResult result)
        {
            List<Vector2Int> cells = result.Cells;
            int count = cells.Count;
            long first = count > 0 ? Key(cells[0]) : 0L;
            long last = count > 0 ? Key(cells[count - 1]) : 0L;
            if (count == _markCount && result.Found == _markFound && result.Cost == _markCost
                && first == _markFirst && last == _markLast) return;

            _markCount = count;
            _markFound = result.Found;
            _markCost = result.Cost;
            _markFirst = first;
            _markLast = last;

            _marks.Clear();
            if (count < 2) return;

            // 向下挖穿地板的那一段：落点还在实心格里，结果里如实报在 BreakCells（AStar.cs:222-223）。
            _dugCells.Clear();
            for (int i = 0; i < result.BreakCells.Count; i++) _dugCells.Add(Key(result.BreakCells[i]));

            // run = 当前这一段竖直位移的方向：+1 上升 / -1 下降 / 0 没有。
            // 只在「水平段之后的第一格」与「方向翻转处」画一次：一次落 8 格的边本来就只占两格；
            // 而一串连续的跳上/攀爬（一格一跳）会给出 N 个同向 step，逐格画就是刷屏，也读不出"转折点"。
            int run = 0;
            for (int i = 0; i + 1 < count; i++)
            {
                int dy = cells[i + 1].y - cells[i].y;
                int dir = dy > 0 ? 1 : (dy < 0 ? -1 : 0);
                if (dir == 0) { run = 0; continue; }   // 走 / 游：没有竖直位移，也不续段
                if (dir == run) continue;              // 同一段抬升/下降的中段
                run = dir;

                // 上升段里只有「跳上 / 蹬墙跳 / 攀爬」要标：水里向上是 SwimUp（MoveSet.cs:429），
                // 一条竖直水道会每格一个三角，所以液体格排除。
                // 下降段里排除「向下挖穿地板」（MoveSet.cs:613，落点仍在实心格）。
                if (dir > 0 ? IsLiquid(cells[i + 1]) : _dugCells.Contains(Key(cells[i + 1]))) continue;

                if (_marks.Count >= MaxMarks)
                {
                    NoticeBudget("Markers", MaxMarks, MaxMarks);
                    break;
                }
                _marks.Add(new Mark { Index = i, Down = dir < 0 });
            }
        }

        /// <summary>该格是不是液体（只用于把 SwimUp 从「向上爬升」里排掉；世界没就绪就返回 false）。</summary>
        private static bool IsLiquid(Vector2Int cell)
        {
            try
            {
                IPathWorld world = PathWorldSeam.World;
                return world != null && world.TryGetLiquid(cell.x, cell.y, out bool _);
            }
            catch (Exception e)
            {
                WorldLog.Once("PathRenderer.IsLiquid", e);
                return false;
            }
        }

        /// <summary>
        /// 标记画在这段路径的**起点格**上（断崖的崖沿、爬升的起跳点），不是落点：
        /// 一次落 8 格的边在 Cells 里只有首尾两格，画在落点等于把「这里要落下」指到崖底。
        /// 形状只表达方向，不承诺安全 —— 与 MoveKind 的语义一致（WallSlide 也只是"下滑"）。
        /// </summary>
        private void DrawMarks(int count, float scale)
        {
            if (_marks.Count == 0) return;

            Color color = Theme.WithAlpha(_look.PathColor, MarkAlpha);
            float half = Mathf.Max(2f, MarkHalfBase * scale);
            float height = Mathf.Max(3f, MarkHeightBase * scale);
            float lift = height * 0.4f;   // 与格心拉开一点：三角不压住折线本身

            for (int m = 0; m < _marks.Count; m++)
            {
                int i = _marks[m].Index;
                if (i < 0 || i >= count) continue;
                if (!_ok[i]) continue;

                Vector2 p = _screen[i];
                if (!Inside(p, height * 2f)) continue;

                float sign = _marks[m].Down ? 1f : -1f;   // IMGUI 的 y 向下
                Vector2 baseCenter = new Vector2(p.x, p.y + sign * lift);
                Vector2 tip = new Vector2(p.x, p.y + sign * (lift + height));
                FillTriangle(tip, baseCenter, half, color);
            }
        }

        /// <summary>
        /// 实心三角：按屏幕行切片段落画（与 HudArrow.Triangle 同一手法），每行一次 Fill。
        /// 行循环夹在本帧画布内，所以单次代价有上界（≤ 三角形高 + 2 行），不需要额外裁剪。
        /// </summary>
        private void FillTriangle(Vector2 tip, Vector2 baseCenter, float halfWidth, Color color)
        {
            Vector2 left = new Vector2(baseCenter.x - halfWidth, baseCenter.y);
            Vector2 right = new Vector2(baseCenter.x + halfWidth, baseCenter.y);

            float minY = Mathf.Max(_view.yMin, Mathf.Floor(Mathf.Min(tip.y, baseCenter.y)));
            float maxY = Mathf.Min(_view.yMax - 1f, Mathf.Ceil(Mathf.Max(tip.y, baseCenter.y)));
            for (float y = minY; y <= maxY; y += 1f)
            {
                float row = y + 0.5f;
                float lo = float.MaxValue;
                float hi = float.MinValue;
                EdgeSpan(row, tip, left, ref lo, ref hi);
                EdgeSpan(row, left, right, ref lo, ref hi);
                EdgeSpan(row, right, tip, ref lo, ref hi);
                if (hi <= lo) continue;

                lo = Mathf.Max(lo, _view.xMin);
                hi = Mathf.Min(hi, _view.xMax);
                if (hi <= lo) continue;
                GD.Fill(new Rect(lo, y, hi - lo, 1f), color);
            }
        }

        /// <summary>一条边在给定屏幕行上的 x（区间外的行直接跳过）：FillTriangle 的三条边共用。</summary>
        private static void EdgeSpan(float y, Vector2 from, Vector2 to, ref float lo, ref float hi)
        {
            float dy = to.y - from.y;
            if (Mathf.Abs(dy) < 1e-5f) return;
            float t = (y - from.y) / dy;
            if (t < 0f || t > 1f) return;
            float x = from.x + (to.x - from.x) * t;
            if (x < lo) lo = x;
            if (x > hi) hi = x;
        }

        /// <summary>格坐标 → 键（与 AStar / GamePathWorld 同一口径：负坐标也唯一）。</summary>
        private static long Key(Vector2Int cell)
        {
            return ((long)cell.x << 32) | (uint)cell.y;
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
            // H12：从 128 降到 32（每节一次旋转+Fill，预览/部分路径长段时这是主要 GUI 开销）。
            const int DashLimit = 32;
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
