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
    }

    /// <summary>
    /// 一条 Break 边要挖开的格：沿同一方向连续，第 i 格 = (X + i * Dx, Y)。
    /// 只描述"挖哪里"，不描述"怎么挖"—— 算法层只算路，真挖是执行层的事。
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
        private const int ReasonCount = 5;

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

        /// <summary>四个方向 × 五条判据压成一行：日志里一屏放得下，眼睛能横着比。</summary>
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
                 + " deep=" + Get(dir, BlockReason.TooDeep);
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

        /// <summary>Kind == Break 时要挖开的格（Count = 0 表示这条边不挖任何东西）。</summary>
        public BreakRun Breaks;
    }

    /// <summary>
    /// 2D 邻居表：Baritone 的 22 项 Moves 注册表在 2D 里退化成
    /// 走 / 上台阶 / 走下边缘坠落 / 攀爬 / 游泳 / 对角（PATHFINDING.md 一·1.6 第 1 点），
    /// 外加三种本游戏真实存在的移动：贴墙下滑（WallSlide）、蹬墙跳（WallJump）、挖开厚墙（Break）。
    /// 只依赖 IPathWorld，不碰 transform —— 所有'能不能'都由 world 的判据回答，
    /// 这样物理口径变了只改 GamePathWorld，算法层不动。
    /// 三种新移动的共同前提：判据全在这里，代价全走 MoveCosts，开关关掉就等于不存在。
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

        /// <summary>
        /// 一次 Break 边最多挖穿几格。3 是经验上限：1 格厚墙很常见，2~3 格是挨着的外墙，
        /// 再厚就不如绕路（每格的 BreakCost 本来就已经很贵，条数再放开只会让 A* 在墙里乱钻）。
        /// </summary>
        private const int MaxBreakRun = 3;

        /// <summary>一条下挖边最多连挖几格（与横挖同口径：再多就拆成两条边，父链照常串联）。</summary>
        private const int MaxDigDown = 3;

        private readonly IPathWorld _world;
        private readonly MoveCosts _costs;
        private readonly int _minX;
        private readonly int _maxX;
        private readonly int _minY;
        private readonly int _maxY;

        /// <summary>实际能跳上去的格数（0 = 跳不动）：由 JumpSpeed/Gravity 反推，不信任 MaxJumpUp。</summary>
        private readonly int _jumpLevels;

        /// <summary>蹬墙跳能上升的格数（0 = 不规划）：近似值 = _jumpLevels + 1，再被 MaxWallJumpUp 夹住。</summary>
        private readonly int _wallJumpLevels;

        /// <summary>四方向判据计数：只有 partial/failed 的诊断日志读它，不参与任何判定。</summary>
        private readonly BlockStats _blocks = new BlockStats();

        // 实际发出去多少条边、各是什么类型：只有 partial/failed 时用来回答"是生成不到边，还是地形到头了"。
        // 与 BlockStats（被拒的探测量）互为对照：这里全 0 说明一条边都没生成，那里计数多说明全被筛掉。
        private static readonly string[] KindNames =
        {
            "walk", "off", "jump1", "jump2", "fall", "climb", "swim", "swimup", "diag", "slide", "wjump", "break", "gap"
        };

        private readonly int[] _accepted = new int[KindNames.Length];

        /// <summary>
        /// 本次搜索"假设已挖开"的格（键 = (x &lt;&lt; 32) | y，与 GamePathWorld.Key 同法）。
        /// 登记点只有 AddDig：它挖出来的格就是**玩家要站进去的洞**（洞底 / 挖穿地板的那一格），
        /// 登记后这些格对本次搜索等价于空气 —— 否则洞底节点在缓存里仍是 Solid，永远回不到走路/坠落
        /// （"盾构机"的根因）。此后所有世界访问先查这里（见 KindAt / FitsAt / StandableAt / FootingAt /
        /// IsBreakableAt / IsWall / TryFall）。
        ///
        /// 为什么 AddBreak 不登记它横穿的那几格（与"登记每一格"的字面要求不同，这里是实测的取舍）：
        /// AddBreak 的落点在墙**后面**，被挖格只是穿过、不会站进去；一旦把它们当空气，同一个节点的
        /// 后续 AddJumpUp / AddJumpGap（以及别的节点）就会以跳跃的代价穿墙而过，而那条边不列出任何被挖格
        /// ⇒ 路径上没有洞、橙框不画、执行时直接撞墙。harness S4（2 格厚墙 y3..7，MaxJumpGap=3）改前实测：
        /// 选出 (5,3)→(8,3) 的 gap 跳跃、BreakCells 为空、代价 12.7；不登记后恢复成 Break 边 + 2 个橙框。
        /// 飞到一半的判据（跳跃中间格、斜走两侧格）另走 TryPassRaw，连"已挖开"也不认。
        ///
        /// 这是**搜索假设，不是真的改世界**：登记不动任何方块，未命中就退回 IPathWorld 的答案。
        /// 近似及其后果：登记跨分支共享（不做"按路径回溯撤销"）。A* 只有一次搜索、节点只按代价比较，
        /// 于是"别的分支挖开的洞"在本分支也算洞 ⇒ 可能规划出一条其实要重挖那一格的捷径（代价少算一格、
        /// BreakCells 也少报一格）。兜底：每挖一格都要付 BreakCost × 格数 + 每条挖边一次的 BreakPenalty，
        /// 重挖不会变便宜；结果层还有 PathService.MaxDigCells 按真实 BreakCells 复核。
        /// </summary>
        private readonly HashSet<long> _dug = new HashSet<long>();

        private static long Key(int x, int y)
        {
            return ((long)x << 32) | (long)(uint)y;
        }

        private bool IsDug(int x, int y)
        {
            return _dug.Contains(Key(x, y));
        }

        /// <summary>登记一条挖边要挖开的格（只登记，不动世界）。</summary>
        private void NoteDug(BreakRun run)
        {
            for (int i = 0; i < run.Count; i++)
            {
                int x;
                int y;
                run.CellAt(i, out x, out y);
                _dug.Add(Key(x, y));
            }
        }

        // ---- 世界判据的唯一入口：先问"本次搜索挖开过没有"，再问世界 ----
        // Probe / AddStep / AddFallOrSlide / AddJumpUp / AddJumpGap / AddDig / AddBreak / AddClimb /
        // AddSwim / AddDiagonal / Standable / TryFall 全部走这里。漏掉一处，就会留下
        // "洞底节点按实心判死"的分支，挖掘又变成只能往下钻的单行道。

        /// <summary>已挖开 ⇒ Air（洞里没有地形，也就没有液体/攀爬物）。</summary>
        private CellKind KindAt(int x, int y)
        {
            return IsDug(x, y) ? CellKind.Air : _world.KindOf(x, y);
        }

        /// <summary>已挖开 ⇒ 放得下（洞按一格宽规划，不需要蹲伏）。</summary>
        private bool FitsAt(int x, int y, out bool needsCrouch)
        {
            if (IsDug(x, y))
            {
                needsCrouch = false;
                return true;
            }
            return _world.Fits(x, y, out needsCrouch);
        }

        /// <summary>
        /// 脚下是否有落脚面。已挖开 ⇒ y−1 是实心或也已挖开就算踩得住。
        /// 后半句同样是假设：连续挖穿的两格之间实际会掉下去，把"下面也是洞"算成有落脚，
        /// 是为了让一条竖直挖穿链不会在第 3 格被自己判死（验收 c）。
        /// </summary>
        private bool FootingAt(int x, int y)
        {
            if (!IsDug(x, y)) return _world.HasFooting(x, y);
            return KindAt(x, y - 1) == CellKind.Solid || IsDug(x, y - 1);
        }

        /// <summary>可停留：已挖开按"脚下有东西"算；其余照旧（液体 / 落脚面 / 攀爬物）。</summary>
        internal bool StandableAt(int x, int y)
        {
            if (IsDug(x, y)) return FootingAt(x, y);
            CellKind kind = _world.KindOf(x, y);
            if (kind == CellKind.Liquid) return true;
            if (_world.HasFooting(x, y)) return true;
            float bottom;
            float top;
            return kind == CellKind.Climbable && _world.TryGetClimb(x, y, out bottom, out top);
        }

        /// <summary>已挖开 ⇒ 不再可挖（已经挖掉了；再算一次只会让 A* 在原地反复生成同一条边）。</summary>
        private bool IsBreakableAt(int x, int y)
        {
            return !IsDug(x, y) && _world.IsBreakable(x, y);
        }

        /// <summary>
        /// 把 (x,y) 四个邻格的判据原样摊开（kind / fits / crouch / footing / breakable）：
        /// 摘要只告诉我们"哪条判据拦住了"，这一行告诉我们"那一格到底是什么"。
        /// </summary>
        internal string DiagnoseAt(int x, int y)
        {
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
                 + " brk=" + (IsBreakableAt(x, y) ? 1 : 0) + "]";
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
            return s == null ? " edges=none" : " edges[" + s + "]";
        }

        /// <summary>可呼吸为 false 的液体的代价倍率（1 = 不加权，等价关闭）。</summary>
        private readonly float _suffocateWeight;

        /// <summary>危险格加价倍率（&lt;= 1 = 不规避，等价关闭；设置项在 Baritone）。</summary>
        private readonly float _dangerWeight;

        /// <summary>启发式缩放 = 已开启动作里'每世界单位的最小代价'，保证 h 是真实代价的下界。</summary>
        private readonly float _heuristicScale;

        /// <summary>硬度权重（0 = 所有方块同价）与耐久基准：挖掘单价 = BreakCost × Lerp(1, health/基准, 权重)。</summary>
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

            // 跳高必须用能量法算：本游戏的跳跃速度是变量（断腿/负重/口渴都改它，PATHFINDING 2.4），
            // 而 MoveCosts.MaxJumpUp 只是'允许的意愿上限'。两者取小才是真的能跳上去的格数。
            float v = Mathf.Max(0f, world.JumpSpeed);
            float g = Mathf.Max(0.01f, world.Gravity);
            float reach = v * v / (2f * g) * JumpSafety;
            int physical = Mathf.FloorToInt(reach + 1e-3f);
            int cap = Mathf.Max(0, costs.MaxJumpUp);
            _jumpLevels = costs.AllowJump ? Mathf.Clamp(physical, 0, cap) : 0;

            // 蹬墙跳 = "比普通跳多上升 1 格"。这个 +1 是**近似**，不是实测：Body::Jump 里蹬墙跳写的竖直速度
            // 与普通跳相同（IL_0435-0456: velocity = (away.x * actualJumpSpeed, actualJumpSpeed * mult)），
            // 真正能"更高"是因为可以连续蹬墙 —— 每次起跳都把 v.y 重新拉满，所以一列里净上升可以远超单跳。
            // 这里只保守地多给 1 格；调用方把 AllowWallJump 关掉就完全回到普通跳。
            // 前提照旧：允许跳、且真的跳得动（_jumpLevels > 0），否则"多 1 格"就成了凭空的梯子。
            int wallCap = Mathf.Max(0, costs.MaxWallJumpUp);
            _wallJumpLevels = costs.AllowJump && costs.AllowWallJump && _jumpLevels > 0
                ? Mathf.Clamp(_jumpLevels + 1, 0, wallCap)
                : 0;

            _hardnessWeight = Mathf.Clamp01(costs.HardnessWeight);
            _healthRef = Mathf.Max(1f, costs.HealthReference);
            _digUnitMin = Mathf.Max(0f, costs.BreakCost) * Mathf.Lerp(1f, 0.25f, _hardnessWeight);

            _heuristicScale = BuildHeuristicScale(costs, _wallJumpLevels);
        }

        /// <summary>每世界单位的最小移动代价（见 PATHFINDING 一·1.4：启发式必须是下界才 admissible）。</summary>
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
            // 跳一格同时水平挪一格 ≈ √2 世界单位，代价 max(跳,走)：按每单位折算才是下界
            if (costs.AllowJump) scale = Mathf.Min(scale, costs.JumpCost * InvSqrt2);
            if (costs.AllowDiagonal) scale = Mathf.Min(scale, costs.DiagonalCost * InvSqrt2);
            // 贴墙下滑每格走 1 个世界单位，每单位的代价就是 WallSlideCost
            if (costs.AllowWallSlide) scale = Mathf.Min(scale, costs.WallSlideCost);
            // 蹬墙跳：代价 max(WallJumpCost*up, WalkCost)、距离 √(1+up²)，两种主导情形各取一个下界再取小
            // （up 只到 wallLevels，WalkCost 主导时最松的一档是 up 最大的那一格，不按它折算就会高估）
            if (costs.AllowWallJump && costs.AllowJump && wallLevels > 0)
            {
                scale = Mathf.Min(scale, costs.WallJumpCost * InvSqrt2);
                scale = Mathf.Min(scale, costs.WalkCost / Mathf.Sqrt(1f + wallLevels * wallLevels));
            }
            // 挖开：横挖 broken 格付 BreakCost*broken + BreakPenalty（距离 broken+1），
            // 下挖 k 格付 BreakCost*k + BreakPenalty（距离 k）。固定惩罚让"哪种形状最便宜"随参数换边，
            // 所以按每条实际形状逐条折算再取最小 —— 这才是真正的下界（旧式 *0.5 在 BreakPenalty 很大时会高估）。
            if (costs.AllowBreak) scale = Mathf.Min(scale, BreakUnitCost(costs));
            // 全关（scale 始终是初值）：启发式恒 0，退化成 Dijkstra —— 此时本来也没有可走的边
            if (scale == float.MaxValue || scale < 0f) return 0f;
            return scale;
        }

        /// <summary>
        /// 挖边"每世界单位"的下界：对所有实际会生成的挖边形状取 (代价 / 距离) 的最小值。
        /// 形状只有两种（见 AddBreak / AddDig），它们的距离口径不同，必须分开折算。
        /// </summary>
        private float BreakUnitCost(MoveCosts costs)
        {
            float breakCost = _digUnitMin;   // 最软的那一档方块：任何一格都不会比它更便宜
            float penalty = Mathf.Max(0f, costs.BreakPenalty);
            float best = float.MaxValue;
            for (int broken = 1; broken <= MaxBreakRun; broken++)
                best = Mathf.Min(best, (breakCost * broken + penalty) / (broken + 1));
            for (int cells = 1; cells <= MaxDigDown; cells++)
                best = Mathf.Min(best, breakCost + penalty / cells);
            return best;
        }

        /// <summary>把 (x,y) 的全部出边写进 into（先清空）。返回前不清 into 之外的状态。</summary>
        internal void Collect(int x, int y, List<MoveEdge> into)
        {
            into.Clear();

            CellKind here = KindAt(x, y);
            bool hereLiquid = here == CellKind.Liquid;

            // KindAt 已经把"本次搜索挖开的格"折成 Air，所以还能走到这里的 Solid 节点只剩一种：
            // 真·实心、且本次搜索没挖过它（下挖边挖开后的洞底会登记进 _dug，正常搜索不会产生这种节点）。
            // 兜底语义照旧：缓存里它是实心，Fits/Footing/液体都会给出错误答案，只允许继续挖与走出去。
            if (here == CellKind.Solid)
            {
                if (_costs.AllowBreak && IsBreakableAt(x, y))
                {
                    AddDig(x, y, -1, 0, ProbeDir.Left, into);
                    AddDig(x, y, 1, 0, ProbeDir.Right, into);
                    AddDig(x, y, 0, -1, ProbeDir.Down, into);
                }

                // 兜底分支走到洞口还要能走出去：只接受真能站住的邻格。没有这一段，这种节点
                // 一旦侧面就是空气（KindAt != Solid，挖不动）就成了死胡同，整条搜索在这里断掉。
                // 但这仍是"走路"：AllowWalk 关掉时必须一起关，否则挖开的隧道里会出现一条恒定
                // WalkCost 的廉价边 —— 它既逃过了走路开关，也会让启发式下界（按已启用动作取最小）高估。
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

            // 起跳门禁：水里不能起跳（MovementParkour.java:101-103），离地/悬空也不行
            bool canJump = _jumpLevels > 0 && !hereLiquid && (hereClimb || hereFooting);
            // 蹬墙跳额外要求"有落脚面"（贴墙悬空时蹬不出去，只能往下滑）
            bool canWallJump = _wallJumpLevels > 0 && !hereLiquid && hereFooting;

            for (int dir = -1; dir <= 1; dir += 2)
            {
                AddStep(x, y, dir, hereLiquid, into);
                if (canJump) AddJumpUp(x, y, dir, into);
                // 横向跳空隙：只有站得住才起跳（canJump 已含这个门禁），能跨几格由设置决定
                if (canJump && _costs.MaxJumpGap > 1) AddJumpGap(x, y, dir, into);
                // x+dir 是墙（贴墙）时，人往**反方向**蹬出去：Body::Jump IL_034c-0360 先取 Vector2.left，
                // canWalljumpLeft 成立才换成 Vector2.right —— 也就是蹬离墙的那一侧。
                if (canWallJump && IsWall(x + dir, y)) AddWallJump(x, y, -dir, into);
            }

            // 贴墙下滑：顺着自己这一列往下，不横移。站立格的正下方就是地板（HasFooting 的探针只到格底），
            // 所以这条判据从站立格出发一定落空；真正生效的是"贴着墙悬在半空"的格
            // （起点在空中、可攀物上、液面以上等）。
            if (_costs.AllowWallSlide && !hereLiquid) AddFallOrSlide(x, y, 0, false, into);

            // 向下挖穿地板：站得住才有东西可挖。自己就是"挖开的洞"时也算站得住——
            // 洞底脚下可能是空气（已经挖穿但下面放不下碰撞箱），这时按 has-footing 判会刚好卡在
            // "离空气还差一格"的地方停住（用户实机报过），所以已挖开的格不再要求落脚。
            if (_costs.AllowBreak && !hereLiquid && (hereFooting || IsDug(x, y)))
                AddDig(x, y, 0, -1, ProbeDir.Down, into);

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

                // 出水：水面那一格是空气时给一条"游上去再爬上岸"的边。没有它水池就是死路 ——
                // 水里 canJump 是关的（MovementParkour 口径），游泳边又只连液体，玩家会被困在水里，
                // 表现就是"一进流体就寻不到路"。代价按游泳 1.5 倍：出水总要蹬一下。
                int outY = y + 1;
                if (outY <= _maxY && KindAt(x, outY) != CellKind.Liquid
                    && FitsAt(x, outY, out bool outCrouch) && StandableAt(x, outY))
                    Add(into, x, outY, _costs.SwimCost * 1.5f, MoveKind.SwimUp, outCrouch);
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
            ProbeDir dir = dx < 0 ? ProbeDir.Left : ProbeDir.Right;
            if (!Probe(nx, y, dir, out bool crouch))
            {
                // 实心墙：允许挖开时沿同一方向挖一条隧道穿过去（只算路，不真挖）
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
                // 从水里横移出去（还在水里，或上岸）都按游泳计费：没有实测泳速，上岸总要蹬一下
                float cost = hereLiquid ? LiquidCost(nx, y) : _costs.WalkCost;
                Add(into, nx, y, cost, hereLiquid ? MoveKind.Swim : MoveKind.Walk, crouch);
                return;
            }

            // 走下边缘：水平一步 + 落到落地格，两段都计费（MovementDescend / MovementFall 的形状）。
            // 落的那一列旁边有墙就改成贴墙下滑，见 AddFallOrSlide。
            if (!_costs.AllowWalk) return;
            AddFallOrSlide(nx, y, dx, true, into);
        }

        private void AddJumpUp(int x, int y, int dx, List<MoveEdge> into)
        {
            int nx = x + dx;
            for (int up = 1; up <= _jumpLevels; up++)
            {
                int ny = y + up;
                // 放不下/实心就跳过这一档，不能 return：2 格高的沿口恰好让 up=1 那格是墙，
                // 但 up=2 的台面是通的 —— 照物理算，人是斜着越过墙角的，不是垂直穿过那一格。
                if (!Probe(nx, ny, ProbeDir.Up, out bool crouch)) continue;
                // 这一格站不住（有净空的空档）：跳过，继续看更高一格能不能站
                if (!StandableAt(nx, ny))
                {
                    _blocks.Note(ProbeDir.Up, BlockReason.NoFooting);
                    continue;
                }

                // 代价形状照 MovementAscend.java:127 的 max(跳, 走)，多上升一格再加一份跳成本
                float cost = Mathf.Max(_costs.JumpCost * up, _costs.WalkCost);
                Add(into, nx, ny, cost, up == 1 ? MoveKind.JumpUp1 : MoveKind.JumpUp2, crouch);
            }
        }

        /// <summary>
        /// 横向跳过空隙：从站得住的格起跳，跨过 k−1 格空气落到**同高**的对岸（k = 2..MaxJumpGap）。
        /// 与 Baritone 的 MovementParkour 同义，但只做同高对岸这一种：中间格必须放得下（空气、不穿墙），
        /// 落点必须站得住。跳不跳得过取决于真实速度与滞空，这里只保证几何上说得通。
        /// </summary>
        private void AddJumpGap(int x, int y, int dx, List<MoveEdge> into)
        {
            ProbeDir dir = dx < 0 ? ProbeDir.Left : ProbeDir.Right;
            for (int k = 2; k <= _costs.MaxJumpGap; k++)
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

                    // 空中经过的格：实心或放不下 = 撞墙/撞天花板，更远的距离也不可能过。
                    // 这里走 TryPassRaw：飞越不吃"已挖开"假设（见 TryPassRaw）。
                    if (!TryPassRaw(gx, y, out _))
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
            if (!FitsAt(x, ny, out bool crouch)) return;
            // 水里只做'水里到水里'：出水靠走/跳/爬，游泳本身不产生向上的净位移
            if (KindAt(x, ny) != CellKind.Liquid) return;
            Add(into, x, ny, LiquidCost(x, ny), dy > 0 ? MoveKind.SwimUp : MoveKind.Swim, crouch);
        }

        private void AddDiagonal(int x, int y, int dx, int dy, List<MoveEdge> into)
        {
            // 对角必须先看两侧正交格：否则会贴着墙角'穿'过去（PATHFINDING 三·移植映射表 斜走那行）
            // 两侧同样用 TryPassRaw：挤过墙角时不吃"已挖开"假设。
            if (!TryPassRaw(x + dx, y, out _)) return;
            if (!TryPassRaw(x, y + dy, out _)) return;

            int nx = x + dx;
            int ny = y + dy;
            if (!TryPass(nx, ny, out bool crouch)) return;
            if (!StandableAt(nx, ny)) return;

            Add(into, nx, ny, _costs.DiagonalCost, MoveKind.Diagonal, crouch);
        }

        /// <summary>
        /// 蹬墙跳：贴着一侧的墙（x+wall 方向有墙）起跳，人往**反方向**（dx = -wall）蹬出去，多上升 1 格。
        ///
        /// 这是近似，不是实测：Body::Jump 给蹬墙跳写的竖直速度与普通跳一样
        /// （IL_0435-0456: velocity = (away.x * actualJumpSpeed, actualJumpSpeed * mult)），
        /// "更高"来自可以连续蹬墙 —— 每次起跳都把 v.y 重新拉满。这里只保守地多给 1 格（_wallJumpLevels）。
        /// 上升 up 格付 up 份代价：一档一价，否则 1 格与 2 格同价会让 A* 无脑偏好最高那一档。
        /// </summary>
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
        /// 从 (sx, fromY) 往下落到落地格：这一列旁边有墙面就贴墙下滑，否则自由落体。
        /// 两条只生成一条边 —— 贴墙时人是"滑"下去的，不是"可选地摔"下去（WallSlideCost &gt; FallCost
        /// 正好也是"下滑比自由落体慢"）；withWalk 表示这条边前面还有一步横移要付 WalkCost。
        /// AllowFall 只管自由落体，AllowWallSlide 独立管下滑："关掉落、留下滑"是有意的组合
        /// （贴着墙往下滑是安全的下法，这正是用户关掉落时想要的那一种）。
        /// </summary>
        private void AddFallOrSlide(int sx, int fromY, int dx, bool withWalk, List<MoveEdge> into)
        {
            ProbeDir dir = dx < 0 ? ProbeDir.Left : (dx > 0 ? ProbeDir.Right : ProbeDir.Down);
            if (!TryFall(sx, fromY, dir, out int landingY, out int cells, out bool landingCrouch)) return;

            bool slide = _costs.AllowWallSlide && WallAlong(sx, fromY, landingY);
            if (!slide && !_costs.AllowFall) return;

            float cost = slide ? _costs.WallSlideCost * cells : _costs.FallCost * cells;
            if (withWalk) cost += _costs.WalkCost;
            Add(into, sx, landingY, cost, slide ? MoveKind.WallSlide : MoveKind.Fall, landingCrouch);
        }

        /// <summary>
        /// 挖开厚墙穿过去：从 (x,y) 沿同一方向扫描，连续最多 MaxBreakRun 个可挖实心块之后的**第一格**
        /// 必须是能站住的空地。代价 = BreakCost × 挖开格数 + BreakPenalty（每条挖边一次的固定惩罚）——
        /// 走路/坠落那一段已经被隧道吃掉了，所以再加一份固定惩罚才是"开挖本身很贵"的真实定价。
        /// 只算路：被挖格写进 MoveEdge.Breaks 交给上层，这里不做任何破坏。
        /// **不**登记进 _dug：这里是"穿过去"，落点在墙后面，被挖格不会站进去 —— 登记它会让同一节点的
        /// 跳/斜走以跳跃价穿墙且不列被挖格（harness S4 实测，见 _dug 的注释）。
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
                    // 第 MaxBreakRun+1 格还是实心：超过一次能挖穿的厚度，整条边作废
                    if (i > MaxBreakRun || !IsBreakableAt(nx, y))
                    {
                        _blocks.Note(dir, BlockReason.Solid);
                        return;
                    }
                    broken = i;
                    continue;
                }

                if (broken == 0) return;   // 一格都没挖：这属于普通走/坠落，别在这里重复生成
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

        /// <summary>
        /// 挖掉一格的实际单价：耐久越高越贵（BlockInfo.health 相对 HealthReference，夹在 0.25~20 倍之间）。
        /// HardnessWeight = 0 时退化成旧的"每格同价"，滑条能连续调。
        /// </summary>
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

        /// <summary>该格是不是实心地形。越界**不算**墙：世界外沿不该被当成可以蹬/可以贴的面。
        /// 已挖开 ⇒ 不是墙（否则挖出来的洞里还贴着"墙"，蹬墙跳/贴墙下滑全算错）。</summary>
        private bool IsWall(int x, int y)
        {
            if (x < _minX || x > _maxX || y < _minY || y > _maxY) return false;
            return KindAt(x, y) == CellKind.Solid;
        }

        /// <summary>
        /// 这一列从 fromY 落到 toY 的途中，两侧有没有面可以贴。只要求"有一段"而不是"整段连续"：
        /// 从台沿外侧跳下来时，只有台体侧面（比落点高一格）是实心的，整段连续会把这种最常见的下滑漏掉。
        /// </summary>
        private bool WallAlong(int sx, int fromY, int toY)
        {
            for (int lvl = toY; lvl < fromY; lvl++)
            {
                if (IsWall(sx - 1, lvl) || IsWall(sx + 1, lvl)) return true;
            }
            return false;
        }

        /// <summary>
        /// 判定一个邻格能不能通过，并把"被哪条判据挡住"记进计数（dir == None 时只判不记）。
        /// 判定顺序即 BlockReason 的顺序，所以每格只记第一条命中的判据。
        /// </summary>
        private bool Probe(int x, int y, ProbeDir dir, out bool needsCrouch)
        {
            needsCrouch = false;
            // 越界当墙：GetBlock 会静默 clamp（PATHFINDING 2.1），不自己拦就会把'世界外'规划成可走
            if (x < _minX || x > _maxX || y < _minY || y > _maxY)
            {
                _blocks.Note(dir, BlockReason.OutOfBounds);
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
        /// 沿一个轴向（down / left / right）挖穿连续的实心可破坏块：一条边最多 MaxDigDown 格，落点是最深那格。
        /// 与 MoveSet.AddBreak（横挖厚墙）的分工：AddBreak 要求"挖完后面是空地"，是给站着的玩家开路；
        /// 这里允许落点仍在岩石里（挖开后的洞），用于已经站在洞里继续掘进。
        /// 缓存里这些格此刻仍记为 Solid，所以不查 Fits/Standable —— 这是"乐观边"，描述的是挖开之后的几何。
        /// 发出去时整条 BreakRun 登记进 _dug：之后这些格对本次搜索等价于空气（洞底节点才能继续走/跳/落），
        /// 也因此不会被第二次挖开（KindAt 已是 Air）。
        /// 代价 = BreakCost × 格数 + BreakPenalty（与横挖同一口径：固定惩罚每条挖边一次）。
        /// 只算路与标记，不会真的替你挖。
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

                // 只挖实心且可破坏的格：水/空气/合金/本次已挖开的格都不在这里开洞
                if (KindAt(nx, ny) != CellKind.Solid || !IsBreakableAt(nx, ny))
                {
                    if (k == 1) _blocks.Note(dir, BlockReason.Solid);
                    return;
                }

                if (dy < 0 && ny - 1 >= _minY && KindAt(nx, ny - 1) != CellKind.Solid)
                {
                    // 挖穿地板下面是空的：这一边就是「挖一格就掉进下层空洞、然后接着走路」。
                    // 以前这里 continue/return 掉，结果只能继续横着挖 —— 用户实机看到的"盾构机"就是这个缺口：
                    // 一旦进了挖掘，就再也回不到走路状态。
                    if (TryFall(nx, ny, ProbeDir.Down, out int landingY, out int fallCells, out bool fallCrouch))
                    {
                        if (Probe(nx, landingY, ProbeDir.Down, out bool landCrouch))
                        {
                            BreakRun run = new BreakRun { Count = k, X = x + dx, Y = y + dy, Dx = dx, Dy = dy };
                            NoteDug(run);   // 本次搜索里这些格从此等价于空气（洞底才能继续走/跳/落）
                            Add(into, nx, landingY,
                                DigSum(x, y, dx, dy, k) + _costs.BreakPenalty + _costs.FallCost * fallCells,
                                MoveKind.Break, fallCrouch || landCrouch, run);
                            return;
                        }
                    }
                    continue;
                }
                if (dy < 0 && ny - 1 < _minY) return;

                BreakRun hole = new BreakRun { Count = k, X = x + dx, Y = y + dy, Dx = dx, Dy = dy };
                NoteDug(hole);   // 落点就是洞底：登记后它不再是 Solid，普通展开才能继续走/跳/落
                Add(into, nx, ny, DigSum(x, y, dx, dy, k) + _costs.BreakPenalty, MoveKind.Break, false, hole);
                return;
            }
        }

        /// <summary>该格能不能放得下碰撞箱：边界当墙 + 非 Solid + Fits。供 AStar 复核终点用，不计数。</summary>
        internal bool TryPass(int x, int y, out bool needsCrouch)
        {
            return Probe(x, y, ProbeDir.None, out needsCrouch);
        }

        /// <summary>
        /// 只给"从这一格**飞过去**"的判据用（横向跳空隙的中间格、斜走的两个正交格）：**不看**挖开假设。
        /// 假设只对"站在 / 落在 / 挖进这一格"成立。若飞越也认假设，同一个 Collect 里 AddStep 刚登记完要挖的墙，
        /// 后面的 AddJumpGap 就会以 5.5 的代价穿过那面墙并**不列出被挖格** —— 路径上没有洞、橙框不画、
        /// 执行时直接撞墙。所以穿过格一律按世界的真实答案（代价：跨越"自己刚挖的洞"的跳跃不会被规划，
        /// 走进去更便宜，损失可忽略）。
        /// </summary>
        private bool TryPassRaw(int x, int y, out bool needsCrouch)
        {
            needsCrouch = false;
            if (x < _minX || x > _maxX || y < _minY || y > _maxY) return false;
            if (_world.KindOf(x, y) == CellKind.Solid) return false;
            return _world.Fits(x, y, out needsCrouch);
        }

        /// <summary>
        /// 可停留：有落脚面 / 液体里 / 挂在可攀物上（PATHFINDING 三·solidity 那行）。
        /// 判据只有一处（StandableAt，已挖开的格走洞的判据）；这个入口留给 AStar 复核终点用。
        /// </summary>
        internal bool Standable(int x, int y)
        {
            return StandableAt(x, y);
        }

        /// <summary>从 (sx, sy) 这一格往下落，直到第一个能站住的格子；按格数返回路程。失败原因记进 dir 方向的计数。</summary>
        private bool TryFall(int sx, int sy, ProbeDir dir, out int landingY, out int cells, out bool needsCrouch)
        {
            landingY = sy;
            cells = 0;
            needsCrouch = false;
            // MoveCosts.MaxFall 的契约：0 = 不限制，负数按 0。世界边界本身给了一个天然上限。
            bool unlimited = _costs.MaxFall <= 0;

            while (true)
            {
                int ny = landingY - 1;
                if (ny < _minY)
                {
                    if (cells > 0) _blocks.Note(dir, BlockReason.OutOfBounds);
                    return false;
                }
                // 落体途中任一格放不下 -> 整段不可行（不给自己留半空穿模的容错）。
                // 站在地板上时正下方那格就是地板，这条每次都会命中 —— 只统计"已经落了一格以上"的卡住，
                // 否则日志里的计数一半只是"脚下有地"，把真正的瓶颈淹掉。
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
            Add(into, x, y, cost, kind, needsCrouch, new BreakRun());
        }

        /// <summary>
        /// 进入 (x,y) 的危险加价：WalkCost × (倍率 − 1) × 危险分。
        /// 用 WalkCost 而不是这条边自己的代价作基数：挖/跳本身已经很贵，再乘危险倍率会让"顺手挖一格"的
        /// 定价与危险程度纠缠在一起；按走路单位定价，危险就只有一种口径（贵了几步路）。
        /// 只加不减 ⇒ 启发式仍是下界（admissible）。
        /// </summary>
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
