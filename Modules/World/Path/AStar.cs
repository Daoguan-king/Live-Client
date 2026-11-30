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

            // 上溯得到的是终点→起点，倒序写入（Path.java:79-86, 103-105）
            for (int i = _chain.Count - 1; i >= 0; i--)
            {
                into.Cells.Add(new Vector2Int(_nodes[_chain[i]].X, _nodes[_chain[i]].Y));
            }

            into.Cost = _nodes[end].Cost;
            into.Found = _phase == SearchPhase.Found;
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

            // 成功判据：必须真的能站住（有落脚面 / 液体里 / 挂在可攀物上），仅贴合格心不算成功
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
