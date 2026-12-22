using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>边生成时探测的方向（只用于诊断计数；与 MoveKind 的语义无关：蹬墙跳记 Up，坠落记它落的那一列）。</summary>
    internal enum ProbeDir
    {
        None = -1,
        Left = 0,
        Right = 1,
        Up = 2,
        Down = 3,
    }

    /// <summary>邻格被挡住的第一条判据，枚举顺序就是 MoveSet.Probe 的判定顺序。</summary>
    internal enum BlockReason
    {
        OutOfBounds = 0,
        Solid = 1,
        NoFits = 2,
        NoFooting = 3,

        /// <summary>下落超过 MaxFall 还没落到能站住的格：不是被地形挡住，是被设置拦住。</summary>
        TooDeep = 4,

        /// <summary>自由坠落高度超过安全落高 h_safe（落地会 Ragdoll）：被物理安全闸门拦住（D6）。</summary>
        UnsafeFall = 5,

        /// <summary>岩浆格：默认禁行（AllowLava=false）时的硬闸门，不是加价。见 IPathWorld.IsLava。</summary>
        Lava = 6,
    }

    /// <summary>
    /// 一条 Break 边要挖开的格：沿同一方向连续，第 i 格 = (X + i * Dx, Y + i * Dy)。
    /// 只描述"挖哪里"，不描述"怎么挖"—— 算法层只算路，真挖是执行层的事。
    /// 它同时是**子节点的本地挖洞足迹**（D1）：节点扩展时唯一可假设"已挖开"的格就是入边这条 run 里的格。
    /// </summary>
    internal struct BreakRun
    {
        public int Count;
        public int X;
        public int Y;
        public int Dx;

        /// <summary>纵向下挖时用 -1：第 i 格 = (X, Y - i)。横挖保持 0。</summary>
        public int Dy;

        internal void CellAt(int i, out int x, out int y)
        {
            x = X + i * Dx;
            y = Y + i * Dy;
        }
    }

    /// <summary>
    /// 一次搜索里"四个方向各被哪条判据挡住"的计数。只为一件事存在：partial/failed 时回答
    /// "只走了一小段，是算路算不动、还是渲染没画出来"—— 哪条判据的计数压倒性多，瓶颈就是它。
    /// 计数单位是**探测量**（同一节点的同一方向可能探多次：跳 1 格、跳 2 格各探一次），不是节点数。
    /// </summary>
    internal sealed class BlockStats
    {
        private const int DirCount = 4;
        private const int ReasonCount = 7;

        private readonly int[] _counts = new int[DirCount * ReasonCount];

        internal void Note(ProbeDir dir, BlockReason reason)
        {
            if (dir == ProbeDir.None) return;
            _counts[(int)dir * ReasonCount + (int)reason]++;
        }

        internal int Get(ProbeDir dir, BlockReason reason)
        {
            if (dir == ProbeDir.None) return 0;
            return _counts[(int)dir * ReasonCount + (int)reason];
        }

        /// <summary>四个方向 × 七条判据压成一行：日志里一屏放得下，眼睛能横着比。</summary>
        internal string Describe()
        {
            return " blocks L[" + One(ProbeDir.Left) + "] R[" + One(ProbeDir.Right)
                 + "] U[" + One(ProbeDir.Up) + "] D[" + One(ProbeDir.Down) + "]";
        }

        private string One(ProbeDir dir)
        {
            return "solid=" + Get(dir, BlockReason.Solid)
                 + " fits=" + Get(dir, BlockReason.NoFits)
                 + " foot=" + Get(dir, BlockReason.NoFooting)
                 + " oob=" + Get(dir, BlockReason.OutOfBounds)
                 + " deep=" + Get(dir, BlockReason.TooDeep)
                 + " unsafe=" + Get(dir, BlockReason.UnsafeFall)
                 + " lava=" + Get(dir, BlockReason.Lava);
        }
    }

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

        /// <summary>这条边要挖开的格（Count = 0 表示不挖）。它成为子节点的本地足迹（D1），与 Kind 解耦（D4）。</summary>
        public BreakRun Breaks;
    }

    /// <summary>
    /// 2D 邻居表：Baritone 的 22 项 Moves 注册表在 2D 里退化成
    /// 走 / 上台阶 / 走下边缘坠落 / 攀爬 / 游泳 / 对角（PATHFINDING.md 一·1.6 第 1 点），
    /// 外加三种本游戏真实存在的移动：贴墙下滑（WallSlide）、蹬墙跳（WallJump）、挖开厚墙（Break）。
    /// 只依赖 IPathWorld，不碰 transform。
    ///
    /// **挖洞足迹是节点本地的（D1，P0 修复）**：不再有任何全局"已挖开"集合。Collect 传入当前节点
    /// 入边的 BreakRun 作为足迹 _foot，本次扩展里只有足迹里的格被当作空气；别的节点挖的洞对本节点不可见。
    /// 足迹随重松弛与父指针一起更新（AStar 负责），于是被丢弃分支的假洞再也成不了全图免费通道。
    /// 飞越判据（跳跃中间格、斜走两侧格）一律走 TryPassRaw，只认真实世界。
    /// </summary>
    internal sealed class MoveSet
    {
        /// <summary>起跳安全系数。v^2/(2g) 是理论顶点高度，离散步进与地面吸附会吃掉一点；取 0.9 留裕度。</summary>
        private const float JumpSafety = 0.9f;

        /// <summary>跨隙跳远的水平安全系数（D5）：maxGap = floor(WalkSpeed × t_air × 0.85)。</summary>
        private const float GapSafety = 0.85f;

        /// <summary>安全落高系数（D6）：h_safe = v_safe²/(2g) × 0.85。</summary>
        private const float FallSafety = 0.85f;

        /// <summary>sqrt(1/2)：把"走一条对角（√2 世界单位）"的代价换算成每世界单位的代价。</summary>
        private const float InvSqrt2 = 0.70710678f;

        /// <summary>一次 Break 边最多挖穿几格（横挖）。</summary>
        private const int MaxBreakRun = 3;

        /// <summary>一条下挖边最多连挖几格（与横挖同口径：再多就拆成两条边，父链照常串联，每段付全价）。</summary>
        private const int MaxDigDown = 3;

        private readonly IPathWorld _world;
        private readonly MoveCosts _costs;
        private readonly int _minX;
        private readonly int _maxX;
        private readonly int _minY;
        private readonly int _maxY;

        /// <summary>实际能跳上去的格数（0 = 跳不动）：由 JumpSpeed/Gravity 能量法反推，不信任 MaxJumpUp。</summary>
        private readonly int _jumpLevels;

        /// <summary>蹬墙跳能上升的格数（0 = 不规划）：近似 = _jumpLevels + 1，再被 MaxWallJumpUp 夹住。</summary>
        private readonly int _wallJumpLevels;

        /// <summary>物理允许的最大跨隙格数（D5）：min(设置 MaxJumpGap, floor(WalkSpeed×t_air×0.85))，无走速样本时 = 1。</summary>
        private readonly int _maxGap;

        /// <summary>安全自由坠落格数（D6）：floor(v_safe²/(2g)×0.85)。超过它的自由坠落边直接不发（Ragdoll 不可接受）。</summary>
        private readonly int _maxSafeFall;

        /// <summary>四方向判据计数：只有 partial/failed 的诊断日志读它，不参与任何判定。</summary>
        private readonly BlockStats _blocks = new BlockStats();

        private static readonly string[] KindNames =
        {
            "walk", "off", "jump1", "jump2", "fall", "climb", "swim", "swimup", "diag", "slide", "wjump", "break", "gap"
        };

        private readonly int[] _accepted = new int[KindNames.Length];

        /// <summary>被 Add() 不变量守卫静默丢弃的边数（非挖边落在真实实心格上）：诊断摘要用。</summary>
        private int _guardDrops;

        /// <summary>
        /// 当前正在扩展的节点的**本地挖洞足迹**（D1）：= 该节点入边 BreakRun 载荷里的格（≤3）。
        /// 每次 Collect 入口重置；本次扩展里 KindAt/FitsAt/FootingAt/StandableAt/IsBreakableAt/IsWall
        /// 只对足迹里的格给"已挖开"答案，其余一律退回真实世界。别的节点的挖洞对本节点不可见。
        /// </summary>
        private BreakRun _foot;

        private bool InFoot(int x, int y)
        {
            for (int i = 0; i < _foot.Count; i++)
            {
                int fx;
                int fy;
                _foot.CellAt(i, out fx, out fy);
                if (fx == x && fy == y) return true;
            }
            return false;
        }

        // ---- 世界判据的唯一入口：先问"本节点足迹里有没有"，再问真实世界 ----

        /// <summary>足迹里 ⇒ Air（洞里没有地形）；否则真实世界。</summary>
        private CellKind KindAt(int x, int y)
        {
            return InFoot(x, y) ? CellKind.Air : _world.KindOf(x, y);
        }

        /// <summary>足迹里 ⇒ 放得下（洞按一格宽规划，不需要蹲伏）；否则真实世界。</summary>
        private bool FitsAt(int x, int y, out bool needsCrouch)
        {
            if (InFoot(x, y))
            {
                needsCrouch = false;
                return true;
            }
            return _world.Fits(x, y, out needsCrouch);
        }

        /// <summary>
        /// 脚下是否有落脚面（D2）。足迹格（洞）的落脚 = 向下穿过足迹格后遇到**真实实心**才算踩得住，
        /// 扫描深度以足迹大小为界；禁止"下面也是洞"的悬空假落脚。非足迹格直接问真实世界。
        /// </summary>
        private bool FootingAt(int x, int y)
        {
            if (!InFoot(x, y)) return _world.HasFooting(x, y);
            int cy = y - 1;
            for (int depth = 0; depth < _foot.Count && cy >= _minY; depth++)
            {
                if (InFoot(x, cy)) { cy--; continue; }
                return _world.KindOf(x, cy) == CellKind.Solid;   // 第一个非足迹格必须真实实心
            }
            return false;
        }

        /// <summary>
        /// 岩浆在当前设置下是不是墙。**默认是**，而且是硬闸门而不是加价：
        /// 实机反馈过"寻路把岩浆当普通流体走过去/寻进岩浆"，根因是它以前只按 DangerAt 加价
        /// （WalkCost×(4−1)×1 = 3/格），在狭窄地形里"穿 3 格岩浆"比"绕 12 步"便宜得多。
        /// 走 / 跳 / 游 / 坠落 / 挖穿 / 落点 / 终点 都经过它（Probe / StandableAt / TryFall）；
        /// 只有"从上方飞过"的中间格（跨隙跳、斜走的两侧格，走 TryPassRaw）故意不吃这道闸：
        /// 跳过一格岩浆池是真实可行且该保留的动作，落点仍然受闸门约束。
        /// </summary>
        private bool LavaBlocked(int x, int y)
        {
            return !_costs.AllowLava && _world.IsLava(x, y);
        }

        /// <summary>可停留：足迹格按"脚下有真实实心"算；其余照旧（液体 / 落脚面 / 攀爬物）。</summary>
        internal bool StandableAt(int x, int y)
        {
            // 岩浆默认不算落脚点，也不当液体"可停留"：站着就灼烧。开 AllowLava 才回到液体语义。
            if (LavaBlocked(x, y)) return false;
            if (InFoot(x, y)) return FootingAt(x, y);
            CellKind kind = _world.KindOf(x, y);
            if (kind == CellKind.Liquid) return true;
            if (_world.HasFooting(x, y)) return true;
            float bottom;
            float top;
            return kind == CellKind.Climbable && _world.TryGetClimb(x, y, out bottom, out top);
        }

        /// <summary>足迹里 ⇒ 不再可挖（本节点视角已挖掉）；否则真实世界。</summary>
        private bool IsBreakableAt(int x, int y)
        {
            return !InFoot(x, y) && _world.IsBreakable(x, y);
        }

        /// <summary>把 (x,y) 四个邻格的判据原样摊开（诊断用，足迹为空 = 真实世界口径）。</summary>
        internal string DiagnoseAt(int x, int y)
        {
            _foot = default(BreakRun);
            return " at(" + x + "," + y + ")"
                 + " L" + OneCell(x - 1, y) + " R" + OneCell(x + 1, y)
                 + " U" + OneCell(x, y + 1) + " D" + OneCell(x, y - 1);
        }

        private string OneCell(int x, int y)
        {
            if (x < _minX || x > _maxX || y < _minY || y > _maxY) return "[oob]";
            bool crouch;
            bool fits = FitsAt(x, y, out crouch);
            return "[" + KindAt(x, y) + " fit=" + (fits ? 1 : 0)
                 + (crouch ? "/c" : "") + " foot=" + (FootingAt(x, y) ? 1 : 0)
                 + " brk=" + (IsBreakableAt(x, y) ? 1 : 0)
                 + " lav=" + (_world.IsLava(x, y) ? 1 : 0) + "]";
        }

        /// <summary>发边统计压成一行（只列非零项）：partial/failed 摘要用。</summary>
        internal string AcceptedDescribe()
        {
            string s = null;
            for (int i = 0; i < _accepted.Length; i++)
            {
                if (_accepted[i] == 0) continue;
                s = (s == null ? "" : s + " ") + KindNames[i] + "=" + _accepted[i];
            }
            string line = s == null ? " edges=none" : " edges[" + s + "]";
            if (_guardDrops > 0) line += " guard=" + _guardDrops;   // 被不变量守卫丢掉的真·实心落点
            return line;
        }

        /// <summary>可呼吸为 false 的液体的代价倍率（1 = 不加权，等价关闭）。</summary>
        private readonly float _suffocateWeight;

        /// <summary>危险格加价倍率（&lt;= 1 = 不规避，等价关闭；设置项在 Baritone）。</summary>
        private readonly float _dangerWeight;

        /// <summary>岩浆格单价（只在 AllowLava 打开时用得上）：SwimCost × LavaCostMult（倍率下限 1）。</summary>
        private readonly float _lavaCellCost;

        /// <summary>启发式缩放 = 已开启动作里'每世界单位的最小代价'，保证 h 是真实代价的下界。</summary>
        private readonly float _heuristicScale;

        private readonly float _hardnessWeight;
        private readonly float _healthRef;

        /// <summary>每格挖掘的最低价（硬度系数取下限 0.25）：启发式下界用。</summary>
        private readonly float _digUnitMin;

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
            _dangerWeight = costs.DangerPenalty > 1f ? costs.DangerPenalty : 1f;
            _lavaCellCost = Mathf.Max(0f, costs.SwimCost) * Mathf.Max(1f, costs.LavaCostMult);

            float v = Mathf.Max(0f, world.JumpSpeed);
            float g = Mathf.Max(0.01f, world.Gravity);

            // 跳高能量法（D5）：v²/(2g)×0.9 裕度，再被设置 MaxJumpUp 夹住。
            float reach = v * v / (2f * g) * JumpSafety;
            int physical = Mathf.FloorToInt(reach + 1e-3f);
            int cap = Mathf.Max(0, costs.MaxJumpUp);
            _jumpLevels = costs.AllowJump ? Mathf.Clamp(physical, 0, cap) : 0;

            int wallCap = Mathf.Max(0, costs.MaxWallJumpUp);
            _wallJumpLevels = costs.AllowJump && costs.AllowWallJump && _jumpLevels > 0
                ? Mathf.Clamp(_jumpLevels + 1, 0, wallCap)
                : 0;

            // 跨隙跳远物理化（D5）：t_air = 2v/g，maxGap = floor(WalkSpeed × t_air × 0.85)。
            // 无走速样本（WalkSpeed<=0）时 maxGap=1 ⇒ 禁用跨隙，绝不凭几何瞎跳（M21：与 PathTypes.WalkSpeed 契约一致）。
            // 设置滑条只作上限：有样本后 maxGap = min(滑条, 物理可达)。
            float walkSpeed = Mathf.Max(0f, world.WalkSpeed);
            float tAir = 2f * v / g;
            int physicalGap = walkSpeed > 0.01f
                ? Mathf.FloorToInt(walkSpeed * tAir * GapSafety)
                : 1;
            _maxGap = Mathf.Max(1, Mathf.Min(Mathf.Max(1, costs.MaxJumpGap), physicalGap));

            // 安全落高（D6）：v_safe = Max(2×actualJumpSpeed, 1.5×jumpSpeed) 由世界给出；h_safe = v_safe²/(2g)×0.85。
            // 取不到安全落速时（Body 还没就绪）不能把上限算成 0：那会让"cells > 0"恒真，
            // 所有自由落体与"挖穿地板坠落"边一起消失（基线此时坠落照常）。取不到就关掉这道闸。
            float vSafe = Mathf.Max(0f, world.SafeFallSpeed);
            float hSafe = vSafe * vSafe / (2f * g) * FallSafety;
            _maxSafeFall = vSafe > 0.01f ? Mathf.FloorToInt(hSafe + 1e-3f) : int.MaxValue;

            _hardnessWeight = Mathf.Clamp01(costs.HardnessWeight);
            _healthRef = Mathf.Max(1f, costs.HealthReference);
            _digUnitMin = Mathf.Max(0f, costs.BreakCost) * Mathf.Lerp(1f, 0.25f, _hardnessWeight);

            _heuristicScale = BuildHeuristicScale(costs, _wallJumpLevels);
        }

        /// <summary>每世界单位的最小移动代价（启发式必须是下界才 admissible）。</summary>
        internal float HeuristicScale { get { return _heuristicScale; } }

        internal int JumpLevels { get { return _jumpLevels; } }

        internal int WallJumpLevels { get { return _wallJumpLevels; } }

        internal BlockStats Blocks { get { return _blocks; } }

        private float BuildHeuristicScale(MoveCosts costs, int wallLevels)
        {
            float scale = float.MaxValue;
            if (costs.AllowWalk) scale = Mathf.Min(scale, costs.WalkCost);
            if (costs.AllowFall) scale = Mathf.Min(scale, costs.FallCost);
            if (costs.AllowSwim) scale = Mathf.Min(scale, costs.SwimCost);
            if (costs.AllowClimb) scale = Mathf.Min(scale, costs.ClimbCost);
            if (costs.AllowJump) scale = Mathf.Min(scale, costs.JumpCost * InvSqrt2);
            if (costs.AllowDiagonal) scale = Mathf.Min(scale, costs.DiagonalCost * InvSqrt2);
            if (costs.AllowWallSlide) scale = Mathf.Min(scale, costs.WallSlideCost);
            if (costs.AllowWallJump && costs.AllowJump && wallLevels > 0)
            {
                scale = Mathf.Min(scale, costs.WallJumpCost * InvSqrt2);
                scale = Mathf.Min(scale, costs.WalkCost / Mathf.Sqrt(1f + wallLevels * wallLevels));
            }
            if (costs.AllowBreak) scale = Mathf.Min(scale, BreakUnitCost(costs));
            // 岩浆：只有开了 AllowLava 才成边，且每格 SwimCost×倍率（≥ SwimCost，通常不进最小值）
            if (costs.AllowLava) scale = Mathf.Min(scale, costs.SwimCost * Mathf.Max(1f, costs.LavaCostMult));
            if (scale == float.MaxValue || scale < 0f) return 0f;
            return scale;
        }

        /// <summary>挖边"每世界单位"的下界：对所有实际会生成的挖边形状取 (代价 / 距离) 的最小值。</summary>
        private float BreakUnitCost(MoveCosts costs)
        {
            float breakCost = _digUnitMin;
            float penalty = Mathf.Max(0f, costs.BreakPenalty);
            float best = float.MaxValue;
            for (int broken = 1; broken <= MaxBreakRun; broken++)
                best = Mathf.Min(best, (breakCost * broken + penalty) / (broken + 1));
            for (int cells = 1; cells <= MaxDigDown; cells++)
                best = Mathf.Min(best, breakCost + penalty / cells);
            return best;
        }

        /// <summary>
        /// 把 (x,y) 的全部出边写进 into（先清空）。foot = 本节点入边的挖洞足迹（D1）：
        /// 本次扩展里只有 foot 里的格被当作已挖开，别的节点挖的洞不可见。
        /// </summary>
        internal void Collect(int x, int y, BreakRun foot, List<MoveEdge> into)
        {
            _foot = foot;
            into.Clear();

            CellKind here = KindAt(x, y);
            bool hereLiquid = here == CellKind.Liquid;

            // 本节点视角仍是 Solid（真·实心、且不在自己足迹里）：只允许继续挖与走出去（兜底语义）。
            if (here == CellKind.Solid)
            {
                if (_costs.AllowBreak && IsBreakableAt(x, y))
                {
                    AddDig(x, y, -1, 0, ProbeDir.Left, into);
                    AddDig(x, y, 1, 0, ProbeDir.Right, into);
                    AddDig(x, y, 0, -1, ProbeDir.Down, into);
                }

                if (!_costs.AllowWalk) return;
                for (int dir = -1; dir <= 1; dir += 2)
                {
                    int nx = x + dir;
                    ProbeDir side = dir < 0 ? ProbeDir.Left : ProbeDir.Right;
                    if (!Probe(nx, y, side, out bool walkCrouch)) continue;
                    if (!StandableAt(nx, y)) continue;
                    Add(into, nx, y, _costs.WalkCost, MoveKind.Walk, walkCrouch);
                }
                return;
            }

            float bottom = 0f;
            float top = 0f;
            bool hereClimb = here == CellKind.Climbable && _world.TryGetClimb(x, y, out bottom, out top);

            bool hereFooting = FootingAt(x, y);

            bool canJump = _jumpLevels > 0 && !hereLiquid && (hereClimb || hereFooting);
            bool canWallJump = _wallJumpLevels > 0 && !hereLiquid && hereFooting;

            for (int dir = -1; dir <= 1; dir += 2)
            {
                AddStep(x, y, dir, hereLiquid, into);
                // F1：横向逐格挖进岩体（Baritone 语义：挖一格站进去、每格全价、DugCount 预算封顶）。
                // AddBreak 只能穿 ≤3 格薄墙直达墙后真实落点；大块岩体没有真实落点，靠这里逐格推进。
                // 两者并存：薄墙走便宜的 AddBreak（一条边穿透），厚岩体走逐格 AddDig（每格 DigSum+BreakPenalty）。
                if (_costs.AllowBreak && !hereLiquid && (hereFooting || InFoot(x, y)))
                {
                    int wx = x + dir;
                    ProbeDir side = dir < 0 ? ProbeDir.Left : ProbeDir.Right;
                    if (IsWall(wx, y) && IsBreakableAt(wx, y)) AddDig(x, y, dir, 0, side, into);
                }
                if (canJump) AddJumpUp(x, y, dir, into);
                if (canJump && _maxGap > 1) AddJumpGap(x, y, dir, into);
                if (canWallJump && IsWall(x + dir, y)) AddWallJump(x, y, -dir, into);
            }

            if (_costs.AllowWallSlide && !hereLiquid) AddFallOrSlide(x, y, 0, false, into);

            // 向下挖穿地板：站得住才有东西可挖；自己就是足迹里的洞时也允许继续掘进。
            if (_costs.AllowBreak && !hereLiquid && (hereFooting || InFoot(x, y)))
                AddDig(x, y, 0, -1, ProbeDir.Down, into);

            if (hereClimb && _costs.AllowClimb)
            {
                AddClimb(x, y, 1, bottom, top, into);
                AddClimb(x, y, -1, bottom, top, into);
            }

            if (hereLiquid && _costs.AllowSwim)
            {
                AddSwim(x, y, 1, into);
                AddSwim(x, y, -1, into);

                int outY = y + 1;
                if (outY <= _maxY && KindAt(x, outY) != CellKind.Liquid
                    && FitsAt(x, outY, out bool outCrouch) && StandableAt(x, outY))
                    Add(into, x, outY, _costs.SwimCost * 1.5f, MoveKind.SwimUp, outCrouch);
            }

            // W1 出水跳：液体节点正上方非液体（水面格）时，可向两侧跳出水面的岸（Body::Jump 的 wasWater 门禁，
            // PATHFINDING 2.4 已证允许从水里跳出）。弧线净空/落点真实可站照 AddJumpUp 旧判据。修「岸比水面高1-2格寻不动路」。
            if (hereLiquid && _jumpLevels > 0 && y + 1 <= _maxY && KindAt(x, y + 1) != CellKind.Liquid)
            {
                AddJumpUp(x, y, -1, into);
                AddJumpUp(x, y, 1, into);
            }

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
            ProbeDir dir = dx < 0 ? ProbeDir.Left : ProbeDir.Right;
            if (!Probe(nx, y, dir, out bool crouch))
            {
                if (_costs.AllowBreak && !hereLiquid && IsWall(nx, y)) AddBreak(x, y, dx, dir, into);
                return;
            }

            CellKind kind = KindAt(nx, y);
            if (kind == CellKind.Liquid)
            {
                if (!_costs.AllowSwim) return;
                Add(into, nx, y, LiquidCost(nx, y), MoveKind.Swim, crouch);
                return;
            }

            if (StandableAt(nx, y))
            {
                if (!_costs.AllowWalk) return;
                float cost = hereLiquid ? LiquidCost(nx, y) : _costs.WalkCost;
                Add(into, nx, y, cost, hereLiquid ? MoveKind.Swim : MoveKind.Walk, crouch);
                return;
            }

            if (!_costs.AllowWalk) return;
            AddFallOrSlide(nx, y, dx, true, into);
        }

        private void AddJumpUp(int x, int y, int dx, List<MoveEdge> into)
        {
            int nx = x + dx;
            for (int up = 1; up <= _jumpLevels; up++)
            {
                int ny = y + up;

                // 弧线净空（D5/P1-2）：起跳列头顶到弧顶逐格 TryPassRaw（只认真实世界，保守）。
                // 净空随 up 单调收紧，一旦不够，更高档也不可能过 ⇒ break。
                bool clear = true;
                for (int k = 1; k <= up; k++)
                {
                    if (!TryPassRaw(x, y + k, out _)) { clear = false; break; }
                }
                if (!clear)
                {
                    _blocks.Note(ProbeDir.Up, BlockReason.NoFits);
                    break;
                }

                // 放不下/实心就跳过这一档，不能 return：2 格高的沿口恰好让 up=1 那格是墙，
                // 但 up=2 的台面是通的 —— 人是斜着越过墙角的，不是垂直穿过那一格。
                if (!Probe(nx, ny, ProbeDir.Up, out bool crouch)) continue;
                if (!StandableAt(nx, ny))
                {
                    _blocks.Note(ProbeDir.Up, BlockReason.NoFooting);
                    continue;
                }

                float cost = Mathf.Max(_costs.JumpCost * up, _costs.WalkCost);
                Add(into, nx, ny, cost, up == 1 ? MoveKind.JumpUp1 : MoveKind.JumpUp2, crouch);
            }
        }

        /// <summary>
        /// 横向跳过空隙（D5）：从站得住的格起跳，跨过 k−1 格空气落到同高对岸（k = 2.._maxGap）。
        /// _maxGap 已由物理（WalkSpeed×t_air×0.85）与设置上限取小；无走速样本时 = 1，整组禁用。
        /// 中间格按弧高逐格 TryPassRaw（格心 + 上一格，保守覆盖弧顶抬升），飞越不吃挖洞假设。
        /// </summary>
        private void AddJumpGap(int x, int y, int dx, List<MoveEdge> into)
        {
            ProbeDir dir = dx < 0 ? ProbeDir.Left : ProbeDir.Right;
            // 起跳列头顶净空：跳起会先抬升，再横移。
            if (!TryPassRaw(x, y + 1, out _))
            {
                _blocks.Note(dir, BlockReason.NoFits);
                return;
            }
            for (int k = 2; k <= _maxGap; k++)
            {
                bool blocked = false;
                for (int i = 1; i < k; i++)
                {
                    int gx = x + dx * i;
                    if (gx < _minX || gx > _maxX)
                    {
                        _blocks.Note(dir, BlockReason.OutOfBounds);
                        return;
                    }
                    if (!TryPassRaw(gx, y, out _) || !TryPassRaw(gx, y + 1, out _))
                    {
                        blocked = true;
                        break;
                    }
                }
                if (blocked) return;

                int nx = x + dx * k;
                if (!Probe(nx, y, dir, out bool crouch)) continue;
                if (!StandableAt(nx, y)) continue;
                Add(into, nx, y, _costs.JumpCost + _costs.WalkCost * k, MoveKind.JumpGap, crouch);
            }
        }

        private void AddClimb(int x, int y, int dy, float bottomY, float topY, List<MoveEdge> into)
        {
            int ny = y + dy;
            if (ny < _minY || ny > _maxY) return;
            if (!FitsAt(x, ny, out bool crouch)) return;
            if (LavaBlocked(x, ny)) return;   // 挂在岩浆里攀爬 = 边爬边烧，不给

            float cellCenterY = _world.CellCenter(x, ny).y;
            if (cellCenterY < bottomY - 0.5f || cellCenterY > topY + 0.5f) return;

            Add(into, x, ny, _costs.ClimbCost, MoveKind.Climb, crouch);
        }

        private void AddSwim(int x, int y, int dy, List<MoveEdge> into)
        {
            int ny = y + dy;
            if (ny < _minY || ny > _maxY) return;
            if (!FitsAt(x, ny, out bool crouch)) return;
            if (LavaBlocked(x, ny)) return;   // 岩浆里不上下"游"：默认连池子里挪一步都不给
            if (KindAt(x, ny) != CellKind.Liquid) return;
            Add(into, x, ny, LiquidCost(x, ny), dy > 0 ? MoveKind.SwimUp : MoveKind.Swim, crouch);
        }

        private void AddDiagonal(int x, int y, int dx, int dy, List<MoveEdge> into)
        {
            if (!TryPassRaw(x + dx, y, out _)) return;
            if (!TryPassRaw(x, y + dy, out _)) return;

            int nx = x + dx;
            int ny = y + dy;
            if (!TryPass(nx, ny, out bool crouch)) return;
            if (!StandableAt(nx, ny)) return;

            Add(into, nx, ny, _costs.DiagonalCost, MoveKind.Diagonal, crouch);
        }

        /// <summary>蹬墙跳：贴着一侧的墙起跳，人往反方向蹬出去，多上升 1 格（近似，见 _wallJumpLevels）。</summary>
        private void AddWallJump(int x, int y, int dx, List<MoveEdge> into)
        {
            for (int up = 1; up <= _wallJumpLevels; up++)
            {
                int nx = x + dx;
                int ny = y + up;
                if (!Probe(nx, ny, ProbeDir.Up, out bool crouch)) continue;
                if (!StandableAt(nx, ny))
                {
                    _blocks.Note(ProbeDir.Up, BlockReason.NoFooting);
                    continue;
                }
                Add(into, nx, ny, Mathf.Max(_costs.WallJumpCost * up, _costs.WalkCost), MoveKind.WallJump, crouch);
            }
        }

        /// <summary>
        /// 从 (sx, fromY) 往下落到落地格：整段贴墙就贴墙下滑（D6），否则自由落体。
        /// 自由落体受安全落高 _maxSafeFall 硬限（超过会 Ragdoll）；贴墙下滑是受控下降，不受落高限。
        /// AllowFall 只管自由落体，AllowWallSlide 独立管下滑。
        /// </summary>
        private void AddFallOrSlide(int sx, int fromY, int dx, bool withWalk, List<MoveEdge> into)
        {
            ProbeDir dir = dx < 0 ? ProbeDir.Left : (dx > 0 ? ProbeDir.Right : ProbeDir.Down);
            if (!TryFall(sx, fromY, dir, out int landingY, out int cells, out bool landingCrouch,
                out int lavaCells)) return;

            bool slide = _costs.AllowWallSlide && WallAlongFull(sx, fromY, landingY);
            if (!slide && !_costs.AllowFall) return;

            // 超过安全落高的坠落不丢边，改成加价：基线根本没有这道闸，直接剪会把深洞/竖井变成"无路径"。
            // 想更保守就把安全落高系数调低，而不是让地形凭空消失。
            float unsafeExtra = 0f;
            if (!slide && cells > _maxSafeFall)
            {
                _blocks.Note(dir, BlockReason.UnsafeFall);
                unsafeExtra = _costs.FallCost * 3f * (cells - _maxSafeFall);
            }

            float cost = slide ? _costs.WallSlideCost * cells : _costs.FallCost * cells + unsafeExtra;
            if (lavaCells > 0) cost += _lavaCellCost * lavaCells;   // 穿过岩浆的坠落：按格重罚（只在 AllowLava 时发生）
            if (withWalk) cost += _costs.WalkCost;
            Add(into, sx, landingY, cost, slide ? MoveKind.WallSlide : MoveKind.Fall, landingCrouch);
        }

        /// <summary>
        /// 挖开厚墙穿过去：沿同一方向扫描，连续最多 MaxBreakRun 个可挖实心块之后的第一格必须能站住。
        /// 代价 = DigSum + BreakPenalty。被挖格写进 MoveEdge.Breaks（成为子节点足迹），不登记任何全局集合（D1）。
        /// </summary>
        private void AddBreak(int x, int y, int dx, ProbeDir dir, List<MoveEdge> into)
        {
            int broken = 0;
            for (int i = 1; i <= MaxBreakRun + 1; i++)
            {
                int nx = x + dx * i;
                if (nx < _minX || nx > _maxX)
                {
                    _blocks.Note(dir, BlockReason.OutOfBounds);
                    return;
                }

                if (KindAt(nx, y) == CellKind.Solid)
                {
                    if (i > MaxBreakRun || !IsBreakableAt(nx, y))
                    {
                        _blocks.Note(dir, BlockReason.Solid);
                        return;
                    }
                    broken = i;
                    continue;
                }

                if (broken == 0) return;
                if (!Probe(nx, y, dir, out bool crouch)) return;
                if (!StandableAt(nx, y))
                {
                    _blocks.Note(dir, BlockReason.NoFooting);
                    return;
                }

                Add(into, nx, y, DigSum(x, y, dx, 0, broken) + _costs.BreakPenalty, MoveKind.Break, crouch,
                    new BreakRun { Count = broken, X = x + dx, Y = y, Dx = dx });
                return;
            }
        }

        /// <summary>挖掉一格的实际单价：耐久越高越贵（夹在 0.25~20 倍之间）。</summary>
        private float DigUnit(int x, int y)
        {
            float baseCost = Mathf.Max(0f, _costs.BreakCost);
            if (_hardnessWeight <= 0f) return baseCost;
            float health = _world.BlockHealth(x, y);
            float factor = Mathf.Clamp(health / _healthRef, 0.25f, 20f);
            return baseCost * Mathf.Lerp(1f, factor, _hardnessWeight);
        }

        /// <summary>一条挖边要挖的几格总价：从 (x,y) 起沿 (dx,dy) 逐格累加。</summary>
        private float DigSum(int x, int y, int dx, int dy, int count)
        {
            float sum = 0f;
            for (int i = 1; i <= count; i++) sum += DigUnit(x + dx * i, y + dy * i);
            return sum;
        }

        /// <summary>该格是不是实心地形（足迹 aware）。越界不算墙。</summary>
        private bool IsWall(int x, int y)
        {
            if (x < _minX || x > _maxX || y < _minY || y > _maxY) return false;
            return KindAt(x, y) == CellKind.Solid;
        }

        /// <summary>
        /// 这一列下落途中是否有面可以贴：任一段贴墙即可（回归 12-01 基线口径）。
        /// 曾经收紧成"整段每格都要贴墙"，结果最常见的下法——台沿外侧一格是墙、下面全空——
        /// 从贴墙下滑退化成自由落体，再被落高闸门剪掉，这类下降就彻底没有边了。
        /// </summary>
        private bool WallAlongFull(int sx, int fromY, int toY)
        {
            for (int lvl = toY; lvl < fromY; lvl++)
            {
                if (IsWall(sx - 1, lvl) || IsWall(sx + 1, lvl)) return true;
            }
            return false;
        }

        /// <summary>判定一个邻格能不能通过，并把"被哪条判据挡住"记进计数（dir == None 时只判不记）。</summary>
        private bool Probe(int x, int y, ProbeDir dir, out bool needsCrouch)
        {
            needsCrouch = false;
            if (x < _minX || x > _maxX || y < _minY || y > _maxY)
            {
                _blocks.Note(dir, BlockReason.OutOfBounds);
                return false;
            }
            // 岩浆硬闸门（见 LavaBlocked）。放在 Solid 之前：炽热方块（36/39）既是 Solid 也是岩浆，
            // 报 lava 比报 solid 更能说明"为什么这里走不了"。
            if (LavaBlocked(x, y))
            {
                _blocks.Note(dir, BlockReason.Lava);
                return false;
            }
            if (KindAt(x, y) == CellKind.Solid)
            {
                _blocks.Note(dir, BlockReason.Solid);
                return false;
            }
            if (!FitsAt(x, y, out needsCrouch))
            {
                _blocks.Note(dir, BlockReason.NoFits);
                return false;
            }
            return true;
        }

        /// <summary>
        /// 沿一个轴向挖穿连续的实心可破坏块：一条边最多 MaxDigDown 格，落点是最深那格（或挖穿地板后的坠落落点）。
        /// 被挖格写进 MoveEdge.Breaks（成为子节点足迹，D1），不登记任何全局集合。
        /// 洞底继续下挖每段付全价（DigSum + BreakPenalty），竖井总深受搜索层 DugCount 预算硬限（D3）。
        /// </summary>
        private void AddDig(int x, int y, int dx, int dy, ProbeDir dir, List<MoveEdge> into)
        {
            for (int k = 1; k <= MaxDigDown; k++)
            {
                int nx = x + dx * k;
                int ny = y + dy * k;
                if (nx < _minX || nx > _maxX || ny < _minY || ny > _maxY)
                {
                    _blocks.Note(dir, BlockReason.OutOfBounds);
                    return;
                }

                if (KindAt(nx, ny) != CellKind.Solid || !IsBreakableAt(nx, ny))
                {
                    if (k == 1) _blocks.Note(dir, BlockReason.Solid);
                    return;
                }

                if (dy < 0 && ny - 1 >= _minY && KindAt(nx, ny - 1) != CellKind.Solid)
                {
                    // 挖穿地板下面是空的：挖一格就掉进下层空洞。坠落段同样受安全落高/贴墙判据约束（D6）。
                    if (TryFall(nx, ny, ProbeDir.Down, out int landingY, out int fallCells, out bool fallCrouch,
                            out int fallLavaCells))
                    {
                        // 挖穿地板之后的坠落是挖掘的必然结果，不受 AllowFall 约束（关掉"允许下落"
                        // 不该连"钻透地板进下层洞"一起禁用）；超安全落高同样只加价不丢边。
                        bool fallSlide = _costs.AllowWallSlide && WallAlongFull(nx, ny, landingY);
                        float fallExtra = 0f;
                        if (!fallSlide && fallCells > _maxSafeFall)
                            fallExtra = _costs.FallCost * 3f * (fallCells - _maxSafeFall);
                        if (Probe(nx, landingY, ProbeDir.Down, out bool landCrouch))
                        {
                            BreakRun run = new BreakRun { Count = k, X = x + dx, Y = y + dy, Dx = dx, Dy = dy };
                            Add(into, nx, landingY,
                                DigSum(x, y, dx, dy, k) + _costs.BreakPenalty + _costs.FallCost * fallCells + fallExtra
                                    + _lavaCellCost * fallLavaCells,
                                MoveKind.Break, fallCrouch || landCrouch, run);
                            return;
                        }
                    }
                    continue;
                }
                if (dy < 0 && ny - 1 < _minY) return;

                BreakRun hole = new BreakRun { Count = k, X = x + dx, Y = y + dy, Dx = dx, Dy = dy };
                Add(into, nx, ny, DigSum(x, y, dx, dy, k) + _costs.BreakPenalty, MoveKind.Break, false, hole);
                return;
            }
        }

        /// <summary>该格能不能放得下碰撞箱（真实世界口径，足迹为空）：供 AStar 复核终点/起点用，不计数。</summary>
        internal bool TryPass(int x, int y, out bool needsCrouch)
        {
            return TryPass(x, y, default(BreakRun), out needsCrouch);
        }

        /// <summary>带本节点足迹的复核（AStar.IsGoalNode 用）：足迹里的格按已挖开判。</summary>
        internal bool TryPass(int x, int y, BreakRun foot, out bool needsCrouch)
        {
            _foot = foot;
            return Probe(x, y, ProbeDir.None, out needsCrouch);
        }

        /// <summary>
        /// 只给"从这一格飞过去"的判据用（横向跳空隙的中间格、斜走的两个正交格、跳跃弧线净空）：
        /// **不看**挖洞假设，一律按真实世界。飞越吃假设会让跳跃以廉价穿墙且不列被挖格（P0 类缺陷）。
        /// 也**不看**岩浆闸门：飞越岩浆（连跳带过）是允许的，落点由 Probe/StandableAt 把关。
        /// </summary>
        private bool TryPassRaw(int x, int y, out bool needsCrouch)
        {
            needsCrouch = false;
            if (x < _minX || x > _maxX || y < _minY || y > _maxY) return false;
            if (_world.KindOf(x, y) == CellKind.Solid) return false;
            return _world.Fits(x, y, out needsCrouch);
        }

        /// <summary>可停留（真实世界口径，足迹为空）：供 AStar 复核终点/起点用。</summary>
        internal bool Standable(int x, int y)
        {
            return Standable(x, y, default(BreakRun));
        }

        /// <summary>带本节点足迹的可停留复核（AStar.IsGoalNode 用）。</summary>
        internal bool Standable(int x, int y, BreakRun foot)
        {
            _foot = foot;
            return StandableAt(x, y);
        }

        /// <summary>
        /// 从 (sx, sy) 这一格往下落，直到第一个能站住的格子；按格数返回路程。失败原因记进 dir 方向的计数。
        /// lavaCells = 途中穿过的岩浆格数（默认禁行时根本不会大于 0，见 AllowLava）。
        /// </summary>
        private bool TryFall(int sx, int sy, ProbeDir dir, out int landingY, out int cells, out bool needsCrouch,
            out int lavaCells)
        {
            landingY = sy;
            cells = 0;
            needsCrouch = false;
            lavaCells = 0;
            bool unlimited = _costs.MaxFall <= 0;

            while (true)
            {
                int ny = landingY - 1;
                if (ny < _minY)
                {
                    if (cells > 0) _blocks.Note(dir, BlockReason.OutOfBounds);
                    return false;
                }
                // 岩浆：默认当墙——不是"沉到池底"。允许穿越时按格记进 lavaCells，由调用方加罚。
                if (_world.IsLava(sx, ny))
                {
                    if (!_costs.AllowLava)
                    {
                        _blocks.Note(dir, BlockReason.Lava);
                        return false;
                    }
                    lavaCells++;
                }
                if (!FitsAt(sx, ny, out bool crouch))
                {
                    if (cells > 0) _blocks.Note(dir, BlockReason.NoFits);
                    return false;
                }

                landingY = ny;
                needsCrouch = crouch;
                cells++;
                if (!unlimited && cells > _costs.MaxFall)
                {
                    _blocks.Note(dir, BlockReason.TooDeep);
                    return false;
                }
                if (StandableAt(sx, landingY)) return true;
            }
        }

        /// <summary>液体计费：岩浆按 LavaCostMult 重罚（只在 AllowLava 时才会走到），其余默认 SwimCost。</summary>
        private float LiquidCost(int x, int y)
        {
            if (_world.IsLava(x, y)) return _lavaCellCost;
            if (_suffocateWeight <= 1f) return _costs.SwimCost;
            bool breathable;
            if (!_world.TryGetLiquid(x, y, out breathable) || breathable) return _costs.SwimCost;
            return _costs.SwimCost * _suffocateWeight;
        }

        private void Add(List<MoveEdge> into, int x, int y, float cost, MoveKind kind, bool needsCrouch)
        {
            Add(into, x, y, cost, kind, needsCrouch, new BreakRun());
        }

        /// <summary>W3：该液体格低于水面几格（水面 = 正上方非液体的液体格，深度0）。按列向上数连续液体格。</summary>
        private int DepthBelowSurface(int x, int y)
        {
            int d = 0;
            for (int yy = y + 1; yy <= _maxY && _world.KindOf(x, yy) == CellKind.Liquid; yy++) d++;
            return d;
        }

        /// <summary>W2：真实世界该格是否液体（供 AStar 计连续水下格数；足迹格已挖开按非液体）。</summary>
        internal bool LiquidCell(int x, int y)
        {
            return _world.KindOf(x, y) == CellKind.Liquid;
        }

        /// <summary>进入 (x,y) 的危险加价：WalkCost × (倍率 − 1) × 危险分。只加不减 ⇒ 启发式仍是下界。</summary>
        private float DangerSurcharge(int x, int y)
        {
            if (_dangerWeight <= 1f) return 0f;
            float danger = _world.DangerAt(x, y);
            if (danger <= 0f) return 0f;
            if (danger > 1f) danger = 1f;
            return _costs.WalkCost * (_dangerWeight - 1f) * danger;
        }

        private void Add(List<MoveEdge> into, int x, int y, float cost, MoveKind kind, bool needsCrouch, BreakRun breaks)
        {
            // 不变量守卫（D1/P0 永久闸门）：非挖边只能落在**真实世界**可通行格（非实心）。
            // 真实实心格只能由自带 BreakRun 的挖边进入 ⇒ 路径上每个真实实心格必在 BreakCells 里，
            // 与启发式权重/重松弛无关。杜绝"父节点足迹里的实心格被子节点以走路价免费踏入、父指针换边后漏报挖格"。
            CellKind cellKind = _world.KindOf(x, y);   // M16：一次 KindOf 结果两处复用（原先调两次）
            if (breaks.Count == 0 && cellKind == CellKind.Solid)
            {
                // 静默丢边会让诊断日志显示"四方向 0 阻塞"而路径其实消失了：记一次账再丢。
                _guardDrops++;
                return;
            }

            // W3 深度附加费：液体边代价 += SwimCost × 0.15 × 该格低于水面格数 ⇒ 沉底天然贵于水面横穿，绕路优先。
            if (cellKind == CellKind.Liquid)
                cost += _costs.SwimCost * 0.15f * DepthBelowSurface(x, y);

            float total = cost + _costs.StepPenalty + DangerSurcharge(x, y);
            if (total < 0f) total = 0f;
            _accepted[(int)kind]++;
            into.Add(new MoveEdge
            {
                X = x, Y = y, Cost = total, Kind = kind, NeedsCrouch = needsCrouch, Breaks = breaks
            });
        }
    }
}
