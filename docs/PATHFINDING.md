# PATHFINDING —— Baritone 骨架取证 + 本游戏移动/地形事实 + 2D 移植映射

> 取证方式：Baritone 源码直读（./Baritone，Java）；游戏侧用 Tools/AsmScan 反编译
> D:/SteamLibrary/steamapps/common/Casualties Unknown/CasualtiesUnknown_Data/Managed/Assembly-CSharp.dll。
> 每条结论后附 file:line 或 AsmScan 命令 + IL 片段。
> 标记：【已证】= 源码/IL 直接可见；【推断】= 由已证事实推出但未运行期确认；【待运行期验证】= 值在 prefab/Inspector 或运行时设置里，静态读不到，给出验证方法。

AsmScan 用法（先 cd Tools/AsmScan）：

    dotnet bin/Release/net8.0/AsmScan.dll <types|members|find|calls|fld|str|il> <正则> [上限]
    # il 的第三个参数是"最大指令数"，默认 60；看全传 2000

（源码 Tools/AsmScan/Program.cs:119-137：il 模式按 类型全名::方法名 精确切分，类型用 ^...$ 锚定、
方法按名字精确匹配，maxIns = limit > 0 ? limit : 60。）

---

## 一、Baritone 的算法骨架

### 1.1 主循环（AStarPathFinder）

| 事实 | 证据 |
| --- | --- |
| 主循环条件：open set 非空 ∧ 未超"空 chunk 抓取"上限 ∧ 未取消 | Baritone/src/main/java/baritone/pathing/calc/AStarPathFinder.java:83 |
| **没有 maxNodes 节点预算**；节点规模由超时 + pathingMaxChunkBorderFetch 约束 | 同上 79-83 |
| 超时检查每 64 个节点一次（timeCheckInterval = 1 << 6） | 同上 79, 84-89 |
| 起点 cost = 0、combinedCost = 启发值 | 同上 56-57 |
| 目标判定在出堆之后、扩展之前 | 同上 95-101 |
| 邻居枚举 = Moves.values() 全表 | 同上 82, 102 |
| 松弛条件 neighbor.cost - tentativeCost > minimumImprovement（默认 0.01） | 同上 167；AbstractNodeCostSearch.java:83 |
| 已在 open set → decrease-key（openSet.update），否则 insert | 同上 171-175 |
| 每个系数各维护一个 best-so-far | 同上 176-185 |

    // AStarPathFinder.java:83-101
    while (!openSet.isEmpty() && numEmptyChunk < pathingMaxChunkBorderFetch && !cancelRequested) {
        if ((numNodes & (timeCheckInterval - 1)) == 0) {      // 每 64 节点
            long now = System.currentTimeMillis();
            if (now - failureTimeoutTime >= 0 || (!failing && now - primaryTimeoutTime >= 0)) break;
        }
        PathNode currentNode = openSet.removeLowest();
        mostRecentConsidered = currentNode;
        numNodes++;
        if (goal.isInGoal(currentNode.x, currentNode.y, currentNode.z)) {
            return Optional.of(new Path(realStart, startNode, currentNode, numNodes, goal, calcContext));
        }

    // AStarPathFinder.java:165-185
    PathNode neighbor = getNodeAtPosition(res.x, res.y, res.z, hashCode);
    double tentativeCost = currentNode.cost + actionCost;
    if (neighbor.cost - tentativeCost > minimumImprovement) {     // neighbor.cost 初值 = COST_INF
        neighbor.previous = currentNode;
        neighbor.cost = tentativeCost;
        neighbor.combinedCost = tentativeCost + neighbor.estimatedCostToGoal;
        if (neighbor.isOpen()) openSet.update(neighbor); else openSet.insert(neighbor);
        for (int i = 0; i < COEFFICIENTS.length; i++) {
            double heuristic = neighbor.estimatedCostToGoal + neighbor.cost / COEFFICIENTS[i];
            if (bestHeuristicSoFar[i] - heuristic > minimumImprovement) { ... bestSoFar[i] = neighbor; ... }
        }
    }

**open / closed set 的真实形态**（最容易照抄错的一点）：

* closed set 不存在。节点是否活跃 = heapPosition != -1；出堆时 result.heapPosition = -1 即天然关闭
  （pathing/calc/openset/BinaryHeapOpenSet.java:103，pathing/calc/PathNode.java:85-87）。
* open set 是手写二叉堆：初始容量 1024 起倍增，数组下标从 1 开始，节点自带 heapPosition 做 decrease-key
  （BinaryHeapOpenSet.java:34, 46-53, 60-85）。
* 去重靠 Long2ObjectOpenHashMap<PathNode>，key = BetterBlockPos.longHash(x,y,z)
  （AbstractNodeCostSearch.java:51, 171-178）。
* 取消：cancelRequested 标志位（AbstractNodeCostSearch.java:61, 95-97），循环头即退出；
  calculate() 里再判 cancelRequested → CANCELLATION（同上 100-139）。
* 多档"努力程度"：COEFFICIENTS = {1.5, 2, 2.5, 3, 4, 5, 10}（同上 69），每个系数一个 bestSoFar[i]，
  最终取"跑够 MIN_DIST_PATH = 5 格"的最好一条（同上 74, 190-224）。系数 >= 3 时作者自己会告警"路径很烂"（206-208）。

### 1.2 PathNode 的代价口径

    // pathing/calc/PathNode.java:35-83
    public final int x, y, z;
    public final double estimatedCostToGoal;   // = goal.heuristic(x,y,z)，构造时算好，之后不变
    public double cost;                        // start→here，初值 ActionCosts.COST_INF
    public double combinedCost;                // cost + estimatedCostToGoal，堆排序键
    public PathNode previous;
    public int heapPosition;                   // -1 = 不在 open set（即已关闭）

* 没有单独的 heuristic 字段——启发式就是 estimatedCostToGoal（缓存，因为 goal.heuristic 每节点会被重复调用）。
* 构造时对 NaN 启发式直接抛异常（PathNode.java:71-78），这是最值得照抄的防御。

### 1.3 Path 的回溯与缓存

* 回溯：从终点沿 previous 链上溯、再倒序（pathing/calc/Path.java:79-86, 103-105）。
* 每段代价 = 相邻节点 cost 之差（Path.java:118）：double cost = nodes.get(i + 1).cost - nodes.get(i).cost;
* 再用 Moves 反查该段属于哪个 Movement，并把代价校正为两者较小值（Path.java:129-143）：

      move.override(Math.min(move.calculateCost(context), cost));   // Path.java:136

  注释写明动机：缓存计算与真实执行之间可能已变化，取更严格的那个。
* 后处理：postProcess() 组装 movements → cutoffAtLoadedChunks → staticCutoff
  （Path.java:146-164；AbstractNodeCostSearch.java:106-130）。
* "缓存"不在 Path 上，而在 Movement 与 CalculationContext：
  Movement.cost 惰性缓存（movement/Movement.java:84-96）、validPositionsCached（104-110）、
  toBreakCached / toPlaceCached / toWalkIntoCached（260-284）、
  方块属性走 context.precomputedData（movement/MovementHelper.java:122-127, 475-480）。

### 1.4 Goal 家族契约

接口只有两个方法（Baritone/src/api/java/baritone/api/pathing/goals/Goal.java:38, 48）：

    boolean isInGoal(int x, int y, int z);
    double heuristic(int x, int y, int z);   // 必须是"下界"才 admissible

| Goal | isInGoal | heuristic | 证据 |
| --- | --- | --- | --- |
| GoalBlock | 三点全等 | GoalYLevel.calculate(0,yDiff) + GoalXZ.calculate(xDiff,zDiff) | GoalBlock.java:58-68, 108-118 |
| GoalXZ | 只比 x,z | (diagonal*√2 + straight) * costHeuristic | GoalXZ.java:56-65, 97-116 |
| GoalYLevel | 只比 y | 下降 FALL_N_BLOCKS_COST[2]/2 * dy；上升 dy * JUMP_ONE_BLOCK_COST；相等 0 | GoalYLevel.java:40-59 |
| GoalNear | 半径球内（rangeSq） | 直接委托 GoalBlock.calculate | GoalNear.java:42-55 |
| GoalComposite | 任一子 goal 满足 | 取所有子 goal 的最小值 | GoalComposite.java:41-58 |

**admissible 判定（别照抄错）**：

* GoalXZ.calculate 末尾乘了 BaritoneAPI.getSettings().costHeuristic.value，源码注释写着 // big TODO tune
  （GoalXZ.java:115）。**只有 costHeuristic == 1.0 时**这套启发式才与代价模型同尺度、才谈得上 admissible；
  调大它就是加权 A*（次优但更快）。GoalBlock / GoalNear 复用 GoalXZ，同样受影响。
* GoalYLevel 用的是"下落两格成本的一半"和"跳一格成本"，都是**代价模型内的下界近似**而非精确值
  （GoalYLevel.java:49-59）——它 admissible 的前提是 Movement 的上升/下降成本确实 >= 这两个常数。
* GoalNear.heuristic()（无参那个）是在球内打网格找"球内最大值 < 球外最小值"，返回安全下界
  （GoalNear.java:58-83），供 PathingBehavior 做预算，与逐点 heuristic 不是一回事。

### 1.5 Movement 契约与 Moves 注册表

    // movement/Movement.java:80-110
    public double getCost() { return cost; }
    public double getCost(CalculationContext context) { if (cost == null) cost = calculateCost(context); return cost; }
    public abstract double calculateCost(CalculationContext context);
    public void override(double cost) { this.cost = cost; }
    protected abstract Set<BetterBlockPos> calculateValidPositions();
    public Set<BetterBlockPos> getValidPositions() { ... }   // 执行期"我还在合法位置吗"

* **搜索期不是"调 Movement 求邻居"**，而是 Moves 枚举表 + apply(context,x,y,z,MutableMoveResult) 纯函数求值
  （Moves.java:348-356）：result.x/y/z = 偏移、result.cost = cost(...)；动态偏移的类型自己 override apply。
* 执行期才 apply0(context,src) 造 Movement 对象（Moves.java:346）。
* 两种偏移标志：dynamicXZ（下落/斜向/跑酷的实际落点要算）与 dynamicY（Moves.java:327-340），
  A* 主循环对它们有专门断言校验（AStarPathFinder.java:135-159）。

**Moves 注册表 = 22 项**（Moves.java:31-325）：

| 组 | 项 | offset |
| --- | --- | --- |
| 竖直 | DOWNWARD / PILLAR | (0,-1,0) / (0,+1,0) |
| 走 | TRAVERSE_NORTH/SOUTH/EAST/WEST | (0,0,-1)(0,0,+1)(+1,0,0)(-1,0,0) |
| 上台阶 | ASCEND_NORTH/SOUTH/EAST/WEST | (0,+1,-1)(0,+1,+1)(+1,+1,0)(-1,+1,0) |
| 下台阶/坠落 | DESCEND_EAST/WEST/NORTH/SOUTH | (±1,-1,0)(0,-1,±1)，dynamicY，落点更深时自动转 MovementFall（Moves.java:151-221） |
| 斜走 | DIAGONAL_NE/NW/SE/SW | (±1,0,±1)，dynamicXZ + dynamicY |
| 跑酷 | PARKOUR_NORTH/SOUTH/EAST/WEST | (0,0,-4)(0,0,+4)(+4,0,0)(-4,0,0)，**声明偏移 4 格**，实际距离运行时算 |

代价口径 ActionCosts（api/java/baritone/api/pathing/movement/ActionCosts.java），单位是 **tick（20/s）**：

    double WALK_ONE_BLOCK_COST    = 20 / 4.317;   // 4.633      :25
    double WALK_ONE_IN_WATER_COST = 20 / 2.2;     // 9.091      :26
    double LADDER_UP_ONE_COST     = 20 / 2.35;    // 8.511      :28
    double SPRINT_ONE_BLOCK_COST  = 20 / 5.612;   // 3.564      :31
    double COST_INF               = 1000000;                   :46
    double FALL_1_25_BLOCKS_COST  = distanceToTicks(1.25);     :50
    double JUMP_ONE_BLOCK_COST    = FALL_1_25_BLOCKS_COST - FALL_0_25_BLOCKS_COST;   :64
    static double velocity(int ticks) { return (Math.pow(0.98, ticks) - 1) * -3.92; }  // :75-77

* 单元测试钉死数值：assertEquals(JUMP_ONE_BLOCK_COST, 3.1634, 0.00001)
  （Baritone/src/test/java/baritone/pathing/movement/ActionCostsTest.java:36）。
* 跳跃 + 走一步取二者较大：walk = Math.max(JUMP_ONE_BLOCK_COST, WALK_ONE_BLOCK_COST)
  （movement/movements/MovementAscend.java:127, 139）。
* 跑酷：可疾跑时 maxJump = 4，否则 3；从液体里不能起跳（MovementParkour.java:101-113）。
  距离→代价映射是写死的（MovementParkour.java:208-219）：

      case 2: return WALK_ONE_BLOCK_COST * 2;    // IDK LOL
      case 3: return WALK_ONE_BLOCK_COST * 3;
      case 4: return SPRINT_ONE_BLOCK_COST * 4;

**Favoring / backoff**：utils/pathing/Favoring.java（注意在 utils 包，不在 api 包）。就是一个
Long2DoubleOpenHashMap，默认返回 1.0；把**上一条路径**的每个位置放 backtrackCostFavoringCoefficient，
再加生物规避球（Favoring.java:39-54）。A* 里直接乘到 actionCost 上（AStarPathFinder.java:161-164）：

    if (isFavoring) actionCost *= favoring.calculate(hashCode);   // issue #18

注意：favored 之后的代价不再与启发式同尺度，所以 Path 组装时用 min(calculateCost, cost) 校正回真实代价
（回到 1.3 的 Path.java:136）。这就是"backoff"在代价层面的语义。

### 1.6 2D 移植时必须改的设计点

1. **邻居表从 22 项砍到 8-12 项**：3D 的 6 向 + 4 斜 + 4 上台阶 + 4 下台阶 + 4 跑酷 + 2 竖直，在 2D 里
   "竖直"退化为"重力自动生效"，只剩 {左/右走, 上 1 台阶, 下台阶/坠落, 2 斜走, 2-3 格跑酷, 爬, 游}。
   PILLAR（原地垫块上柱）在 2D 无对应物，直接删。
2. **跳跃高度不再是常数 1.25**：Baritone 把 JUMP_ONE_BLOCK_COST 写死成 FALL_1_25 - FALL_0_25
   （ActionCosts.java:64），因为 MC 跳跃恒为 1.25 格。本游戏的跳高 = v²/(2g)，v 来自
   jumpSpeed × legSpeedMult × clamp01(1.45 - liquidSlipTime)（见 2.4），**是变量**（断腿/负重/口渴都改它）。
   移植时"能否上 1 格 / 2 格"必须由运行期算出的跳高决定，而不是常数表。
3. **Parkour 必须重写**：MovementParkour 的 2/3/4 格代价是 MC 疾跑跳跃曲线的经验值
   （MovementParkour.java:208-219 的 // IDK LOL 就是承认这点），且起跳判定依赖 MC 的 Input.SPRINT、
   jumpBoost、灵魂沙/岩浆块特判（MovementParkour.java:104-113）。本游戏没有"疾跑键"等价物、也没有 1.25 格
   跳跃曲线 → 只能按"起跳水平速度 × 滞空时间 >= 间隙"重算，且滞空时间要按实际 rb.velocity.x 与
   gravityScale（下落可能变 2.5，见 2.4）算。
4. **水的处理完全不同**：Baritone 用 WALK_ONE_IN_WATER_COST、assumeWalkOnWater、"从水里不能起跳"。本游戏水是
   FluidManager.fluid 的 byte 网格（8 种液体 id）+ LiquidAffect 组件施加物理效果，没有"泳速"常量可用 → 水的代价必须实测。
5. **代价单位要重定**：Baritone 1 单位 = 1 tick（20/s）。本游戏移动在 FixedUpdate 里，
   建议 1 单位 = 1 个 FixedUpdate 步（Time.fixedDeltaTime，【待运行期验证】，Unity 默认 0.02s）。
   照抄 tick 数值会得到"路径看起来对、代价比例错"的隐性 bug。
6. **无"方块可破坏"维度**：Baritone 的 positionsToBreak / toPlace / costOfPlacingAt 在本游戏里对应
   DamageBlock / SetBlock。若首版不做挖掘，所有 Movement 的 break/place 代价恒为 COST_INF
   （等价 Baritone 关闭 mining）——这是合法简化，但要显式声明。
7. **加载边界**：Baritone 用 calcContext.isLoaded(x,z) 跳 chunk（AStarPathFinder.java:105-111）。
   本游戏整张 worldBlocks 常驻内存（见 2.1），没有 chunk 加载问题 → 这一层整段删除，
   但**世界边界**必须显式当墙（GetBlock 会 clamp，见 2.1，clamp 会让"越界"看起来是可走的）。

---

## 二、本游戏的移动与地形事实（AsmScan 取证）

### 2.1 世界网格与坐标换算

    dotnet bin/Release/net8.0/AsmScan.dll members "^WorldGeneration$"

    ### WorldGeneration  :  UnityEngine.MonoBehaviour
      F public UInt32 width
      F public UInt32 height
      F public UInt32 chunkWidth
      F public UInt32 chunkHeight
      F private UInt16[0...,0...] worldBlocks
      F private Tilemap[0...,0...] chunks
      F public TileBase[] tiles
      F public static Int32 CHUNKSIZE
      F public Grid worldGrid
      P UInt32 halfWidth { get; }
      P UInt32 halfHeight { get; }
      P Int32 HALFCHUNKSIZE { get; }
      M public Vector2Int WorldToBlockPos(Vector2 pos)
      M public UInt16 GetBlock(Vector2Int pos)
      M public UInt16 GetBlock(Vector2 pos)
      M public Void SetBlock(Vector2Int pos, UInt16 block)

**一格 = 1 个世界单位。【已证】** —— WorldToBlockPos 只做平移，没有任何除数：

    --- public Vector2Int WorldGeneration::WorldToBlockPos(Vector2 pos)
        IL_0001: ldfld System.Single UnityEngine.Vector2::x
        IL_0007: call System.UInt32 WorldGeneration::get_halfWidth()
        IL_000e: add
        IL_000f: conv.i4                       // (int)(pos.x + halfWidth)
        IL_0011: ldfld System.Single UnityEngine.Vector2::y
        IL_0017: call System.UInt32 WorldGeneration::get_halfHeight()
        IL_001e: add
        IL_001f: conv.i4
        IL_0020: newobj System.Void UnityEngine.Vector2Int::.ctor(System.Int32,System.Int32)

交叉验证：WorldGeneration::Linecast（游戏自己的网格 DDA，做视线检测）用同一套换算 ——
IL_0024-0044 对起点算 (startWorld.x + halfWidth, startWorld.y + halfHeight)，IL_006d-0084 再
Mathf.FloorToInt 得格子索引。**1 单位 = 1 格，世界坐标原点在网格中心。**

| 事实 | 证据 |
| --- | --- |
| halfWidth = width * 0.5、halfHeight = height * 0.5 | il WorldGeneration::get_halfWidth IL_0001-000f；get_halfHeight 同构 |
| CHUNKSIZE = 64 | il WorldGeneration::.cctor IL_0000-0002：ldc.i4.s 64 / stsfld CHUNKSIZE |
| HALFCHUNKSIZE = CHUNKSIZE * 0.5 = 32 | il WorldGeneration::get_HALFCHUNKSIZE IL_0000-000c |
| width = chunkWidth * CHUNKSIZE、height = chunkHeight * CHUNKSIZE | il "WorldGeneration/<InstantiateWorld>d__222::MoveNext" IL_006a-0089 |
| worldBlocks 是 UInt16[width, height] 二维数组，索引 [x, y] | GetBlock IL_0001, 0038；唯一分配点在 InstantiateWorld |
| GetBlock 越界**静默 clamp**，不抛异常 | GetBlock IL_0006-003d：x/y 各 Math.Clamp(v, 0, width-1 / height-1) |

    --- public UInt16 WorldGeneration::GetBlock(Vector2Int pos)
        IL_0001: ldfld System.UInt16[0...,0...] WorldGeneration::worldBlocks
        IL_0008: call System.Int32 UnityEngine.Vector2Int::get_x()
        IL_0010: ldfld System.UInt32 WorldGeneration::width
        IL_0016: ldc.i4.1
        IL_0017: sub
        IL_0019: call System.Int64 System.Math::Clamp(...)     // 0 .. width-1
        IL_0021: call System.Int32 UnityEngine.Vector2Int::get_y()
        ...                                                    // 0 .. height-1
        IL_0038: call System.UInt16 System.UInt16[0...,0...]::Get(System.Int32,System.Int32)

**世界坐标 ↔ 格坐标**（移植时直接用这一对）：

    格 -> 世界中心 : world  = (blockX - halfWidth + 0.5, blockY - halfHeight + 0.5)
    世界 -> 格     : block  = ((int)(worldX + halfWidth), (int)(worldY + halfHeight))   // conv.i4 = 截断
    注：x + halfWidth 恒 >= 0，截断等价于 floor，不会踩到负数的坑

**格子 id 语义【已证，LOS 口径】**：Linecast 把 block == 0 或 block == 7 当作"空"：

    --- public Boolean WorldGeneration::Linecast(...)
        IL_0234: call System.UInt16 System.UInt16[0...,0...]::Get(System.Int32,System.Int32)
        IL_0239: stloc.s V_19
        IL_023b: ldloc.s V_19
        IL_023d: brfalse.s IL_0244        // block == 0 -> 视为透明
        IL_0241: ldc.i4.7
        IL_0242: bne.un.s IL_0249         // block != 7 -> 视为遮挡
        IL_0244: ldc.i4.1                 // 无遮挡

即 **0 = 空气，7 = 透明/可穿**（7 具体是什么方块【待运行期验证】：打印 WorldGeneration.world.tiles[7].name）。
**注意这不是碰撞口径** —— LOS 透明 != 可走，见 2.2。

**【待运行期验证】chunkWidth / chunkHeight**：这两个 public UInt32 字段在程序集内**没有任何写入点**
（fld "WorldGeneration::chunkWidth" 只有 read、无 WRITE），说明来自 Inspector/prefab。
验证：运行期打印 WorldGeneration.world.width / height / chunkWidth / chunkHeight。

### 2.2 碰撞：TilemapCollider2D（每 chunk 一个），Ground 层

**地形碰撞是 TilemapCollider2D，不是逐块 Collider。【已证】** —— InstantiateWorld 给每个 chunk 造一个
GameObject，装 Tilemap + TilemapRenderer + TilemapCollider2D：

    --- WorldGeneration/<InstantiateWorld>d__222::MoveNext
        IL_0199: ldstr "Chunk"
        IL_01a6: ldtoken UnityEngine.Tilemaps.Tilemap
        IL_01b3: ldtoken UnityEngine.Tilemaps.TilemapRenderer
        IL_01c0: ldtoken UnityEngine.Tilemaps.TilemapCollider2D
        IL_01cb: newobj System.Void UnityEngine.GameObject::.ctor(System.String,System.Type[])
        IL_01d4: ldc.i4.1
        IL_01d5: callvirt System.Void UnityEngine.GameObject::set_isStatic(System.Boolean)
        IL_01dc: ldc.i4.6
        IL_01dd: callvirt System.Void UnityEngine.GameObject::set_layer(System.Int32)      // ★ layer = 6
        IL_01e4: ldstr "BlockGround"
        IL_01e9: callvirt System.Void UnityEngine.GameObject::set_tag(System.String)
        ...
        IL_0208: ldc.r4 0.0005
        IL_020d: callvirt ...TilemapCollider2D::set_extrusionFactor(System.Single)
        IL_0213: ldc.i4.0
        IL_0214: callvirt ...TilemapCollider2D::set_useDelaunayMesh(System.Boolean)
        IL_0219: ldc.i4 99999
        IL_021e: callvirt ...TilemapCollider2D::set_maximumTileChangeCount(System.UInt32)

* chunk 层 = **layer 6**、tag "BlockGround"、isStatic = true、extrusionFactor = 0.0005、
  关闭 Delaunay 合并（保留逐块四边形，边缘更贴合）、maximumTileChangeCount = 99999（允许大量瓦片增量重建）。
* 全程序集对 TilemapCollider2D 的调用只有这 3 个 setter（calls "TilemapCollider2D|CompositeCollider2D" → TOTAL=3），
  且没有 CompositeCollider2D → **碰撞体是 tile 级四边形集合**。

**Ground 层包含什么【已证 = 层名字符串；索引映射待验证】**：LayerMask.GetMask(String[]) 的实参全是字面量
"Ground"，30+ 处（Body::Stand / PlaceBody / Attack / TryStepUp / HandleGroundedState / HandlePhysics /
HandleVisuals、WorldGeneration::DistributeEntities / GenerateLifePods 等）。同族层名还有 "Wall"
（Body::HandleVisuals）、"BlockGround"（tag，Body::Attack）、"Player" / "Body" / "Item"。
**【待运行期验证】** LayerMask.NameToLayer("Ground") == 6 ？静态只能证"chunk 用 6 + tag BlockGround +
所有地形查询都用 GetMask(Ground)"，两者一致是很强的推断但不是同一份数据。验证：打印一次
LayerMask.NameToLayer("Ground")。

**Physics2D 能否可靠查询地形：能，游戏自己就是这么做的。【已证】** 精确照抄
Body::HandleGroundedState 的探针写法（全程序集最标准的地面检测）：

    --- private Void Body::HandleGroundedState()
        IL_0002: call UnityEngine.Transform UnityEngine.Component::get_transform()
        IL_0008: callvirt UnityEngine.Vector3 UnityEngine.Transform::get_position()
        IL_000d: call UnityEngine.Vector2 UnityEngine.Vector2::op_Implicit(UnityEngine.Vector3)
        IL_0013: ldfld UnityEngine.BoxCollider2D Body::col
        IL_0018: callvirt UnityEngine.Vector2 UnityEngine.Collider2D::get_offset()
        IL_001d: call UnityEngine.Vector2 UnityEngine.Vector2::op_Addition   // origin = tf.position + col.offset
        IL_0023: ldfld System.Boolean Body::standing
        IL_003a: ldc.r4 0.25                                                 // 非站立(ragdoll): size = (w, 0.25)
        ...
        IL_0070: call UnityEngine.Vector2 UnityEngine.Vector2::get_down()
        IL_007b: ldc.r4 3.5                                                  // 非站立: distance = 3.5
        IL_008a: callvirt System.Single UnityEngine.BoxCollider2D::get_edgeRadius()
        IL_008f: ldc.r4 0.2
        IL_0094: add                                                         // 站立: distance = edgeRadius + 0.2
        IL_009d: ldstr "Ground"
        IL_00a3: call System.Int32 UnityEngine.LayerMask::GetMask(System.String[])
        IL_00a8: call UnityEngine.RaycastHit2D UnityEngine.Physics2D::BoxCast(
                   Vector2 origin, Vector2 size, Single angle, Vector2 dir, Single distance, Int32 layerMask)

同一函数 IL_00af-016b 用同样参数对 Vector2.right / Vector2.left 各做一次 BoxCast
（distance = edgeRadius + 0.1）—— 即**左右贴墙检测**。这就是 autopilot 该复用的三探针。

可靠性与坑：

1. 【已证】地形查询一律走 LayerMask.GetMask("Ground")；Body::HandlePhysics → Physics2D::OverlapBox、
   Body::Attack → BoxCastAll / Linecast / RaycastAll、PlayerCamera::HandleBlockPlaceGhost → Linecast 都在用
   （calls "Physics2D::(Overlap|BoxCast|Raycast|Linecast)" → TOTAL=69）。
2. 【推断】TilemapCollider2D 的几何重建发生在 SetBlock/UpdateTile 之后、下次物理步之前；
   **同一帧内刚写完方块立刻用物理查询**可能拿到旧几何。所以规划期走 worldBlocks（内存数组，立即生效），
   执行期/落地检测才走 Physics2D。
3. 推荐双通道：
   * 规划期 solidity = WorldGeneration.world.GetBlock(new Vector2Int(x, y)) + tiles[id] 的 collider 类型
     （【待运行期验证】：tiles 是 TileBase[]，程序集内**没有任何** colliderType 调用 ——
     calls "colliderType" → TOTAL=0 —— 说明碰撞形状是 Tile 资产在编辑器里配的）。
   * 执行期真假 = Physics2D.BoxCast / OverlapBox + LayerMask.GetMask("Ground")，参数照上面那段 IL。

### 2.3 玩家碰撞箱：Body.col，尺寸来自 prefab，蹲伏减半

    --- private Void Body::Awake()
        IL_001b: call !!0 UnityEngine.Component::GetComponent<UnityEngine.BoxCollider2D>()
        IL_0020: stfld UnityEngine.BoxCollider2D Body::col
        ...
        IL_0084: ldfld UnityEngine.BoxCollider2D Body::col
        IL_008a: callvirt UnityEngine.Vector2 UnityEngine.BoxCollider2D::get_size()
        IL_008f: stfld UnityEngine.Vector2 Body::origColSize        // ★ 尺寸只是被"抄一份"，不是被设置

* **谁设置 size？没有人。** calls "BoxCollider2D::set_size" → **TOTAL=1，唯一一处是 Body::HandlePhysics**
  （蹲伏）；calls "BoxCollider2D::set_offset" → **TOTAL=0**（offset 用 Collider2D::set_offset 设，见下）。
  ⇒ 站立尺寸是 prefab 上的 col.size，代码只在 Awake 抄进 origColSize。
* **是否随 charType 变？【推断：是，通过不同 prefab】** Body::charType（public Int32）在程序集内
  **只有读、没有写**（AsmScan fld "Body::charType" → read 41 处 / WRITE 0 处），说明它同样是 prefab 序列化值；
  不同 charType 用不同人物 prefab → 不同 col.size。charType 的用途是本地化文本索引
  （Locale::GetCharacter(String) IL_0001-0010 拿 PlayerCamera.main.body.charType 索引
  Language::character[chr]），与物理无关。

* **蹲伏的精确公式【已证】**（Body::HandlePhysics）：

        IL_024f: ldfld UnityEngine.BoxCollider2D Body::col
        IL_0256: ldfld UnityEngine.Vector2 Body::origColSize
        IL_0261: ldc.r4 1
        IL_0266: ldc.r4 0.5
        IL_026b: newobj UnityEngine.Vector2::.ctor(System.Single,System.Single)
        IL_0270: call UnityEngine.Vector2 UnityEngine.Vector2::op_Multiply   // origColSize * (1, 0.5)
        IL_027b: call UnityEngine.Vector2 UnityEngine.Vector2::Lerp          // Lerp(orig, orig*(1,.5), crouchAmount)
        IL_0280: callvirt System.Void UnityEngine.BoxCollider2D::set_size(UnityEngine.Vector2)
        ...
        IL_028b: call UnityEngine.Vector2 UnityEngine.Vector2::get_zero()
        IL_0296: ldflda UnityEngine.Vector2 Body::origColSize
        IL_029b: ldfld System.Single UnityEngine.Vector2::y
        IL_02a0: neg
        IL_02a1: ldc.r4 0.25
        IL_02a6: mul
        IL_02a7: newobj UnityEngine.Vector2::.ctor(System.Single,System.Single)   // (0, -origH*0.25)
        IL_02b2: call UnityEngine.Vector2 UnityEngine.Vector2::Lerp               // Lerp(zero, 上式, crouchAmount)
        IL_02b7: callvirt System.Void UnityEngine.Collider2D::set_offset(UnityEngine.Vector2)

    即：
    col.size   = Lerp(origColSize, (origW, origH * 0.5), crouchAmount)
    col.offset = Lerp((0, 0),        (0, -origH * 0.25), crouchAmount)

crouchAmount 是 [0,1] 的 public float，被三处夹住（Body::HandlePhysics IL_01e2-024a）：
Lerp(crouchAmount, 0, dt*6)（松手回弹）、Max(crouchAmount, 1 - energy)、
Max(crouchAmount, (harmer.timeWasStill - 25) * 0.1)。

**与用户给的尺寸表对照（重要，别直接写进代码）**：

| 来源 | 站立高 | 蹲伏高 | 与 H/2 是否自洽 |
| --- | --- | --- | --- |
| 用户给的表 | 5.2 / 4.45 / 5.4 | 2.7 / 2.3 / 2.8 | 5.4/2 = 2.7 对；4.45/2 = 2.225 约 2.3（差 0.075）；5.2/2 = 2.6 != 2.8 不符 |

公式是**严格的 H × 0.5**，所以要么表里的站立高有误，要么蹲伏高不是 crouchAmount == 1 的稳态值
（例如 Max(crouchAmount, 1 - energy) 让 crouchAmount 停在 0.9 附近：Lerp(H, H/2, 0.9) = 0.55H，
对 5.2 得 2.86，对 4.45 得 2.45）。**【待运行期验证】** 验证方法（只看，不改代码）：

    var b = PlayerCamera.main.body;
    // 站立: b.origColSize ；蹲下时: b.col.size / b.col.offset / b.crouchAmount
    // 同时打印 b.charType，建立 charType <-> origColSize 表

**结论：实现里只认运行期读到的 origColSize，不要把 1.8×5.2 这类数字硬编码。**

### 2.4 跳跃与重力

**Body::Jump() 的门禁与结果【已证】**（il Body::Jump 2000）：

        IL_0000: ldfld System.Boolean Body::standing            // 必须 standing
        IL_000c: ldfld System.Single Body::jumpCooldown
        IL_0016: bgt.un IL_056a                                 // jumpCooldown > 0 直接返回
        IL_001c: ldfld System.Boolean Body::forceWalk  -> brtrue 返回
        IL_0027: ldfld System.Boolean Body::movingAllowed -> brfalse 返回
        ...                                                     // 累乘每件装备 ItemInfo::jumpHeightMultChange + 1
        IL_0088: ldloc.0 / ldc.r4 0.25 / add                    // hasCargo: 倍率 + 0.25
        IL_0091: ldfld System.Boolean Body::grounded
        IL_0099: ldfld Climbable Body::currentClimbable         // 或挂在可攀物上
        IL_00a6: ldfld System.Single Body::timeSinceGrounded
        IL_00ab: ldc.r4 0.11  -> ble.s                          // 或离地 <= 0.11s（土狼时间）
        IL_00b3: ldfld LiquidAffect Body::bodyAffect / wasWater // 或刚在水里
        IL_00c3: ldc.r4 0.25 / stfld Body::jumpCooldown          // 起跳后 cooldown = 0.25
        IL_00e1: ldfld UnityEngine.Rigidbody2D Body::rb
        IL_0150: callvirt UnityEngine.Vector2 UnityEngine.Rigidbody2D::get_velocity()
        IL_015b: call System.Single Body::get_actualJumpSpeed()
        IL_0160: ldloc.0 / mul                                   // v.y = actualJumpSpeed * 倍率
        IL_0167: callvirt Rigidbody2D::set_velocity

**起跳竖直速度【已证】**（Body::get_actualJumpSpeed）：

        IL_0001: ldfld System.Boolean Body::hasCargo -> brfalse IL_000f
        IL_0009: ldfld System.Single Body::jumpSpeed / ret        // 有货物: 直接用 jumpSpeed
        IL_0010: call System.Single Body::get_legSpeedMult()
        IL_0016: ldfld System.Single Body::jumpSpeed / mul
        IL_001c: ldc.r4 1.45
        IL_0022: ldfld System.Single Body::liquidSlipTime / sub
        IL_0028: call System.Single UnityEngine.Mathf::Clamp01
        IL_002d: mul / ret

    actualJumpSpeed = jumpSpeed * legSpeedMult * clamp01(1.45 - liquidSlipTime)     // hasCargo 时 = jumpSpeed

legSpeedMult = Mathf.Min 于 8 个因子（Body::get_legSpeedMult IL_0034-011f）：腿力均值、两腿断/脱臼（0.7）、
意识 consciousness*0.01、actualStaminaStrength、1 - temporarySlowdown、负重 currentWeightMovementMult、
体温 currentTemperatureMovementMult、饥饿曲线 foodMovementCurve；再乘 (1 - overEncumberance²)、
口渴（>125 时 ×0.9）、(1 + stimulantMultiplier)、(1 + 0.166*bonusMovement)。

**重力【已证】**：Body::FixedUpdate 每帧写 rb.gravityScale：

    --- private Void Body::FixedUpdate()
        IL_003d: callvirt UnityEngine.Vector2 UnityEngine.Rigidbody2D::get_velocity()
        IL_0042: ldfld System.Single UnityEngine.Vector2::y
        IL_004c: ble.un.s IL_0080                       // v.y <= 0 -> "1"
        IL_004f: ldfld System.Boolean Body::endedJump
        IL_0054: brfalse.s IL_0080
        IL_005c: ldfld System.Single UnityEngine.Vector2::y / ldc.r4 1 / beq.s   // moveDir.y == 1
        IL_0073: ldfld System.Single UnityEngine.Vector2::y
        IL_0079: ldfld System.Single Body::jumpSpeed
        IL_007e: ble.s IL_0087
        IL_0080: ldc.r4 1
        IL_0085: br.s IL_008c                           // gravityScale = 1
        IL_0087: ldc.r4 2.5
        IL_008c: callvirt UnityEngine.Rigidbody2D::set_gravityScale   // 松手急坠 = 2.5

    gravityScale = 2.5  若 (v.y > 0 && endedJump && moveDir.y != 1 && v.y > jumpSpeed)
                 = 1    其余

**估算公式（cost 模型直接用）**：

    g      = |Physics2D.gravity.y| * gravityScale        // 默认 9.81；jump-cut 后 24.525
    h_max  = (actualJumpSpeed * itemMult)^2 / (2g)        // 纯竖直跳高
    t_up   = v / g ,  t_air ~= 2v/g                       // 无 jump-cut
    跳距    ~= v.x * t_air    （v.x = 起跳瞬间水平速度，见 2.9）

【待运行期验证】Body.jumpSpeed 的真实数值：fld "Body::jumpSpeed" 显示唯一 WRITE 在
Item/<>c::<SetupItems>b__43_53（某物品 lambda），**没有任何代码给玩家 Body 赋 jumpSpeed** → prefab 序列化值。
验证：打印 PlayerCamera.main.body.jumpSpeed、get_actualJumpSpeed()、rb.gravityScale，
并实测"站立平地跳一次的最大 Δy"。

### 2.5 攀爬：Climbable 折线 + Body 状态机

    dotnet bin/Release/net8.0/AsmScan.dll members "^Climbable$"

    ### Climbable  :  UnityEngine.MonoBehaviour
      F public List points                // List<Vector2>，折线顶点
      F private List segmentLengths
      F public Single totalLength
      F public Single downwardsVelocity
      F public Bounds bounds
      F public static List allClimbables
      F public Single lastStartedClimbing
      F public AudioClip[] climbSounds
      F public Boolean autoSet
      F public Boolean localPoints
      M public static Climbable GetClosestClimbable(Vector2 playerPos)
      M public Vector2 GetPositionAtDistance(Single dist)
      M public ClimbableGrabInfo GetGrabInfo(Vector2 worldPos)
      M public Void CalculateTotalLength()

* GetClosestClimbable：遍历 allClimbables，取 bounds.ClosestPoint(playerPos) 距玩家最近的那个，
  **没有距离阈值**（IL_0009-0071，从 float.MaxValue 起找最小）。
* GetGrabInfo(worldPos)：对每条线段 points[i] → points[i+1] 求投影参数
  t = clamp01(dot(worldPos - p0, seg) / |seg|²)，得最近点与 distanceToPlayer / pathDistance
  （IL_0023-00d6）。即**可攀物是一维折线**，抓取 = 找折线上最近点。

**Body 侧契约【已证】**：

    Body::HandlePhysics   -> Climbable::GetClosestClimbable     // 每帧找最近可攀物
    Body::StartClimbing   -> Climbable::GetGrabInfo             // 抓取时才求抓取信息
    Body::HandleClimbing  -> Climbable::GetGrabInfo / GetPositionAtDistance

    --- public Void Body::StartClimbing(Climbable climbable)
        IL_000b: ldfld Body::jumpCooldown / ldc.r4 0 / bgt.un -> 返回      // 冷却中不能抓
        IL_001b: call Time::get_time() / ldfld Climbable::lastStartedClimbing / sub
        IL_0027: ldc.r4 1.25 / ble.un -> 返回                              // 1.25s 内不能重抓同一根
        IL_0032: ldfld Climbable Body::currentClimbable -> brtrue 返回     // 已在攀爬
        IL_0052: callvirt ClimbableGrabInfo Climbable::GetGrabInfo(...)
        IL_0059: ldfld System.Single ClimbableGrabInfo::distanceToPlayer
        IL_005e: ldc.r4 1
        IL_0063: bge.un.s IL_00d5                                          // ★ 距离 >= 1.0 格 -> 失败
        IL_0067: stfld Climbable Body::currentClimbable
        IL_006e: ldfld ClimbableGrabInfo::pathDistance
        IL_0073: stfld System.Single Body::climbableProgress               // 沿折线的弧长进度
        IL_0079: ldfld System.Single UnityEngine.Vector2::y                // lastTimeStepVelocity.y
        IL_0084: stfld System.Single Body::climbVelocity                   // 以当前竖直速度接着爬
        IL_009a: stfld System.Single Body::jumpCooldown                    // 0.5

**什么物体生成 Climbable【已证 = 字符串；逐一对应待验证】**：str "vine|rope|ladder" 命中一批 prefab 路径，
全部由 WorldGeneration/<WorldPlaceEntities>d__200::MoveNext 生成：

    "Special/mushroomrope"   "Special/mushroomropeend"
    "Special/sandvinerope"   "Special/sandvinehook"
    "spicevine"              "spicevineceiling"
    "climbingropeextended"   "climbingrope"(物品)

即**藤蔓（spicevine / sandvine）与绳索（mushroomrope / climbingrope）**；程序集内**没有 "ladder" 字面量**
（AsmScan str "ladder" → TOTAL=0）→ 本游戏没有梯子。**【待运行期验证】** 这些 prefab 是否都挂了 Climbable：
打印 Climbable.allClimbables 里每个实例的 points.Count / bounds，并可反推"哪些格旁边可以爬"。

### 2.6 液体

    dotnet bin/Release/net8.0/AsmScan.dll members "^FluidManager$"

      F public static FluidManager main
      F public Byte[0...,0...] fluid
      F public static Dictionary WorldFluidToLiquidID
      M public Boolean Empty(Vector2Int pos) / Empty(Int32 x, Int32 y)
      M public Boolean HasLiquid(Vector2Int pos)
      M public Boolean HasWetLiquid(Vector2Int pos)
      M public Byte GetLiquid(Int32 x, Int32 y) / GetLiquid(Vector2 ps)
      M public Void SetLiquid(Int32 x, Int32 y, Byte type) / SetLiquid(Vector2 ps, Byte type)
      M public ValueTuple LiquidName(Vector2Int pos)
      M public ValueTuple WaterInfo(Vector2Int pos)
      M public Void DrinkLiquid(Vector2Int pos, Body body)
      M public Void StartFill(Vector2Int pos, Byte fill, Int32 max)
      M public Void SimulationStep()
      M public ValueTuple SimulationRange() / SimulationRangeIndex()

* **查某点是否在水里**：FluidManager.main.HasWetLiquid(WorldGeneration.world.WorldToBlockPos(pos))
  —— 一次 WorldToBlockPos + 一次数组读，O(1)。GetLiquid(Vector2) 的 IL 就是
  "WorldToBlockPos（IL_0006）→ Math.Clamp（IL_0019-004b）→ fluid[x,y]（IL_004c）"，与 worldBlocks 同一套索引。
* **液体类型枚举【已证】**（il FluidManager::.cctor）：

        ldc.i4.0 "water"     ldc.i4.1 "groundwater"   ldc.i4.2 "lumalgae"   ldc.i4.3 "oil"
        ldc.i4.4 "sap"       ldc.i4.5 "dirtywater"    ldc.i4.6 ""           ldc.i4.7 "redsludge"

  0 = water，1 = groundwater，2 = lumalgae，3 = oil，4 = sap，5 = dirtywater，6 = 空名字（非浸润），7 = redsludge。
* **"湿"的判定【已证】**（HasWetLiquid IL_000f-0031）：

      v > 0 && v != 6

  即 **id 6 是唯一"不湿"的液体**（无名字，【待运行期验证】是否为岩浆/虚空占位：
  打印 FluidManager.main.LiquidName(pos) 看它有没有名字）。
  > 后续已证（2025-12）：id 6 = **magma（岩浆）**，`FluidManager::LiquidName` IL_00da-00f3 把 6→"magma"、7→"redsludge"；`LiquidAffect::FixedUpdate` IL_0214-021b 对 id 6 直接按 damage 结算（skin 33.3/s、muscle 8/s）。所以寻路里岩浆是**硬闸门**（默认禁行，开关放行并按倍率折算），不是「水里的行走代价」。
* **没有密度/浮力 API【已证】**：AsmScan find "buoyancy|swim|density|floatForce" → TOTAL=0；
  浮力/游泳效果由组件 LiquidAffect 施加（LiquidAffect::wasWater、FluidManager::DrinkLiquid）。
  ⇒ 移植时**不能算"水里的行走代价"，只能实测**，或用 HasWetLiquid 给一个惩罚系数。
* **水下呼吸与 charType == 2【未定论】**：Body 有 inWater / breathing / bloodOxygen
  （find "breath|drown|oxygen|inWater"），但**没有任何一处把 charType 与呼吸/游泳联系起来**
  （fld "Body::charType" 的全部读点见 2.3，无一是 water/breath 逻辑）。若 charType == 2 表示某个非人角色，
  其"水下呼吸"差异应该也落在不同 prefab 上。**【待运行期验证】**：分别用 charType 0/1/2 的角色测
  Body.bloodOxygen 的水下衰减曲线。

### 2.7 终端：ConsoleScript 的命令入口

    dotnet bin/Release/net8.0/AsmScan.dll members "^ConsoleScript$"
    dotnet bin/Release/net8.0/AsmScan.dll il "ConsoleScript::TryExecuteCommand" 2000

      F public static List Commands          // List<Command>
      F public static ConsoleScript instance
      F public List logs
      F public List executedCommands
      F public Dictionary customBinds
      M private Void TryExecuteCommand(String[] args, Boolean addToLog)
      M public Void ExecuteCommand(String command)
      M public Void TryFinishCommandPart(String[] args)
      M private Void RunCommandString(String commandstr)
      M private Void AddCustomCommand(String[] args)
      M private Void CheckArgumentCount(String[] args, Int32 desired)
      M public Void RegisterAllCommands()

**参数切分与未知命令判定【已证】**：

    --- public Void ConsoleScript::ExecuteCommand(String command)
        IL_0002: ldc.i4.s 32                                     // ' '
        IL_0004: ldc.i4.1                                        // StringSplitOptions.RemoveEmptyEntries
        IL_0005: callvirt System.String[] System.String::Split(System.Char,System.StringSplitOptions)
        IL_000a: ldc.i4.1                                        // addToLog = true
        IL_000b: call System.Void ConsoleScript::TryExecuteCommand(System.String[],System.Boolean)

    --- private Void ConsoleScript::TryExecuteCommand(String[] args, Boolean addToLog)
        IL_0001: ldlen / brfalse.s IL_000e                        // args.Length == 0 -> 返回
        IL_0007: call System.Boolean System.String::IsNullOrEmpty // args[0] 空 -> 返回
        IL_0012: call Command ConsoleScript::SearchExact(System.String)   // ★ 未知命令判定点
        IL_0017: stloc.0 / IL_0018: ldloc.0 / brtrue.s IL_003d
        IL_001c: ldstr "<color=orange>Invalid command ..."
        IL_002e: call System.Void ConsoleScript::LogToConsole(System.String)
        IL_003c: ret                                              // ← 未知命令在此结束
        IL_003d: ldloc.0 / IL_003f: ldfld Command/Action Command::action
        IL_0045: callvirt System.Void Command/Action::Invoke(System.String[])   // 在 try 里
        IL_004c: stloc.1
        IL_004e: ... ldstr "Command ..." ldstr " failed: " ldloc.1 get_Message() ...
        IL_0080: call System.Void ConsoleScript::LogToConsole(System.String)     // catch -> 打日志

**调用方（决定补丁点）**【已证，calls "ConsoleScript::(ExecuteCommand|TryExecuteCommand|RunCommandString|AddCustomCommand)"】：

    ConsoleScript::Update           -> ConsoleScript::TryExecuteCommand   // 控制台里敲回车
    ConsoleScript::RunCommandString -> ConsoleScript::TryExecuteCommand   // 自定义绑定 bind
    ConsoleScript::ExecuteCommand   -> ConsoleScript::TryExecuteCommand   // 公开 API + Alert
    TerminalScript::OnUse           -> ConsoleScript::ExecuteCommand      // 场景里的终端机
    PreRunScript::Start             -> ConsoleScript::ExecuteCommand
    ConsoleScript::HandleBinds      -> ConsoleScript::RunCommandString

Update 里的回车分支（il ConsoleScript::Update，TryExecuteCommand 调用点前）：

    IL_01d1: ldc.i4.s 9      // Tab
    IL_01dc: call ConsoleScript::TryFinishCommandPart
    IL_01e1: ldc.i4.s 13     // ★ Enter
    IL_01eb: ldloc.0         // 已切好的 args
    IL_01ec: ldc.i4.1
    IL_01ed: call ConsoleScript::TryExecuteCommand(String[], Boolean)

**最适合拦截 "#" 前缀命令的补丁点**：

| 方案 | 目标 | 优点 | 缺点 |
| --- | --- | --- | --- |
| **A（推荐）** | ConsoleScript::TryExecuteCommand(String[] args, Boolean addToLog) 的 HarmonyPrefix：args[0] 以 "#" 开头则自己处理并 return false | 唯一漏斗，Update / RunCommandString / ExecuteCommand 三条入口全覆盖；在 IL_0012 SearchExact 之前截住，不会打 "Invalid command" 红字 | 方法是 private（Harmony 可补，但游戏升级时签名更脆） |
| B | ConsoleScript::ExecuteCommand(String) Prefix | public，签名稳定 | **漏掉控制台手打路径**（Update 直连 TryExecuteCommand），"#" 命令在控制台里会变成 Invalid command |
| C | 往 ConsoleScript.Commands 注册真 Command | 与游戏机制最一致（有补全/帮助） | Command / Command.Action 构造签名要额外取证；会成为全局可见命令 |

方案 A 的实现要点：args[0] 已是 "#xxx"；Split(' ', RemoveEmptyEntries) 保证 args[0] 非空；
return false 前自行记日志（LogToConsole 是 private，可用 ConsoleScript.instance 走 logs/UpdateLogScreen 或直接用 BepInEx Logger）。

### 2.8 中键（Mouse2）与输入阻断

* **程序集内没有 KeyCode.Mouse2 的引用【已证】**：calls "KeyCode::Mouse|Input::GetMouseButton" →
  唯一命中 AdaptiveButton::Update -> UnityEngine.Input::GetMouseButtonDown（UI 按钮，无键码常量）。
* **键位表是运行时字典，静态读不到绑定【已证】**：

    --- public static KeyCode KeyBinds::GetBind(String action)
        IL_0000: ldsfld System.Collections.Generic.Dictionary KeyBinds::cachedBinds
        IL_0008: callvirt System.Boolean ...::TryGetValue(!0,!1&)
        IL_000d: brfalse.s IL_0011
        IL_000f: ldloc.0 / ret                    // 命中 -> 该 KeyCode
        IL_0011: ldc.i4.0 / ret                   // 未绑定 -> KeyCode.None(0)

  cachedBinds 由 KeyBinds::CacheBind(SettingKeybind) 从玩家设置填（.cctor 只 new 一个空字典）。
  ⇒ **"Mouse2 是否与现有绑定冲突"必须运行期查**：

      foreach (var kv in KeyBinds.cachedBinds) if (kv.Value == KeyCode.Mouse2) log(kv.Key);
      // cachedBinds 是 private static，反射读

  动作名清单可从 il PlayerCamera::HandleInput 的 ldstr + KeyBinds::GetBind 序列拿到：
  pause、craft、iteminteract、woundview、speed1、speed2、speed3、right、left、up、down、switchhands、…
* **GUI 打开时的输入阻断已覆盖到什么程度【已证，读本地补丁源码 + AsmScan 复核】**：

| 补丁 | 目标 | 效果 |
| --- | --- | --- |
| Live/Patches/PlayerCameraPatches.cs:23-31, 42-52 | PlayerCamera::Update / LateUpdate Prefix | GUI 打开时整帧跳过 → 相机与 HandleInput（含 body.moveDir 归零/累加）全停 |
| Live/Patches/MinigameInputPatches.cs:24-34 | MinigameBase::Update Prefix | 小游戏读键全停 |
| Live/Patches/KeyBindPatches.cs:25-35 | KeyBinds::GetBind Prefix | 阻断时返回 KeyCode.None（if (!GameInputBlocker.Blocked) return true; ... return false;） |

  状态源是 Live/Patches/GameInputBlocker.cs:53-63（Blocked 属性；契约写在 12 行注释：
  Plugin.Update 每帧写 GameInputBlocker.Blocked = ClickGui.Visible）。

  **两个推论（对自动寻路很重要）**：

  1. **不要用 KeyBinds::GetBind 读自己的热键** —— GUI 打开时它被补丁打回 None（这正好也是"冲突 = 0"的天然保证）；
     中键热键请在自己的 driver Update 里直接 Input.GetMouseButtonDown(2)。
  2. **PlayerCamera::Update 被 Prefix 跳过时 body.moveDir 不会被清零**（清零写在 PlayerCamera::HandleInput
     IL_00f8-0121）。autopilot 若在 GUI 打开时仍写 moveDir，会残留上一帧的移动意图 → 阻断期间必须自己把
     moveDir 归零。

### 2.9 移动意图的唯一写入口（自动寻路必须知道）

fld "moveDir" 全量 17 处，**唯一执行赋值的地方是 PlayerCamera::HandleInput**（其余都是 ldflda 读分量或物理侧消费）：

    IL_00f8: ldfld Body PlayerCamera::body
    IL_00fe: ldflda UnityEngine.Vector2 Body::moveDir
    IL_0103: ldc.r4 0
    IL_0108: stfld System.Single UnityEngine.Vector2::x        // 每帧先归零
    IL_0113: ldflda UnityEngine.Vector2 Body::moveDir
    IL_0118: ldc.r4 0
    IL_011d: stfld System.Single UnityEngine.Vector2::y
    IL_0122: call System.Boolean PauseHandler::get_paused() -> brtrue IL_0136（返回）
    ...
    IL_0283: KeyBinds::GetBind("right") + Input::GetKey   // 之后按 right/left/up/down 累加

消费方是物理侧：Body::FixedUpdate / HandlePhysics / HandleGroundedState / TryStepUp / Jump / HandleClimbing
全部读 moveDir。⇒ autopilot 的两条路：

* **推荐**：自己的 driver 在 LateUpdate（晚于 PlayerCamera.Update）写 body.moveDir（public 字段，可直接写）；
  跳跃调 body.Jump()（public），攀爬调 body.StartClimbing(Climbable) / body.StopClimbing()。
* 或补丁 PlayerCamera::HandleInput Prefix：autopilot 激活时 return false 并自行写 moveDir
  （能顺带吃掉相机旋转等副作用，但耦合更紧）。

---

## 三、移植映射表（Baritone 概念 → 本游戏）

| Baritone 概念 | 证据 | 本游戏对应物 | 2D 简化后怎么做 | 缺数据时怎么退让 |
| --- | --- | --- | --- | --- |
| 世界网格 | Moves.java:31-325 的整数 offset | WorldGeneration.worldBlocks[x,y]，1 单位 1 格（2.1） | 节点 = Vector2Int；换算用 WorldToBlockPos / halfWidth | 越界：GetBlock 会 clamp（2.1）→ 自己在 [0,width-1]×[0,height-1] 之外直接判不可走 |
| Goal 接口 | Goal.java:38, 48 | 同构：bool IsInGoal(Vector2Int) + double Heuristic(Vector2Int) | 直接照抄；GoalXZ→横移目标，GoalYLevel→GoalDepth（本游戏"层"= 竖直 y，WorldGeneration.PlayerLayerDepthUnits 存在），GoalNear→GoalNear | 没有 costHeuristic 设置就固定 1.0，保证 admissible |
| GoalBlock 启发式 | GoalBlock.java:108-118 | 同构 | GoalDepth.calculate + GoalXZ.calculate，但 JUMP_ONE_BLOCK_COST 换成实测跳成本 | 跳高未测时先给"1 格 = 2 × 走一格"的保守值，标 TODO |
| ActionCosts 单位 | ActionCosts.java:25-64（20 tick/s） | 移动在 FixedUpdate（Time.fixedDeltaTime） | 1 单位 = 1 个 FixedUpdate 步（默认 0.02s） | 【待运行期验证】Time.fixedDeltaTime；不确定就统一用秒再乘常数 |
| 走一格 | WALK_ONE_BLOCK_COST = 20/4.317 | Body.rb 水平速度 + legSpeedMult（2.4） | cost = 1 / 实测水平速度，不做常数表 | 没有 actualMaxSpeed 的同名 getter → 用 rb.velocity.x 稳态采样 |
| 上 1 格（ASCEND×4） | MovementAscend.java:127；Moves.java:103-149 | actualJumpSpeed + gravityScale = 1（2.4） | 由 h_max = v²/2g 判定能否登 1 格；代价 = max(jumpCost, walkCost)（照抄 MovementAscend.java:127 的形状） | 跳高未测 → 先只允许"走/下"，跳跃类 Move 关闭（等价 Baritone allowJump = false） |
| 下 1 格（DESCEND×4） | MovementDescend.java:130, 159；Moves.java:151-221 | 重力自由落体，gravityScale 可能 2.5 | 落体时间 t = sqrt(2h/g)；cost = WALK_OFF_BLOCK + FALL(h) | 高度差 > 1 时统一按 MovementFall 处理（照抄 MovementFall.java:61-68 的形状） |
| 坠落（MovementFall） | MovementFall.java:61-68 | 同构；但本游戏有硬着陆伤害（Body::OnCollisionEnter2D 的 "hitgroundhard"） | 代价随高度增长 + 一个"伤害惩罚"维（Baritone 没有这一维） | 无伤害阈值数据 → 保守：超过 N 格不规划（N 待实测） |
| 跑酷（PARKOUR×4） | MovementParkour.java:104-113, 208-219 | 无疾跑键、无 1.25 格跳跃曲线 | 重写：maxGap = v.x × 滞空(2v/g)，代价按实际滞空 × 走速 | **不该照抄 2/3/4 格代价表**；数据不足时整组置 COST_INF |
| 爬（Baritone 无此 Move，靠 LADDER_* 常数走 Traverse） | ActionCosts.java:28-29 | Climbable 折线 + Body.climbVelocity / climbableProgress（2.5） | 新增 Move：ClimbUp / ClimbDown，沿折线弧长推进；入抓条件 grabDist < 1.0 且 jumpCooldown <= 0 | 无攀爬速度常量 → cost = 1 / climbVelocity（可能是负/0，需 clamp）或直接给固定值 |
| 游（Water 处理） | MovementParkour.java:101-103；WALK_ONE_IN_WATER_COST | FluidManager.HasWetLiquid（O(1)）+ LiquidAffect（2.6） | 不走"泳速"模型：水格 = 带惩罚系数的可走格；水**不能起跳**（照抄 MovementParkour.java:101-103 的禁跳） | 无浮力 API → 惩罚系数实测；先给 ×2 并标 TODO |
| solidity 采样 | MovementHelper.canWalkThrough / canWalkOn（MovementHelper.java:114-130, 397-496） | 双通道：worldBlocks + tiles[id]；Physics2D.BoxCast + GetMask("Ground")（2.2） | 规划期用数组（同帧一致、O(1)），执行期用物理（真实）；"可站立"= 脚位格实心 + 脚上一格空（等价 MC 的两格高） | tiles[id].colliderType 静态读不到 → 首次进世界时对每个 id 用 OverlapBox 采样建表 |
| 头顶净空 | Movement.java:42（positionsToBreak 含 dest.above()） | col.size / 蹲伏（2.3） | 站立需 origColSize.y 的净空，蹲伏只需 origColSize.y × 0.5（2.3 公式） | 用运行期 col.size.y，别硬编码 5.2 |
| cost 口径（tick） | ActionCosts.java:75-97 | 见上 | 全套代价常量按"步"重算；跳跃/坠落统一用 v²/2g 家族公式保证自洽 | 只想要"能跑到"时，先全用 1/速度 的等权代价 |
| open set / decrease-key | BinaryHeapOpenSet.java:60-133；PathNode.java:65, 85-87 | 同构 | 直接照抄（含 heapPosition = -1 表示关闭、下标从 1 开始） | — |
| closed set | 无（隐式，见 1.1） | 同构 | 不要额外造 closed 集合，否则与 decrease-key 冲突 | — |
| 节点预算 | 无 maxNodes；靠超时 + pathingMaxChunkBorderFetch（AStarPathFinder.java:79-89） | 无 chunk 加载概念（2.1） | 必须自己补 maxNodes + 时间片（每帧 N 个节点，协程化） | 世界常驻内存 → 只用"每帧预算 + 总超时" |
| 多档努力 / best-so-far | AbstractNodeCostSearch.java:69, 190-224 | 同构 | 照抄 COEFFICIENTS 与 MIN_DIST_PATH = 5 | 世界小时可砍到 {1.5, 2} |
| Favoring / backoff | Favoring.java:39-54；AStarPathFinder.java:161-164 | 同构（Long2ObjectOpenHashMap 换 (x,y) 打包 key） | 上一条路径位置 × 系数；代价校正用 min(calc, delta)（Path.java:136） | 无生物规避数据 → 只做"回溯惩罚" |
| 路径缓存 / 方块预计算 | Movement.java:84-110, 260-284；PrecomputedData | worldBlocks 本身就在内存 | 缓存"某格是否实心"到自己的 bool[,] 或 Dictionary，SetBlock 事件后失效 | — |
| 执行器 | pathing/path/PathExecutor.java | Body.moveDir（2.9）+ Jump() + StartClimbing() | 自己写：按 Move 类型下发 moveDir.x = ±1 / Jump() / StartClimbing()；阈值用 grabDist < 1.0、timeSinceGrounded <= 0.11 | PlayerCamera::Update 被 GUI 阻断时会残留 moveDir（2.8）→ 阻断时必须归零 |
| 渲染（路径可视化） | Baritone 的 IRenderer / IGoalRenderPos | Unity 2D：LineRenderer 或 GL / OnGUI | 世界坐标 = (格 - half + 0.5)（2.1 公式）；相机是 PlayerCamera（正交 2D） | 只要能画到屏幕空间就够 |

---

## 四、待办：所有"未定论 / 待运行期验证"条目汇总

| # | 未知量 | 静态已证 | 运行期验证方法 |
| --- | --- | --- | --- |
| 1 | chunkWidth / chunkHeight / width / height 数值 | 只在 InstantiateWorld 读，来自 Inspector | 打印 WorldGeneration.world.width/height/chunkWidth/chunkHeight |
| 2 | Layer 名 → 索引映射（Ground 是否 = 6） | chunk 用 layer 6 + tag BlockGround；地形查询全用 GetMask("Ground") | 打印 LayerMask.NameToLayer("Ground") 与 NameToLayer("Wall") |
| 3 | 方块 id 7 是什么（LOS 透明） | Linecast 把 0 与 7 视为空 | 打印 WorldGeneration.world.tiles[7].name |
| 4 | 每个 tile id 是否实心（碰撞） | 程序集内无 colliderType 调用 → 资产配置 | 对每个 id 在世界里 OverlapBox 采样一次，建 id→solid 表 |
| 5 | col.size 与 charType 的对应（1.8×5.2 / 4.45 / 5.4） | size 来自 prefab；蹲伏 = H×0.5；offset = -H×0.25 | 打印 body.charType、body.origColSize；蹲下时打印 col.size/offset/crouchAmount |
| 6 | 蹲伏高 2.7 / 2.3 / 2.8 的稳态 | 公式是严格 H×0.5，与 5.2/4.45/5.4 不完全自洽（见 2.3 表） | 同上；重点看 crouchAmount 是否停在 1.0 |
| 7 | jumpSpeed 数值 / 实际跳高 | 唯一写入是物品 lambda → prefab 值；gravityScale 1 或 2.5 | 打印 body.jumpSpeed / get_actualJumpSpeed() / rb.gravityScale；实测平地最大 Δy 与跳距 |
| 8 | charType 与水下呼吸/游泳的关系 | 无任何 charType ↔ water 逻辑 | 用 charType 0/1/2 分别测 bloodOxygen 水下衰减 |
| 9 | 哪些 prefab 真挂了 Climbable | 藤蔓/绳索 prefab 名已知，无 ladder | 打印 Climbable.allClimbables 的 points.Count / bounds |
| 10 | 液体 id 6 是什么 | WorldFluidToLiquidID[6] = ""，HasWetLiquid 排除 6 | 打印 LiquidName / WaterInfo 在某处 id 6 格上的结果 |
| 11 | Time.fixedDeltaTime（代价单位换算） | 移动在 FixedUpdate | 打印 Time.fixedDeltaTime |
| 12 | KeyCode.Mouse2 是否已被绑定 | 程序集内无 Mouse2 常量；绑定来自运行时 cachedBinds | 反射遍历 KeyBinds.cachedBinds 找 Mouse2 |
| 13 | 水的行走代价 / 浮力 | 无 buoyancy/swim/density API | 在水里实测水平稳态速度，反算 cost |
| 14 | 硬着陆伤害阈值 | Body::OnCollisionEnter2D 有 "hitgroundhard" | 不同落高测伤害曲线，定"不规划"阈值 |



---

## 四、2026-12-05 重写记录（Lead 验收后定稿）

> 本节取代上文与旧实现描述冲突的部分。旧实现的 P0 缺陷与修复均已实机/离线双重验证。

### 4.1 旧实现根因（已修复）

1. **全局共享 _dug 假设集合**（旧 MoveSet.cs:181）：边生成即登记、永不撤销、全搜索可见 ⇒ 被丢弃分支的假洞成为全图免费通道（Walk/Fall 价穿实心），代价场非静态，A* 最优性失效。这是「开了允许挖开就一路标挖隧道」的根因，不是定价问题。
2. **BreakCells 按节点 Kind 反推**（旧 AStar.cs:222）：经假洞的边漏报挖格 ⇒ MaxDigCells 结果层闸门被绕过。
3. **洞内假落脚 + 挖边拆段串联**：无限竖井/厚墙隧道。
4. 其余已证 bug：JumpGap 纯几何无物理、AddJumpUp 不查弧线净空、坠落无 ragdoll 维度、SetBlock 失效半径 3x3 小于箱高覆盖、液体无失效、AutoReplan x 起点 snap 站定死循环、float 代价 ulp、partial 无进展过滤、Gravity 采样命中 jump-cut。

### 4.2 新语义（对照 Baritone）

- **节点本地挖洞足迹**：节点扩展时唯一可假设已挖开的格 = 入边 BreakRun 载荷（最多 3 格），随重松弛与父指针更新；跨分支不可见（Baritone「搜索期世界不可变 + Moves.apply 纯函数」的 2D 等价）。
- **不变量守卫**（MoveSet.Add choke point）：非挖边不得落真实实心格；真实实心格只能由自带 run 的挖边进入 ⇒ 路径上每个真实实心格必在 BreakCells，与启发式权重/重松弛无关。
- **两种挖边并存**：AddBreak 穿最多 3 格薄墙、墙后必须真实可站落点（便宜）；AddDig 逐格挖进岩体（横/竖），每格 DigSum+BreakPenalty 全价，洞底落脚必须真实实心。
- **挖格预算进搜索层**：节点累计 DugCount，超 MaxDigCells 的边松弛时直接剪掉；结果层闸门保留为 UX 提示。
- **BreakCells 沿父链按边载荷聚合**（与 Kind 解耦），同格去重。
- **A***：double 代价；松弛时多系数 best-so-far（1.5/2/2.5/3/4/5/10）；partial 过滤 MIN_DIST_PATH=5；保留堆 decrease-key/出堆即关闭/NaN 抛异常/目标出堆后判定。
- **物理夹取**：跳高=能量法 x0.9；跨隙=floor(WalkSpeed EMA x 2v/g x 0.85)，无走速样本禁跨隙；安全落高 h_safe=Max(2*actualJumpSpeed,1.5*jumpSpeed)^2/(2g) x0.85，超过不规划（ragdoll）；WallSlide 整段贴墙；g=|Physics2D.gravity.y|。
- **AutoReplan**：玩家格相对上次规划变化且不在路上（Chebyshev<=1 容差）才重算；found 0.4s / partial&failed 3s 冷却；站定绝不重搜。
- **缓存**：CellInfo 只缓存固体几何，液体活读 FluidManager；SetBlock 失效域 x±2、y-8..y+2。

### 4.3 新增 IL 已证事实（补第二节）

- **硬着陆 = ragdoll**（Body::OnCollisionEnter2D IL_0000-0054）：lastTimeStepVelocity.y < -Max(2*actualJumpSpeed, 1.5*jumpSpeed) ⇒ Talk("hitgroundhard") + WorldGeneration.hasRagdolled=true + Body.Ragdoll()。上表第 14 项「待运行期验证」就此关闭（阈值已证，无需实测曲线）。
- **蹬墙跳真实存在**：Body.canWalljumpLeft/Right = timeSinceSlidLeft/Right < 0.21（土狼时间）；墙滑减速 actualWallSlideSlowdown = wallSlideSlowdown/(1+0.35*timeSlidfor)*actualStaminaStrength。

### 4.4 离线回归工程（永久闸门）

    dotnet run --project Tools/PathHarness/PathHarness.csproj -c Release

S1 绕路优先 / S2 薄墙付费挖穿 / S3 跨分支污染回归 / S4 竖井预算 / S5 洞底真实落脚 / S6 跳跃物理 / S7 坠落安全 / S8 partial 质量 / S9 确定性 / S10 特色回归（攀爬/液体/危险/蹲伏/行目标）/ S11 大块岩体横挖（maxDig=0 → Found break=20；maxDig=8 → 预算硬限）/ S12-S16 水体语义（见 4.6）。
每场景跑**路径不变量检查器**：路径触碰的每个真实实心格 ∈ BreakCells、每格真实可挖、总数 <= 预算。

### 4.5 设置默认值变更（key 不变，老配置保留）

maxDig 128→16（0=不限语义不变）、jumpGap 10→3、maxJumpUp 10→2；三者均被物理夹取再封顶。用户实机配置（heuristicWeight=0.1、maxDig=0、breakCostScale=1.66 等）原样生效。


### 4.6 水体语义（run3 + Lead 定标，2026-12-05）

- **分类洞根因**：旧 LiquidAt 把 id6（HasWetLiquid 的"不湿"例外）折成 0 ⇒ 水下格被判成 Air 干地，从"水下干地"发起 AddDig 挖湖底 = 用户实机看到的「沉底挖底」。修成**凡流体网格非零即 Liquid**（危险口径另读 RawLiquidAt，id6/7 照常可见）。
- **出水跳（W1）**：液体节点正上方非液体（水面）时向两侧 AddJumpUp 出水（依据 Body::Jump 的 wasWater/liquidSlipTime 门禁）。修「岸比水面高 1-2 格寻不动路」。
- **深度附加费（W3）**：液体边代价 += SwimCost × 0.15 × 低于水面格数 ⇒ 沉底天然贵于水面横穿。
- **氧气闸（W2，Lead 按 IL 定标）**：Body::HandleCirculation IL_0000-0045：bloodOxygen += deltaTime × (respiratoryRate×0.01×flag − 0.5)，flag = breathing && (!inWater || hasScubaGear) ⇒ 水下无装备净衰减 0.5/s，氧气 100 → 排空约 200s。规划预算取 25% 容量（50s）× 保守泳速 1 格/s = **连续液体格上限 50**（初版 12 系把衰减误读为每物理步，会误杀 >12 格宽湖面，Lead 在 R8 自修中定标为 50）。水面横穿同样计数（inWater 按身体入水写，不区分头部）。
- **水下禁挖**：所有挖边起点 !hereLiquid 门禁 + 不变量检查器「挖边起点非液体」断言。
- harness S12 湖面横穿 / S13 高岸出水（高1高2）/ S14 湖底下方目标（水下禁挖）/ S15 深水氧气闸（60 格水柱不直沉）/ S16 宽湖面横穿（20 格宽 > 旧闸 12，Found）。


### 4.7 昂贵挖掘下的 partial 兜底（Lead R8 二修，2026-12-05 实机反馈）

实机：底部行目标、9317 节点、break 边 20264 条，却报 failed/best=none。机理：多系数 best-so-far 的
est + cost/coeff 在「唯一通路是昂贵挖掘」（挖价≈160×走价）时被起点附近廉价节点垄断，全部系数 best
进展 < MIN_DIST_PATH → 明明挖出去几十格也交付不了 partial。修复：AStar 增加**纯进展 best**（只按
EstToGoal 最小记录），Finish 在系数 best 全不达标时用它兜底交付 Partial。harness S17（封壳下目标、
唯一进展=挖穿 34 格岩体）：修前 Failed → 修后 Partial progress=34。S4/S11 的预算受限场景随之从
Failed 变为 Partial(break=预算上限)，语义更诚实。另：底部行目标若被不可挖壳层（infinirock/合金）封死，
failed/partial 是正确结论——不可挖格永远不进 BreakCells。


### 4.8 扫描式实时预览 + 跟随裁剪（2026-12-05 用户需求，Lead 验收）

- **实时预览（F1）**：searching 期间 PathService 每 0.15s 调 AStar.FillPreview，把**纯进展 best**（_bestProgressNode，离目标最近的已探索前沿）的父链 + BreakCells 填进 Result（Found=false，状态码不变）。预览选取**不用**终态的系数 best：默认代价下 est+cost/1.5 随进展递增（−0.6+1.02/1.5=+0.08/格），系数 best 恒为起点旁廉价格，预览永不延伸（S18 实证 lastProgress=1，子代理 hand_back 后 Lead 定夺改纯进展）。终态 PickBestNode/Finish 一字未动。
- **跟随裁剪（F2）**：渲染从离玩家最近的路径格下标起画（Chebyshev≤8 才裁），只改绘制下标不动 Result；贴路走不重搜（D8 闸门）+ 身后路径自动裁掉。
- **预览态风格（F3）**：Running 期间线宽×0.6、alpha 0.5；终态 found 实线 / partial 虚线 0.45 原样；橙框预览期照常画。
- harness S18：S11 世界 Step(2) 分片，13 次采样预览链合法、进展单调不减、lastProgress=26、终态与 S11 逐位一致。
- 实施子代理 run2 因网络中断未及报告，改动已完整落盘，Lead 独立复核代码 + 全量 S1-S18 复跑全绿后验收。
