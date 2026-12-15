using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>世界生成期的三态判据：Unknown = 反射读不到闩字段，调用方必须按「不可判定」处理。</summary>
    internal enum WorldGenPhase
    {
        Idle,
        Busy,
        Unknown
    }

    /// <summary>一次跳层观察窗的结论。</summary>
    internal enum WorldGenOutcome
    {
        None,
        Finished,
        TimedOut
    }

    /// <summary>超时兜底时世界的真实状态。</summary>
    internal enum WorldGenTimeout
    {
        StillGenerating,
        LatchStuck,
        NoGeneration,
        Unknown
    }

    /// <summary>能否开始跳层。</summary>
    internal enum WorldGenGate
    {
        Ready,
        WorldNotReady,
        Cutscene,
        Busy,
        Unknown
    }

    /// <summary>
    /// 世界生成状态的唯一入口：反射、判据、超时兜底、完成清理都在这里，别处不再碰私有字段。
    ///
    /// 反射字段（AsmScan members）：
    ///   · doingRegen：&lt;RegenerateWorld&gt;d__170 IL_002f 置 true，IL_013f 在 InstantiateWorld **之前**清 false
    ///     ⇒ 它只说明协程走到了哪一步，不能单独当完成判据（会造成「生成中」被判成「已完成」）。
    ///   · instantiatingWorld：&lt;InstantiateWorld&gt;d__223 IL_0065 置 true、IL_03ab 复位，配合 get_worldExists 用。
    ///   · 完成判据取 generatingWorld + doingRegen + instantiatingWorld + loadingObject 四者：loadingObject 由
    ///     &lt;Clear&gt;d__172 IL_002a 打开、&lt;InstantiateWorld&gt; IL_03b1 或 &lt;FinishWorldGeneration&gt;d__216 IL_01eb 关闭，
    ///     正好盖住「Clear 结束、InstantiateWorld 未开始」那段 doingRegen 已为 false 的空档。
    /// 保守性：任何一处读不到（字段改名/类型变化/反射异常）都返回 Unknown —— 不判完成、不释放闩、不启动新的跳层；
    /// 只在首次失败时记一条日志，等 90s 超时给用户明确提示。把 Unknown 当 false 正是之前那次事故的形状。
    /// </summary>
    internal sealed class WorldGenState
    {
        /// <summary>生成起步的观察期：&lt;Clear&gt; 的两帧 + InstantiateWorld 建 chunk 都在这段里，避免误判完成。</summary>
        internal const float MinObserve = 2.5f;

        /// <summary>硬超时：超过就判定失败并给出提示，不靠调大等待时间掩盖问题。</summary>
        internal const float HardTimeout = 90f;

        internal const float PollInterval = 0.5f;

        // 私有字段名只在这里出现一次：游戏改名只需改这两行。
        private const string DoingRegenName = "doingRegen";
        private const string InstantiatingName = "instantiatingWorld";

        private static readonly FieldInfo DoingRegen = Resolve(DoingRegenName);
        private static readonly FieldInfo Instantiating = Resolve(InstantiatingName);

        /// <summary>
        /// 跳层前的 Item 快照（实例 id → 组件引用）：完成后「同一个实例」还在 = 游戏 Clear 没清掉的旧世界残留。
        /// 存引用而不是只存 id：GetInstanceID 理论上可能在对象销毁后被复用，靠 ReferenceEquals 兜住这种情形。
        /// </summary>
        private readonly Dictionary<int, Item> _before = new Dictionary<int, Item>();

        private readonly float _started;

        private WorldGenState()
        {
            _started = Time.time;
        }

        /// <summary>开始观察窗（与 StartCoroutine 同帧；观察期 2.5s，启动阶段的毫秒级误差无影响）。</summary>
        internal static WorldGenState Begin()
        {
            return new WorldGenState();
        }

        /// <summary>完成判据（四者同时为假才叫完成）。Unknown 一律不算完成。</summary>
        internal static WorldGenPhase Phase(WorldGeneration world)
        {
            if (world == null) return WorldGenPhase.Unknown;

            bool? doingRegen = ReadFlag(DoingRegen, world);
            bool? instantiating = ReadFlag(Instantiating, world);
            if (world.generatingWorld || doingRegen == true || instantiating == true || Loading(world))
                return WorldGenPhase.Busy;
            if (doingRegen == null || instantiating == null)
                return WorldGenPhase.Unknown;
            return WorldGenPhase.Idle;
        }

        /// <summary>
        /// 启动闸门：沿用原有判据（generatingWorld / doingRegen / instantiatingWorld，不看 loadingObject）。
        /// 与旧实现的唯一区别：读不到闩字段时返回 Unknown 并拒绝启动，而不是当成「没在生成」。
        /// </summary>
        internal static WorldGenGate CanStart(WorldGeneration world, out string reason)
        {
            if (world == null || !world.worldExists)
            {
                reason = "world not ready";
                return WorldGenGate.WorldNotReady;
            }
            if (world.cutsceneActive)
            {
                reason = "cutscene playing";
                return WorldGenGate.Cutscene;
            }

            bool? doingRegen = ReadFlag(DoingRegen, world);
            bool? instantiating = ReadFlag(Instantiating, world);
            if (world.generatingWorld || doingRegen == true || instantiating == true)
            {
                reason = "generation in flight (" + Describe(world) + ")";
                return WorldGenGate.Busy;
            }
            if (doingRegen == null || instantiating == null)
            {
                reason = "generation latches unreadable (" + Describe(world) + ")";
                return WorldGenGate.Unknown;
            }

            reason = null;
            return WorldGenGate.Ready;
        }

        /// <summary>
        /// 目标层（1 基：层号 = biomeDepth + 1，见 FinishWorldGeneration d__216 IL_0209-022f 与 SaveInfo.biome）→
        /// 启动 RegenerateWorld 前要写的 biomeDepth 初值。RegenerateWorld d__170 在 WaitUntil(darkening) 之后还会
        /// biomeDepth += 1（IL_00a3-00b7；IL_00be-00c0 在 &gt;= amountOfLayers - 1 时折回 1）⇒ 先写 target - 2，
        /// +1 后 = target - 1。等价于控制台 b__51_7 的「layer n → biomeDepth = n - 1」（它的 n 是 0 基索引）；
        /// target == 1 时初值 -1 与 console 的 layer 0 相同，暗屏等待期间短暂存在，+1 后回到 0。
        /// </summary>
        internal static int BiomeDepthForTarget(int targetLayer)
        {
            return targetLayer - 2;
        }

        /// <summary>
        /// 等待完成：观察期内一律 None；四闩全灭 ⇒ Finished；否则到 90s 才 TimedOut。
        /// Unknown 只会以 TimedOut 收场，永远不会被当成完成。
        /// </summary>
        internal WorldGenOutcome Observe(WorldGeneration world)
        {
            float elapsed = Time.time - _started;
            if (elapsed <= MinObserve) return WorldGenOutcome.None;
            if (Phase(world) == WorldGenPhase.Idle) return WorldGenOutcome.Finished;
            return elapsed > HardTimeout ? WorldGenOutcome.TimedOut : WorldGenOutcome.None;
        }

        /// <summary>超时分类：决定能不能、该不该写回 doingRegen。</summary>
        internal WorldGenTimeout ClassifyTimeout(WorldGeneration world)
        {
            if (world == null) return WorldGenTimeout.Unknown;

            bool? doingRegen = ReadFlag(DoingRegen, world);
            bool? instantiating = ReadFlag(Instantiating, world);
            if (world.generatingWorld || instantiating == true) return WorldGenTimeout.StillGenerating;
            if (doingRegen == null || instantiating == null) return WorldGenTimeout.Unknown;
            return doingRegen.Value ? WorldGenTimeout.LatchStuck : WorldGenTimeout.NoGeneration;
        }

        /// <summary>
        /// 只在 ClassifyTimeout 判到 LatchStuck 后调用：释放 doingRegen，让 WorldGeneration::Update IL_0990 与
        /// ContinueRun IL_0001-0006 重新允许换层。读不到或写不进都返回 false（绝不盲写）。
        /// </summary>
        internal bool TryReleaseLatch(WorldGeneration world)
        {
            if (ReadFlag(DoingRegen, world) != true) return false;
            try
            {
                DoingRegen.SetValue(world, false);
                return true;
            }
            catch (Exception e)
            {
                WorldLog.Once("WorldGenState.ReleaseLatch", e);
                return false;
            }
        }

        /// <summary>生成结束（完成或失败兜底）必须走这里：世界块/chunks 全换过 ⇒ 渲染缓存一律失效；仍生成时不调用。返回等待秒数。</summary>
        internal float OnFinished()
        {
            Live.Modules.Render.EntityCache.Invalidate();
            return Time.time - _started;
        }

        /// <summary>
        /// 跳层前的物品实例 id 快照：完成后核对「同一实例是否还活着」（新世界物品必是新实例，绝不误伤；坐标与 id 每层都会重复）。
        /// </summary>
        internal void CaptureItems()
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
        /// 补偿清理：只销毁「跳层前存在 + 跳层后仍存在 + 不在玩家身上」的物品（Clear 漏掉的那批）；销毁走 Object.Destroy。
        /// </summary>
        internal int CleanLeftovers()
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
                if (item == null || !IsLeftover(item) || IsCarriedByPlayer(item.transform, player)) continue;
                UnityEngine.Object.Destroy(item.gameObject);
                removed++;
            }
            _before.Clear();
            return removed;
        }

        /// <summary>放弃快照（观察窗提前结束）：只丢引用，不碰任何游戏对象。</summary>
        internal void DiscardItems()
        {
            _before.Clear();
        }

        /// <summary>
        /// 是不是「跳层前就在、现在还在」的同一个实例。三道判据缺一不可：实例 id 在快照里；快照里记的组件还活着
        /// （original == null ⇒ 已被游戏 Clear 销毁，不是残留）；就是同一个托管对象（ReferenceEquals，同 id 但换了
        /// 包装器时宁可漏清，也不误删新世界的物品）。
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
            if (item == null) return false;
            Transform t = item;
            for (int depth = 0; depth < 16 && t != null; depth++)
            {
                if (t == player) return true;
                t = t.parent;
            }
            return false;
        }

        /// <summary>日志用闩快照，便于用户复现后直接判断卡在哪一段。</summary>
        internal static string Describe(WorldGeneration world)
        {
            if (world == null) return "world=null";
            return "generatingWorld=" + world.generatingWorld +
                   " doingRegen=" + Literal(ReadFlag(DoingRegen, world)) +
                   " instantiatingWorld=" + Literal(ReadFlag(Instantiating, world)) +
                   " loading=" + Loading(world);
        }

        private static bool Loading(WorldGeneration world)
        {
            return world.loadingObject != null && world.loadingObject.activeSelf;
        }

        private static string Literal(bool? value)
        {
            if (!value.HasValue) return "unknown";
            return value.Value ? "true" : "false";
        }

        private static FieldInfo Resolve(string name)
        {
            try
            {
                FieldInfo field = AccessTools.Field(typeof(WorldGeneration), name);
                if (field == null)
                {
                    LivePlugin.Log?.LogError("[World] WorldGenState: WorldGeneration." + name +
                        " not found (game update?); generation state is reported as UNKNOWN and layer jumps are refused");
                }
                return field;
            }
            catch (Exception e)
            {
                WorldLog.Once("WorldGenState.Resolve." + name, e);
                return null;
            }
        }

        private static bool? ReadFlag(FieldInfo field, WorldGeneration world)
        {
            if (world == null || field == null) return null;
            try
            {
                object value = field.GetValue(world);
                if (value is bool) return (bool)value;
                WorldLog.Once("WorldGenState.Read." + field.Name,
                    new InvalidCastException("WorldGeneration." + field.Name + " is not a bool"));
                return null;
            }
            catch (Exception e)
            {
                WorldLog.Once("WorldGenState.Read." + field.Name, e);
                return null;
            }
        }
    }
}
