using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>
    /// 一条可执行边（父格 → 子格）。AStar 只负责松弛，'能不能走'全部在这里判定：
    /// 判据与代价只有一处，改规则不会两边漂移（Baritone 的 Moves.apply 纯函数同构，Moves.java:348-356）。
    /// </summary>
    internal struct MoveEdge
    {
        public int X;
        public int Y;
        public float Cost;
        public MoveKind Kind;

        /// <summary>目标格只能蹲着才放得下：执行期要按住蹲伏，读数/可视化也用它。</summary>
        public bool NeedsCrouch;
    }

    /// <summary>
    /// 2D 邻居表：Baritone 的 22 项 Moves 注册表在 2D 里退化成
    /// 走 / 上台阶 / 走下边缘坠落 / 攀爬 / 游泳 / 对角（PATHFINDING.md 一·1.6 第 1 点）。
    /// 只依赖 IPathWorld，不碰 transform —— 所有'能不能'都由 world 的判据回答，
    /// 这样物理口径变了只改 GamePathWorld，算法层不动。
    /// </summary>
    internal sealed class MoveSet
    {
        /// <summary>
        /// 起跳安全系数。v^2/(2g) 是理论顶点高度，FixedUpdate 的离散步进与起跳瞬间的地面吸附会吃掉一点；
        /// 取 0.9 让'刚好够高'的台阶判为跳不上去，而不是规划出一条执行期永远卡住的路径。
        /// </summary>
        private const float JumpSafety = 0.9f;

        /// <summary>sqrt(1/2)：把"走一条对角（√2 世界单位）"的代价换算成每世界单位的代价。</summary>
        private const float InvSqrt2 = 0.70710678f;

        private readonly IPathWorld _world;
        private readonly MoveCosts _costs;
        private readonly int _minX;
        private readonly int _maxX;
        private readonly int _minY;
        private readonly int _maxY;

        /// <summary>实际能跳上去的格数（0 = 跳不动）：由 JumpSpeed/Gravity 反推，不信任 MaxJumpUp。</summary>
        private readonly int _jumpLevels;

        /// <summary>可呼吸为 false 的液体的代价倍率（1 = 不加权，等价关闭）。</summary>
        private readonly float _suffocateWeight;

        /// <summary>启发式缩放 = 已开启动作里'每世界单位的最小代价'，保证 h 是真实代价的下界。</summary>
        private readonly float _heuristicScale;

        internal MoveSet(IPathWorld world, MoveCosts costs, float suffocateWeight,
            int minX, int maxX, int minY, int maxY)
        {
            _world = world;
            _costs = costs;
            _minX = minX;
            _maxX = maxX;
            _minY = minY;
            _maxY = maxY;
            _suffocateWeight = suffocateWeight > 1f ? suffocateWeight : 1f;

            // 跳高必须用能量法算：本游戏的跳跃速度是变量（断腿/负重/口渴都改它，PATHFINDING 2.4），
            // 而 MoveCosts.MaxJumpUp 只是'允许的意愿上限'。两者取小才是真的能跳上去的格数。
            float v = Mathf.Max(0f, world.JumpSpeed);
            float g = Mathf.Max(0.01f, world.Gravity);
            float reach = v * v / (2f * g) * JumpSafety;
            int physical = Mathf.FloorToInt(reach + 1e-3f);
            int cap = Mathf.Max(0, costs.MaxJumpUp);
            _jumpLevels = costs.AllowJump ? Mathf.Clamp(physical, 0, cap) : 0;

            _heuristicScale = BuildHeuristicScale(costs);
        }

        /// <summary>每世界单位的最小移动代价（见 PATHFINDING 一·1.4：启发式必须是下界才 admissible）。</summary>
        internal float HeuristicScale { get { return _heuristicScale; } }

        internal int JumpLevels { get { return _jumpLevels; } }

        private static float BuildHeuristicScale(MoveCosts costs)
        {
            float scale = float.MaxValue;
            if (costs.AllowWalk) scale = Mathf.Min(scale, costs.WalkCost);
            if (costs.AllowFall) scale = Mathf.Min(scale, costs.FallCost);
            if (costs.AllowSwim) scale = Mathf.Min(scale, costs.SwimCost);
            if (costs.AllowClimb) scale = Mathf.Min(scale, costs.ClimbCost);
            // 跳一格同时水平挪一格 ≈ √2 世界单位，代价 max(跳,走)：按每单位折算才是下界
            if (costs.AllowJump) scale = Mathf.Min(scale, costs.JumpCost * InvSqrt2);
            if (costs.AllowDiagonal) scale = Mathf.Min(scale, costs.DiagonalCost * InvSqrt2);
            // 全关（scale 始终是初值）：启发式恒 0，退化成 Dijkstra —— 此时本来也没有可走的边
            if (scale == float.MaxValue || scale < 0f) return 0f;
            return scale;
        }

        /// <summary>把 (x,y) 的全部出边写进 into（先清空）。返回前不清 into 之外的状态。</summary>
        internal void Collect(int x, int y, List<MoveEdge> into)
        {
            into.Clear();

            CellKind here = _world.KindOf(x, y);
            bool hereLiquid = here == CellKind.Liquid;

            float bottom = 0f;
            float top = 0f;
            bool hereClimb = here == CellKind.Climbable && _world.TryGetClimb(x, y, out bottom, out top);

            // 起跳门禁：水里不能起跳（MovementParkour.java:101-103），离地/悬空也不行
            bool canJump = _jumpLevels > 0 && !hereLiquid && (hereClimb || _world.HasFooting(x, y));

            for (int dir = -1; dir <= 1; dir += 2)
            {
                AddStep(x, y, dir, hereLiquid, into);
                if (canJump) AddJumpUp(x, y, dir, into);
            }

            // 攀爬：上下各一格，攀爬途中不要求落脚（PATHFINDING 2.5：可攀物是一维折线）
            if (hereClimb && _costs.AllowClimb)
            {
                AddClimb(x, y, 1, bottom, top, into);
                AddClimb(x, y, -1, bottom, top, into);
            }

            if (hereLiquid && _costs.AllowSwim)
            {
                AddSwim(x, y, 1, into);
                AddSwim(x, y, -1, into);
            }

            // 水里不做对角：游泳没有独立的斜向速度，方向由 moveDir 归一化，斜着游并不更快
            if (_costs.AllowDiagonal && !hereLiquid)
            {
                AddDiagonal(x, y, -1, -1, into);
                AddDiagonal(x, y, -1, 1, into);
                AddDiagonal(x, y, 1, -1, into);
                AddDiagonal(x, y, 1, 1, into);
            }
        }

        private void AddStep(int x, int y, int dx, bool hereLiquid, List<MoveEdge> into)
        {
            int nx = x + dx;
            if (!TryPass(nx, y, out bool crouch)) return;

            CellKind kind = _world.KindOf(nx, y);
            if (kind == CellKind.Liquid)
            {
                if (!_costs.AllowSwim) return;
                Add(into, nx, y, LiquidCost(nx, y), MoveKind.Swim, crouch);
                return;
            }

            if (Standable(nx, y))
            {
                if (!_costs.AllowWalk) return;
                // 从水里横移出去（还在水里，或上岸）都按游泳计费：没有实测泳速，上岸总要蹬一下
                float cost = hereLiquid ? LiquidCost(nx, y) : _costs.WalkCost;
                Add(into, nx, y, cost, hereLiquid ? MoveKind.Swim : MoveKind.Walk, crouch);
                return;
            }

            // 走下边缘：水平一步 + 自由落体到落地，两段都计费（MovementDescend / MovementFall 的形状）
            if (!_costs.AllowWalk || !_costs.AllowFall) return;
            if (!TryFall(nx, y, out int landingY, out int cells, out bool landingCrouch)) return;
            Add(into, nx, landingY, _costs.WalkCost + _costs.FallCost * cells, MoveKind.Fall, landingCrouch);
        }

        private void AddJumpUp(int x, int y, int dx, List<MoveEdge> into)
        {
            int nx = x + dx;
            for (int up = 1; up <= _jumpLevels; up++)
            {
                int ny = y + up;
                // 放不下/实心就跳过这一档，不能 return：2 格高的沿口恰好让 up=1 那格是墙，
                // 但 up=2 的台面是通的 —— 照物理算，人是斜着越过墙角的，不是垂直穿过那一格。
                if (!TryPass(nx, ny, out bool crouch)) continue;
                // 这一格站不住（有净空的空档）：跳过，继续看更高一格能不能站
                if (!Standable(nx, ny)) continue;

                // 代价形状照 MovementAscend.java:127 的 max(跳, 走)，多上升一格再加一份跳成本
                float cost = Mathf.Max(_costs.JumpCost * up, _costs.WalkCost);
                Add(into, nx, ny, cost, up == 1 ? MoveKind.JumpUp1 : MoveKind.JumpUp2, crouch);
            }
        }

        private void AddClimb(int x, int y, int dy, float bottomY, float topY, List<MoveEdge> into)
        {
            int ny = y + dy;
            if (ny < _minY || ny > _maxY) return;
            if (!_world.Fits(x, ny, out bool crouch)) return;

            // 上下端点约束：只能沿这根折线实际覆盖的高度移动（TryGetClimb 的 bottomY/topY 是折线的世界 y）。
            // 半格容差：格心贴着端点时玩家身体仍挂在折线上。
            float cellCenterY = _world.CellCenter(x, ny).y;
            if (cellCenterY < bottomY - 0.5f || cellCenterY > topY + 0.5f) return;

            // 攀爬途中不要求 HasFooting（PATHFINDING 2.5：抓取条件是折线距离 < 1.0，不是脚下有地）
            Add(into, x, ny, _costs.ClimbCost, MoveKind.Climb, crouch);
        }

        private void AddSwim(int x, int y, int dy, List<MoveEdge> into)
        {
            int ny = y + dy;
            if (ny < _minY || ny > _maxY) return;
            if (!_world.Fits(x, ny, out bool crouch)) return;
            // 水里只做'水里到水里'：出水靠走/跳/爬，游泳本身不产生向上的净位移
            if (_world.KindOf(x, ny) != CellKind.Liquid) return;
            Add(into, x, ny, LiquidCost(x, ny), dy > 0 ? MoveKind.SwimUp : MoveKind.Swim, crouch);
        }

        private void AddDiagonal(int x, int y, int dx, int dy, List<MoveEdge> into)
        {
            // 对角必须先看两侧正交格：否则会贴着墙角'穿'过去（PATHFINDING 三·移植映射表 斜走那行）
            if (!TryPass(x + dx, y, out _)) return;
            if (!TryPass(x, y + dy, out _)) return;

            int nx = x + dx;
            int ny = y + dy;
            if (!TryPass(nx, ny, out bool crouch)) return;
            if (!Standable(nx, ny)) return;

            Add(into, nx, ny, _costs.DiagonalCost, MoveKind.Diagonal, crouch);
        }

        /// <summary>该格能不能放得下碰撞箱：边界当墙 + 非 Solid + Fits。</summary>
        internal bool TryPass(int x, int y, out bool needsCrouch)
        {
            needsCrouch = false;
            // 越界当墙：GetBlock 会静默 clamp（PATHFINDING 2.1），不自己拦就会把'世界外'规划成可走
            if (x < _minX || x > _maxX || y < _minY || y > _maxY) return false;
            if (_world.KindOf(x, y) == CellKind.Solid) return false;
            return _world.Fits(x, y, out needsCrouch);
        }

        /// <summary>可停留：有落脚面 / 液体里 / 挂在可攀物上（PATHFINDING 三·solidity 那行）。</summary>
        internal bool Standable(int x, int y)
        {
            CellKind kind = _world.KindOf(x, y);
            if (kind == CellKind.Liquid) return true;
            if (_world.HasFooting(x, y)) return true;
            float bottom;
            float top;
            return kind == CellKind.Climbable && _world.TryGetClimb(x, y, out bottom, out top);
        }

        /// <summary>从 (sx, sy) 这一格往下落，直到第一个能站住的格子；按格数返回路程。</summary>
        private bool TryFall(int sx, int sy, out int landingY, out int cells, out bool needsCrouch)
        {
            landingY = sy;
            cells = 0;
            needsCrouch = false;
            // MoveCosts.MaxFall 的契约：0 = 不限制，负数按 0。世界边界本身给了一个天然上限。
            bool unlimited = _costs.MaxFall <= 0;

            while (true)
            {
                int ny = landingY - 1;
                if (ny < _minY) return false;
                // 落体途中任一格放不下 -> 整段不可行（不给自己留半空穿模的容错）
                if (!_world.Fits(sx, ny, out bool crouch)) return false;

                landingY = ny;
                needsCrouch = crouch;
                cells++;
                if (!unlimited && cells > _costs.MaxFall) return false;
                if (Standable(sx, landingY)) return true;
            }
        }

        /// <summary>液体计费：默认 SwimCost；不可呼吸的液体可按倍率加权（默认 1 = 关闭，不进 MoveCosts）。</summary>
        private float LiquidCost(int x, int y)
        {
            if (_suffocateWeight <= 1f) return _costs.SwimCost;
            bool breathable;
            if (!_world.TryGetLiquid(x, y, out breathable) || breathable) return _costs.SwimCost;
            return _costs.SwimCost * _suffocateWeight;
        }

        private void Add(List<MoveEdge> into, int x, int y, float cost, MoveKind kind, bool needsCrouch)
        {
            float total = cost + _costs.StepPenalty;
            if (total < 0f) total = 0f;
            into.Add(new MoveEdge { X = x, Y = y, Cost = total, Kind = kind, NeedsCrouch = needsCrouch });
        }
    }
}
