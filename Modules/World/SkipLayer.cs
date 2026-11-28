using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using Live.Modules.Misc;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 跳级（跳到第 N 层）。
    ///
    /// 入口与游戏自己的控制台命令一致（AsmScan il "ConsoleScript::<RegisterAllCommands>b__51_7"）：
    ///   world.biomeDepth = n - 1; world.StartCoroutine(world.RegenerateWorld(false));
    /// n-1 是对的：&lt;RegenerateWorld&gt;d__169::MoveNext IL_0093-00c1 在 &lt;WaitUntil&gt; 之后才
    /// biomeDepth += (twice ? 2 : 1)，而 IncreaseDepthByLayer()（IL_001c-0032）只加 totalTraveled 与经验、
    /// 不碰 biomeDepth ⇒ 落点正好是 n。RegenerateWorld 自己还会把 n &gt;= amountOfLayers 折回第 2 层
    /// （IL_009f-00c0），所以下面仍按 amountOfLayers - 1 夹住目标层。
    ///
    /// 这条协程的完整等待链（AsmScan，2000 条指令上限逐个体读完）只有两处「等游戏状态」，其余全是帧等待：
    ///   · &lt;RegenerateWorld&gt;d__169::MoveNext IL_002f doingRegen = true，IL_003b-0040 GlobalDark.main.Darken()，
    ///     IL_0065 yield WaitUntil(&lt;RegenerateWorld&gt;b__169_0)；该谓词的 IL 就是 GlobalDark::IsDarkening() 取反。
    ///     也就是说：**第一段协程在 StartCoroutine 里同步执行完，并把 doingRegen 闩成 true**，之后才让出。
    ///   · &lt;Clear&gt;d__171::MoveNext IL_0042 generatingWorld = true → 两次 yield null → IL_0158 generatingWorld = false。
    ///   · &lt;InstantiateWorld&gt;d__222::MoveNext IL_0065 generatingWorld = true、IL_03a2 复位置 false，
    ///     IL_03d1 StartCoroutine(GenerateWorld)，每个 chunk 行 yield 一次。
    ///   · &lt;FinishWorldGeneration&gt;d__215::MoveNext IL_0120 又 Darken()，IL_0162 yield WaitUntil(!IsDarkening())，
    ///     直到 IL_0175 恢复后才 IL_019e generatingWorld = false、IL_01ea 关掉 loadingObject。
    /// ⇒ 生成期间的「完成」信号不是 doingRegen（IL_013f 在 InstantiateWorld **之前**就把它清成 false），
    ///   而是 generatingWorld + loadingObject；判完成必须同时看这两个，见 Poll()。
    ///
    /// 为什么必须自己做看门狗：这条链上有两个一次性闩（doingRegen / generatingWorld）只能由游戏自己复位，
    /// 且整条链只有 GlobalDark 那两处状态等待。一旦协程在 yield 之后中断（例如 IL_013f 之前抛异常，
    /// 或 GlobalDark 状态被第三方按在 0/1），界面不会报错、游戏也不会崩，只会永远停在那里。
    /// 所以这里：① 启动前把游戏自己入口 continueRun 的清理动作补上（body.forceWalk / savePanel）；
    /// ② 启动放在 OnUpdate、不在 OnGUI 里（IMGUI 一帧多次回调，不能在里面半途改世界）；
    /// ③ 超时给出用户可见的失败提示，并且只在「世界没在生成」时释放 doingRegen 闩，绝不去动 generatingWorld
    ///    （chunks 还没重建好就放行 Body::HandlePhysics 这类生成期闸门，会把空世界交给物理）。
    /// 2026-11 复查：上一轮「跳层卡死」不是闩的问题——IncreaseDepthByLayer IL_001c-002d 会喂
    /// Skills::AddExp(2,80)，无视智力把 INT 钉到 100 后这条经验链在 Skills::CheckForLevelUp 里无限自增
    /// （原因见 IgnoreIntelligence 注释）。同步死循环期间 OnUpdate 也停摆，90s 看门狗永远不会打印，
    /// 所以现在在进入 IncreaseDepthByLayer 前先落一条 [World] 日志，并在生成期间暂停该模块写状态。
    /// 「跳层后物质重复刷新」的定性（2026-11 复查，全部有 IL 证据）：
    ///   · 跳层走的就是游戏自己的路 —— RegenerateWorld(false)；原版下潜入口 ContinueRun IL_007e-008b
    ///     与本模块 TryJump 的调用逐条等价（forceWalk / savePanel / StartCoroutine），控制台 skiplayer
    ///     &lt;RegisterAllCommands&gt;b__51_7 也是同一句 ⇒ 这条路径上我们没有额外生成任何东西。
    ///   · RegenerateWorld 的步骤：Darken → wait → IncreaseDepthByLayer → biomeDepth++ → Clear()
    ///     → doingRegen=false → InstantiateWorld(true)。InstantiateWorld IL_008e-0117 会**整体换掉**
    ///     worldBlocks / chunks / renderChunks / ChunkUpdated / chunkScripts 与 FluidManager.fluid，
    ///     IL_03d1 再 StartCoroutine(GenerateWorld)（WorldPlaceEntities 重新铺物品）。所以「物质刷新」
    ///     = 这一层被整层重掷，是 RegenerateWorld 的定义，不是我们能关掉的东西（关掉它就没有跳层了）。
    ///   · 游戏自己的清理 Clear 只覆盖三类：BuildingEntity（含尸体：CorpseScript::Start IL_001d-0024
    ///     GetComponent&lt;BuildingEntity&gt;）、父物体为 null 或名为 DOSPAWN 的 Item（IL_007f-00da）、
    ///     worldGrid 的全部子物体（IL_010e-0141）。世界物品都是无父 Instantiate（DistributeEntities IL_01a9），
    ///     因此正常情况下会被清干净；**唯一会被漏掉的是「父物体既不是 null 也不是 DOSPAWN」的 Item**
    ///     （也就是被挂到某个 transform 下的物品，例如玩家随身容器/尸体/敌对身上的东西）。
    ///     这就是本模块的可选补偿项 clean：跳层前记下 Item::allItems 的实例 id 快照，跳层完成后凡
    ///     「同一实例仍然活着 且 不在玩家身上」的，就是游戏没清掉的旧世界残留，直接销毁。
    ///     新世界的物品是新的实例 id，永远不会被这条规则误伤（这正是不按位置/不按 id 盲扫的原因）。
    ///     开关默认关闭：根因在游戏侧（整层重掷），是否清理残留由用户决定。
    /// 危险操作：目标层先在滑条选，再勾 ①解锁、再勾 ②执行（两次独立确认）才会触发。
    /// </summary>
    public sealed class SkipLayer : ModuleBase
    {
        private const int MaxLayer = 10;

        /// <summary>生成起步的观察期：&lt;Clear&gt; 的两帧 + InstantiateWorld 建 chunk 都在这段里，避免误判完成。</summary>
        private const float MinObserve = 2.5f;

        /// <summary>硬超时：超过就判定失败并给出提示，不靠调大等待时间掩盖问题。</summary>
        private const float HardTimeout = 90f;

        private const float PollInterval = 0.5f;

        private static readonly FieldInfo DoingRegenField =
            AccessTools.Field(typeof(WorldGeneration), "doingRegen");

        private static readonly FieldInfo InstantiatingField =
            AccessTools.Field(typeof(WorldGeneration), "instantiatingWorld");

        private readonly SliderSetting _layer;
        private readonly BoolSetting _arm;
        private readonly BoolSetting _jump;
        private readonly BoolSetting _cleanItems;

        /// <summary>
        /// 跳层前的 Item 快照（实例 id → 组件引用）：跳层后「同一个实例」还在 = 游戏 Clear 没清掉的旧世界残留。
        /// 存引用而不是只存 id：GetInstanceID 理论上可能在对象销毁后被复用，靠 ReferenceEquals 兜住这种情形。
        /// </summary>
        private readonly Dictionary<int, Item> _before = new Dictionary<int, Item>();

        /// <summary>跳层进行中（供补丁判断是否要打日志）。</summary>
        internal static bool InFlight;

        private bool _suppress;
        private bool _suspendedIntel;
        private bool _armed;
        private bool _pending;
        private bool _waiting;
        private float _started;
        private float _nextPoll;

        public SkipLayer()
        {
            _layer = Add(new SliderSetting("layer", L.T("目标层数", "Target layer"), 2.0, 1.0, MaxLayer, 0));
            _arm = Add(new BoolSetting("arm", L.T("① 解锁跳层", "1) Unlock layer jump"), false));
            _jump = Add(new BoolSetting("jump", L.T("② 执行跳层（点一下开始生成）", "2) Jump now"), false));
            _cleanItems = Add(new BoolSetting("cleanItems",
                L.T("跳层后清理世界物品（补偿游戏漏清的旧物品）", "Clean up leftover world items after the jump"), false));
            _arm.Changed += OnArmChanged;
            _jump.Changed += OnJumpChanged;
        }

        public override string Name => "SkipLayer";

        public override string DisplayName => L.T("跳层", "Skip Layer");

        public override string Description => L.T(
            "用游戏自己的 RegenerateWorld 直接把世界重生成到指定层。需要两次确认才会执行，层数上限 " + MaxLayer +
            "；生成失败会明确提示，不会静默卡住。" +
            "「跳层后物质重复刷新」是 RegenerateWorld 本身的语义（整层 worldBlocks/chunks/fluid 全部换新，物品重新铺），" +
            "游戏自己的 Clear 会清掉无父物品与建筑实体；可选的「清理世界物品」只补清它漏掉的那批" +
            "（跳层前就在、跳层后仍在、且不在玩家身上的旧物品），默认关闭。",
            "Regenerates the world at the chosen layer using the game's own RegenerateWorld. Two confirmations required; " +
            "failures are reported instead of hanging. 'Matter refreshes after a jump' is what RegenerateWorld does by " +
            "design (worldBlocks/chunks/fluid are all replaced and loot is re-placed); the game's own Clear removes " +
            "unparented items and building entities. The optional 'clean up world items' switch only removes what Clear " +
            "misses (items that existed before the jump, still exist after it, and are not carried by the player). Off by default.");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnEnable()
        {
            _armed = false;
            _pending = false;
            _waiting = false;
            ResetButtons();
        }

        public override void OnDisable()
        {
            _armed = false;
            _pending = false;
            _waiting = false;
            ResumeIntel("module disabled");
            ResetButtons();
        }

        public override void OnUpdate()
        {
            try
            {
                if (_pending)
                {
                    _pending = false;
                    TryJump();
                }

                if (_waiting) Poll();
            }
            catch (Exception e)
            {
                _waiting = false;
                ResumeIntel("update exception");
                WorldLog.Once("SkipLayer.Update", e);
            }
        }

        private void OnArmChanged()
        {
            if (_suppress) return;
            _armed = _arm.Value;
            if (_armed)
                Notifications.Show(L.T("已解锁：再勾选②执行跳层", "Unlocked: tick ② to jump"), true);
        }

        /// <summary>只置位：真正启动协程留到下一帧 OnUpdate，见类注释②。</summary>
        private void OnJumpChanged()
        {
            if (_suppress || !_jump.Value) return;
            if (!Enabled) return;
            _pending = true;
        }

        private void TryJump()
        {
            bool armed = _armed;
            ResetButtons();
            if (!armed)
            {
                Notifications.Show(L.T("请先勾选①解锁跳层", "Tick ① to unlock first"), false);
                return;
            }

            WorldGeneration world = WorldGeneration.world;
            if (world == null || !world.worldExists)
            {
                Notifications.Show(L.T("世界尚未就绪", "World not ready"), false);
                return;
            }
            if (_waiting)
            {
                Notifications.Show(L.T("上一次跳层仍在进行", "A jump is still in progress"), false);
                return;
            }
            if (world.cutsceneActive)
            {
                Notifications.Show(L.T("过场动画中，稍后再试", "Cutscene playing, try later"), false);
                return;
            }
            if (world.generatingWorld || Flag(DoingRegenField, world) || Flag(InstantiatingField, world))
            {
                Notifications.Show(L.T("世界正在生成/过场中，稍后再试", "World is busy, try again later"), false);
                return;
            }

            PlayerCamera camera = PlayerCamera.main;
            if (camera == null || camera.body == null)
            {
                Notifications.Show(L.T("玩家角色尚未就绪", "Player body not ready"), false);
                return;
            }
            // RegenerateWorld 的第一条语句就是 GlobalDark.main.Darken()（IL_003b-0040）：没有它协程会立刻中断，
            // 而 doingRegen 已经在 IL_002f 被闩成 true —— 那正是「跳层后世界再也走不动」的形状。
            if (GlobalDark.main == null)
            {
                Notifications.Show(L.T("全局变暗对象缺失，无法安全生成", "GlobalDark missing, refusing to generate"), false);
                return;
            }

            MinigameBase minigame = MinigameBase.main;
            if (minigame != null && minigame.currentMinigame != null)
            {
                Notifications.Show(L.T("请先结束当前小游戏", "Finish the minigame first"), false);
                return;
            }

            // 与游戏自己的入口 WorldGeneration::ContinueRun IL_0045-0058 对齐：它下潜前先清 forceWalk、
            // 关掉 savePanel。否则残留状态会让 WorldGeneration::Update IL_0a8f-0aa2 在新世界里立刻
            // 重新打开下潜面板并强制玩家继续往下走（WorldGeneration::Update 只在 y &lt; -halfHeight + 3.1 时开面板）。
            try
            {
                camera.body.forceWalk = false;
                if (world.savePanel != null && world.savePanel.activeSelf) world.savePanel.SetActive(false);
            }
            catch (Exception e)
            {
                WorldLog.Once("SkipLayer.ResetDescentState", e);
            }

            int target = (int)_layer.Value;
            int max = Math.Min(MaxLayer, world.amountOfLayers - 1);
            if (max < 1) max = 1;
            if (target > max) target = max;
            if (target < 1) target = 1;

            int previousDepth = world.biomeDepth;
            // 生成期间暂停「每帧写玩家状态」的模块：HandleBody 在本阶段本来就早退（IL_0000-0018），
            // 写入没有收益；暂停后任何生成期回调都不会把玩家状态改到一半。
            _suspendedIntel = true;
            InFlight = true;
            IgnoreIntelligence.SetSuspended(true);
            LivePlugin.Log?.LogInfo("[World] SkipLayer: start layer " + target + " (from " + (previousDepth + 1) +
                "); IgnoreIntelligence writes suspended for generation");

            if (_cleanItems.Value) CaptureBeforeJump();

            world.biomeDepth = target - 1;
            try
            {
                world.StartCoroutine(world.RegenerateWorld(false));
            }
            catch (Exception e)
            {
                // 协程连第一段都没跑起来：别把 biomeDepth 留在半路上。
                world.biomeDepth = previousDepth;
                ResumeIntel("start failed");
                WorldLog.Once("SkipLayer.Start", e);
                Notifications.Show(L.T("跳层启动失败（详见日志）", "Could not start the layer jump (see log)"), false);
                return;
            }

            _waiting = true;
            _started = Time.time;
            _nextPoll = Time.time + PollInterval;
            Notifications.Show(L.T("正在生成第 " + target + " 层", "Generating layer " + target), true);
        }

        /// <summary>
        /// 完成判据取 generatingWorld + doingRegen + instantiatingWorld + loadingObject 四者：
        /// doingRegen 在 &lt;RegenerateWorld&gt; IL_013f 就被清掉（早于 InstantiateWorld），单看它会在
        /// 「Clear 结束、InstantiateWorld 还没开始」的空档里误报完成；loadingObject 由 &lt;Clear&gt; IL_0029 打开、
        /// 由 &lt;InstantiateWorld&gt; IL_03b0 或 &lt;FinishWorldGeneration&gt; IL_01ea 关闭，正好盖住那个空档。
        /// </summary>
        private void Poll()
        {
            if (Time.time < _nextPoll) return;
            _nextPoll = Time.time + PollInterval;

            WorldGeneration world = WorldGeneration.world;
            if (world == null)
            {
                _waiting = false;
                ResumeIntel("world reference lost");
                return;
            }

            float elapsed = Time.time - _started;
            if (elapsed > MinObserve && IsFinished(world))
            {
                _waiting = false;
                // 先补清（用跳层前的实例 id 快照），再失效缓存 / 恢复写入：CleanLeftovers 内部会清空快照，
                // 而 ResumeIntel 也会清空它，所以顺序必须是「清理 → ResumeIntel」。
                int cleaned = 0;
                if (_cleanItems.Value)
                {
                    try { cleaned = CleanLeftovers(); }
                    catch (Exception e) { WorldLog.Once("SkipLayer.CleanLeftovers", e); }
                }
                Live.Modules.Render.EntityCache.Invalidate();
                LivePlugin.Log?.LogInfo("[World] SkipLayer: finished layer " + (world.biomeDepth + 1) + " in " +
                    elapsed.ToString("0.0") + "s (" + Latches(world) + ")" +
                    (cleaned > 0 ? "; cleaned " + cleaned + " leftover item(s)" : ""));
                ResumeIntel("generation finished");
                Notifications.Show(L.T("已到达第 " + (world.biomeDepth + 1) + " 层", "Now on layer " + (world.biomeDepth + 1)), true);
                return;
            }

            if (elapsed <= HardTimeout) return;

            _waiting = false;
            bool stillGenerating = world.generatingWorld || Flag(InstantiatingField, world);
            if (stillGenerating)
            {
                // 世界确实还在生成：绝不替游戏清 generatingWorld —— chunks 可能还是 null，
                // 一放行生成期闸门（Body::HandlePhysics 等都会读这个字段）就会拿空世界跑物理。
                LivePlugin.Log?.LogWarning("[World] SkipLayer: generation still running after " + (int)HardTimeout +
                    "s, giving up the watchdog (" + Latches(world) + ")");
                ResumeIntel("watchdog gave up while generation still running");
                Notifications.Show(L.T(
                    "世界生成超过 " + (int)HardTimeout + " 秒仍未结束（游戏侧卡住）：请退出到主菜单重进本局",
                    "World generation has not finished after " + (int)HardTimeout + "s: quit to the main menu and re-enter"), false);
                return;
            }

            if (Flag(DoingRegenField, world))
            {
                // 协程在 yield 之后中断了（RegenerateWorld 只在 IL_013f 清 doingRegen），把闩释放掉，
                // 否则 WorldGeneration::Update IL_0990 与 ContinueRun IL_0001-0006 会永久拒绝换层。
                SetFlag(DoingRegenField, world, false);
                Live.Modules.Render.EntityCache.Invalidate();
                LivePlugin.Log?.LogWarning("[World] SkipLayer: RegenerateWorld never finished, doingRegen latch released (" +
                    Latches(world) + ")");
                ResumeIntel("doingRegen latch released");
                Notifications.Show(L.T(
                    "跳层失败：生成协程中断，已释放游戏锁，可重试（层数可能未变）",
                    "Layer jump failed: the generation coroutine died; game lock released, safe to retry"), false);
                return;
            }

            Live.Modules.Render.EntityCache.Invalidate();
            LivePlugin.Log?.LogWarning("[World] SkipLayer: jump timed out after " + (int)HardTimeout +
                "s with no generation in flight (" + Latches(world) + ")");
            ResumeIntel("timeout with no generation in flight");
            Notifications.Show(L.T("跳层超时（世界未生成）", "Layer jump timed out"), false);
        }

        /// <summary>
        /// 跳层前的物品实例 id 快照：跳完核对「同一实例是否还活着」，还活着的就是游戏 Clear 漏掉的旧世界物品。
        /// 用实例 id 而不是 id/坐标：新世界铺的物品必然是新的实例，绝不误伤（坐标与 id 每层都会重复）。
        /// </summary>
        private void CaptureBeforeJump()
        {
            _before.Clear();
            List<Item> all = Item.allItems;
            if (all == null) return;
            for (int i = 0; i < all.Count; i++)
            {
                Item item = all[i];
                if (item == null) continue;
                _before[item.GetInstanceID()] = item;
            }
            LivePlugin.Log?.LogInfo("[World] SkipLayer: item snapshot taken (" + _before.Count + " instance(s))");
        }

        /// <summary>
        /// 补偿清理：只销毁「跳层前存在 + 跳层后仍存在 + 不在玩家身上」的物品（Clear 漏掉的那批），
        /// 新世界的物品实例 id 不在快照里，一概不动。销毁用游戏自己的路径 Object.Destroy(item.gameObject)
        /// （Item::Update IL_0175 与 &lt;Clear&gt; IL_00ce 都是这一句，Item::OnDestroy 负责摘出 allItems）。
        /// </summary>
        private int CleanLeftovers()
        {
            if (_before.Count == 0) return 0;

            PlayerCamera camera = PlayerCamera.main;
            Body body = camera != null ? camera.body : null;
            Transform player = body != null ? body.transform : null;
            if (player == null)
            {
                // 拿不到玩家就没法区分「随身」与「遗留」：宁可不清，也不能把玩家的背包一起烧了。
                _before.Clear();
                LivePlugin.Log?.LogWarning("[World] SkipLayer: cleanup skipped, player body missing");
                return 0;
            }

            List<Item> all = Item.allItems;
            if (all == null || all.Count == 0)
            {
                _before.Clear();
                return 0;
            }

            int removed = 0;
            Item[] snapshot = all.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                Item item = snapshot[i];
                if (item == null) continue;
                if (!IsLeftover(item)) continue;
                if (IsCarriedByPlayer(item.transform, player)) continue;
                UnityEngine.Object.Destroy(item.gameObject);
                removed++;
            }
            _before.Clear();
            return removed;
        }

        /// <summary>
        /// 是不是「跳层前就在、现在还在」的同一个实例。三道判据缺一不可：
        ///   · 实例 id 在快照里；
        ///   · 快照里记的那个组件还活着（original == null 说明它已被游戏 Clear 销毁 ⇒ 这一项不是残留）；
        ///   · 就是同一个托管对象（ReferenceEquals；同 id 但换了包装器时宁可漏清，也不误删新世界的物品）。
        /// </summary>
        private bool IsLeftover(Item item)
        {
            Item original;
            if (!_before.TryGetValue(item.GetInstanceID(), out original)) return false;
            if (original == null) return false;
            return ReferenceEquals(original, item);
        }

        /// <summary>
        /// 玩家携带物：沿 parent 上溯命中玩家 transform 即算（Body::PickUpItem / Body::WearWearable 用
        /// Transform::SetParent 挂到肢体，Container::LoadItem 挂到容器，容器再挂到玩家身上）。
        /// </summary>
        private static bool IsCarriedByPlayer(Transform item, Transform player)
        {
            if (item == null || player == null) return false;
            Transform t = item;
            for (int depth = 0; depth < 16 && t != null; depth++)
            {
                if (t == player) return true;
                t = t.parent;
            }
            return false;
        }

        /// <summary>超时日志用的闩快照，便于用户复现后直接判断卡在哪一段。</summary>
        private static string Latches(WorldGeneration world)
        {
            return "generatingWorld=" + world.generatingWorld +
                   " doingRegen=" + Flag(DoingRegenField, world) +
                   " instantiatingWorld=" + Flag(InstantiatingField, world) +
                   " loading=" + (world.loadingObject != null && world.loadingObject.activeSelf);
        }

        /// <summary>恢复被本模块暂停的写入（重复调用安全；只有第一次会写日志）。</summary>
        private void ResumeIntel(string reason)
        {
            InFlight = false;
            _before.Clear();
            if (!_suspendedIntel) return;
            _suspendedIntel = false;
            IgnoreIntelligence.SetSuspended(false);
            LivePlugin.Log?.LogInfo("[World] SkipLayer: " + reason + "; IgnoreIntelligence resumed");
        }

        private static bool IsFinished(WorldGeneration world)
        {
            if (world.generatingWorld) return false;
            if (Flag(DoingRegenField, world)) return false;
            if (Flag(InstantiatingField, world)) return false;
            return world.loadingObject == null || !world.loadingObject.activeSelf;
        }

        private static bool Flag(FieldInfo field, WorldGeneration world)
        {
            if (field == null) return false;
            object value = field.GetValue(world);
            return value is bool && (bool)value;
        }

        private static void SetFlag(FieldInfo field, WorldGeneration world, bool value)
        {
            if (field == null) return;
            field.SetValue(world, value);
        }

        private void ResetButtons()
        {
            _suppress = true;
            _arm.Value = false;
            _jump.Value = false;
            _suppress = false;
            _armed = false;
        }
    }

    /// <summary>
    /// 诊断探针：IncreaseDepthByLayer IL_001c-002d 会调用 Skills::AddExp(2, 80)（喂 INT 经验）。
    /// 上一轮「跳层卡死」正是死在这条经验链的 while (expINT &gt;= maxINT) 无限自增上；主线程死循环时
    /// OnUpdate 也停摆，90s 看门狗永远不会触发，所以必须在进入该调用前留一条日志。
    /// 只在 SkipLayer 自己发起跳层时记录，正常下潜不刷屏。
    /// </summary>
    [HarmonyPatch(typeof(WorldGeneration), "IncreaseDepthByLayer")]
    internal static class SkipLayerDepthPatch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            if (!SkipLayer.InFlight) return;
            LivePlugin.Log?.LogInfo("[World] SkipLayer: IncreaseDepthByLayer entered (grants Skills::AddExp(2,80) INT exp)");
        }
    }
}
