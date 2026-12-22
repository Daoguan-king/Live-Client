using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>一次搜索走到哪一步了。PathService 负责把它翻译成对外的状态码。</summary>
    internal enum SearchPhase
    {
        Searching = 0,
        Found = 1,
        Partial = 2,
        Failed = 3,
    }

    /// <summary>
    /// 2D A*：Baritone AStarPathFinder + AbstractNodeCostSearch 的移植（PATHFINDING.md 一·1.1）。
    ///
    /// 与 Baritone 逐条对应：
    ///   · open set 是手写二叉堆，下标从 1 起，节点自带 HeapPos 做 decrease-key（BinaryHeapOpenSet.java）；
    ///   · 没有 closed 集合：出堆时 HeapPos = -1 即天然关闭（PathNode.java:85-87）；
    ///   · 节点代价用 double，松弛改善不足 0.01 就不动（AbstractNodeCostSearch.java:83，D7/P2 ulp 修复）；
    ///   · 目标判定在出堆之后、扩展之前（AStarPathFinder.java:95-101）；
    ///   · best-so-far 在**松弛时**按多系数 {1.5,2,2.5,3,4,5,10} 各维护一个（AbstractNodeCostSearch.java:69,176-185，D7）；
    ///   · partial 过滤 MIN_DIST_PATH=5：起点→best 曼哈顿进展 ≥5 才交付，否则 failed（D7）；
    ///   · 时间检查每 8 次展开一次（M20：原先 64 次，2ms 预算可被一次长展开甩出一量级）。
    /// 挖掘正确性（D1-D4）：节点带本地挖洞足迹（入边 BreakRun）与累计 DugCount；松弛时超 MaxDigCells 的挖边直接剪掉；
    /// BreakCells 沿父链聚合每条 BreakRef>=0 的边载荷（与 Kind 解耦）。
    /// </summary>
    internal sealed class AStar
    {
        /// <summary>松弛改善阈值（double，避免 float ulp 抖动导致同节点无限重复入堆）。</summary>
        private const double MinimumImprovement = 0.01;

        /// <summary>时间片取样间隔（2 的幂）：每 8 次展开查一次墙钟（M20）。</summary>
        private const int TimeCheckInterval = 8;

        /// <summary>多档"努力程度"系数（AbstractNodeCostSearch.java:69）：每个系数各维护一个 best-so-far。</summary>
        private static readonly double[] Coefficients = { 1.5, 2, 2.5, 3, 4, 5, 10 };

        /// <summary>partial 最小进展（格，曼哈顿）：起点→best 不到 5 格的"部分路径"没有意义（MIN_DIST_PATH=5）。</summary>
        private const int MinDistPath = 5;

        /// <summary>
        /// W2 潜水氧气闸：连续水下格上限。依据 Body::HandleCirculation IL_0000-0045（Lead 复核定标）：
        /// bloodOxygen += deltaTime × (respiratoryRate×0.01×flag − 0.5)，flag = breathing &amp;&amp; (!inWater || hasScubaGear)
        /// ⇒ 水下无潜水装备时净衰减 0.5/s，氧气上限 100 → 排空约 200s。规划预算取容量的 25%（50s），
        /// 按保守泳速 1 格/s 折算 = 50 个连续液体格；超过的液体边松弛时直接剪掉（与 DugCount 同层）。
        /// 水面横穿同样计数（inWater 由 HandlePhysics 按身体入水写，不区分头部），50 格足够横穿正常湖面。
        /// </summary>
        private const int MaxSubmergedRun = 50;

        /// <summary>节点：一个格子一个，全部装进数组里复用。</summary>
        private struct Node
        {
            public int X;
            public int Y;

            /// <summary>起点到本节点（double，初值 COST_INF）。</summary>
            public double Cost;

            /// <summary>缓存的启发式（构造时算一次，之后不变）。</summary>
            public double EstToGoal;

            /// <summary>堆排序键 = Cost + EstToGoal * weight。</summary>
            public double Combined;

            public int ParentIndex;

            /// <summary>-1 = 不在 open set：出堆即关闭。</summary>
            public int HeapPos;

            /// <summary>走到本格用的是哪种动作（读数与可视化）。</summary>
            public MoveKind Kind;

            /// <summary>本格入边要挖的格在 _breakRuns 里的下标；-1 = 这条边不用挖。它也是本节点的本地足迹（D1）。</summary>
            public int BreakRef;

            /// <summary>起点到本节点累计挖格数（父累计 + 本边 run.Count，不去重、保守）：搜索层预算闸门（D3）。</summary>
            public int DugCount;

            /// <summary>W2：连续水下格计数（入边目标是液体则父+1，否则清零）：氧气闸。</summary>
            public int SubmergedRun;
        }

        private readonly PathGoal _goal;
        private readonly MoveSet _moves;
        private readonly float _weight;
        private readonly int _maxDigCells;
        private readonly int _startX;
        private readonly int _startY;

        private Node[] _nodes = new Node[1024];
        private int _nodeCount;

        private int[] _heap = new int[1024];
        private int _heapCount;

        private readonly Dictionary<long, int> _cellToNode = new Dictionary<long, int>(1024);

        /// <summary>Break 边的被挖格池（只增不减，重松弛不回收旧条目）。</summary>
        private readonly List<BreakRun> _breakRuns = new List<BreakRun>(16);

        private readonly HashSet<long> _breakSeen = new HashSet<long>();
        private readonly List<MoveEdge> _edges = new List<MoveEdge>(24);
        private readonly List<int> _chain = new List<int>(64);
        private readonly Stopwatch _clock = new Stopwatch();

        private SearchPhase _phase;
        private int _goalNode = -1;

        /// <summary>每个系数一个 best-so-far（松弛时更新）。</summary>
        private readonly int[] _bestNodes = new int[Coefficients.Length];
        private readonly double[] _bestH = new double[Coefficients.Length];

        /// <summary>Finish 选定的 partial 终点（交付/诊断用）。</summary>
        private int _bestNode = -1;

        /// <summary>
        /// 纯进展 best（Lead R8 补）：只按 EstToGoal 最小记录，不看代价。多系数 best 的 est+cost/coeff
        /// 在「唯一通路是昂贵挖掘」时被起点附近的廉价节点垄断（挖价≈160×走价，cost 项压倒 est 进展），
        /// 全部系数 best 进展 <5 → 明明挖出去几十格也报 Failed/best=none（实机 9317 节点 failed 的根因）。
        /// Finish 在系数 best 全部不达标时用它兜底交付 partial。
        /// </summary>
        private int _bestProgressNode = -1;
        private double _bestProgressEst = double.MaxValue;
        private int _expanded;

        internal AStar(IPathWorld world, PathGoal goal, MoveCosts costs, float heuristicWeight, float suffocateWeight,
            Vector2Int start, int minX, int maxX, int minY, int maxY)
        {
            _goal = goal;
            _moves = new MoveSet(world, costs, suffocateWeight, minX, maxX, minY, maxY);
            _weight = heuristicWeight > 0f ? heuristicWeight : 1f;
            _maxDigCells = Mathf.Max(0, costs.MaxDigCells);
            _startX = start.x;
            _startY = start.y;

            for (int i = 0; i < Coefficients.Length; i++)
            {
                _bestNodes[i] = -1;
                _bestH[i] = double.MaxValue;
            }

            int startNode = GetOrCreate(start.x, start.y);
            _nodes[startNode].Cost = 0d;
            _nodes[startNode].Combined = _nodes[startNode].EstToGoal * _weight;
            _nodes[startNode].SubmergedRun = _moves.LiquidCell(start.x, start.y) ? 1 : 0;
            HeapInsert(startNode);

            _phase = IsGoalNode(startNode) ? SearchPhase.Found : SearchPhase.Searching;
            if (_phase == SearchPhase.Found) _goalNode = startNode;
        }

        internal SearchPhase Phase { get { return _phase; } }

        internal bool Done { get { return _phase != SearchPhase.Searching; } }

        internal int NodesExpanded { get { return _expanded; } }

        internal int NodesCreated { get { return _nodeCount; } }

        internal int JumpLevels { get { return _moves.JumpLevels; } }

        internal int WallJumpLevels { get { return _moves.WallJumpLevels; } }

        internal BlockStats Blocks { get { return _moves.Blocks; } }

        internal string Accepted { get { return _moves.AcceptedDescribe(); } }

        internal string Diagnose(int x, int y) { return _moves.DiagnoseAt(x, y); }

        internal bool TryGetBest(out Vector2Int cell)
        {
            // 终态之前 _bestNode 还没赋值（只在 Finish 里写），失败摘要就会恒打 best=none、
            // 连带跳过 DumpOnce/Diagnose —— 恰恰是最需要现场的那种失败。这里回退到实时进展节点。
            int best = _bestNode >= 0 ? _bestNode : _bestProgressNode;
            if (best < 0)
            {
                cell = default(Vector2Int);
                return false;
            }
            cell = new Vector2Int(_nodes[best].X, _nodes[best].Y);
            return true;
        }

        internal SearchPhase Step(int maxNodesThisTick, int maxNodesTotal, double timeBudgetMs)
        {
            if (_phase != SearchPhase.Searching) return _phase;

            _clock.Restart();
            int tickExpanded = 0;

            while (_heapCount > 0)
            {
                if (tickExpanded >= maxNodesThisTick) return SearchPhase.Searching;
                if ((tickExpanded & (TimeCheckInterval - 1)) == 0 &&
                    _clock.Elapsed.TotalMilliseconds >= timeBudgetMs) return SearchPhase.Searching;

                int current = HeapPopLowest();
                _expanded++;
                tickExpanded++;

                if (IsGoalNode(current))
                {
                    _goalNode = current;
                    _phase = SearchPhase.Found;
                    return _phase;
                }

                if (_nodeCount >= maxNodesTotal)
                {
                    _phase = Finish();
                    return _phase;
                }

                Relax(current);
            }

            _phase = Finish();
            return _phase;
        }

        internal void FillResult(PathResult into)
        {
            into.Clear();
            into.NodesExpanded = _expanded;

            int end = _phase == SearchPhase.Found ? _goalNode : (_phase == SearchPhase.Partial ? _bestNode : -1);
            if (end < 0) return;
            FillChain(into, end, _phase == SearchPhase.Found);
        }

        /// <summary>
        /// F1 搜索中实时预览：把**纯进展 best 节点**（_bestProgressNode = 离目标最近的已探索点）的父链
        /// 导出为预览路径（Found=false）。预览语义 = 扫描前沿；成本折中是终态交付的事，系数循环仅终态用
        /// （Lead run2 定夺：默认代价下系数 best 恒为起点旁廉价格，不能当预览）。
        /// 不受 MIN_DIST_PATH 门槛——起点即 best 时预览 = 1 格存根，合法；不改 _phase/_bestNode，
        /// 终态照旧被 FillResult 覆盖。契约：searching 期间 Result 可能非空（预览），状态码六值不变。
        /// </summary>
        internal void FillPreview(PathResult into)
        {
            into.Clear();
            into.NodesExpanded = _expanded;
            int end = _bestProgressNode;
            if (end < 0) return;
            FillChain(into, end, false);
        }

        /// <summary>链 walk + BreakCells 聚合（FillResult / FillPreview 共用）。严格按父链一环一环走，不跳环。</summary>
        private void FillChain(PathResult into, int end, bool found)
        {
            _chain.Clear();
            for (int i = end; i >= 0; i = _nodes[i].ParentIndex)
            {
                _chain.Add(i);
                if (_chain.Count > _nodeCount) break;   // 防御：父指针成环时不要死循环
            }

            _breakSeen.Clear();
            for (int i = _chain.Count - 1; i >= 0; i--)
            {
                int node = _chain[i];
                into.Cells.Add(new Vector2Int(_nodes[node].X, _nodes[node].Y));

                // D4：BreakCells 与 Kind 解耦 —— 沿父链聚合每条 BreakRef>=0 的边载荷（无论 Kind），同格去重。
                if (i < _chain.Count - 1 && _nodes[node].BreakRef >= 0)
                    AppendBreaks(into, _nodes[node].BreakRef);
            }

            into.Cost = (float)_nodes[end].Cost;
            into.Found = found;
        }

        private int AllocBreak(BreakRun run)
        {
            _breakRuns.Add(run);
            return _breakRuns.Count - 1;
        }

        private void AppendBreaks(PathResult into, int refIndex)
        {
            if (refIndex < 0 || refIndex >= _breakRuns.Count) return;
            BreakRun run = _breakRuns[refIndex];
            for (int i = 0; i < run.Count; i++)
            {
                int bx;
                int by;
                run.CellAt(i, out bx, out by);
                long key = ((long)bx << 32) | (uint)by;
                if (_breakSeen.Add(key)) into.BreakCells.Add(new Vector2Int(bx, by));
            }
        }

        private void Relax(int current)
        {
            int cx = _nodes[current].X;
            int cy = _nodes[current].Y;

            // 本节点的本地挖洞足迹 = 入边 BreakRun（D1）。别的节点挖的洞对本节点不可见。
            BreakRun foot = _nodes[current].BreakRef >= 0 ? _breakRuns[_nodes[current].BreakRef] : default(BreakRun);
            _moves.Collect(cx, cy, foot, _edges);

            double baseCost = _nodes[current].Cost;
            int baseDug = _nodes[current].DugCount;
            for (int i = 0; i < _edges.Count; i++)
            {
                MoveEdge edge = _edges[i];

                // D3：挖格预算进搜索层。累计 DugCount 超限的边直接剪掉（不去重、保守）。
                int newDug = baseDug + edge.Breaks.Count;
                if (_maxDigCells > 0 && newDug > _maxDigCells) continue;

                // W2 氧气闸：连续水下格超限的液体边直接剪掉（与挖格预算同层）。
                int newRun = _moves.LiquidCell(edge.X, edge.Y) ? _nodes[current].SubmergedRun + 1 : 0;
                if (newRun > MaxSubmergedRun) continue;

                int neighbor = GetOrCreate(edge.X, edge.Y);
                double tentative = baseCost + edge.Cost;

                if (!(_nodes[neighbor].Cost - tentative > MinimumImprovement)) continue;

                _nodes[neighbor].Cost = tentative;
                _nodes[neighbor].ParentIndex = current;
                _nodes[neighbor].Combined = tentative + _nodes[neighbor].EstToGoal * _weight;
                _nodes[neighbor].Kind = edge.Kind;
                _nodes[neighbor].BreakRef = edge.Breaks.Count > 0 ? AllocBreak(edge.Breaks) : -1;
                _nodes[neighbor].DugCount = newDug;
                _nodes[neighbor].SubmergedRun = newRun;

                if (_nodes[neighbor].HeapPos != -1) SiftUp(_nodes[neighbor].HeapPos);
                else HeapInsert(neighbor);

                TrackBest(neighbor);
            }
        }

        /// <summary>best-so-far（松弛时、多系数）：heuristic_i = EstToGoal + Cost / coefficient_i（AbstractNodeCostSearch.java:176-185）。</summary>
        private void TrackBest(int index)
        {
            double est = _nodes[index].EstToGoal;
            double cost = _nodes[index].Cost;
            for (int i = 0; i < Coefficients.Length; i++)
            {
                double h = est + cost / Coefficients[i];
                if (_bestH[i] - h > MinimumImprovement)
                {
                    _bestH[i] = h;
                    _bestNodes[i] = index;
                }
            }
            if (_bestProgressEst - est > MinimumImprovement)
            {
                _bestProgressEst = est;
                _bestProgressNode = index;
            }
        }

        private SearchPhase Finish()
        {
            int n = PickBestNode(true);
            if (n >= 0)
            {
                _bestNode = n;
                return SearchPhase.Partial;
            }
            return SearchPhase.Failed;
        }

        /// <summary>
        /// 共享 best picker（F1 抽取，终态/预览同一套逻辑）：按系数从低到高（路径质量从好到差）取第一个
        /// 达标的 best-so-far；系数 best 全被廉价近点垄断时用纯进展兜底（挖出去几十格也是进展）。
        /// applyMinDist=true 终态（MIN_DIST_PATH=5）；false 预览（有 1 格进展也画）。纯函数，不改任何状态。
        /// </summary>
        private int PickBestNode(bool applyMinDist)
        {
            int threshold = applyMinDist ? MinDistPath : 1;
            for (int i = 0; i < Coefficients.Length; i++)
            {
                int n = _bestNodes[i];
                if (n < 0) continue;
                int dist = Mathf.Abs(_nodes[n].X - _startX) + Mathf.Abs(_nodes[n].Y - _startY);
                if (dist >= threshold) return n;
            }
            if (_bestProgressNode >= 0)
            {
                int dist = Mathf.Abs(_nodes[_bestProgressNode].X - _startX) + Mathf.Abs(_nodes[_bestProgressNode].Y - _startY);
                if (dist >= threshold) return _bestProgressNode;
            }
            return -1;
        }

        private bool IsGoalNode(int index)
        {
            int x = _nodes[index].X;
            int y = _nodes[index].Y;
            if (!_goal.IsInGoal(x, y)) return false;

            // 成功判据 = 落在目标内 && 真的能站住 && 放得下碰撞箱（按本节点足迹复核）。
            BreakRun foot = _nodes[index].BreakRef >= 0 ? _breakRuns[_nodes[index].BreakRef] : default(BreakRun);
            bool crouch;
            return _moves.Standable(x, y, foot) && _moves.TryPass(x, y, foot, out crouch);
        }

        private int GetOrCreate(int x, int y)
        {
            long key = ((long)x << 32) | (uint)y;
            int index;
            if (_cellToNode.TryGetValue(key, out index)) return index;

            double est = (double)_goal.Heuristic(x, y) * _moves.HeuristicScale;
            if (double.IsNaN(est) || double.IsInfinity(est))
            {
                throw new InvalidOperationException("PathGoal.Heuristic returned " + est + " at " + x + "," + y);
            }

            if (_nodeCount == _nodes.Length) Array.Resize(ref _nodes, _nodes.Length * 2);

            index = _nodeCount++;
            _nodes[index].X = x;
            _nodes[index].Y = y;
            _nodes[index].Cost = double.MaxValue;
            _nodes[index].EstToGoal = est;
            _nodes[index].Combined = double.MaxValue;
            _nodes[index].ParentIndex = -1;
            _nodes[index].HeapPos = -1;
            _nodes[index].Kind = MoveKind.Walk;
            _nodes[index].BreakRef = -1;
            _nodes[index].DugCount = 0;
            _nodes[index].SubmergedRun = 0;
            _cellToNode[key] = index;
            return index;
        }

        private void HeapInsert(int nodeIndex)
        {
            if (_heapCount + 1 >= _heap.Length) Array.Resize(ref _heap, _heap.Length * 2);
            _heapCount++;
            _heap[_heapCount] = nodeIndex;
            _nodes[nodeIndex].HeapPos = _heapCount;
            SiftUp(_heapCount);
        }

        private void SiftUp(int i)
        {
            while (i > 1)
            {
                int parent = i >> 1;
                if (_nodes[_heap[parent]].Combined <= _nodes[_heap[i]].Combined) return;
                Swap(i, parent);
                i = parent;
            }
        }

        private void SiftDown(int i)
        {
            while (true)
            {
                int child = i << 1;
                if (child > _heapCount) return;
                if (child + 1 <= _heapCount && _nodes[_heap[child + 1]].Combined < _nodes[_heap[child]].Combined) child++;
                if (_nodes[_heap[i]].Combined <= _nodes[_heap[child]].Combined) return;
                Swap(i, child);
                i = child;
            }
        }

        private void Swap(int a, int b)
        {
            int t = _heap[a];
            _heap[a] = _heap[b];
            _heap[b] = t;
            _nodes[_heap[a]].HeapPos = a;
            _nodes[_heap[b]].HeapPos = b;
        }

        private int HeapPopLowest()
        {
            int result = _heap[1];
            _nodes[result].HeapPos = -1;

            _heap[1] = _heap[_heapCount];
            _heap[_heapCount] = 0;
            _heapCount--;

            if (_heapCount >= 1)
            {
                _nodes[_heap[1]].HeapPos = 1;
                SiftDown(1);
            }
            return result;
        }
    }
}
