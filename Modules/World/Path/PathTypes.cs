using System;
using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>
    /// 网格寻路的契约层（冻结）：这里只放类型与接口，不放任何游戏 API 调用。
    ///
    /// 分工（改动前先读 Live/docs/PATHFINDING.md）：
    ///   · AStar / MoveSet / PathEngine —— 纯算法，只依赖 IPathWorld；
    ///   · GamePathWorld —— IPathWorld 的游戏实现（物理采样 + 缓存 + Climbable + 液体）；
    ///   · Baritone 模块 / PathNav / PathRenderer / PathCommands —— 设置、HUD、绘制、终端命令。
    ///
    /// 坐标口径：格坐标 (x, y) 与 WorldGeneration 的方块网格一一对应，
    /// 格心 = Grid + (0.5, 0.5)；世界坐标与格坐标的换算由 IPathWorld 负责，算法层不碰 transform。
    /// </summary>
    internal enum CellKind
    {
        /// <summary>格子中心没有地形。</summary>
        Air = 0,
        /// <summary>格子中心在实体地形里（不可站立、不可穿过）。</summary>
        Solid = 1,
        /// <summary>格子中心是液体（游泳/浮力）。</summary>
        Liquid = 2,
        /// <summary>格子中心没有地形，但覆盖着可攀爬物（Climbable 折线 / 藤蔓 / 绳索）。</summary>
        Climbable = 3,
    }

    /// <summary>一条边（父格 → 子格）对应的动作，只用于代价与可视化分类。</summary>
    internal enum MoveKind
    {
        Walk = 0,
        WalkOff = 1,
        JumpUp1 = 2,
        JumpUp2 = 3,
        Fall = 4,
        Climb = 5,
        Swim = 6,
        SwimUp = 7,
        Diagonal = 8,

        /// <summary>贴墙下滑：面向笔直的墙可以无伤下滑（游戏里真实存在的下降方式）。</summary>
        WallSlide = 9,

        /// <summary>蹬墙跳：贴着墙起跳可获得额外上升高度。</summary>
        WallJump = 10,

        /// <summary>挖开一格可破坏方块通过（只算路与标记，不会真的替你挖）。</summary>
        Break = 11,
    }

    /// <summary>玩家碰撞箱（世界单位）。宽高按角色类型与蹲伏状态取值，由 GamePathWorld 提供。</summary>
    internal struct PlayerBox
    {
        public float Width;
        public float Height;
        public float CrouchHeight;

        public static PlayerBox Default => new PlayerBox { Width = 1.8f, Height = 5.2f, CrouchHeight = 2.7f };
    }

    /// <summary>
    /// 算法层需要的全部世界信息。实现必须做到：同一个格子在一次寻路过程中判据稳定（Solidity 可缓存，
    /// 缓存失效点由实现自己在世界重生成/拆方块时处理）。
    /// </summary>
    internal interface IPathWorld
    {
        /// <summary>世界网格范围（格坐标，含端点）。取不到时返回 false，寻路应直接失败而不是瞎猜。</summary>
        bool TryGetBounds(out int minX, out int maxX, out int minY, out int maxY);

        /// <summary>格坐标 → 格心世界坐标。</summary>
        Vector2 CellCenter(int x, int y);

        /// <summary>世界坐标 → 格坐标（地板取整，与 WorldGeneration::WorldToBlockPos 一致）。</summary>
        Vector2Int CellOf(Vector2 world);

        /// <summary>该格属于哪一类（见 CellKind）。</summary>
        CellKind KindOf(int x, int y);

        /// <summary>该格下方是否有可站立面（站在格心时脚底接触地面）。</summary>
        bool HasFooting(int x, int y);

        /// <summary>玩家碰撞箱放在该格是否不再与实体地形/其它障碍相交（站立高度或蹲伏高度，取能放下的那一种）。</summary>
        bool Fits(int x, int y, out bool needsCrouch);

        /// <summary>该格是否被可攀爬物覆盖；攀爬段用上下端点的世界 y 表示。</summary>
        bool TryGetClimb(int x, int y, out float bottomY, out float topY);

        /// <summary>液体判据：是否在水里，以及该液体能否呼吸（犬种差异）。</summary>
        bool TryGetLiquid(int x, int y, out bool breathable);

        /// <summary>该格是否是可挖开的实体方块（有血量、不是空气、不是不可破坏合金）。挖开才能通过。</summary>
        bool IsBreakable(int x, int y);

        /// <summary>本局的跳跃能力（由 Body.actualJumpSpeed 与当前重力换算成“能跳几格”的原始参数）。</summary>
        float JumpSpeed { get; }

        /// <summary>重力加速度（正数，世界单位/秒^2）。</summary>
        float Gravity { get; }
    }

    /// <summary>寻路目标。启发式必须 admissible（不得高估真实代价），否则 A* 会给出次优路径。</summary>
    internal abstract class PathGoal
    {
        public abstract bool IsInGoal(int x, int y);

        public abstract float Heuristic(int x, int y);

        /// <summary>给界面与日志用的一句话描述（双语走 L.T 由调用方拼）。</summary>
        public abstract string Describe();

        /// <summary>目标格（可选，仅用于绘制标记；复合目标返回 false）。</summary>
        public virtual bool TryGetAnchor(out Vector2Int cell)
        {
            cell = default(Vector2Int);
            return false;
        }
    }

    /// <summary>精确到一格（Baritone 的 GoalBlock）。</summary>
    internal sealed class GoalCell : PathGoal
    {
        public readonly int X;
        public readonly int Y;

        public GoalCell(int x, int y) { X = x; Y = y; }

        public override bool IsInGoal(int x, int y) => x == X && y == Y;

        public override float Heuristic(int x, int y)
        {
            float dx = x - X;
            float dy = y - Y;
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        public override string Describe() => "cell " + X + "," + Y;

        public override bool TryGetAnchor(out Vector2Int cell)
        {
            cell = new Vector2Int(X, Y);
            return true;
        }
    }

    /// <summary>到达某格附近半径内即可（Baritone 的 GoalNear）。</summary>
    internal sealed class GoalNear : PathGoal
    {
        public readonly int X;
        public readonly int Y;
        private readonly int _radius;

        public GoalNear(int x, int y, int radius)
        {
            X = x;
            Y = y;
            _radius = Mathf.Max(0, radius);
        }

        public override bool IsInGoal(int x, int y)
        {
            int dx = x - X;
            int dy = y - Y;
            return dx * dx + dy * dy <= _radius * _radius;
        }

        public override float Heuristic(int x, int y)
        {
            float dx = x - X;
            float dy = y - Y;
            return Mathf.Max(0f, Mathf.Sqrt(dx * dx + dy * dy) - _radius);
        }

        public override string Describe() => "near " + X + "," + Y + " r=" + _radius;

        public override bool TryGetAnchor(out Vector2Int cell)
        {
            cell = new Vector2Int(X, Y);
            return true;
        }
    }

    /// <summary>抵达某一列（Baritone 的 GoalXZ 在 2D 的对应物：只约束 x，y 任意但有落脚点）。</summary>
    internal sealed class GoalColumn : PathGoal
    {
        public readonly int X;
        private readonly bool _requireFooting;

        public GoalColumn(int x, bool requireFooting)
        {
            X = x;
            _requireFooting = requireFooting;
        }

        public bool RequiresFooting => _requireFooting;

        public override bool IsInGoal(int x, int y) => x == X;

        public override float Heuristic(int x, int y) => Mathf.Abs(x - X);

        public override string Describe() => "column x=" + X;

        public override bool TryGetAnchor(out Vector2Int cell)
        {
            cell = new Vector2Int(X, 0);
            return true;
        }
    }

    /// <summary>抵达某一行（Baritone 的 GoalYLevel 在 2D 的对应物：只约束 y）。</summary>
    internal sealed class GoalRow : PathGoal
    {
        public readonly int Y;

        public GoalRow(int y) { Y = y; }

        public override bool IsInGoal(int x, int y) => y == Y;

        public override float Heuristic(int x, int y) => Mathf.Abs(y - Y);

        public override string Describe() => "row y=" + Y;

        public override bool TryGetAnchor(out Vector2Int cell)
        {
            cell = new Vector2Int(0, Y);
            return true;
        }
    }

    /// <summary>求解结果。Cells 从起点到终点（含起终点），Cost 与 NodesExpanded 用于界面读数。</summary>
    internal sealed class PathResult
    {
        public readonly List<Vector2Int> Cells = new List<Vector2Int>();

        /// <summary>路径上需要挖开的格（按经过顺序，可能重复）；开关关闭时恒为空。</summary>
        public readonly List<Vector2Int> BreakCells = new List<Vector2Int>();

        public float Cost;
        public int NodesExpanded;
        public bool Found;
        public string Status = "";

        public void Clear()
        {
            Cells.Clear();
            BreakCells.Clear();
            Cost = 0f;
            NodesExpanded = 0;
            Found = false;
            Status = "";
        }
    }

    /// <summary>
    /// 动作开关与代价。设置项由 Baritone 模块持有，每次寻路前拷贝一份进来，
    /// 算法层不直接读模块静态字段（否则设置变更会让一次寻路中途换规则）。
    /// </summary>
    internal struct MoveCosts
    {
        public bool AllowWalk;
        public bool AllowJump;
        public bool AllowFall;
        public bool AllowClimb;
        public bool AllowSwim;
        public bool AllowDiagonal;
        public bool AllowBreak;
        public bool AllowWallSlide;
        public bool AllowWallJump;

        /// <summary>最多允许下落多少格（0 = 不限制，负数按 0 处理）。</summary>
        public int MaxFall;

        /// <summary>跳跃可上升的最大格数（实际能否跳上去还要用 JumpSpeed 校验）。</summary>
        public int MaxJumpUp;

        public float WalkCost;
        public float JumpCost;
        public float FallCost;
        public float ClimbCost;
        public float SwimCost;
        public float DiagonalCost;
        public float BreakCost;
        public float WallSlideCost;
        public float WallJumpCost;

        /// <summary>蹬墙跳允许上升的格数（实际仍受能量法校验）。</summary>
        public int MaxWallJumpUp;

        /// <summary>每格的额外惩罚（越大越倾向于少拐弯/走直线）。</summary>
        public float StepPenalty;

        public static MoveCosts Default => new MoveCosts
        {
            AllowWalk = true,
            AllowJump = true,
            AllowFall = true,
            AllowClimb = true,
            AllowSwim = true,
            AllowDiagonal = false,
            MaxFall = 12,
            MaxJumpUp = 2,
            WalkCost = 1f,
            JumpCost = 2.5f,
            FallCost = 0.6f,
            ClimbCost = 1.6f,
            SwimCost = 2.2f,
            DiagonalCost = 1.5f,
            AllowBreak = false,
            AllowWallSlide = true,
            AllowWallJump = true,
            BreakCost = 6f,
            WallSlideCost = 0.9f,
            WallJumpCost = 2.2f,
            MaxWallJumpUp = 2,
            StepPenalty = 0.02f,
        };
    }
}
