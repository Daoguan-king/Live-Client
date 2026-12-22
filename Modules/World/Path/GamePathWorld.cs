using System;
using System.Collections.Generic;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>
    /// IPathWorld 的游戏侧实现：把「能不能站 / 能不能过 / 能不能爬 / 是不是水」变成可缓存的物理查询。
    ///
    /// 坐标口径（AsmScan 复核，取证见 Live/docs/PATHFINDING.md 2.1）：
    ///   · 1 世界单位 = 1 格，世界原点在网格中心（WorldGeneration::get_halfWidth IL_0001-000d = width * 0.5）。
    ///   · 格心直接调游戏自己的 WorldGeneration::BlockToWorldPos(x, y)：IL_0000-0033 展开就是
    ///     (x - halfWidth + 0.5, y - halfHeight + 0.5)，与 WorldToBlockPos 的 (int)(pos + half) 互为逆运算。
    ///     自己再算一遍只会多一处偏移错误，所以一律调游戏函数。
    ///   · 节点格 =「玩家脚底所在的那一格」（格心 = 脚底高度）：HasFooting 从格心往下探脚底附近有没有地，
    ///     Fits 把玩家箱的**箱底放在格底边界**上。若按「格心 = 碰撞箱中心」放，5.2 高的箱会向下探两格半，
    ///     与 HasFooting 的 0.5 格口径自相矛盾。
    ///
    /// 边界：GetBlock 越界静默 clamp（IL_0006-003d）⇒ 越界格必须在这里判死（KindOf → Solid、Fits → false），
    /// 否则 A* 会以为世界外面是通的（PATHFINDING.md 1.6 第 7 条）。线程：只允许主线程调用。
    /// </summary>
    internal static class GamePathWorld
    {
        private static readonly Impl Backend = new Impl();

        /// <summary>算法层拿到的唯一实例：同一个对象，缓存与静态缓冲都在它身上。</summary>
        internal static IPathWorld Instance => Backend;

        /// <summary>玩家碰撞箱的运行期取值（宽高 = Body.origColSize，蹲伏高 = 高 × 0.5），见 PathBox.cs。</summary>
        internal static PlayerBox CurrentBox => PathBox.Current();

        /// <summary>丢弃全部按格缓存：世界重生成/换层后的公开入口。</summary>
        internal static void Invalidate() => Backend.Reset();

        /// <summary>
        /// 改一个方块的失效域（D9/P1-4）：x±2、y-8..y+2。Fits 箱从脚底格向上覆盖约 6 格，
        /// 上方改块会让下方格的陈旧 Fits 失效，所以纵向要往下覆盖到 y-8；横向箱宽 ~1.8 取 ±2 保守。
        /// </summary>
        internal static void DropAround(int cx, int cy) => Backend.DropAround(cx, cy);

        /// <summary>每帧采样行走稳态速度（Baritone.OnUpdate 调）：grounded &amp;&amp; standing 时累积 |rb.velocity.x|。</summary>
        internal static void SampleMovement() => Backend.SampleMovement();

        /// <summary>
        /// 实现体。地形查询一律走 LayerMask.GetMask("Ground")：游戏自己的地形查询
        /// （Body::HandleGroundedState IL_009d-00a8、Body::HandlePhysics、Body::Attack）全是这个掩码，
        /// chunk 的 TilemapCollider2D 在 layer 6 且 tag = BlockGround（PATHFINDING.md 2.2）。
        /// </summary>
        private sealed class Impl : IPathWorld
        {
            // ---- 常量：每个都写清楚为什么是这个数 ----

            /// <summary>缓存条数上限。512×512 的世界铺满也才 262144 格，超过它说明世界比预期大或键泄漏 ⇒ 整体清空。</summary>
            private const int CacheCap = 1 << 18;

            /// <summary>格心探针 0.2×0.2：远小于 1 格，不会蹭到邻居，又能覆盖瓦片 collider 的 extrusionFactor = 0.0005。</summary>
            private static readonly Vector2 ProbeSize = new Vector2(0.2f, 0.2f);

            /// <summary>落脚探针是一张薄片（照 Body::HandleGroundedState 的 size 形状，只把整箱高换成薄片）。</summary>
            private const float FootingThickness = 0.05f;

            /// <summary>落脚探测距离 = 0.5 + 0.05 容差：格心到格底正好 0.5，整格地形的顶面就在那条线上；
            /// 用 0.25 只到格心下方半格，永远够不到下一格顶面（1 格 = 1 世界单位，没有半格地形）。</summary>
            private const float FootingReach = 0.55f;

            /// <summary>攀爬判定半径 0.6。抓取阈值 1.0 是给手的（Body::StartClimbing IL_005e-0063 判
            /// distanceToPlayer &lt; 1.0），规划用更紧的 0.6，避免把「隔着一格够得着」当成「这格能爬」。</summary>
            private const float ClimbReach = 0.6f;

            /// <summary>Fits 的箱体容差 0.02：Unity 对「刚好贴合」的浮点判定不稳，两边各让 1cm 才可复现。</summary>
            private const float BoxTolerance = 0.02f;

            /// <summary>
            /// 站立时的物理接触间隙（实测）：玩家 bounds.min.y = -109.88，所在格底边界 = -110.00，
            /// 也就是说脚底比格底高 0.12（BoxCollider2D 的 skin/contact offset，不是浮点误差）。
            /// Fits 若把箱底贴在格底边界上，就会与地板互相重叠 0.12 而把任何落脚点都判成「放不下」。
            /// 因此箱底从格底抬起这个间隙，同时把高度相应减小，箱顶与原来持平（不会因为整体上移而误判天花板）。
            /// </summary>
            private const float GroundGap = 0.12f;

            private const byte WaterLiquid = 0;

            /// <summary>液体 id 6 是唯一「不湿」的液体（FluidManager::HasWetLiquid IL_000f-0031 判据 v &gt; 0 &amp;&amp; v != 6）。</summary>
            private const byte NonWetLiquid = 6;

            /// <summary>空气与不可破坏合金：这两个 id 永远不算可挖。</summary>
            private const ushort Air = 0;
            private const ushort IndestructibleAlloy = 42;

            // ---- 危险格评分（寻路的「危险格加价」维度；代价口径见 MoveSet.DangerSurcharge）----

            /// <summary>危险快照节拍 = EntityCache.RefreshInterval（0.5s）：绝不每帧扫场景。</summary>
            private const float DangerInterval = 0.5f;

            /// <summary>
            /// 伤害性液体 id：6 = magma，7 = redsludge。
            /// 依据：LiquidAffect::FixedUpdate IL_0214-021b 对 WaterInfo.Item3 == 6 每帧扣
            /// skinHealth 33.3/s、muscleHealth 8/s，并加 20 疼痛 + 0.1 体温（岩浆）；
            /// FluidManager::LiquidName IL_00da-00f3 把 6/7 映射为 magma/redsludge。
            /// 注意 id 6 同时是 NonWetLiquid（HasWetLiquid 判 v != 6）—— 它"不湿"但仍然烫，
            /// 所以这里读**未过滤**的原始液体字节（LiquidAt 会把 6 折成 0，那是几何口径，不是危险口径）。
            /// </summary>
            private const byte MagmaLiquid = 6;
            private const byte RedSludgeLiquid = 7;

            private const float TrapDanger = 1f;
            private const float HostileDanger = 1f;

            /// <summary>尸体要绕，但不必像炮塔那样拼命绕（危险分 0.6 ⇒ 默认倍率下约 1.8 步走路）。</summary>
            private const float CorpseDanger = 0.6f;

            private const float BurningLiquidDanger = 1f;

            /// <summary>M16：id → BlockDanger 备忘（与 HotById 同一理由：GetBlockInfo 每次都 new）。方块属性整局常量。</summary>
            private static readonly Dictionary<ushort, float> DangerById = new Dictionary<ushort, float>();

            /// <summary>id → BlockInfo.hot 备忘：GetBlockInfo 是巨型 switch、每次 new 一个 BlockInfo，
            /// 逐格现查等于给每格分配一个对象；方块属性在整局内是常量，按 id 记一次即可。</summary>
            private static readonly Dictionary<ushort, bool> HotById = new Dictionary<ushort, bool>();

            /// <summary>
            /// 无限岩（BlockTable Row Id=14, Key=infinirock）：BlockInfo.health 非 0，但玩家挖不动。
            /// 把它当可挖会让路径规划出一条"挖穿无限岩"的假路线（实机确认的假标记），所以单独排除。
            /// </summary>
            private const ushort InfiniRock = 14;

            /// <summary>OverlapBoxNonAlloc 的复用缓冲：主线程、非重入，可以共用一份，避免每格分配。</summary>
            private static readonly Collider2D[] Hits = new Collider2D[16];

            private readonly Dictionary<long, CellInfo> _cells = new Dictionary<long, CellInfo>(4096);

            /// <summary>危险格快照：格 → 危险分（0..1）。每 DangerInterval 从 EntityCache 的三张表重建一次，
            /// 不存几何判据（那些进 _cells），所以世界重生成清缓存时它一起清。</summary>
            private readonly Dictionary<long, float> _danger = new Dictionary<long, float>(256);
            private float _dangerAt = float.NegativeInfinity;
            private Vector2Int _dangerPlayerCell;
            private bool _dangerHasPlayerCell;

            private readonly HashSet<int> _playerColliders = new HashSet<int>();

            private WorldGeneration _stamp;
            private Body _boxBody;
            private Body _playerOwner;
            private PlayerBox _box;
            private int _width;
            private int _height;
            private int _groundMask = -1;
            private bool _maskLogged;
            private int _climbCount = -1;   // M18：Climbable.allClimbables.Count 失效戳

            // ---- 失效 / 闸门 ----

            internal void Reset()
            {
                _cells.Clear();
                _danger.Clear();
                _dangerAt = float.NegativeInfinity;
                _stamp = null;
                _climbCount = -1;
                _walkSpeed = 0f;   // M21：换世界/重生成后走速 EMA 作废（新身体/新地形不沿用旧样本）
            }

            internal void DropAround(int cx, int cy)
            {
                if (_cells.Count == 0) return;   // L20：缓存为空时别白付 55 次字典删除
                for (int x = cx - 2; x <= cx + 2; x++)
                    for (int y = cy - 8; y <= cy + 2; y++)
                        _cells.Remove(Key(x, y));
            }

            /// <summary>闸门：世界没准备好直接判失败（寻路必须立刻失败，不许瞎猜）。换世界 ⇒ 清缓存：键里只有
            /// 格坐标、没有世界身份，实例比对是唯一可靠的作废信号。但 RegenerateWorld 是**实例方法**、重生成时
            /// WorldGeneration 实例并不换，所以另有 GamePathWorldPatches.RegenerateWorldPostfix（见 PathBox.cs）。</summary>
            private bool EnsureReady()
            {
                WorldGeneration world = WorldGeneration.world;
                if (world == null || !world.worldExists || world.generatingWorld) return false;

                if (!ReferenceEquals(world, _stamp))
                {
                    _cells.Clear();
                    _stamp = world;
                    _climbCount = -1;
                    _walkSpeed = 0f;   // M21：跨世界重置走速 EMA
                }

                // M18：Climbable 增删与方块改写是两回事（不走 SetBlock 补丁），单独用列表数量做失效戳。
                int climbCount = ClimbCount();
                if (climbCount != _climbCount)
                {
                    _cells.Clear();
                    _climbCount = climbCount;
                }

                int width = (int)world.width;
                int height = (int)world.height;
                if (width <= 0 || height <= 0) return false;
                _width = width;
                _height = height;

                if (GroundMask() == 0) return false;   // 层名读不到 ⇒ 所有物理查询都会漏判，宁可整体失败
                RefreshBox();
                return true;
            }

            /// <summary>LayerMask.GetMask 每次都创建 string[]，缓存一次；读不到返回 0（由 EnsureReady 判死）。</summary>
            private int GroundMask()
            {
                if (_groundMask >= 0) return _groundMask;
                _groundMask = LayerMask.GetMask("Ground");
                if (_groundMask == 0 && !_maskLogged)
                {
                    _maskLogged = true;
                    LivePlugin.Log?.LogError("[World] Path: LayerMask 里没有 Ground 层，物理查询全部失效（寻路会一直失败）");
                }
                return _groundMask;
            }

            /// <summary>玩家箱变了（换角色/换 prefab）⇒ 旧的 Fits 结果不再可信，整表清空；同一 Body 下不重复算。</summary>
            private void RefreshBox()
            {
                Body body = PathBox.Body();
                if (ReferenceEquals(body, _boxBody) && _box.Height > 0f) return;
                _boxBody = body;
                _box = PathBox.Current();
                _cells.Clear();
                _walkSpeed = 0f;   // M21：换角色/换 prefab，旧行走稳态样本不再可信
            }

            /// <summary>爬绳/藤蔓这类 Climbable 的全局列表数量（不存在时 -1）。</summary>
            private static int ClimbCount()
            {
                List<Climbable> all = Climbable.allClimbables;
                return all == null ? -1 : all.Count;
            }

            // ---- IPathWorld ----

            public bool TryGetBounds(out int minX, out int maxX, out int minY, out int maxY)
            {
                minX = 0;
                minY = 0;
                maxX = -1;
                maxY = -1;
                if (!EnsureReady()) return false;
                maxX = _width - 1;
                maxY = _height - 1;
                return true;
            }

            public Vector2 CellCenter(int x, int y)
            {
                WorldGeneration world = WorldGeneration.world;
                if (world != null && world.worldExists) return world.BlockToWorldPos(new Vector2Int(x, y));
                // 世界不在时只给「原点在格角」的占位值：调用方必须先过 TryGetBounds，这里不装作知道 halfWidth。
                return new Vector2(x + 0.5f, y + 0.5f);
            }

            public Vector2Int CellOf(Vector2 world)
            {
                WorldGeneration instance = WorldGeneration.world;
                if (instance != null && instance.worldExists) return instance.WorldToBlockPos(world);
                return new Vector2Int(Mathf.FloorToInt(world.x), Mathf.FloorToInt(world.y));
            }

            public CellKind KindOf(int x, int y)
            {
                if (!EnsureReady() || !InBounds(x, y)) return CellKind.Solid;
                CellInfo info = GetCell(x, y);
                if (info.Solid) return CellKind.Solid;
                if (LiquidAt(x, y) != 0) return CellKind.Liquid;   // 液体活读（D9）：不缓存，流动即时反映
                if (info.HasClimb) return CellKind.Climbable;
                return CellKind.Air;
            }

            public bool HasFooting(int x, int y)
            {
                if (!EnsureReady() || !InBounds(x, y)) return false;
                return GetCell(x, y).Footing;
            }

            public float BlockHealth(int x, int y)
            {
                if (!EnsureReady() || !InBounds(x, y)) return 0f;
                return GetCell(x, y).Health;
            }

            public bool Fits(int x, int y, out bool needsCrouch)
            {
                needsCrouch = false;
                if (!EnsureReady() || !InBounds(x, y)) return false;
                CellInfo info = GetCell(x, y);
                needsCrouch = info.NeedsCrouch;
                return info.Fits;
            }

            public bool TryGetClimb(int x, int y, out float bottomY, out float topY)
            {
                bottomY = 0f;
                topY = 0f;
                if (!EnsureReady() || !InBounds(x, y)) return false;
                CellInfo info = GetCell(x, y);
                if (!info.HasClimb) return false;
                bottomY = info.ClimbBottom;
                topY = info.ClimbTop;
                return true;
            }

            /// <summary>
            /// 可挖判据：有血量的方块才算可挖。空气（id 0）不是方块；indestructiblealloy（id 42）是唯一
            /// 不可破坏的方块，单独排除（它的 BlockInfo.health 也可能非 0，不能只看血量）。
            /// 只用于「允许挖开时算路」，不会真的替玩家挖。
            /// </summary>
            public bool IsBreakable(int x, int y)
            {
                if (!EnsureReady() || !InBounds(x, y)) return false;
                return GetCell(x, y).Breakable;
            }

            /// <summary>
            /// 岩浆格（MoveSet 的硬闸门只认这一个函数）：
            ///   · 液体 id 6 = 熔岩。LiquidAffect::FixedUpdate IL_0214-021b：WaterInfo.Item3 == 6 时对每个
            ///     泡在里面的肢体每帧扣 skinHealth 33.3/s、muscleHealth 8/s、+20 疼痛、+0.1 体温、
            ///     DamageWearables(0.5/s) 并把 eyePanicTime 置 0.2 —— 这是全程序集**唯一**的液体致伤分支；
            ///     另一条独立证据是 WorldGeneration::GeothermalLavaCool 的 MoveNext IL_005a-0078：液体 6
            ///     会被 SetBlock 成 37 号方块（obsidian），即"熔岩凝固"。
            ///     id 6 同时是 HasWetLiquid 的唯一例外（v != 6）—— 它不湿（没有浮力/打滑），但仍然烫。
            ///   · 脚底那格是炽热方块。Body::HandleGroundedState IL_0662-066d 读 standingOn.hot，
            ///     非 0 就走 IL_0692-071f：对双脚（limbs 11/14）skinHealth −20/s、pain +20/s 并播 ScaldSound。
            ///     方块表里只有 36 heatedrock（health 80）与 39 mantle（地幔，health 50000）带 hot=true
            ///     （WorldGeneration::GetBlockInfo IL_09f4 / IL_0ac7）。所以"站在地幔上走"也必须算岩浆。
            /// redsludge（7）**不在**这里：它没有致伤分支，只走 DangerAt 的软加价（可以绕、也可以穿）。
            /// 液体活读（会流动），方块侧读 CellInfo 的缓存（DropAround 会随方块改动一起失效）。
            /// </summary>
            public bool IsLava(int x, int y)
            {
                if (!EnsureReady() || !InBounds(x, y)) return false;
                if (RawLiquidAt(x, y) == MagmaLiquid) return true;
                CellInfo info = GetCell(x, y);
                return info.Hot || info.HotBelow;
            }

            public bool TryGetLiquid(int x, int y, out bool breathable)
            {
                breathable = false;
                if (!EnsureReady() || !InBounds(x, y)) return false;
                byte liquid = LiquidAt(x, y);   // 液体活读（D9）
                if (liquid == 0) return false;
                Body body = PathBox.Body();
                // 呼吸判据不缓存：它随 Body 走（hasGills 是 prefab 字段），缓存会把换角色前的结果带进来。
                breathable = liquid == WaterLiquid && body != null && body.hasGills;
                return true;
            }

            /// <summary>
            /// 危险分（0 = 安全，1 = 满额）：陷阱层 + 敌对层 + 尸体（Body 且 !alive）+ 岩浆/redsludge。
            /// 数据源全部是 EntityCache 已有的 0.5s 快照（陷阱/敌对/生物三张表），这里只把它们的
            /// transform 折算成格坐标，**不做 FindObjectsOfType**；液体按格读数组，O(1)。
            /// 玩家自己所在格恒 0：站在陷阱/岩浆里时，"走出去"的第一步不该比"待着"更贵。
            /// </summary>
            public float DangerAt(int x, int y)
            {
                if (!EnsureReady() || !InBounds(x, y)) return 0f;
                RefreshDanger();
                if (_dangerHasPlayerCell && x == _dangerPlayerCell.x && y == _dangerPlayerCell.y) return 0f;

                float score = 0f;
                _danger.TryGetValue(Key(x, y), out score);   // 未命中保持 0：这张表只装陷阱/敌对/尸体
                float burning = BurningLiquid(x, y);
                if (burning > score) score = burning;
                // 方块自身的危险属性：辐蚀岩（BlockInfo.toxicity>0）、炽热方块（hot）。
                // 这两类是"地形自带"的伤害源，不在实体快照里，必须从方块表读。
                float block = BlockDanger(x, y);
                if (block > score) score = block;

                // 还有一个方向：**脚底**那格是炽热方块（地幔/加热岩）。Body::HandleGroundedState
                // IL_0662-066d 读的是 standingOn.hot，也就是本格方块属性里根本没有这份伤害；
                // 只按本格判会得到"地幔表面完全安全"，路径就会贴着地幔走一路烧。
                if (score < 1f && GetCell(x, y).HotBelow) score = 1f;
                return score;
            }

            /// <summary>重建危险快照。只遍历 EntityCache 已有的表，异常一律吞掉并记一次：寻路不能因为危险层挂掉而失败。</summary>
            private void RefreshDanger()
            {
                // realtimeSinceStartup 不随场景/读档归零（unscaledTime 会），否则读档后 now < _dangerAt 会让快照永久冻结。
                float now = Time.realtimeSinceStartup;
                if (now < _dangerAt) return;
                _dangerAt = now + DangerInterval;

                _danger.Clear();
                _dangerHasPlayerCell = false;

                try
                {
                    // 只在模块启用时才有数据（引用计数在 Baritone.OnEnable）；未启用时三张表为空，加价为 0。
                    EntityCache.Ensure();

                    List<Entity> traps = EntityCache.Traps;
                    for (int i = 0; i < traps.Count; i++) MarkTransform(traps[i].Transform, TrapDanger);

                    List<Entity> hostiles = EntityCache.Hostiles;
                    for (int i = 0; i < hostiles.Count; i++)
                        MarkBodyFoot(hostiles[i].Body, hostiles[i].Transform, HostileDanger);

                    List<Entity> bodies = EntityCache.Bodies;
                    for (int i = 0; i < bodies.Count; i++)
                    {
                        Body body = bodies[i].Body;
                        if (body == null || body.alive) continue;      // 活着的生物不是尸体（敌对层那一路另算）
                        MarkBodyFoot(body, bodies[i].Transform, CorpseDanger);
                    }

                    Body player = _boxBody != null ? _boxBody : PathBox.Body();
                    if (player != null)
                    {
                        _dangerPlayerCell = FootCell(player.transform, _box.Height);
                        _dangerHasPlayerCell = true;
                        _danger.Remove(Key(_dangerPlayerCell.x, _dangerPlayerCell.y));
                    }
                }
                catch (Exception e)
                {
                    WorldLog.Once("GamePathWorld.Danger", e);
                }
            }

            /// <summary>
            /// 危险半径（格）：只标"危险源所在的那一格"不够——炮塔打得远、地雷炸一片、辐射会扩散，
            /// 贴着危险源走一样会死。这里按曼哈顿距离两圈标：本格满额，相邻一圈半额。
            /// </summary>
            private const int DangerRadius = 2;

            /// <summary>陷阱这类装置的 transform 就是它的落点。</summary>
            private void MarkTransform(Transform t, float score)
            {
                if (t == null) return;
                Vector2Int cell = CellOf(t.position);
                MarkDisc(cell.x, cell.y, score);
            }

            /// <summary>以 (cx,cy) 为中心按曼哈顿距离标注危险：0 距满额，1~DangerRadius 半额。</summary>
            private void MarkDisc(int cx, int cy, float score)
            {
                Mark(cx, cy, score);
                float edge = score * 0.5f;
                for (int dx = -DangerRadius; dx <= DangerRadius; dx++)
                {
                    int span = DangerRadius - Mathf.Abs(dx);
                    for (int dy = -span; dy <= span; dy++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        Mark(cx + dx, cy + dy, edge);
                    }
                }
            }

            /// <summary>
            /// 生物（敌对/尸体）的 transform.position 是碰撞箱**中心**，而节点格是"脚底格"
            /// （与 PathService.TryGetPlayerCell 同一口径）：不减半个箱高会整体偏高 2~3 格，加价加错地方。
            /// </summary>
            private void MarkBodyFoot(Body body, Transform t, float score)
            {
                if (body == null)
                {
                    // 没有 Body 的敌对（GuardScript / BuildingEntity::animal）：transform 就是落点，按格取。
                    MarkTransform(t, score);
                    return;
                }
                float height = body.col != null ? body.col.size.y : _box.Height;
                Vector2Int cell = FootCell(body.transform, height);
                // 整个身体占的竖列都算：尸体有 5 格高，只标脚底那一格的话，走它头顶或身侧都不会加价。
                int cells = Mathf.Clamp(Mathf.CeilToInt(height), 1, 8);
                for (int i = 0; i < cells; i++) MarkDisc(cell.x, cell.y + i, score);
            }

            private Vector2Int FootCell(Transform tr, float height)
            {
                Vector3 p = tr.position;
                return CellOf(new Vector2(p.x, p.y - height * 0.5f));
            }

            /// <summary>同格多来源时取最大值（陷阱压过尸体），越界丢弃。</summary>
            private void Mark(int x, int y, float score)
            {
                if (!InBounds(x, y)) return;
                long key = Key(x, y);
                float old;
                if (_danger.TryGetValue(key, out old) && old >= score) return;
                _danger[key] = score;
            }

            /// <summary>
            /// 方块危险分：hot（炽热/岩浆类方块）= 满额；toxicity &gt; 0（辐蚀岩一类）= 0.6 起，
            /// 随 toxicity 线性加到 1。读的是游戏自己的 BlockInfo，不抄表。
            /// </summary>
            private static float BlockDanger(int x, int y)
            {
                WorldGeneration world = WorldGeneration.world;
                if (world == null) return 0f;
                try
                {
                    ushort id = world.GetBlock(new Vector2Int(x, y));
                    if (id == 0) return 0f;
                    // M16：按方块 id 备忘（仿 HotAt）；查不到 BlockInfo 时不缓存，下次再试。
                    float danger;
                    if (DangerById.TryGetValue(id, out danger)) return danger;
                    BlockInfo info = world.GetBlockInfo(id);
                    if (info == null) return 0f;
                    danger = info.hot ? 1f
                        : (info.toxicity > 0f ? Mathf.Clamp01(0.6f + 0.4f * info.toxicity) : 0f);
                    DangerById[id] = danger;
                    return danger;
                }
                catch (Exception e)
                {
                    WorldLog.Once("GamePathWorld.BlockDanger", e);
                    return 0f;
                }
            }

            /// <summary>方块表里该格是否 hot=true（炽热方块：站上去就灼烧，见 IsLava 的 IL 取证）。</summary>
            private static bool HotAt(int x, int y)
            {
                WorldGeneration world = WorldGeneration.world;
                if (world == null) return false;
                try
                {
                    ushort id = world.GetBlock(new Vector2Int(x, y));
                    if (id == Air) return false;
                    bool hot;
                    if (HotById.TryGetValue(id, out hot)) return hot;
                    BlockInfo info = world.GetBlockInfo(id);
                    hot = info != null && info.hot;
                    HotById[id] = hot;
                    return hot;
                }
                catch (Exception e)
                {
                    WorldLog.Once("GamePathWorld.HotAt", e);
                    return false;
                }
            }

            /// <summary>岩浆/redsludge：读未过滤的原始液体字节（见 MagmaLiquid 上的口径说明）。</summary>
            private static float BurningLiquid(int x, int y)
            {
                byte id = RawLiquidAt(x, y);
                return id == MagmaLiquid || id == RedSludgeLiquid ? BurningLiquidDanger : 0f;
            }

            /// <summary>Body.actualJumpSpeed（getter）已含 hasCargo / legSpeedMult / 液体打滑（Body::get_actualJumpSpeed IL_0000-002d）。</summary>
            public float JumpSpeed
            {
                get
                {
                    Body body = PathBox.Body();
                    if (body == null) return 0f;
                    try
                    {
                        return body.actualJumpSpeed;
                    }
                    catch (Exception e)
                    {
                        WorldLog.Once("GamePathWorld.JumpSpeed", e);
                        return body.jumpSpeed;
                    }
                }
            }

            /// <summary>g = |Physics2D.gravity.y|（D9/P2）：**不乘**瞬时 rb.gravityScale —— jump-cut 那一刻
            /// gravityScale=2.5 会把 g 采大 2.5 倍，跳高/落高全算错。规划期统一用基础重力。</summary>
            public float Gravity
            {
                get
                {
                    float g = Mathf.Abs(Physics2D.gravity.y);
                    return g > 0.01f ? g : 9.81f;
                }
            }

            /// <summary>近期稳态行走速度（D5）：SampleMovement 每帧累积的 EMA；无样本返回 0（禁用跨隙跳）。</summary>
            public float WalkSpeed { get { return _walkSpeed; } }

            /// <summary>安全落地速度阈值 v_safe = Max(2×actualJumpSpeed, 1.5×jumpSpeed)（D6，Body::OnCollisionEnter2D IL）。</summary>
            public float SafeFallSpeed
            {
                get
                {
                    Body body = PathBox.Body();
                    if (body == null) return 0f;
                    try
                    {
                        return Mathf.Max(2f * body.actualJumpSpeed, 1.5f * body.jumpSpeed);
                    }
                    catch (Exception e)
                    {
                        WorldLog.Once("GamePathWorld.SafeFallSpeed", e);
                        return 2f * body.jumpSpeed;
                    }
                }
            }

            /// <summary>行走稳态采样：grounded &amp;&amp; standing 且 |vx| 明显在走时，EMA 累积（忽略静止/微动/空中）。</summary>
            private float _walkSpeed;
            internal void SampleMovement()
            {
                Body body = PathBox.Body();
                if (body == null || body.rb == null) return;
                if (!body.grounded || !body.standing) return;
                float vx = Mathf.Abs(body.rb.velocity.x);
                if (vx <= 0.3f) return;
                _walkSpeed = _walkSpeed <= 0.01f ? vx : _walkSpeed * 0.7f + vx * 0.3f;
            }

            // ---- 缓存 ----

            private CellInfo GetCell(int x, int y)
            {
                long key = Key(x, y);
                CellInfo info;
                if (_cells.TryGetValue(key, out info)) return info;

                info = Evaluate(x, y);
                if (_cells.Count >= CacheCap) _cells.Clear();   // 淘汰策略：整体清空（理由见 CellInfo 上的估算注释）
                _cells[key] = info;
                return info;
            }

            /// <summary>键 = (x &lt;&lt; 32) | y，负坐标也唯一；不用字符串/元组，避免每格分配。</summary>
            private static long Key(int x, int y)
            {
                return ((long)x << 32) | (long)(uint)y;
            }

            private bool InBounds(int x, int y)
            {
                return x >= 0 && y >= 0 && x < _width && y < _height;
            }

            // ---- 单格评估（只在缓存未命中时跑）----

            private CellInfo Evaluate(int x, int y)
            {
                CellInfo info = default(CellInfo);
                Vector2 center = CellCenter(x, y);

                info.Breakable = BreakableAt(x, y);
                info.Health = BlockHealthAt(x, y);
                // 岩浆的方块侧成分（见 IsLava）：液体侧每次都活读，方块侧按格缓存。
                info.Hot = HotAt(x, y);
                info.HotBelow = HotAt(x, y - 1);
                info.HasClimb = TryFindClimb(center, out info.ClimbBottom, out info.ClimbTop);

                // 只缓存固体几何（D9）：液体活读，Kind 由 KindOf 即时合成（水优先于藤蔓）。
                bool solid = OverlapsTerrain(center, ProbeSize);
                info.Solid = solid;

                if (!solid)
                {
                    if (PlaceFits(center, _box.Width, _box.Height))
                    {
                        info.Fits = true;
                    }
                    else if (PlaceFits(center, _box.Width, _box.CrouchHeight))
                    {
                        info.Fits = true;
                        info.NeedsCrouch = true;
                    }
                }

                // 实心格里谈不上落脚；水格下面照样可能是地，所以只排除 Solid。
                info.Footing = !solid && FootingAt(center, _box.Width);
                return info;
            }

            /// <summary>站位是否放得下：玩家箱（宽 × 高）的箱底从格底抬起 GroundGap（物理接触间隙），
            /// 高度相应减掉同一值，箱顶与「贴格底放」持平。站立放不下就试蹲伏高（H × 0.5），都放不下返回 false。</summary>
            private bool PlaceFits(Vector2 center, float width, float height)
            {
                float w = width - BoxTolerance;
                float h = height - BoxTolerance - GroundGap;
                if (w <= 0f || h <= 0f) return false;
                float bottom = center.y - 0.5f + GroundGap;
                Vector2 boxCenter = new Vector2(center.x, bottom + h * 0.5f);
                return !OverlapsTerrain(boxCenter, new Vector2(w, h));
            }

            /// <summary>
            /// 落脚检测：姿势照抄 Body::HandleGroundedState（IL_0002-00a8）——origin = 箱中心、size = 宽 × 薄片、
            /// 方向 Vector2.down、掩码 GetMask("Ground")，只把整箱高换成薄片、把距离换成 0.5 + 容差（见 FootingReach）。
            /// </summary>
            private bool FootingAt(Vector2 center, float width)
            {
                Vector2 size = new Vector2(width * 0.9f, FootingThickness);
                RaycastHit2D hit = Physics2D.BoxCast(center, size, 0f, Vector2.down, FootingReach, GroundMask());
                return hit.collider != null && !IsPlayerCollider(hit.collider);
            }

            private bool OverlapsTerrain(Vector2 center, Vector2 size)
            {
                int n = Physics2D.OverlapBoxNonAlloc(center, size, 0f, Hits, GroundMask());
                for (int i = 0; i < n; i++)
                {
                    Collider2D hit = Hits[i];
                    if (hit == null || IsPlayerCollider(hit)) continue;
                    return true;
                }
                return false;
            }

            /// <summary>排除玩家自身：掩码只取 Ground、玩家在 Player/Body 层，正常不会命中；仍然过滤是因为
            /// （a）掩码以后若放宽，（b）挂玩家身上又在 Ground 层的随身物不该把脚下判成「放不下」。
            /// 按 Body 实例重建一次 id 集合，之后只做 HashSet 查。</summary>
            private bool IsPlayerCollider(Collider2D collider)
            {
                Body body = _boxBody;
                if (body == null) return false;
                if (!ReferenceEquals(body, _playerOwner))
                {
                    _playerOwner = body;
                    _playerColliders.Clear();
                    Collider2D[] own = body.GetComponentsInChildren<Collider2D>(true);
                    for (int i = 0; i < own.Length; i++)
                        if (own[i] != null) _playerColliders.Add(own[i].GetInstanceID());
                }
                return _playerColliders.Contains(collider.GetInstanceID());
            }

            // ---- 游戏侧原始值 ----

            /// <summary>
            /// 液体（W4）：**凡流体网格非零即 Liquid**。不再把 id6（magma，HasWetLiquid 的"不湿"例外）折成 0 ——
            /// 折叠会把水下格判成 Air 干地，玩家实际在水下、规划却当干地并从那里发起挖边（"沉底挖底"的分类洞根因）。
            /// 危险口径仍另读 RawLiquidAt（BurningLiquid 看见 id6/7）。数组可能比世界小（生成早期），越界当无液体。
            /// </summary>
            private static byte LiquidAt(int x, int y)
            {
                return RawLiquidAt(x, y);
            }

            /// <summary>液体字节原值（不做「不湿」过滤）：危险判据要看见 id 6（岩浆）。</summary>
            private static byte RawLiquidAt(int x, int y)
            {
                FluidManager fluids = FluidManager.main;
                if (fluids == null) return 0;
                byte[,] grid = fluids.fluid;
                if (grid == null) return 0;
                if (x < 0 || y < 0 || x >= grid.GetLength(0) || y >= grid.GetLength(1)) return 0;
                return grid[x, y];
            }

            /// <summary>攀爬：Climbable 是一维折线（GetGrabInfo IL_0023-00d6 对每段求投影），判据 = 格心到折线
            /// 距离 ≤ 0.6。bounds 先预筛：CalculateTotalLength IL_0077-00c6 把每个折线点 Encapsulate 进去。</summary>
            private static bool TryFindClimb(Vector2 center, out float bottomY, out float topY)
            {
                bottomY = 0f;
                topY = 0f;
                List<Climbable> all = Climbable.allClimbables;
                if (all == null || all.Count == 0) return false;

                float best = ClimbReach * ClimbReach;
                bool found = false;
                for (int i = 0; i < all.Count; i++)
                {
                    Climbable climbable = all[i];
                    if (climbable == null) continue;
                    List<Vector2> points = climbable.points;
                    if (points == null || points.Count < 2) continue;

                    Bounds bounds = climbable.bounds;
                    if (center.x < bounds.min.x - ClimbReach || center.x > bounds.max.x + ClimbReach) continue;
                    if (center.y < bounds.min.y - ClimbReach || center.y > bounds.max.y + ClimbReach) continue;

                    for (int s = 0; s < points.Count - 1; s++)
                    {
                        Vector2 a = points[s];
                        Vector2 b = points[s + 1];
                        float sqr = (ClosestOnSegment(center, a, b) - center).sqrMagnitude;
                        if (sqr > best) continue;
                        best = sqr;
                        bottomY = Mathf.Min(a.y, b.y);
                        topY = Mathf.Max(a.y, b.y);
                        found = true;
                    }
                }
                return found;
            }

            /// <summary>可挖判据（id 与 BlockInfo 都从游戏自己的表读，不抄表）。</summary>
            /// <summary>方块耐久（BlockInfo.health）。空气/取不到 = 0：不参与挖掘定价。</summary>
            private static float BlockHealthAt(int x, int y)
            {
                WorldGeneration world = WorldGeneration.world;
                if (world == null) return 0f;
                try
                {
                    ushort id = world.GetBlock(new Vector2Int(x, y));
                    if (id == 0) return 0f;
                    BlockInfo info = world.GetBlockInfo(id);
                    return info != null && info.health > 0f ? info.health : 0f;
                }
                catch (Exception e)
                {
                    WorldLog.Once("GamePathWorld.BlockHealth", e);
                    return 0f;
                }
            }

            private static bool BreakableAt(int x, int y)
            {
                WorldGeneration world = WorldGeneration.world;
                if (world == null) return false;
                try
                {
                    ushort id = world.GetBlock(new Vector2Int(x, y));
                    if (id == 0 || id == IndestructibleAlloy || id == InfiniRock) return false;
                    BlockInfo info = world.GetBlockInfo(id);
                    if (info == null || info.health <= 0f) return false;
                    // 炽热方块（36 heatedrock health=80、39 mantle health=50000）也"有血量"，
                    // 但它们就是岩浆：允许挖等于给岩浆开一条隧道（挖穿 mantle 进地幔）。
                    // 岩浆默认禁行（MoveCosts.AllowLava=false），挖掘的兜底必须同一口径。
                    return !info.hot;
                }
                catch (Exception e)
                {
                    WorldLog.Once("GamePathWorld.Breakable", e);
                    return false;
                }
            }

            private static Vector2 ClosestOnSegment(Vector2 point, Vector2 a, Vector2 b)
            {
                Vector2 ab = b - a;
                float length = ab.sqrMagnitude;
                if (length < 1e-6f) return a;
                float t = Mathf.Clamp01(Vector2.Dot(point - a, ab) / length);
                return a + ab * t;
            }
        }

        /// <summary>一格的判据集合：KindOf / HasFooting / Fits / TryGetClimb / TryGetLiquid 共用同一条缓存。
        /// 冷格 = 1 次 OverlapBox（种类）+ 1 次 BoxCast（落脚）+ 1~2 次 OverlapBox（站立/蹲伏）≈ 3~4 次物理查询，
        /// 命中 = 1 次字典查。估算：A* 展开 1 万节点 × 8 邻居 = 8 万次邻居判定，邻居高度重叠，去重后冷格约
        /// 1.5~2.5 万 ⇒ 首次进图一次寻路约 5~9 万次物理查询；同区域反复寻路命中率 95%+。
        /// 上限 262144 超出整体清空：不做 LRU —— 访问局部性强，清空重填比维护淘汰链便宜。</summary>
        private struct CellInfo
        {
            public bool Solid;         // 格心是否实体地形（液体不缓存，KindOf 即时合成）
            public bool Footing;
            public bool Fits;
            public bool NeedsCrouch;
            public bool HasClimb;
            public bool Breakable;
            public float Health;       // BlockInfo.health（挖掘定价用；空气/不可挖 = 0）
            public bool Hot;           // 本格方块 BlockInfo.hot（炽热岩石）
            public bool HotBelow;      // 脚底那格方块 hot：站在上面就灼烧（Body::HandleGroundedState）
            public float ClimbBottom;
            public float ClimbTop;
        }
    }
}
