using System;
using HarmonyLib;
using Live.Core;
using Live.Modules.Misc;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 跳级（跳到第 N 层）。状态判据、反射、超时兜底、完成后清理（EntityCache + 旧世界残留物品）全在 WorldGenState
    /// （逐条 IL 出处也在那边）；本类只保留设置项、两步确认、生命周期、preflight、触发 RegenerateWorld 与提示/日志。
    ///
    /// 入口是游戏自己的 RegenerateWorld(false)（控制台 &lt;RegisterAllCommands&gt;b__51_7 走的同一条路）。层号口径（2026-12 IL 复核）：
    ///   · 游戏显示 / 存档的层号是 1 基：FinishWorldGeneration d__216 IL_0209-022f 用 "layer" + (biomeDepth + 1) 拼层名，
    ///     biomeTitles[i] = layertitle(i+1)；SaveInfo.biome = biomeDepth + 1。
    ///   · RegenerateWorld d__170 在 WaitUntil(darkening) 之后才 biomeDepth += 1（IL_00a3-00b7；biomeDepth &gt;=
    ///     amountOfLayers - 1 时折回 1，IL_00be-00c0）。IncreaseDepthByLayer IL_0000-0032 只加 totalTraveled 与
    ///     Skills::AddExp(2,80)，不碰 biomeDepth；InstantiateWorld d__223 IL_0041-0057 只做上界夹紧，不加深度。
    ///   · 所以启动前写 biomeDepth = target - 2（WorldGenState.BiomeDepthForTarget）：+1 之后 = target - 1，HUD 显示
    ///     Layer target。旧写法 target - 1 会落到 target + 1 层（用户报的「跳 1 到 2」）。
    ///   · 上界取 amountOfLayers - 2 的初值：target ≤ min(MaxLayer, amountOfLayers) 时初值 ≤ amountOfLayers - 2，不会折回。
    /// 为什么要自己做看门狗：doingRegen / generatingWorld 这两个一次性闩只能由游戏复位，协程在 yield 之后中断时界面不报错、
    /// 游戏不崩，只会永远停在那里（上一轮「跳层卡死」实为 IncreaseDepthByLayer 喂 Skills::AddExp(2,80) 把 INT 钉到 100 后
    /// Skills::CheckForLevelUp 无限自增，见 IgnoreIntelligence；故进入前先落日志并暂停该模块写状态）。
    /// 「跳层后物质重复刷新」是 RegenerateWorld 的定义（InstantiateWorld IL_008e-0117 整体换掉 worldBlocks/chunks/
    /// renderChunks/fluid 并重铺物品），不是能关掉的东西。游戏自己的 Clear 只清 BuildingEntity、父物体为 null 或名为
    /// DOSPAWN 的 Item、worldGrid 子物体；挂在某个 transform 下（随身容器/尸体/敌对身上）的旧 Item 会留到新世界
    /// —— 这就是可选的 clean 补偿（WorldGenState.CaptureItems / CleanLeftovers），默认关闭。
    /// 危险操作：滑条选层 → 勾 ①解锁 → 勾 ②执行（两次独立确认）才触发。
    /// </summary>
    public sealed class SkipLayer : ModuleBase
    {
        private const int MaxLayer = 10;

        private readonly SliderSetting _layer;
        private readonly BoolSetting _arm;
        private readonly BoolSetting _jump;
        private readonly BoolSetting _cleanItems;

        /// <summary>跳层进行中（供补丁判断是否要打日志）。</summary>
        internal static bool InFlight;

        /// <summary>非 null = 观察窗开着（生成进行中），取代原来的 _waiting / _started 两个字段。</summary>
        private WorldGenState _gen;

        private bool _suppress;
        /// <summary>IgnoreIntelligence 写入是否被本模块暂停（全局单一状态；静态保存，语言重建换实例也不丢）。</summary>
        private static bool _suspendedIntel;
        /// <summary>生成中途停止时把恢复推迟到世界生成结束（L12）。</summary>
        private static bool _resumePending;
        private bool _armed;
        private bool _pending;
        private float _nextPoll;

        public SkipLayer()
        {
            _layer = Add(new SliderSetting("layer", L.K("skiplayer_target_layer"), 2.0, 1.0, MaxLayer, 0));
            _arm = Add(new BoolSetting("arm", L.K("skiplayer_1_unlock_layer_jump"), false));
            _jump = Add(new BoolSetting("jump", L.K("skiplayer_2_jump_now"), false));
            _cleanItems = Add(new BoolSetting("cleanItems",
                L.K("skiplayer_clean_up_leftover_world_items_after_the_jump"), false));
            _arm.Changed += OnArmChanged;
            _jump.Changed += OnJumpChanged;
        }

        public override string Name => "SkipLayer";

        public override string DisplayName => L.K("skiplayer");

        public override string Description => L.T(
            "用游戏自己的 RegenerateWorld 直接把世界重生成到指定层。需要两次确认才会执行，层数上限 " + MaxLayer +
            "；生成失败会明确提示，不会静默卡住。" +
            "「跳层后物质重复刷新」是 RegenerateWorld 本身的语义（整层 worldBlocks/chunks/fluid 全部换新，物品重新铺），" +
            "游戏自己的 Clear 会清掉无父物品与建筑实体；可选的「清理世界物品」只补清它漏掉的那批" +
            "（跳层前就在、跳层后仍在、且不在玩家身上的旧物品），默认关闭。",
            "Regenerates the world at the chosen layer using the game's own RegenerateWorld. Two confirmations required; " +
            "failures are reported instead of hanging. 'Matter refreshes after a jump' is what RegenerateWorld does by " +
            "design (worldBlocks/chunks/fluid are all replaced and loot is re-placed); the game's own Clear removes unparented " +
            "items and building entities, and the optional switch only removes what Clear misses (items that existed before the " +
            "jump, still exist after it, and are not carried by the player). Off by default.");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnEnable()
        {
            _armed = false;
            _pending = false;
            _gen = null;
            ResetButtons();
        }

        public override void OnDisable()
        {
            _armed = false;
            _pending = false;
            Stop("module disabled");
            ResetButtons();
        }

        public override void OnUpdate()
        {
            try
            {
                if (_pending) { _pending = false; TryJump(); }
                if (_gen != null) Poll();
            }
            catch (Exception e)
            {
                Stop("update exception");
                WorldLog.Once("SkipLayer.Update", e);
            }
        }

        private void OnArmChanged()
        {
            if (_suppress) return;
            _armed = _arm.Value;
            if (_armed)
                Notifications.Show(L.K("skiplayer_unlocked_tick_to_jump"), true);
        }

        /// <summary>只置位：真正启动协程留到下一帧 OnUpdate（IMGUI 一帧多次回调，不能在里面半途改世界）。</summary>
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
            if (!armed) { Notifications.Show(L.K("skiplayer_tick_to_unlock_first"), false); return; }
            if (_gen != null) { Notifications.Show(L.K("skiplayer_a_jump_is_still_in_progress"), false); return; }

            WorldGeneration world = WorldGeneration.world;
            string reason;
            WorldGenGate gate = WorldGenState.CanStart(world, out reason);
            if (gate != WorldGenGate.Ready)
            {
                if (gate == WorldGenGate.Busy || gate == WorldGenGate.Unknown)
                    LivePlugin.Log?.LogWarning("[World] SkipLayer: jump refused, " + reason);
                Notifications.Show(GateMessage(gate), false);
                return;
            }
            PlayerCamera camera;
            string blocker = Blocker(out camera);
            if (blocker != null) { Notifications.Show(blocker, false); return; }
            // 只有一层（含任何非沙盒的单层世界）也没地方可跳；amountOfLayers 钳到 1 去 RegenerateWorld 只会白换一次世界。
            if (world.amountOfLayers <= 1)
            {
                Notifications.Show(L.T("本局只有一层，没有可跳的目标层", "This run has only one layer — nothing to jump to"), false);
                return;
            }

            // 与游戏自己的入口 WorldGeneration::ContinueRun IL_0045-0058 对齐：下潜前先清 forceWalk、关掉 savePanel，
            // 否则残留状态会让 WorldGeneration::Update IL_0a8f-0aa2 在新世界里立刻重开下潜面板并强制玩家继续下潜。
            try
            {
                camera.body.forceWalk = false;
                if (world.savePanel != null && world.savePanel.activeSelf) world.savePanel.SetActive(false);
            }
            catch (Exception e) { WorldLog.Once("SkipLayer.ResetDescentState", e); }

            int target = (int)_layer.Value;
            int max = Math.Max(1, Math.Min(MaxLayer, world.amountOfLayers));
            if (target > max) target = max;
            if (target < 1) target = 1;

            int previousDepth = world.biomeDepth;
            // 生成期暂停「每帧写玩家状态」的模块：HandleBody 在本阶段本来就早退（IL_0000-0018），写入没有收益。
            // 快照必须在写 biomeDepth / 启动协程之前取：协程第一段同步跑完，Clear 之后旧物品就没了。
            _gen = WorldGenState.Begin();
            _suspendedIntel = true;
            InFlight = true;
            IgnoreIntelligence.SetSuspended(true);
            LivePlugin.Log?.LogInfo("[World] SkipLayer: start layer " + target + " (from " + (previousDepth + 1) +
                "); IgnoreIntelligence writes suspended for generation");
            if (_cleanItems.Value) _gen.CaptureItems();

            world.biomeDepth = WorldGenState.BiomeDepthForTarget(target);
            try
            {
                world.StartCoroutine(world.RegenerateWorld(false));
            }
            catch (Exception e)
            {
                // 协程连第一段都没跑起来：别把 biomeDepth 留在半路上。
                world.biomeDepth = previousDepth;
                Stop("start failed");
                WorldLog.Once("SkipLayer.Start", e);
                Notifications.Show(L.K("skiplayer_could_not_start_the_layer_jump_see_log"), false);
                return;
            }

            // H9：轮询节拍用 unscaledTime（Timer 冻结时 Time.time 不前进）。
            _nextPoll = Time.unscaledTime + WorldGenState.PollInterval;
            Notifications.Show(L.T("正在生成第 " + target + " 层", "Generating layer " + target), true);
        }

        /// <summary>启动前剩下的三道闸门（玩家身体 / GlobalDark / 小游戏）；返回提示文案，null = 放行。</summary>
        private static string Blocker(out PlayerCamera camera)
        {
            camera = PlayerCamera.main;
            if (camera == null || camera.body == null) return L.K("skiplayer_player_body_not_ready");
            // RegenerateWorld 第一条语句就是 GlobalDark.main.Darken()（IL_003b-0040）：没有它协程会立刻中断，
            // 而 doingRegen 已经在 IL_002f 被闩成 true —— 那正是「跳层后世界再也走不动」的形状。
            if (GlobalDark.main == null) return L.K("skiplayer_globaldark_missing_refusing_to_generate");
            MinigameBase minigame = MinigameBase.main;
            if (minigame != null && minigame.currentMinigame != null) return L.K("skiplayer_finish_the_minigame_first");
            // 沙盒模式（教程沙盒 SandboxCourse，游戏语言 other/sandbox）只有固定的一层，世界不是按种子生成的正常世界：
            // RegenerateWorld 会把它换成正常生成的世界（尸体、柠檬水罐、间歇泉、食物箱…），所以沙盒里直接拒绝跳层。
            TutorialHandler tutorial = TutorialHandler.main;
            if (tutorial != null && tutorial.activeCourse is SandboxCourse)
                return L.T("沙盒模式只有固定的一层，不支持跳层", "Sandbox mode has only one fixed layer — layer jump is not available");
            return null;
        }

        /// <summary>等待完成：判定与超时分类都在 WorldGenState，这里只分派结果。</summary>
        private void Poll()
        {
            if (Time.unscaledTime < _nextPoll) return;
            _nextPoll = Time.unscaledTime + WorldGenState.PollInterval;

            WorldGeneration world = WorldGeneration.world;
            if (world == null) { Stop("world reference lost"); return; }
            switch (_gen.Observe(world))
            {
                case WorldGenOutcome.Finished: Finish(world); return;
                case WorldGenOutcome.TimedOut: TimedOut(world); return;
            }
        }

        private void Finish(WorldGeneration world)
        {
            // 先补清（跳层前的 Item 直接引用快照，不读完成时的 Item.allItems），再失效缓存 / 恢复写入：CleanLeftovers 与 Stop 都会丢弃快照。
            int cleaned = 0;
            if (_cleanItems.Value)
            {
                try { cleaned = _gen.CleanLeftovers(); }
                catch (Exception e) { WorldLog.Once("SkipLayer.CleanLeftovers", e); }
            }
            float elapsed = _gen.OnFinished();
            LivePlugin.Log?.LogInfo("[World] SkipLayer: finished layer " + (world.biomeDepth + 1) + " in " +
                elapsed.ToString("0.0") + "s (" + WorldGenState.Describe(world) + ")" +
                (cleaned > 0 ? "; cleaned " + cleaned + " leftover item(s)" : ""));
            Stop("generation finished");
            Notifications.Show(L.T("已到达第 " + (world.biomeDepth + 1) + " 层", "Now on layer " + (world.biomeDepth + 1)), true);
        }

        /// <summary>90s 硬超时兜底：按 WorldGenState 的三态分类决定能不能写回，绝不盲动 generatingWorld。</summary>
        private void TimedOut(WorldGeneration world)
        {
            string latches = WorldGenState.Describe(world);
            switch (_gen.ClassifyTimeout(world))
            {
                case WorldGenTimeout.StillGenerating:
                    // 世界确实还在生成：绝不替游戏清 generatingWorld —— chunks 可能还是 null，
                    // 一放行生成期闸门（Body::HandlePhysics 等都会读它）就会拿空世界跑物理。
                    LivePlugin.Log?.LogWarning("[World] SkipLayer: generation still running after " +
                        (int)WorldGenState.HardTimeout + "s, giving up the watchdog (" + latches + ")");
                    Stop("watchdog gave up while generation still running");
                    Notifications.Show(L.T("世界生成超过 " + (int)WorldGenState.HardTimeout +
                        " 秒仍未结束（游戏侧卡住）：请退出到主菜单重进本局",
                        "World generation has not finished after " + (int)WorldGenState.HardTimeout +
                        "s: quit to the main menu and re-enter"), false);
                    return;
                case WorldGenTimeout.LatchStuck:
                    // 协程在 yield 之后中断了（RegenerateWorld 只在 IL_013f 清 doingRegen）：把闩释放掉，
                    // 否则 WorldGeneration::Update IL_0990 与 ContinueRun IL_0001-0006 会永久拒绝换层。
                    if (!_gen.TryReleaseLatch(world))
                    {
                        TimeoutUnknown(world); // 闩读不到或写不进：不盲写
                        return;
                    }
                    _gen.OnFinished();
                    LivePlugin.Log?.LogWarning("[World] SkipLayer: RegenerateWorld never finished, doingRegen latch released (" +
                        latches + ")");
                    Stop("doingRegen latch released");
                    Notifications.Show(L.K("skiplayer_layer_jump_failed_the_generation_coroutine_died_game_lock_releas"), false);
                    return;
                case WorldGenTimeout.NoGeneration:
                    _gen.OnFinished();
                    LivePlugin.Log?.LogWarning("[World] SkipLayer: jump timed out after " + (int)WorldGenState.HardTimeout +
                        "s with no generation in flight (" + latches + ")");
                    Stop("timeout with no generation in flight");
                    Notifications.Show(L.K("skiplayer_layer_jump_timed_out"), false);
                    return;
                default:
                    TimeoutUnknown(world);
                    return;
            }
        }

        /// <summary>反射读不到闩字段时的收场：保持游戏锁原样，只提示用户（日志里有 unknown 快照）。</summary>
        private void TimeoutUnknown(WorldGeneration world)
        {
            _gen.OnFinished();
            LivePlugin.Log?.LogWarning("[World] SkipLayer: generation state unreadable after " +
                (int)WorldGenState.HardTimeout + "s (reflection failed), doingRegen left untouched (" +
                WorldGenState.Describe(world) + ")");
            Stop("timeout with unknown generation state");
            Notifications.Show(L.K("skiplayer_layer_jump_timed_out_world_generation_state_is_unreadable_game_l"), false);
        }

        private static string GateMessage(WorldGenGate gate)
        {
            switch (gate)
            {
                case WorldGenGate.WorldNotReady: return L.K("skiplayer_world_not_ready");
                case WorldGenGate.Cutscene: return L.K("skiplayer_cutscene_playing_try_later");
                case WorldGenGate.Busy: return L.K("skiplayer_world_is_busy_try_again_later");
                default:
                    return L.K("skiplayer_cannot_tell_whether_the_world_is_generating_reflection_failed_se");
            }
        }

        /// <summary>结束观察窗并恢复被本模块暂停的写入（幂等）；reason 只进日志。</summary>
        private void Stop(string reason)
        {
            if (_gen != null) _gen.DiscardItems();
            _gen = null;
            ResumeIntel(reason);
        }

        /// <summary>
        /// 恢复被本模块暂停的写入（重复调用安全；只有第一次会写日志）。
        /// L12：生成仍在进行（Phase != Idle）时绝不立即恢复 —— 那会让 IgnoreIntelligence 在生成期
        /// 每帧写玩家状态（chunks 可能还没就绪）。改由 ResumeIntelWhenIdle 在世界生成结束后补做。
        /// </summary>
        private static void ResumeIntel(string reason)
        {
            InFlight = false;
            if (!_suspendedIntel) return;
            WorldGeneration world = WorldGeneration.world;
            if (world != null && WorldGenState.Phase(world) != WorldGenPhase.Idle)
            {
                _resumePending = true;
                LivePlugin.Log?.LogInfo("[World] SkipLayer: " + reason +
                    "; world generation still in flight, IgnoreIntelligence resume deferred until it finishes");
                return;
            }
            _suspendedIntel = false;
            _resumePending = false;
            IgnoreIntelligence.SetSuspended(false);
            LivePlugin.Log?.LogInfo("[World] SkipLayer: " + reason + "; IgnoreIntelligence resumed");
        }

        /// <summary>被推迟的 IgnoreIntelligence 恢复：世界生成结束或世界已不在后补做，每帧 O(1)。</summary>
        internal static void ResumeIntelWhenIdle()
        {
            if (!_resumePending || !_suspendedIntel) return;
            WorldGeneration world = WorldGeneration.world;
            if (world != null && WorldGenState.Phase(world) != WorldGenPhase.Idle) return;
            _resumePending = false;
            _suspendedIntel = false;
            IgnoreIntelligence.SetSuspended(false);
            LivePlugin.Log?.LogInfo("[World] SkipLayer: world generation finished; deferred IgnoreIntelligence resume done");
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
    /// 上一轮「跳层卡死」正是死在这条经验链的 while (expINT &gt;= maxINT) 无限自增上；主线程死循环时 OnUpdate
    /// 也停摆，90s 看门狗永远不会触发，所以必须在进入该调用前留一条日志。只在 SkipLayer 自己发起跳层时记录。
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

    /// <summary>
    /// L12：被推迟的 IgnoreIntelligence 恢复。挂在 WorldGeneration.Update（每帧）而不是协程方法本身：
    /// FinishWorldGeneration 是 IEnumerator，其 postfix 在协程启动那一刻就跑了，不是生成结束时。
    /// </summary>
    [HarmonyPatch(typeof(WorldGeneration), "Update")]
    internal static class SkipLayerIntelResumePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            try { SkipLayer.ResumeIntelWhenIdle(); }
            catch (Exception e) { WorldLog.Once("SkipLayer.ResumeIntel", e); }
        }
    }
}
