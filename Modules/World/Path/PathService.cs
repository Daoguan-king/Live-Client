using System;
using System.Diagnostics;
using Live.Core;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>
    /// 寻路门面：UI（Baritone 模块 / 快速导航 / 终端命令）只与这里交互，算法实现放在 AStar / MoveSet。
    ///
    /// 生命周期：SetGoal 登记目标 → 模块 OnUpdate 每帧 Tick()（内部按节点预算 + 时间片增量搜索）→
    /// 外部每帧读 Result / Status 做绘制与读数。Stop 取消并清空；Invalidate 在世界重生成后丢弃缓存。
    /// 契约（F1）：**searching 期间 Result 非空** —— 每 0.15s 填一次当前 best 父链的实时预览
    /// （Found=false，Status 保持 searching），终态被最终 FillResult 覆盖；状态码六值不变。
    /// 线程：全部在主线程调用。
    ///
    /// 预算与代价都是'开始一次搜索时快照'：搜索途中改 Costs / HeuristicWeight 不会让同一张搜索表
    /// 中途换规则（规则漂移比"改完立刻生效"更贵——一次找到的路径会自相矛盾）。
    /// </summary>
    internal static class PathService
    {
        // 对外状态码。文案由 UI 本地化，这里只保证码稳定（承诺给 C 端的六个值）。
        internal const string StatusPending = "pending";
        internal const string StatusSearching = "searching";
        internal const string StatusFound = "found";
        internal const string StatusPartial = "partial";
        internal const string StatusFailed = "failed";
        internal const string StatusStopped = "stopped";

        /// <summary>单帧时间片（毫秒）。60fps 的 16.6ms 里割一小块给寻路，超时就下帧继续。</summary>
        internal static float TimeBudgetMs { get; set; } = 2f;

        /// <summary>单次 Tick 最多展开的节点数（预算耗尽就交还主线程）。</summary>
        internal static int MaxNodesPerTick { get; set; } = 2500;

        /// <summary>一次搜索的节点总上限：到了就收尾（有 best-so-far 就交 partial）。</summary>
        internal static int MaxNodesTotal { get; set; } = 300000;

        /// <summary>启发式权重。1.0 = 标准 A*（最优）；&gt;1 = 加权 A*，次优但更快，界面上要提示。</summary>
        internal static float HeuristicWeight { get; set; } = 1f;

        /// <summary>不可呼吸液体的额外代价倍率（1 = 不加权）。不进 MoveCosts：它是世界属性，不是动作开关。</summary>
        internal static float UnbreathableWeight { get; set; } = 1f;

        /// <summary>动作开关与代价。每次 BeginSearch 快照一份，算法层不再回读这里。</summary>
        internal static MoveCosts Costs { get; set; } = MoveCosts.Default;

        internal static bool Running { get; private set; }

        internal static PathGoal Goal { get; private set; }

        internal static string GoalLabel { get; private set; } = "";

        internal static PathResult Result { get; } = new PathResult();

        internal static string Status { get; private set; } = "";

        /// <summary>M17：上一次 Tick 异常退出时的错误文本（null = 没有异常）；面板据此在「无路径」提示旁展示原因。</summary>
        internal static string LastError { get; private set; }

        /// <summary>上一次 Tick 的实测耗时（毫秒）：HUD 读数，也是"时间预算怎么测的"的现场证据。</summary>
        internal static float LastTickMs { get; private set; }

        /// <summary>上一次 Tick 实际展开的节点数。</summary>
        internal static int LastTickNodes { get; private set; }

        /// <summary>当前搜索实际能跳上去的格数（由 JumpSpeed/Gravity 算出，不是设置值）。</summary>
        internal static int JumpLevels { get; private set; }

        private static readonly Stopwatch Clock = new Stopwatch();
        private static AStar _search;
        private static int _lastExpanded;
        private static Vector2Int _startCell;

        /// <summary>登记新目标并立即开始搜索（旧目标与旧路径被丢弃）。</summary>
        internal static void SetGoal(PathGoal goal, string label)
        {
            _search = null;
            Goal = goal;
            GoalLabel = label ?? "";
            Result.Clear();
            LastError = null;
            Running = goal != null;
            Status = goal == null ? "" : StatusPending;
            _lastExpanded = 0;
            LastTickMs = 0f;
            LastTickNodes = 0;
            _nextPreviewAt = 0f;   // 首份预览在第一个 searching Tick 立即填（空窗 ≤0.15s）
        }

        internal static void Stop()
        {
            _search = null;
            Running = false;
            Goal = null;
            GoalLabel = "";
            Result.Clear();
            LastError = null;
            // 保留"被叫停"这一态：UI 才能区分"从没设过目标"（""）和"刚被停掉"
            Status = StatusStopped;
            _lastExpanded = 0;
            LastTickMs = 0f;
            LastTickNodes = 0;
        }

        /// <summary>每帧调用：按节点预算 + 时间片推进搜索；到达终态后 Running 置 false，Result 保留给执行器绘制。</summary>
        /// <summary>一条路径最多允许挖开多少格（0 = 不限）。结果层 UX 闸门，与搜索层 Costs.MaxDigCells 及滑条默认对齐（D10=16）。</summary>
        internal static int MaxDigCells = 16;

        /// <summary>上一次搜索被"挖掘总量"拦下时的说明文字；没有触发时为 null。</summary>
        internal static string LimitNote;

        /// <summary>已经打过日志的那条限制说明：自动重算会反复触发同一条，别刷屏。</summary>
        private static string _limitLogged;

        /// <summary>F1 预览节拍（秒）：searching 期间每 0.15s 把当前 best 父链填进 Result（Baritone 式扫描效果）。</summary>
        private const float PreviewInterval = 0.15f;
        private static float _nextPreviewAt;

        internal static void Tick()
        {
            if (!Running || Goal == null) { ObserveClock(); return; }

            Clock.Restart();
            try
            {
                if (_search == null && !BeginSearch()) return;   // 世界/玩家还没就绪：保持 pending，下帧再试

                double budget = TimeBudgetMs > 0f ? TimeBudgetMs : double.MaxValue;
                int nodeBudget = MaxNodesPerTick > 0 ? MaxNodesPerTick : 1;

                SearchPhase phase = _search.Step(nodeBudget, MaxNodesTotal, budget);

                LastTickNodes = _search.NodesExpanded - _lastExpanded;
                _lastExpanded = _search.NodesExpanded;
                JumpLevels = _search.JumpLevels;

                if (phase == SearchPhase.Searching)
                {
                    Status = StatusSearching;
                    // F1 搜索中实时预览：路径一边扫一边长出来，而不是空白等几秒。预览 Found=false、
                    // 状态码保持 searching；渲染器按预览态画（细线半透明），终态照旧被最终 FillResult 覆盖。
                    float now = Time.realtimeSinceStartup;
                    if (now >= _nextPreviewAt)
                    {
                        _nextPreviewAt = now + PreviewInterval;
                        _search.FillPreview(Result);
                    }
                    return;
                }

                _search.FillResult(Result);

                // 挖掘总量闸门：算路允许挖，但"一路挖成隧道"没有意义（用户实机反馈过）。
                // 判据放在结果层而不是搜索层：BreakCells 是精确的，超预算就整条作废并说明原因。
                LimitNote = null;
                if (MaxDigCells > 0 && Result.BreakCells.Count > MaxDigCells)
                {
                    // 只提示、不吞路径：用户明确要求"开了允许挖之后仍然要能看到路径"。
                    // 状态降成 partial（虚线显示 + 弹提示），橙框照常画出来。
                    LimitNote = L.K("needs_digging") + Result.BreakCells.Count
                        + L.T(" 格，超过上限 " + MaxDigCells + "（可在设置里调大或关掉挖掘）",
                             " cells, above the limit " + MaxDigCells + " (raise it in settings or turn digging off)");
                    if (LimitNote != _limitLogged)
                    {
                        _limitLogged = LimitNote;
                        WorldLog.Info("[Path] " + LimitNote);
                    }
                    if (phase == SearchPhase.Found)
                    {
                        Result.Found = false;
                        phase = SearchPhase.Partial;
                    }
                }
                else
                {
                    // D10：只在本次没有触发限制时清空，重复的同一条限制不再刷屏（旧代码无条件清零导致每次重算都重记）。
                    _limitLogged = null;
                }
                LastError = null;
                Status = Code(phase);
                WorldLog.Info("[Path] 搜索结束 status=" + Status + " nodes=" + Result.NodesExpanded
                    + " cost=" + Result.Cost.ToString("F1") + " cells=" + Result.Cells.Count
                    + " goal=" + (GoalLabel ?? ""));
                Running = false;   // 终态：搜索不再推进；Goal / GoalLabel / Result 留到 Stop() 或下一次 SetGoal

                // 一次都没展开邻居就失败，几乎总是"起点或它的邻居全被判为不可站立/放不下"，
                // 只报 failed 会让使用者不知道是箱子高度、物理层还是落脚判据出的问题。这里把判据摊开记一次。
                if (phase == SearchPhase.Failed && Result.NodesExpanded <= 2) LogStartDiagnostics(_startCell);

                // 展开过节点却只走到 partial/failed：再记一条摘要，摊开"最远走到哪、四个方向各被哪条判据挡住"。
                // 这是回答"只显示一小段到底是算路算不动、还是渲染没画出来"的唯一凭据（展开 ≤2 的那条在上一行）。
                if ((phase == SearchPhase.Partial || phase == SearchPhase.Failed) && Result.NodesExpanded > 2)
                    LogStallSummary();
            }
            catch (Exception e)
            {
                // H11：key 带上异常类型/消息，不同故障不再共用同一条去重键。
                WorldLog.Once("path.tick." + e.GetType().Name + ":" + e.Message, e);
                // M17：失败后清空 Result，绝不残留上一份预览路径（否则面板显示 failed 却还画着虚线）。
                Result.Clear();
                LastError = e.GetType().Name + ": " + e.Message;
                Status = StatusFailed;
                Running = false;
                _search = null;
            }
            finally
            {
                LastTickMs = (float)Clock.Elapsed.TotalMilliseconds;
                ObserveClock();
            }
        }

        /// <summary>L20：面板耗时时钟直接采样（原先挂 Harmony Postfix 打自家 Tick 的间接层）。</summary>
        private static void ObserveClock()
        {
            if (!Baritone.Active) return;
            try { PathClock.Observe(); }
            catch (Exception e) { WorldLog.Once("path.clock", e); }
        }

        /// <summary>世界重生成 / 拆方块后丢弃所有按格缓存；当前搜索作废，下次 Tick 用同一 Goal 重开。</summary>
        internal static void Invalidate()
        {
            try
            {
                GamePathWorld.Invalidate();
            }
            catch (Exception e)
            {
                WorldLog.Once("path.invalidate", e);
            }

            _search = null;
            _lastExpanded = 0;
            Result.Clear();
            LastError = null;
            LastTickMs = 0f;
            LastTickNodes = 0;
            if (Goal != null)
            {
                Running = true;
                Status = StatusPending;
            }
            else
            {
                Running = false;
            }
        }

        private static bool BeginSearch()
        {
            IPathWorld world = GamePathWorld.Instance;
            if (world == null) return false;

            int minX;
            int maxX;
            int minY;
            int maxY;
            if (!world.TryGetBounds(out minX, out maxX, out minY, out maxY)) return false;

            Vector2Int start;
            if (!TryGetPlayerCell(world, minX, maxX, minY, maxY, out start)) return false;
            if (start.x < minX || start.x > maxX || start.y < minY || start.y > maxY) return false;

            _startCell = start;
            _search = new AStar(world, Goal, Costs, HeuristicWeight, UnbreathableWeight, start, minX, maxX, minY, maxY);
            _lastExpanded = 0;
            JumpLevels = _search.JumpLevels;
            Status = StatusSearching;
            _nextPreviewAt = 0f;
            return true;
        }

        /// <summary>等效起点最多离脚底格几格（曼哈顿距离）。</summary>
        private const int StartSnapLimit = 8;

        /// <summary>端点行在玩家列左右各扫多少格：行选取只看这个窗口，目标本身仍是整行（行外的可站格照样算到达）。</summary>
        private const int EdgeRowHalfWidth = 32;

        /// <summary>
        /// 起点格：玩家脚底所在格（格心 ≈ 脚底高度，见 GamePathWorld 的坐标口径）。
        /// 节点格是「脚底所在格」：直接用碰撞箱中心的 transform.position 会高出 H/2（5.2 高时约 2 格），
        /// 起点就会以「先掉两格」开局，目标格同样偏高。这里先把位置下移到脚底再换算。
        ///
        /// 脚底格放不下（站在空投箱这类非地形物体上：格子被实体占着）或站不住（脚下不是 Ground 层的
        /// 可站立面）时，在脚底格周围找最近一个「放得下且站得住」的格当等效起点（见 TrySnapStart）。
        /// 只放宽「玩家脚下这一格」，**不**放宽成「任意空气」：拿空气当起点会把路径规划成从半空出发，
        /// 画出来的线跟人实际要走的路线无关。
        /// </summary>
        private static bool TryGetPlayerCell(IPathWorld world, int minX, int maxX, int minY, int maxY, out Vector2Int cell)
        {
            cell = default(Vector2Int);
            PlayerCamera cam = PlayerCamera.main;
            if (cam == null || cam.body == null) return false;
            float halfHeight = GamePathWorld.CurrentBox.Height * 0.5f;
            Vector3 foot = cam.body.transform.position - new Vector3(0f, halfHeight, 0f);
            Vector2Int raw = world.CellOf(foot);
            cell = raw;

            MoveSet moves = new MoveSet(world, Costs, UnbreathableWeight, minX, maxX, minY, maxY);
            if (IsStartCell(moves, raw.x, raw.y)) return true;

            if (!TrySnapStart(moves, raw, out cell))
            {
                cell = raw;   // 8 格内没有落脚点：保持原样，让 A* 照旧给 partial/failed 与起点诊断
                return true;
            }

            int dx = cell.x - raw.x;
            int dy = cell.y - raw.y;
            string how = (dy < 0 ? "下" + (-dy) : dy > 0 ? "上" + dy : "")
                       + (dy != 0 && dx != 0 ? "、" : "")
                       + (dx < 0 ? "左" + (-dx) : dx > 0 ? "右" + dx : "");
            WorldLog.Info("[Path] 起点已下移到 " + cell.x + "," + cell.y
                + "（脚底格 " + raw.x + "," + raw.y + " 放不下或站不住，偏 " + how + "）");
            return true;
        }

        /// <summary>
        /// 能当起点：放得下碰撞箱且站得住 —— 与 AStar.IsGoalNode 同一套判据。起点站不住的格搜出去
        /// 只有 2 个节点就失败（左右邻格没有落脚面、下方又被实体挡住，一条边都发不出来）。
        /// </summary>
        private static bool IsStartCell(MoveSet moves, int x, int y)
        {
            if (!moves.TryPass(x, y, out _)) return false;   // 越界 / 实心 / 放不下都在这里挡掉
            return moves.Standable(x, y);
        }

        /// <summary>
        /// 找等效起点：以脚底格为中心、曼哈顿距离 ≤ StartSnapLimit 的菱形，先下半圈（含本行）再上半圈，
        /// 每层从中间往两边试、最近先用。站在空投箱上时真正的落脚点在箱子旁边/下方的地面上，
        /// 所以只朝四个方向各打一条直线是不够的（箱子把它下面那一片全占住了）。
        /// </summary>
        private static bool TrySnapStart(MoveSet moves, Vector2Int raw, out Vector2Int cell)
        {
            for (int k = 0; k <= StartSnapLimit; k++)
            {
                if (TrySnapRow(moves, raw, -k, StartSnapLimit - k, out cell)) return true;
            }
            for (int k = 1; k <= StartSnapLimit; k++)
            {
                if (TrySnapRow(moves, raw, k, StartSnapLimit - k, out cell)) return true;
            }
            cell = raw;
            return false;
        }

        /// <summary>在 y = raw.y + dy 这一层里，从 raw.x 向两侧各试最多 maxDx 格（先本列、再左、再右）。</summary>
        private static bool TrySnapRow(MoveSet moves, Vector2Int raw, int dy, int maxDx, out Vector2Int cell)
        {
            cell = raw;
            int y = raw.y + dy;
            for (int d = 0; d <= maxDx; d++)
            {
                for (int side = -1; side <= 1; side += 2)
                {
                    if (d == 0 && side > 0) continue;
                    int x = raw.x + side * d;
                    if (!IsStartCell(moves, x, y)) continue;
                    cell = new Vector2Int(x, y);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 顶部 / 底部端点行（#top / #bottom 与面板的两个行按钮）。世界的上下缘本身通常是实心岩石，
        /// 所以从边缘往里扫，取第一条「行内存在放得下且站得住的格」的行；判据不看玩家所在列 ——
        /// 玩家那一列整列是岩石也照样能选出端点行，A* 从任意一侧进入这一行就算到达（GoalRow，整行）。
        ///
        /// 为什么要求「站得住」而不只是「可通行」：A* 的到达判据是 IsGoalNode = 在行内 &amp;&amp; 能站住
        /// （AStar.cs:298-307）。只挑一条纯空气行当目标，是永远到不了的目标，只会退化成 failed。
        /// </summary>
        internal static bool TryPickEdgeRow(bool top, out int row, out string message)
        {
            row = 0;
            message = L.K("world_not_ready");

            IPathWorld world = GamePathWorld.Instance;
            if (world == null) return false;

            int minX;
            int maxX;
            int minY;
            int maxY;
            if (!world.TryGetBounds(out minX, out maxX, out minY, out maxY)) return false;

            Vector2Int from;
            int fromX;
            if (TryGetPlayerCell(world, minX, maxX, minY, maxY, out from))
            {
                fromX = Mathf.Clamp(from.x, minX, maxX);
            }
            else
            {
                fromX = (minX + maxX) / 2;   // 取不到玩家：行本身与列无关，从中间列往两边扫
            }

            int left = Mathf.Max(minX, fromX - EdgeRowHalfWidth);
            int right = Mathf.Min(maxX, fromX + EdgeRowHalfWidth);
            MoveSet moves = new MoveSet(world, Costs, UnbreathableWeight, minX, maxX, minY, maxY);

            int step = top ? -1 : 1;
            int probes = 0;
            for (int y = (top ? maxY : minY) + step; y >= minY && y <= maxY; y += step)
            {
                if (TryFindRowGoal(moves, y, fromX, left, right, ref probes, out int standableX))
                {
                    row = y;
                    message = "";
                    WorldLog.Info("[Path] " + (top ? "顶部" : "底部") + "目标 = 整行第 " + row + " 行（玩家列 x=" + fromX
                        + "，行内可站格 x=" + standableX + "）");
                    return true;
                }
                if (probes >= EdgeScanProbeLimit) break;   // L19：探测预算用完，不再整列扫世界
            }

            message = top
                ? L.K("no_standable_row_from_the_top")
                : L.K("no_standable_row_from_the_bottom");
            WorldLog.Info("[Path] " + (top ? "顶部" : "底部") + "目标未定：没有可站立的行（玩家列 x=" + fromX
                + "，扫描 x " + left + ".." + right + "，"
                + (probes >= EdgeScanProbeLimit ? "达到探测上限 " + EdgeScanProbeLimit + " 格" : "探测 " + probes + " 格") + "）");
            return false;
        }

        /// <summary>
        /// 这一行里有没有「放得下且站得住」的格：从玩家列往两边展开，命中最近的一格就返回它的 x。
        /// 行选取只看 x ∈ [left, right] 窗口：目标本身仍是整行（窗口外同一行的可站格照样算到达），
        /// 但把物理查询量摁在「几十格/行」—— 每个冷格要 3~4 次物理查询（GamePathWorld.CellInfo 注释），
        /// 整行整行地扫整个世界宽度会明显卡主线程。
        /// </summary>
        /// <summary>端点行扫描的探测预算（格）：竖井地形里整列扫世界会单帧打十几万次物理查询（L19）。</summary>
        private const int EdgeScanProbeLimit = 4000;

        private static bool TryFindRowGoal(MoveSet moves, int y, int fromX, int left, int right, ref int probes, out int standableX)
        {
            standableX = 0;
            int span = right - left;
            for (int d = 0; d <= span; d++)
            {
                for (int side = -1; side <= 1; side += 2)
                {
                    if (d == 0 && side > 0) continue;
                    int x = fromX + side * d;
                    if (x < left || x > right) continue;
                    probes++;
                    if (!RowCellStandable(moves, x, y)) continue;
                    standableX = x;
                    return true;
                }
                if (probes >= EdgeScanProbeLimit) return false;
            }
            return false;
        }

        /// <summary>
        /// 「这一行里的这格能当目标」= A* 的到达判据（放得下 &amp;&amp; 站得住），与 IsGoalNode 一字不差。
        /// 不另加便宜的预筛：GamePathWorld 的 Kind/Fits/Footing 共用一条 CellInfo 缓存，冷格一次就付清
        /// 3~4 次物理查询，先判 Kind 省不下任何一次 —— 省物理查询只能靠少扫格（见 EdgeRowHalfWidth）。
        /// </summary>
        private static bool RowCellStandable(MoveSet moves, int x, int y)
        {
            if (!moves.TryPass(x, y, out _)) return false;      // 越界 / 实心 / 放不下
            return moves.Standable(x, y);
        }

        /// <summary>失败诊断：只在"展开 ≤2 节点就失败"时记一次，正常寻路不产生任何日志。</summary>
        private static void LogStartDiagnostics(Vector2Int start)
        {
            try
            {
                IPathWorld world = GamePathWorld.Instance;
                if (world == null) return;
                PlayerBox box = GamePathWorld.CurrentBox;
                CellKind kind = world.KindOf(start.x, start.y);
                world.Fits(start.x, start.y, out bool crouch);
                bool footing = world.HasFooting(start.x, start.y);
                Vector2 center = world.CellCenter(start.x, start.y);

                string neighbours = "";
                for (int dx = -1; dx <= 1; dx += 2)
                {
                    int nx = start.x + dx;
                    bool nf = world.Fits(nx, start.y, out bool nc);
                    neighbours += " [" + nx + "," + start.y + " fits=" + nf + (nc ? "(crouch)" : "") +
                                  " foot=" + world.HasFooting(nx, start.y) + "]";
                }

                Body body = PlayerCamera.main != null ? PlayerCamera.main.body : null;
                string geom = " n/a";
                if (body != null && body.col != null)
                {
                    Bounds b = body.col.bounds;
                    geom = " pos=" + body.transform.position.y.ToString("F2")
                         + " offset=" + body.col.offset.y.ToString("F2")
                         + " colSize=" + body.col.size.y.ToString("F2")
                         + " boundsMinY=" + b.min.y.ToString("F2")
                         + " boundsMaxY=" + b.max.y.ToString("F2");
                }

                WorldLog.Info("[Path] 起点诊断 cell=" + start.x + "," + start.y
                    + " kind=" + kind + " fits=" + world.Fits(start.x, start.y, out bool c2)
                    + (c2 ? "(crouch)" : "") + " foot=" + footing
                    + " centerY=" + center.y.ToString("F2")
                    + " box=" + box.Width.ToString("F2") + "x" + box.Height.ToString("F2")
                    + " crouchH=" + box.CrouchHeight.ToString("F2")
                    + " jump=" + world.JumpSpeed.ToString("F2") + " g=" + world.Gravity.ToString("F2")
                    + " jumpLevels=" + JumpLevels + geom + " neighbours:" + neighbours);
            }
            catch (Exception e) { WorldLog.Once("path.diag", e); }
        }

        /// <summary>
        /// partial/failed 摘要：status、展开数、best-so-far 的格子与"还差多远"，以及四个方向
        /// （左/右/上/下）各被哪条判据挡住的计数（solid = 实心墙，fits = 放不下碰撞箱，foot = 悬空无落脚，
        /// oob = 越界，deep = 超过 MaxFall）。计数口径见 MoveSet.BlockStats：按"探测量"计，不是节点数。
        /// </summary>
        private static void LogStallSummary()
        {
            try
            {
                AStar search = _search;
                if (search == null) return;   // 被 Stop / Invalidate 抢先清掉的竞态：没有现场就不编一条

                Vector2Int best;
                bool hasBest = search.TryGetBest(out best);
                // 距离直接用目标自己的启发式（格数），不要用节点里缓存的那个：那个乘过 HeuristicScale
                float dist = hasBest && Goal != null ? Goal.Heuristic(best.x, best.y) : -1f;

                WorldLog.Info("[Path] 摘要 status=" + Status + " nodes=" + Result.NodesExpanded
                    + " cells=" + Result.Cells.Count
                    + " best=" + (hasBest ? best.x + "," + best.y : "none")
                    + " dist=" + dist.ToString("F1")
                    + " jumpLevels=" + JumpLevels + " wallJumpLevels=" + search.WallJumpLevels
                    + search.Blocks.Describe() + search.Accepted
                    + DumpOnce(hasBest, best)
                    + (hasBest ? search.Diagnose(best.x, best.y) : ""));
            }
            catch (Exception e) { WorldLog.Once("path.stall", e); }
        }

        /// <summary>
        /// 终态时顺手把起点周围 8 格的判据图打进日志（15 秒一次，避免连续重算刷屏）。
        /// 这是"明明能绕却还在挖 / 走不过去"的现场取证：谁挡住了、是实心、放不下、还是悬空，一眼能看出来。
        /// </summary>
        private static string DumpOnce(bool hasBest, Vector2Int best)
        {
            float now = Time.realtimeSinceStartup;
            if (now < _dumpAt) return "";
            _dumpAt = now + 15f;
            try
            {
                // 起点格永远打一份（这才是玩家真正站的地方）；最佳格不同就再打一份。
                WorldLog.Info("[Path] start=" + _startCell.x + "," + _startCell.y
                    + " best=" + (hasBest ? best.x + "," + best.y : "none"));
                PathCommands.DumpCells(_startCell, 8);
                if (hasBest && (best.x != _startCell.x || best.y != _startCell.y))
                {
                    WorldLog.Info("[Path] cells@best " + best.x + "," + best.y);
                    PathCommands.DumpCells(best, 6);
                }
                return " dump=1";
            }
            catch (Exception e)
            {
                WorldLog.Once("path.dump", e);
                return "";
            }
        }

        private static float _dumpAt;

        private static string Code(SearchPhase phase)
        {
            switch (phase)
            {
                case SearchPhase.Found:
                    return StatusFound;
                case SearchPhase.Partial:
                    return StatusPartial;
                case SearchPhase.Failed:
                    return StatusFailed;
                default:
                    return StatusSearching;
            }
        }
    }
}
