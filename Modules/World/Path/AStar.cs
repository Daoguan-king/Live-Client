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
    /// 2D A*：Baritone AStarPathFinder + AbstractNodeCostSearch 的移植（PATHFINDING.md 一·1.1 / 三·移植映射表）。
    ///
    /// 与 Baritone 逐条对应的地方：
    ///   · open set 是手写二叉堆，数组下标从 1 起，节点自带 HeapPos 做 decrease-key（BinaryHeapOpenSet.java:34-133）；
    ///   · 没有 closed 集合：出堆时 HeapPos = -1 即天然关闭（PathNode.java:85-87）；
    ///   · 节点缓存 estimatedCostToGoal + cost + combinedCost，松弛改善不足 0.01 就不动（AbstractNodeCostSearch.java:83）；
    ///   · 目标判定在出堆之后、扩展之前（AStarPathFinder.java:95-101）；
    ///   · best-so-far：没走到目标时返回'已探索里离目标最近的那个'的回溯路径（同文件 176-185）；
    ///   · 时间检查每 64 次展开一次（timeCheckInterval = 1 &lt;&lt; 6，同文件 79-89）。
    /// 差别：Baritone 没有节点预算，靠超时收尾；这里必须给每帧节点预算与总节点上限（PATHFINDING 三·节点预算那行）。
    /// </summary>
    internal sealed class AStar
    {
        /// <summary>松弛改善阈值：小于它就不改父指针，避免浮点抖动导致同节点无限重复入堆（AbstractNodeCostSearch.java:83）。</summary>
        private const float MinimumImprovement = 0.01f;

        /// <summary>时间片取样间隔（2 的幂，用位与取模）：Stopwatch 调用本身不为零，不能每节点都取。</summary>
        private const int TimeCheckInterval = 64;

        /// <summary>节点：一个格子一个，全部装进数组里复用，避免每次 new 对象。</summary>
        private struct Node
        {
            public int X;
            public int Y;

            /// <summary>起点到本节点（PathNode.cost，初值 COST_INF）。</summary>
            public float Cost;

            /// <summary>缓存的启发式（PathNode.estimatedCostToGoal：构造时算一次，之后不变）。</summary>
            public float EstToGoal;

            /// <summary>堆排序键 = Cost + EstToGoal * weight（PathNode.combinedCost）。</summary>
            public float Combined;

            public int ParentIndex;

            /// <summary>-1 = 不在 open set：出堆即关闭，出堆后又被改善的节点会重新插入（Baritone 也没有 closed 集合）。</summary>
            public int HeapPos;

            /// <summary>走到本格用的是哪种动作（WallSlide / WallJump / Break 的读数与可视化靠它）。</summary>
            public MoveKind Kind;

            /// <summary>本格的 Break 边要挖的格在 _breakRuns 里的下标；-1 = 这条边不用挖。</summary>
            public int BreakRef;
        }

        private readonly PathGoal _goal;
        private readonly MoveSet _moves;
        private readonly float _weight;

        private Node[] _nodes = new Node[1024];
        private int _nodeCount;

        /// <summary>二叉堆，下标 1.._heapCount 有效（下标 0 不用，照抄 BinaryHeapOpenSet）。</summary>
        private int[] _heap = new int[1024];
        private int _heapCount;

        private readonly Dictionary<long, int> _cellToNode = new Dictionary<long, int>(1024);

        /// <summary>
        /// Break 边的被挖格单独放池里，不塞进 Node：一个 BreakRun 是 16 字节，30 万节点上限下 Node 数组
        /// 会多出约 5MB，而 Break 边在整张表里只占极小一部分。重松弛时旧条目不回收（只增不减），
        /// 数量级 = Break 边的松弛次数，远小于节点数。
        /// </summary>
        private readonly List<BreakRun> _breakRuns = new List<BreakRun>(16);

        /// <summary>FillResult 里给 BreakCells 去重用（"同格去重"）。只在回溯时用一次。</summary>
        private readonly HashSet<long> _breakSeen = new HashSet<long>();
        private readonly List<MoveEdge> _edges = new List<MoveEdge>(24);
        private readonly List<int> _chain = new List<int>(64);
        private readonly Stopwatch _clock = new Stopwatch();

        private SearchPhase _phase;
        private int _goalNode = -1;
        private int _bestNode = -1;
        private float _bestEst = float.MaxValue;
        private float _startEst;
        private int _expanded;

        internal AStar(IPathWorld world, PathGoal goal, MoveCosts costs, float heuristicWeight, float suffocateWeight,
            Vector2Int start, int minX, int maxX, int minY, int maxY)
        {
            _goal = goal;
            _moves = new MoveSet(world, costs, suffocateWeight, minX, maxX, minY, maxY);
            // weight > 1 = 加权 A*：允许次优换速度，界面上要提示（PATHFINDING 一·1.4 的 costHeuristic 同构）
            _weight = heuristicWeight > 0f ? heuristicWeight : 1f;

            int startNode = GetOrCreate(start.x, start.y);
            _nodes[startNode].Cost = 0f;
            _nodes[startNode].Combined = _nodes[startNode].EstToGoal * _weight;
            _startEst = _nodes[startNode].EstToGoal;
            HeapInsert(startNode);

            // 起点已经在目标里：给出一条只有一个格的路径，不浪费一次 Tick
            _phase = IsGoalNode(startNode) ? SearchPhase.Found : SearchPhase.Searching;
            if (_phase == SearchPhase.Found) _goalNode = startNode;
        }

        internal SearchPhase Phase { get { return _phase; } }

        internal bool Done { get { return _phase != SearchPhase.Searching; } }

        internal int NodesExpanded { get { return _expanded; } }

        internal int NodesCreated { get { return _nodeCount; } }

        internal int JumpLevels { get { return _moves.JumpLevels; } }

        internal int WallJumpLevels { get { return _moves.WallJumpLevels; } }

        /// <summary>四方向判据计数：partial/failed 的诊断摘要读它。</summary>
        internal BlockStats Blocks { get { return _moves.Blocks; } }

        /// <summary>本次搜索真正发出去的边（按 MoveKind 计数）：partial/failed 摘要读它。</summary>
        internal string Accepted { get { return _moves.AcceptedDescribe(); } }

        /// <summary>某格四邻的判据明细（诊断用，只在摘要里跑一次，不参与搜索）。</summary>
        internal string Diagnose(int x, int y) { return _moves.DiagnoseAt(x, y); }

        /// <summary>best-so-far 的格子（没走到目标时"最远走到哪"）：诊断摘要用。</summary>
        internal bool TryGetBest(out Vector2Int cell)
        {
            if (_bestNode < 0)
            {
                cell = default(Vector2Int);
                return false;
            }
            cell = new Vector2Int(_nodes[_bestNode].X, _nodes[_bestNode].Y);
            return true;
        }

        /// <summary>
        /// 推进搜索：最多展开 maxNodesThisTick 个节点，且本次调用耗时不超过 timeBudgetMs。
        /// 还有活干就返回 Searching（PathService 下帧继续），否则返回终态。
        /// </summary>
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

                // 目标判定在出堆之后、扩展之前（AStarPathFinder.java:95-101）
                if (IsGoalNode(current))
                {
                    _goalNode = current;
                    _phase = SearchPhase.Found;
                    return _phase;
                }

                TrackBest(current);

                if (_nodeCount >= maxNodesTotal)
                {
                    // 总节点超限：不再造新节点，直接收尾（有 best-so-far 就交 partial）
                    _phase = Finish();
                    return _phase;
                }

                Relax(current);
            }

            // 开放集空 = 连能扩展的节点都没有了
            _phase = Finish();
            return _phase;
        }

        /// <summary>把终点（found）或 best-so-far（partial）的回溯链写进 into。</summary>
        internal void FillResult(PathResult into)
        {
            into.Clear();
            into.NodesExpanded = _expanded;

            int end = _phase == SearchPhase.Found ? _goalNode : (_phase == SearchPhase.Partial ? _bestNode : -1);
            if (end < 0) return;

            _chain.Clear();
            for (int i = end; i >= 0; i = _nodes[i].ParentIndex)
            {
                _chain.Add(i);
                if (_chain.Count > _nodeCount) break;   // 防御：父指针成环时不要死循环
            }

            // 上溯得到的是终点→起点，倒序写入（Path.java:79-86, 103-105）。
            // 严格按父链一环一环走，不跳环：每一格就是链上的一节。只有"一条边跨多格"是设计上的原子动作
            // （坠落/下滑/挖隧道），中间那些格是空气或要被挖开的方块 —— 后者由 BreakCells 如实报出来。
            _breakSeen.Clear();
            for (int i = _chain.Count - 1; i >= 0; i--)
            {
                int node = _chain[i];
                into.Cells.Add(new Vector2Int(_nodes[node].X, _nodes[node].Y));

                // i 的父格是链上的 i+1：这一格是通过 i+1 → i 那条边进来的，它的被挖格属于这一段。
                // 判据用 Kind（这条边的动作）而不是 BreakRef：动作是语义，池下标只是载荷。
                if (i < _chain.Count - 1 && _nodes[node].Kind == MoveKind.Break)
                    AppendBreaks(into, _nodes[node].BreakRef);
            }

            into.Cost = _nodes[end].Cost;
            into.Found = _phase == SearchPhase.Found;
        }

        /// <summary>记一条 Break 边要挖的格，返回它在池里的下标（池只增不减，见 _breakRuns 注释）。</summary>
        private int AllocBreak(BreakRun run)
        {
            _breakRuns.Add(run);
            return _breakRuns.Count - 1;
        }

        /// <summary>按路径顺序追加被挖格，同格只留第一次（一条路径理论上不该重复挖同一格，去重是防御）。</summary>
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
            _moves.Collect(cx, cy, _edges);

            float baseCost = _nodes[current].Cost;
            for (int i = 0; i < _edges.Count; i++)
            {
                MoveEdge edge = _edges[i];
                int neighbor = GetOrCreate(edge.X, edge.Y);
                float tentative = baseCost + edge.Cost;

                // 改善不足就不动：这也是"同一节点反复出入堆"的刹车（AbstractNodeCostSearch.java:83）
                if (!(_nodes[neighbor].Cost - tentative > MinimumImprovement)) continue;

                _nodes[neighbor].Cost = tentative;
                _nodes[neighbor].ParentIndex = current;
                _nodes[neighbor].Combined = tentative + _nodes[neighbor].EstToGoal * _weight;
                // 动作与被挖格跟着父指针一起换：回溯时这条边就是最终路径上的一段
                _nodes[neighbor].Kind = edge.Kind;
                _nodes[neighbor].BreakRef = edge.Breaks.Count > 0 ? AllocBreak(edge.Breaks) : -1;

                // 已在堆里 -> decrease-key；否则插入（出堆后又被改善的节点会重新插入，Baritone 同）
                if (_nodes[neighbor].HeapPos != -1) SiftUp(_nodes[neighbor].HeapPos);
                else HeapInsert(neighbor);
            }
        }

        /// <summary>best-so-far：记录"已探索节点里离目标最近的那个"（AStarPathFinder.java:176-185 的单系数版）。</summary>
        private void TrackBest(int index)
        {
            float est = _nodes[index].EstToGoal;
            if (!(_bestEst - est > MinimumImprovement)) return;
            _bestEst = est;
            _bestNode = index;
        }

        private SearchPhase Finish()
        {
            // 只有当 best-so-far 真的比起点更靠近目标时才交出去：原地打转的"部分路径"没有意义
            // （Baritone 在这里用 MIN_DIST_PATH = 5 过滤，本实现单系数、partial 是最后退路，故只要求有进展）
            if (_bestNode >= 0 && _startEst - _nodes[_bestNode].EstToGoal > MinimumImprovement) return SearchPhase.Partial;
            return SearchPhase.Failed;
        }

        private bool IsGoalNode(int index)
        {
            int x = _nodes[index].X;
            int y = _nodes[index].Y;
            if (!_goal.IsInGoal(x, y)) return false;

            // 成功判据 = 落在目标内 && 真的能站住（有落脚面 / 液体里 / 挂在可攀物上）&& 放得下碰撞箱，
            // 仅贴合格心不算成功。GoalRow 由此天然是「整行」目标：行内任何一格满足就算到达（Baritone
            // GoalYLevel 同义）；GoalCell 只有一个点，端点目标用前者才不会逼玩家精确走到某一列。
            bool crouch;
            return _moves.Standable(x, y) && _moves.TryPass(x, y, out crouch);
        }

        private int GetOrCreate(int x, int y)
        {
            long key = ((long)x << 32) | (uint)y;
            int index;
            if (_cellToNode.TryGetValue(key, out index)) return index;

            float est = _goal.Heuristic(x, y) * _moves.HeuristicScale;
            if (float.IsNaN(est) || float.IsInfinity(est))
            {
                // 启发式一旦是 NaN，堆比较会失序、整张搜索表当场废掉（PathNode.java:71-78 也是直接抛）
                throw new InvalidOperationException("PathGoal.Heuristic returned " + est + " at " + x + "," + y);
            }

            if (_nodeCount == _nodes.Length) Array.Resize(ref _nodes, _nodes.Length * 2);

            index = _nodeCount++;
            _nodes[index].X = x;
            _nodes[index].Y = y;
            _nodes[index].Cost = float.MaxValue;
            _nodes[index].EstToGoal = est;
            _nodes[index].Combined = float.MaxValue;
            _nodes[index].ParentIndex = -1;
            _nodes[index].HeapPos = -1;
            _nodes[index].Kind = MoveKind.Walk;
            _nodes[index].BreakRef = -1;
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

        /// <summary>decrease-key 只需要上浮：代价只会变小。</summary>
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
            _nodes[result].HeapPos = -1;      // 出堆即关闭：不另建 closed 集合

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
