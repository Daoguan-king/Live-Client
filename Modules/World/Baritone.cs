using System;
using System.Collections.Generic;
using HarmonyLib;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Render;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>
    /// 寻路模块（世界分类）：只算路与可视化，不自动移动。
    ///
    /// 职责边界：
    ///   · 本类 = 设置 + 每帧推进（PathService.Tick）+ 热键 + HUD 生命周期；
    ///   · PathNav = 快速导航面板（中键呼出），PathRenderer = 路径绘制，PathCommands = 终端 # 命令；
    ///   · 目标登记的唯一入口是 PathGoals（面板、命令、以后可能的自动执行器都走它），
    ///     所以越界/世界未就绪的拒绝文案只有一份。
    ///
    /// 设置快照：MoveCosts 与三个预算项每帧写回 PathService。A 端（PathService）在新目标开始时
    /// 快照一份，所以「搜索途中改设置」不会让正在跑的那次中途换规则；改了下次搜索才生效。
    ///
    /// 热键为什么不用 KeyBinds.GetBind：GUI 打开时 GameInputBlocker 会把 GetBind 打成 None
    /// （Live/Patches/KeyBindPatches.cs:25-35），自己的热键必须直接读 Input —— 见 NavPressed。
    /// </summary>
    public sealed class Baritone : ModuleBase
    {
        private readonly KeybindSetting _navKey;
        private readonly BoolSetting _showPath;
        private readonly BoolSetting _showNodes;
        private readonly ColorSetting _pathColor;
        private readonly ColorSetting _nodeColor;
        private readonly ColorSetting _goalColor;
        private readonly ColorSetting _breakColor;
        private readonly SliderSetting _lineWidth;
        private readonly SliderSetting _heuristicWeight;
        private readonly SliderSetting _maxNodesPerTick;
        private readonly SliderSetting _maxNodesTotal;

        private readonly BoolSetting _allowWalk;
        private readonly BoolSetting _allowJump;
        private readonly BoolSetting _allowFall;
        private readonly BoolSetting _allowClimb;
        private readonly BoolSetting _allowWater;

        /// <summary>允许把岩浆/炽热方块（36 heatedrock / 39 mantle）当通路：默认关（那是持续灼烧，不是水）。</summary>
        private readonly BoolSetting _allowLava;

        /// <summary>岩浆格代价倍率（只在 <see cref="_allowLava"/> 打开时生效）：1 = 与普通游泳同价。</summary>
        private readonly SliderSetting _costLava;

        private readonly BoolSetting _allowDiagonal;
        /// <summary>允许「挖开一格」作为通路（只算路与标记，绝不替你挖）。</summary>
        private readonly BoolSetting _allowBreak;
        private readonly SliderSetting _maxFall;
        private readonly SliderSetting _maxJumpUp;

        /// <summary>最大横向跳跃距离（格）：模拟玩家跳过空隙，1 = 只走相邻格，不跨空隙。</summary>
        private readonly SliderSetting _jumpGap;

        /// <summary>挖掘代价是否按方块耐久折算：0 = 每格同价，1 = 完全按 health/基准。</summary>
        private readonly SliderSetting _hardnessWeight;

        /// <summary>一条路径最多允许挖开多少格（0 = 不限）：防止"盾构机式"一条隧道挖到底。</summary>
        private readonly SliderSetting _maxDig;

        private readonly SliderSetting _costWalk;
        private readonly SliderSetting _costJump;
        private readonly SliderSetting _costFall;
        private readonly SliderSetting _costClimb;
        private readonly SliderSetting _costWater;
        private readonly SliderSetting _stepPenalty;

        /// <summary>挖掘代价倍率：同时缩放 BreakCost（每格）与 BreakPenalty（每条挖边的固定惩罚）。</summary>
        private readonly SliderSetting _costBreakScale;

        /// <summary>危险规避总开关：关掉等价于倍率 1（加价为 0）。</summary>
        private readonly BoolSetting _avoidDanger;

        /// <summary>危险格惩罚倍率：1 = 不规避（改造前行为），默认 4 = 满额危险格额外付 3 步走路。</summary>
        private readonly SliderSetting _costDanger;

        /// <summary>玩家离开已规划路径时是否自动按同一目标重算（Baritone 的 recalculate 行为）。</summary>
        private readonly BoolSetting _autoReplan;

        /// <summary>到达一个同类目标后是否自动挑下一个（TickFollow）；关掉就退回「一次一个目标」。</summary>
        private readonly BoolSetting _followTargets;

        /// <summary>到达判定半径（格）：玩家与目标格的欧氏距离 ≤ 该值即算到达，同时也是 GoalNear 的半径。</summary>
        private readonly SliderSetting _followRadius;

        private static float _lastPlanAt;
        private static string _lastStatus = "";

        /// <summary>D8：上次规划/重算时玩家所在格。站着不动（格不变）绝不重搜，修复 AutoReplan×起点snap 死循环。</summary>
        private static Vector2Int _lastReplanCell;
        private static bool _hasReplanCell;

        private readonly PathNav _nav = new PathNav();
        private readonly PathRenderer _renderer = new PathRenderer();
        private bool _hudRegistered;

        /// <summary>上一次搜索的实际耗时（秒，从登记目标到进入终态）；面板读数用。</summary>
        internal static float SearchSeconds { get; private set; }

        /// <summary>模块是否启用：只有启用时 PathService.Tick 才会被推进、EntityCache 才有快照。</summary>
        internal static bool Active { get; private set; }

        private static PathGoal _timedGoal;
        private static float _searchStart;
        private static bool _searching;

        // ───────────────────────── 目标跟随 ─────────────────────────

        /// <summary>跟随心跳：0.25s 一次（够快跟上生物移动，又不用每帧扫场景；候选数据来自 EntityCache 快照）。</summary>
        private const float FollowInterval = 0.25f;

        /// <summary>目标走动导致的重设上限：最快 1s 一次（否则追着跑的生物会每 0.25s 重开一次搜索）。</summary>
        private const float FollowReplanInterval = 1f;

        private enum FollowMode { None = 0, Item = 1, Entity = 2 }

        private static FollowMode _followMode;
        private static string _followToken = "";
        private static string _followLabel = "";
        private static Transform _followTransform;
        private static Vector2Int _followCell;
        private static PathGoal _followGoal;
        private static float _followAt;
        private static float _followReplanAt;
        private static bool _followEnabled;
        private static int _followRadiusCells = 1;

        /// <summary>到过的实例 id / 到过的格：切换候选时两道去重（同一格上的多个实例算一个停靠点）。</summary>
        private static readonly HashSet<int> _followSeen = new HashSet<int>();
        private static readonly HashSet<Vector2Int> _followSeenCells = new HashSet<Vector2Int>();

        internal static bool FollowActive => _followMode != FollowMode.None;

        /// <summary>跟随开着时用设置半径，关着时固定 1 —— 与旧的 GoalNear(cell, 1) 行为完全一致。</summary>
        internal static int FollowRadius => _followEnabled ? _followRadiusCells : 1;

        /// <summary>命令/面板要提示「会不会继续跟随」时用：跟随被关掉就只走一次。</summary>
        internal static bool FollowEnabled => _followEnabled;

        /// <summary>物品目标已登记（PathGoals.Item 调用）：记住「跟随哪一类」，到达后由 TickFollow 换下一个。</summary>
        internal static void FollowItem(string token, string label, Transform target, Vector2Int cell)
            => FollowBegin(FollowMode.Item, token, label, target, cell);

        /// <summary>生物目标已登记（PathGoals.Entity 调用）。</summary>
        internal static void FollowEntity(string token, string label, Transform target, Vector2Int cell)
            => FollowBegin(FollowMode.Entity, token, label, target, cell);

        /// <summary>
        /// 跟随必须是「当前目标的所有者」：任何别的登记入口（#goto / 顶部底部 / XY / 停止）都要先调这里，
        /// 否则玩家换了目标，跟随还会在半秒后把目标抢回去。
        /// </summary>
        internal static void FollowCancel()
        {
            _followMode = FollowMode.None;
            _followToken = "";
            _followLabel = "";
            _followTransform = null;
            _followGoal = null;
            _followAt = 0f;
            _followReplanAt = 0f;
            _followSeen.Clear();
            _followSeenCells.Clear();
        }

        private static void FollowBegin(FollowMode mode, string token, string label, Transform target, Vector2Int cell)
        {
            _followMode = mode;
            _followToken = token ?? "";
            _followLabel = label ?? "";
            _followTransform = target;
            _followCell = cell;
            _followGoal = PathService.Goal;
            _followAt = Time.realtimeSinceStartup + FollowInterval;   // 先让刚下的目标搜一拍，不立刻判到达
            _followReplanAt = 0f;
            _followSeen.Clear();
            _followSeenCells.Clear();
            if (target != null) _followSeen.Add(target.GetInstanceID());
            _followSeenCells.Add(cell);
        }

        /// <summary>
        /// 跟随心跳（OnUpdate 内、PathService.Tick 之后）：每 0.25s 判一次，顺序是
        ///   1) 设置关了 / 目标已被别的入口换掉 → 静默退出；
        ///   2) 到达（玩家格与目标格距离 ≤ 半径，含「物品刚被捡走→Transform 已销毁但人就在旁边」）；
        ///   3) 目标对象消失 → Stop + 提示；
        ///   4) 目标还活着但走开了 → 同一目标按新格重设 GoalNear（生物会移动，目标不能钉死在旧格）。
        /// 候选枚举在 PathGoals.NearestItem / NearestEntity（EntityCache 快照，不扫场景）。
        /// </summary>
        private static void TickFollow()
        {
            if (_followMode == FollowMode.None) return;
            if (!_followEnabled) { FollowCancel(); return; }

            // 目标已不是我们登记的那个实例（#goto / 面板按钮 / Stop）：跟随退出，绝不抢目标。
            if (!ReferenceEquals(PathService.Goal, _followGoal)) { FollowCancel(); return; }

            float now = Time.realtimeSinceStartup;
            if (now < _followAt) return;
            _followAt = now + FollowInterval;

            Transform target = _followTransform;
            bool alive = target != null;
            Vector2Int cell = _followCell;
            if (alive)
            {
                try { cell = PathWorldSeam.CellOf(target.position); }
                catch (Exception e) { WorldLog.Once("Baritone.FollowCell", e); alive = false; }
            }

            if (PathWorldSeam.TryPlayerCell(out Vector2Int player))
            {
                int dx = player.x - cell.x;
                int dy = player.y - cell.y;
                if (dx * dx + dy * dy <= _followRadiusCells * _followRadiusCells)
                {
                    Arrive(cell);
                    return;
                }
            }

            if (!alive)
            {
                string lost = _followLabel;
                FollowCancel();
                PathService.Stop();
                WorldLog.Info("[Path] 跟随目标已消失：" + lost);
                Notifications.ShowInfo(L.K("baritone_target_disappeared_stopped") + lost);
                return;
            }

            // 生物走动 / 物品被挪走：目标格出了当前 GoalNear 的半径 → 同一目标重新设格。
            // 只在半径外才重设，避免目标在半径内小幅移动时每 0.25s 重开搜索。
            if (now >= _followReplanAt && PathService.Goal is GoalNear near && !near.IsInGoal(cell.x, cell.y))
            {
                _followReplanAt = now + FollowReplanInterval;
                _followCell = cell;
                PathGoal goal = new GoalNear(cell.x, cell.y, _followRadiusCells);
                PathService.SetGoal(goal, _followLabel);
                _followGoal = goal;
            }
        }

        /// <summary>
        /// 到达一个目标：先按「同类里最近且没到过」挑下一个；没有候选就 Stop 并说明。
        /// 排序/去重规则见 PathGoals.NearestItem（等级 → 距离 → 实例 id；跳过到过的 id 与格）。
        /// </summary>
        private static void Arrive(Vector2Int cell)
        {
            string reached = _followLabel;
            _followSeenCells.Add(cell);

            bool item = _followMode == FollowMode.Item;
            PathGoals.PathTarget next;
            bool found = item
                ? PathGoals.NearestItem(_followToken, _followSeen, _followSeenCells, out next)
                : PathGoals.NearestEntity(_followToken, _followSeen, _followSeenCells, out next);

            if (!found)
            {
                FollowCancel();
                PathService.Stop();
                WorldLog.Info("[Path] 跟随结束：已到达最后一个目标 " + reached);
                Notifications.ShowInfo(L.K("baritone_arrived") + reached + "，" +
                                       L.K("baritone_no_more_matching_targets_stopped"));
                return;
            }

            PathGoal goal = new GoalNear(next.Cell.x, next.Cell.y, _followRadiusCells);
            PathService.SetGoal(goal, next.Label);
            _followGoal = goal;
            _followTransform = next.Transform;
            _followLabel = next.Label;
            _followCell = next.Cell;
            _followSeen.Add(next.Id);
            _followSeenCells.Add(next.Cell);
            Notifications.ShowInfo(L.K("baritone_arrived") + reached + "，" +
                                   L.K("baritone_next") + next.Label);
        }

        public Baritone()
        {
            // 默认 K（鼠标键也能绑：Lead 已修 GUI 捕获）；绑成 None 时仍退化成中键，见 NavPressed。
            // 默认 F9：K 在游戏里是“四肢/部位选择轮盘”的键，按 K 会同时弹出游戏 UI 并把面板挤掉
            // （实机截图确认）；F9 不在游戏默认绑定里，且与 RSHIFT 的 ClickGUI 不冲突。
            _navKey = Add(new KeybindSetting("navKey", L.K("baritone_quick_nav_key"), KeyCode.F9));
            _showPath = Add(new BoolSetting("showPath", L.K("baritone_draw_path"), true));
            _showNodes = Add(new BoolSetting("showNodes", L.K("baritone_draw_nodes"), false));
            _pathColor = Add(new ColorSetting("pathColor", L.K("baritone_path_color"), Theme.Hex("#00E5A0")));
            _nodeColor = Add(new ColorSetting("nodeColor", L.K("baritone_node_color"), Theme.Hex("#FFFFFF")));
            _goalColor = Add(new ColorSetting("goalColor", L.K("baritone_goal_color"), Theme.Hex("#FFD200")));
            // key 与 PathRenderer.Look.BreakColor 的缺省兜底同名同值（#FF7A00），见 PathRenderer.BreakColorOrDefault。
            _breakColor = Add(new ColorSetting("breakColor", L.K("baritone_break_marker_color"), Theme.Hex("#FF7A00")));
            _lineWidth = Add(new SliderSetting("lineWidth", L.K("baritone_line_width"), 2.0, 1.0, 6.0, 1));

            // 加权 A*：> 1 允许次优换速度（GoalXZ 的 costHeuristic 在 Baritone 里就是同一个旋钮）。
            _heuristicWeight = Add(new SliderSetting("heuristicWeight",
                L.K("baritone_heuristic_weight_1_faster_maybe_suboptimal"),
                0.95, 0.1, 4.0, 2));
            _maxNodesPerTick = Add(new SliderSetting("maxNodesPerTick",
                L.K("baritone_nodes_per_tick"), 2500.0, 32.0, 20000.0, 0));
            _maxNodesTotal = Add(new SliderSetting("maxNodesTotal",
                L.K("baritone_node_budget"), 300000.0, 1000.0, 1000000.0, 0));

            _allowWalk = Add(new BoolSetting("allowWalk", L.K("baritone_allow_walk"), true));
            _allowJump = Add(new BoolSetting("allowJump", L.K("baritone_allow_jump"), true));
            _allowFall = Add(new BoolSetting("allowFall", L.K("baritone_allow_fall"), true));
            _allowClimb = Add(new BoolSetting("allowClimb", L.K("baritone_allow_climb"), true));
            _allowWater = Add(new BoolSetting("allowWater", L.K("baritone_allow_water"), true));
            _allowLava = Add(new BoolSetting("allowLava", L.K("baritone_allow_lava"), false));
            _costLava = Add(new SliderSetting("costLava", L.K("baritone_cost_lava"), 20f, 1f, 100f, 1));
            _allowDiagonal = Add(new BoolSetting("allowDiagonal", L.K("baritone_allow_diagonal"), false));
            // 默认关闭 = 等价 Baritone 关闭 mining；开了也只是「路径上标出要挖的格」，不会真的挖。
            _allowBreak = Add(new BoolSetting("allowBreak", L.K("baritone_allow_breaking"), false));
            _autoReplan = Add(new BoolSetting("autoReplan", L.K("baritone_auto_replan_when_you_move"), true));
            _followTargets = Add(new BoolSetting("followTargets",
                L.K("baritone_follow_the_next_matching_target_after_arriving"), true));
            _followRadius = Add(new SliderSetting("followRadius",
                L.K("baritone_follow_arrive_radius_cells"), 1.0, 1.0, 3.0, 0));
            _maxFall = Add(new SliderSetting("maxFall", L.K("baritone_max_fall_0_no_limit"),
                12.0, 0.0, 64.0, 0));
            _maxJumpUp = Add(new SliderSetting("maxJumpUp", L.K("baritone_max_jump_up"), 2.0, 0.0, 30.0, 0));
            _jumpGap = Add(new SliderSetting("jumpGap",
                L.K("baritone_max_horizontal_jump_distance_cells_1_none"),
                3.0, 1.0, 20.0, 0));

            _costWalk = Add(new SliderSetting("costWalk", L.K("baritone_walk_cost"), 1.0, 0.1, 10.0, 2));
            _costJump = Add(new SliderSetting("costJump", L.K("baritone_jump_cost"), 2.5, 0.1, 10.0, 2));
            _costFall = Add(new SliderSetting("costFall", L.K("baritone_fall_cost"), 0.6, 0.0, 10.0, 2));
            _costClimb = Add(new SliderSetting("costClimb", L.K("baritone_climb_cost"), 1.6, 0.1, 10.0, 2));
            _costWater = Add(new SliderSetting("costWater", L.K("baritone_water_cost"), 2.2, 0.1, 10.0, 2));
            _stepPenalty = Add(new SliderSetting("stepPenalty", L.K("baritone_step_penalty"), 0.02, 0.0, 1.0, 3));

            // 挖掘定价：默认 BreakCost 20/格 + 每条挖边 20 固定惩罚 ⇒ 挖 3 格 ≈ 80 步走路，
            // 绕行十几格（≈15）永远优先。倍率同时缩放两项，否则调低时"每格价"降了、固定惩罚还在，定价会失真。
            _costBreakScale = Add(new SliderSetting("breakCostScale",
                L.K("baritone_break_cost_scale"), 1.0, 0.5, 5.0, 2));
            // 耐久：BlockInfo.health 越高的方块挖得越慢，代价按 health/基准 折算；滑条 0 = 回到"每格同价"。
            _maxDig = Add(new SliderSetting("maxDig",
                L.K("baritone_max_dug_cells_0_unlimited"), 16.0, 0.0, 256.0, 0));
            _hardnessWeight = Add(new SliderSetting("hardnessWeight",
                L.K("baritone_dig_cost_follows_block_hardness_0_flat"),
                1.0, 0.0, 1.0, 2));
            // 危险规避：默认开。倍率 1.0 = 不规避（加价为 0），也就是改造前的行为。
            _avoidDanger = Add(new BoolSetting("avoidDanger",
                L.K("baritone_avoid_danger_traps_hostiles_corpses_magma"), true));
            _costDanger = Add(new SliderSetting("dangerPenalty",
                L.K("baritone_danger_penalty_multiplier_1_off"), 4.0, 1.0, 40.0, 1));
        }

        public override string Name => "Baritone";

        public override string DisplayName => L.K("baritone");

        public override string Description => L.K("tooltip_baritone");
        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnEnable()
        {
            // M19：补丁/反射一次性健康检查 —— 缺失即拒绝启用（否则拆放方块后缓存陈旧、终端 # 命令全变 Invalid command）。
            if (!PathHealth.Check(out string problem))
            {
                Active = false;
                LivePlugin.Log?.LogError("[Path] Baritone: health check failed, refusing to enable: " + problem);
                Notifications.Show(L.T("寻路所需补丁缺失，已拒绝启用：" + problem,
                    "Pathfinder patches missing, refusing to enable: " + problem), false);
                try { LivePlugin.Instance?.Modules?.SetEnabled(this, false); }
                catch (Exception e) { WorldLog.Once("Baritone.DisableOnUnhealthy", e); }
                return;
            }

            Active = true;
            // L17：模块级 static 在禁用/语言重建后复位，重启用时不带旧会话的重算节流/状态。
            _lastPlanAt = 0f;
            _lastStatus = "";
            _hasReplanCell = false;
            _lastReplanCell = default(Vector2Int);
            // 一行带上"这次搜索实际会用到的定价"：挖掘两项 + 危险倍率，用户反馈"还是乱挖/还是往陷阱走"时先看这一行。
            MoveCosts costs = BuildCosts();
            WorldLog.Info("[Path] Baritone 启用：HUD 注册=" + _hudRegistered + "，navKey=" + _navKey.Value
                + "，挖掘=" + costs.BreakCost.ToString("F2") + "/格+" + costs.BreakPenalty.ToString("F2") + "/边"
                + "，硬度权重=" + costs.HardnessWeight.ToString("F2") + "(基准" + costs.HealthReference.ToString("F0") + ")"
                + "，跳距=" + costs.MaxJumpGap + "格"
                + "，危险倍率=" + costs.DangerPenalty.ToString("F2"));
            // 物品/生物列表要读 EntityCache 的快照（与 ESP / 查找同一份），按引用计数共享。
            EntityCache.Acquire();
            if (!_hudRegistered)
            {
                HudLayer.Register(_renderer);
                HudLayer.Register(_nav);
                _hudRegistered = true;
            }
        }

        public override void OnDisable()
        {
            // 第一件事就是复位输入闩：后面任何一行抛异常都不能让它留在真值上。
            _nav.Close();
            Active = false;
            FollowCancel();
            PathService.Stop();
            if (_hudRegistered)
            {
                HudLayer.Unregister(_nav);
                HudLayer.Unregister(_renderer);
                _hudRegistered = false;
            }
            EntityCache.Release();
            _timedGoal = null;
            _searching = false;
            SearchSeconds = 0f;
        }

        public override void OnUpdate()
        {
            // 输入闩与搜索分两层 try：搜索/设置里的任何异常都不许把「面板关不掉、键鼠被吃掉」拖进来。
            try { NavInput(); }
            catch (Exception e) { WorldLog.Once("Baritone.NavInput", e); }

            try
            {
                ApplyTuning();
                GamePathWorld.SampleMovement();   // D5：每帧累积行走稳态速度样本
                TickTimer();
                PathService.Tick();
                AutoReplan();
                TickFollow();
                StatusToast();
                _renderer.Apply(BuildLook());
            }
            catch (Exception e)
            {
                WorldLog.Once("Baritone.OnUpdate", e);
            }
        }

        /// <summary>
        /// 面板的唯一开关通道（在 OnUpdate 里跑，不依赖 OnGUI —— OnGUI 一旦被异常打断，Esc 就没人处理了）：
        ///   1) 离开可游玩状态（场景切换 / 读档 / 世界生成中 / 暂停菜单）→ 关面板，等于复位输入闩；
        ///   2) Esc → 取消聚焦或关面板（与 PathNav.Draw 共用 PathNav.CancelOrClose，帧锁去重）；
        ///   3) 热键 → 开关；只在可游玩状态下打开，避免刚置真就被第 1 条复位。
        /// 模块被禁用时由 OnDisable 关（同样走 PathNav.Close，幂等）。
        /// </summary>
        private void NavInput()
        {
            bool inGame = HudLayer.InGame;
            if (_nav.IsOpen && !inGame) { _nav.Close(); return; }
            if (_nav.IsOpen && Input.GetKeyDown(KeyCode.Escape)) { _nav.CancelOrClose(); return; }
            if (!NavPressed()) return;
            // 面板开着且正在输入（XY / 命令行）时热键让位：默认键是字母 K，否则打一个字就把面板关了。
            if (_nav.IsOpen && _nav.CapturingText) return;

            if (_nav.IsOpen) _nav.Close();
            else if (inGame)
            {
                _nav.Open();
                // 一行、只在真正打开时记：用户报「默认中键没反应」时，这条日志能区分
                // 「按键没被读到」和「面板开了又立刻被别的路径关掉」。
                WorldLog.Info("[Path] 快速导航已打开（键 " + KeybindSetting.KeyName(_navKey.Value) + "）");
            }
        }

        /// <summary>
        /// 玩家离开已规划路径时用同一目标自动重算（D8）。判据：
        ///   · 冷却：found 0.4s；partial/failed 3s（不可达目标不该被反复全量搜索）；
        ///   · **玩家格相对上次规划发生变化**（站着不动绝不重搜 —— 修复站非 Ground 物体时 OnPath 恒 false 的死循环）；
        ///   · 且不在路上（OnPath 容差 = 与任一路径格 Chebyshev ≤ 1）。
        /// 只在 Running == false（上一次已结束）时动手，不会打断进行中的搜索。
        /// </summary>
        private void AutoReplan()
        {
            if (!_autoReplan.Value) return;
            if (PathService.Goal == null || PathService.Running) return;

            float now = Time.realtimeSinceStartup;
            string status = PathService.Status;
            float cooldown = (status == "failed" || status == "partial") ? 3f : 0.4f;
            if (now - _lastPlanAt < cooldown) return;
            if (!PathWorldSeam.TryPlayerCell(out Vector2Int here)) return;

            // 格没变 = 站着不动：绝不重搜（哪怕 OnPath 因起点 snap 恒 false）。
            if (_hasReplanCell && here.x == _lastReplanCell.x && here.y == _lastReplanCell.y) return;

            if (OnPath(here))
            {
                _lastReplanCell = here;
                _hasReplanCell = true;
                _lastPlanAt = now;
                return;
            }

            PathGoal goal = PathService.Goal;
            string label = PathService.GoalLabel;
            PathService.SetGoal(goal, label);
            _lastReplanCell = here;
            _hasReplanCell = true;
            _lastPlanAt = now;
        }

        /// <summary>在路上：与任一路径格 Chebyshev 距离 ≤ 1（D8 容差，吸收脚底格取整抖动）。</summary>
        private static bool OnPath(Vector2Int cell)
        {
            IList<Vector2Int> cells = PathService.Result.Cells;
            for (int i = 0; i < cells.Count; i++)
            {
                int dx = Mathf.Abs(cells[i].x - cell.x);
                int dy = Mathf.Abs(cells[i].y - cell.y);
                if (Mathf.Max(dx, dy) <= 1) return true;
            }
            return false;
        }

        /// <summary>搜索进入终态时弹一次提示：路径在画布之外时，用户至少知道「算出来了 / 不可达」。</summary>
        private void StatusToast()
        {
            string status = PathService.Status;
            if (status == _lastStatus) return;
            _lastStatus = status;
            _lastPlanAt = Time.realtimeSinceStartup;

            // D8：搜索进入终态时锚定玩家格，作为"相对上次规划"的基准（站着不动绝不重搜）。
            if (status == "found" || status == "partial" || status == "failed" || status == "stopped")
            {
                if (PathWorldSeam.TryPlayerCell(out Vector2Int here))
                {
                    _lastReplanCell = here;
                    _hasReplanCell = true;
                }
            }

            if (status == "found")
                Notifications.ShowInfo(L.K("baritone_path_found") + PathService.Result.Cells.Count + L.K("baritone_cells"));
            else if (status == "partial")
                Notifications.ShowInfo(L.K("baritone_partial_path") + PathService.Result.Cells.Count + L.K("baritone_cells"));
            else if (status == "failed")
                Notifications.ShowInfo(PathService.LimitNote ?? L.K("baritone_no_path_found"));
        }

        // ───────────────────────── 设置 → 算法 ─────────────────────────

        /// <summary>每帧写回一次：A 端在新目标开始时快照，搜索途中改设置不影响在跑的那次。</summary>
        private void ApplyTuning()
        {
            PathService.Costs = BuildCosts();
            // 跟随的两个旋钮也走快照：TickFollow 与 PathGoals 都读静态值，不在搜索途中读实例字段。
            _followEnabled = _followTargets.Value;
            _followRadiusCells = Mathf.Clamp((int)_followRadius.Value, 1, 3);
            PathService.MaxNodesPerTick = (int)_maxNodesPerTick.Value;
            PathService.MaxNodesTotal = (int)_maxNodesTotal.Value;
            PathService.HeuristicWeight = _heuristicWeight.ValueF;
            PathService.MaxDigCells = Mathf.Clamp((int)_maxDig.Value, 0, 256);
        }

        private MoveCosts BuildCosts()
        {
            MoveCosts costs = MoveCosts.Default;
            costs.AllowWalk = _allowWalk.Value;
            costs.AllowJump = _allowJump.Value;
            costs.AllowFall = _allowFall.Value;
            costs.AllowClimb = _allowClimb.Value;
            costs.AllowSwim = _allowWater.Value;      // 契约里叫 AllowSwim；设置项按用户语言叫「涉水」
            // 岩浆是硬闸门（GamePathWorld.IsLava：液体 id 6 或本格/脚底是 hot 方块），不是水；
            // 打开时按倍率加价，仍能绕开水/血/redsludge 的原行为。
            costs.AllowLava = _allowLava.Value;
            costs.LavaCostMult = Mathf.Max(1f, _costLava.ValueF);
            costs.AllowDiagonal = _allowDiagonal.Value;
            costs.AllowBreak = _allowBreak.Value;
            costs.MaxFall = (int)_maxFall.Value;
            costs.MaxJumpUp = (int)_maxJumpUp.Value;
            costs.MaxJumpGap = Mathf.Clamp((int)_jumpGap.Value, 1, 8);
            // D3：挖格预算进搜索层（节点累计 DugCount 剪枝），与结果层闸门/滑条同值对齐。
            costs.MaxDigCells = Mathf.Clamp((int)_maxDig.Value, 0, 256);
            costs.HardnessWeight = _hardnessWeight.ValueF;
            costs.WalkCost = _costWalk.ValueF;
            costs.JumpCost = _costJump.ValueF;
            costs.FallCost = _costFall.ValueF;
            costs.ClimbCost = _costClimb.ValueF;
            costs.SwimCost = _costWater.ValueF;
            // 斜走没有单独滑条：按「走 × 1.5」定价（Baritone 的斜向 ≈ 走 × √2 量级）。
            costs.DiagonalCost = _costWalk.ValueF * 1.5f;
            costs.StepPenalty = _stepPenalty.ValueF;
            // 挖掘：两项同倍率缩放（理由见设置项上的注释）。
            float breakScale = _costBreakScale.ValueF;
            costs.BreakCost = MoveCosts.Default.BreakCost * breakScale;
            costs.BreakPenalty = MoveCosts.Default.BreakPenalty * breakScale;
            // 危险：开关优先，关掉时退化成 1（= 改造前行为）。
            costs.DangerPenalty = _avoidDanger.Value ? _costDanger.ValueF : 1f;
            return costs;
        }

        private PathRenderer.Look BuildLook()
        {
            return new PathRenderer.Look
            {
                ShowPath = _showPath.Value,
                ShowNodes = _showNodes.Value,
                PathColor = _pathColor.Value,
                NodeColor = _nodeColor.Value,
                GoalColor = _goalColor.Value,
                BreakColor = _breakColor.Value,
                LineWidth = _lineWidth.ValueF,
            };
        }

        // ───────────────────────── 热键与计时 ─────────────────────────

        /// <summary>
        /// 直接读 Input（不经 KeyBinds.GetBind，理由见类注释）：
        /// Mouse0..Mouse6 走 GetMouseButtonDown，其余走 GetKeyDown。
        /// </summary>
        private bool NavPressed()
        {
            KeyCode key = _navKey.Value;
            // 没有绑定任何键时退化成中键：默认键已改成 K，但旧配置仍是 Mouse2、或者被误绑成
            // None 的用户会以为「热键坏了」，这里保留一条兜底路径（Mouse2 也能绑，见 GUI 捕获补丁）。
            if (key == KeyCode.None) key = KeyCode.Mouse2;

            int mouse = key >= KeyCode.Mouse0 && key <= KeyCode.Mouse6 ? key - KeyCode.Mouse0 : -1;
            return mouse >= 0 ? Input.GetMouseButtonDown(mouse) : Input.GetKeyDown(key);
        }

        /// <summary>
        /// 只观测、不干预：目标引用变化 = 新一次搜索开始，Running 落回 false = 进入终态。
        /// 面板显示「耗时」要的是用户真正等待的时间，所以量的是墙钟而不是算法内部预算。
        /// </summary>
        private static void TickTimer()
        {
            PathGoal goal = PathService.Goal;
            if (!ReferenceEquals(goal, _timedGoal))
            {
                _timedGoal = goal;
                _searchStart = Time.realtimeSinceStartup;
                _searching = goal != null;
                SearchSeconds = 0f;
                return;
            }

            if (!_searching) return;
            SearchSeconds = Time.realtimeSinceStartup - _searchStart;
            if (!PathService.Running) _searching = false;   // 终态：读数冻结在这里
        }

        /// <summary>面板第一行：状态 + 节点 + 代价 + 耗时（耗时只统计墙钟等待，见 TickTimer）。</summary>
        internal static string ReadingLine()
        {
            return L.K("baritone_status") + StatusText()
                 + "   " + L.K("baritone_nodes") + PathService.Result.NodesExpanded
                 + "   " + L.K("baritone_cost") + PathService.Result.Cost.ToString("F1")
                 + "   " + L.K("baritone_time") + SearchSeconds.ToString("F2") + "s";
        }

        /// <summary>面板第二行：目标 + 起点→终点 + 直线距离（格 = 世界单位）。</summary>
        internal static string DistanceLine()
        {
            string goal = PathService.Goal != null ? PathService.GoalLabel : L.K("baritone_no_goal");
            if (!PathWorldSeam.TryPlayerCell(out Vector2Int from))
                return goal + "   " + L.K("baritone_no_player_position");
            if (PathService.Goal == null || !PathWorldSeam.TryGoalCell(PathService.Goal, out Vector2Int to))
                return goal + "   " + L.K("baritone_from") + from.x + "," + from.y;

            float distance = Vector2.Distance(new Vector2(from.x, from.y), new Vector2(to.x, to.y));
            return goal + "   " + from.x + "," + from.y + " -> " + to.x + "," + to.y
                 + "   " + L.K("baritone_dist") + distance.ToString("F1");
        }

        /// <summary>Status 是算法侧字符串（""/pending/searching/found/partial/failed/stopped），未知值原样显示。</summary>
        internal static string StatusText()
        {
            switch (PathService.Status)
            {
                case "": return L.K("baritone_idle");
                case "pending": return L.K("baritone_queued");
                case "searching": return L.K("baritone_searching");
                case "found": return L.K("baritone_found");
                case "partial": return L.K("baritone_partial");
                case "failed": return L.K("baritone_no_path");
                case "stopped": return L.K("baritone_stopped");
                default: return PathService.Status;
            }
        }
    }

    /// <summary>
    /// 世界重生成（跳层 / 读档 / 新图）后，旧目标与新世界没有任何坐标关系：停掉当前搜索，
    /// 不能让 AStar 继续在旧网格上展开。GamePathWorld 的缓存由 path-world 自己的
    /// RegenerateWorldPostfix 作废；这里负责 PathService 这一层的"搜索作废"。
    /// </summary>
    [HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
    internal static class BaritoneRegeneratePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            try
            {
                PathService.Stop();
            }
            catch (Exception e)
            {
                WorldLog.Once("Baritone.RegenerateWorld", e);
            }
        }
    }

    /// <summary>
    /// IPathWorld 的唯一取用点：绘制、面板读数、命令都从这里拿世界。
    /// 把「世界可能还没生成」的异常与「取不到玩家」的判空收在一处，调用方只写 bool 判据。
    /// </summary>
    internal static class PathWorldSeam
    {
        internal static IPathWorld World => GamePathWorld.Instance;

        internal static bool TryBounds(out int minX, out int maxX, out int minY, out int maxY)
        {
            minX = maxX = minY = maxY = 0;
            try
            {
                return World.TryGetBounds(out minX, out maxX, out minY, out maxY);
            }
            catch (Exception e)
            {
                WorldLog.Once("PathWorldSeam.TryBounds", e);
                return false;
            }
        }

        internal static Vector2 CellCenter(Vector2Int cell) => World.CellCenter(cell.x, cell.y);

        internal static Vector2Int CellOf(Vector2 world) => World.CellOf(world);

        /// <summary>玩家碰撞箱中心（Body.transform.position）：只用于「离谁最近」这类相对排序。</summary>
        internal static bool TryPlayerPosition(out Vector2 position)
        {
            Body body = EntityCache.PlayerBody;
            if (body == null)
            {
                position = default(Vector2);
                return false;
            }
            position = body.transform.position;
            return true;
        }

        /// <summary>
        /// 玩家脚底世界坐标。Body.transform.position 是碰撞箱中心，而节点格是「脚底格」
        /// （GamePathWorld 的 Fits 把箱底放在格底边界上），所以换算格坐标前必须下移 H/2 ——
        /// 与 PathService.TryGetPlayerCell 同一口径，否则起点/目标格系统性偏高约 2 格（5.2 高），
        /// 路径会以「先掉两格」开局，面板读数、XY 默认行、目标十字也跟着偏。
        /// </summary>
        internal static bool TryPlayerFoot(out Vector2 foot)
        {
            foot = default(Vector2);
            if (!TryPlayerPosition(out Vector2 center)) return false;
            try
            {
                foot = center - new Vector2(0f, GamePathWorld.CurrentBox.Height * 0.5f);
                return true;
            }
            catch (Exception e)
            {
                WorldLog.Once("PathWorldSeam.TryPlayerFoot", e);
                return false;
            }
        }

        /// <summary>玩家脚底所在的格子（全部"起点"口径的唯一来源）。</summary>
        internal static bool TryPlayerCell(out Vector2Int cell)
        {
            cell = default(Vector2Int);
            if (!TryPlayerFoot(out Vector2 foot)) return false;
            try
            {
                cell = CellOf(foot);
                return true;
            }
            catch (Exception e)
            {
                WorldLog.Once("PathWorldSeam.TryPlayerCell", e);
                return false;
            }
        }

        /// <summary>
        /// 目标格：GoalRow / GoalColumn 的锚点是 (0,Y) / (X,0)，直接投影会指到世界左缘/底缘，
        /// 所以换成「玩家所在列/行」的那个格，十字才落在看得见的地方。
        /// </summary>
        internal static bool TryGoalCell(PathGoal goal, out Vector2Int cell)
        {
            cell = default(Vector2Int);
            if (goal == null) return false;

            if (goal is GoalRow row)
            {
                int x = 0;
                if (TryPlayerCell(out Vector2Int player)) x = player.x;
                cell = new Vector2Int(x, row.Y);
                return true;
            }

            if (goal is GoalColumn column)
            {
                int y = 0;
                if (TryPlayerCell(out Vector2Int player)) y = player.y;
                cell = new Vector2Int(column.X, y);
                return true;
            }

            return goal.TryGetAnchor(out cell);
        }
    }
}
