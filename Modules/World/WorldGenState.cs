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
        /// 跳层前的 Item 快照（实例 id → 组件引用），仅用于计数/诊断。
        /// 清理本身改看 _beforeItems 的直接引用：不依赖完成时 Item.allItems 的内容。
        /// </summary>
        private readonly Dictionary<int, Item> _before = new Dictionary<int, Item>();

        /// <summary>
        /// 跳层前 Item 的直接引用快照（与 _before 同一批对象）。IL 复核（2026-12，Assembly-CSharp.dll）：
        ///   · WorldGeneration/&lt;Clear&gt;d__172::MoveNext IL_007f-00dc 是遍历 Item.allItems，只 Destroy
        ///     「transform.parent == null」或「parent.name == "DOSPAWN"」的物品（并不调用 allItems.Clear）」；
        ///   · Item::Start IL_0048 把自身 Add 进 allItems，Item::OnDestroy IL_0000 把自身 Remove；
        ///   · 完成时再遍历 allItems 等于依赖这份列表的簿记在完成那一刻是否还留着旧对象；直接持有引用后，只要捕获时
        ///     拿到过的旧对象还活着（Unity != null）就能被识别并清掉，不再看完成时 allItems 里有什么。
        /// </summary>
        private readonly List<Item> _beforeItems = new List<Item>();

        private readonly float _started;

        private WorldGenState()
        {
            // H9：跳层计时用不随 timeScale 停摆的墙钟 —— Timer 冻结时 Time.time 恒 0，
            // 观察窗/90s 超时会把「跳层进行中」永久挂起。
            _started = Time.unscaledTime;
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
            // 暂停菜单期间不判定（既不判完成也不判超时）：unscaledTime 照走，暂停里超时没有意义。
            if (PauseHandler.paused) return WorldGenOutcome.None;
            float elapsed = Time.unscaledTime - _started;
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
            return Time.unscaledTime - _started;
        }

        /// <summary>
        /// 跳层前的物品快照：实例 id 字典 + 直接引用列表（同一批对象）。必须在启动 RegenerateWorld 之前取。
        /// 新世界的物品必是新实例，完成时对照的只是这份旧实例名单，绝不误伤新世界物品。
        /// </summary>
        internal void CaptureItems()
        {
            _before.Clear();
            _beforeItems.Clear();
            List<Item> all = Item.allItems;
            if (all == null) return;
            for (int i = 0; i < all.Count; i++)
            {
                Item item = all[i];
                if (item == null) continue;
                _before[item.GetInstanceID()] = item;
                _beforeItems.Add(item);
            }
            LivePlugin.Log?.LogInfo("[World] SkipLayer: item snapshot taken (" + _beforeItems.Count + " instance(s))");
        }

        /// <summary>
        /// 补偿清理：遍历跳层前的直接引用快照，只销毁「旧实例仍然活着（Unity != null）+ 不在玩家身上」的物品；
        /// 销毁走 Object.Destroy。已销毁的旧物品（Unity == null）归游戏 Clear，跳过且不计数；不再读完成时的 Item.allItems。
        /// </summary>
        internal int CleanLeftovers()
        {
            if (_beforeItems.Count == 0)
            {
                _before.Clear();
                return 0;
            }
            PlayerCamera camera = PlayerCamera.main;
            Body body = camera != null ? camera.body : null;
            if (body == null || body.transform == null)
            {
                // 拿不到玩家就没法区分「随身」与「遗留」：宁可不清，也不能把玩家的背包一起烧了。
                _before.Clear();
                _beforeItems.Clear();
                LivePlugin.Log?.LogWarning("[World] SkipLayer: cleanup skipped, player body missing");
                return 0;
            }

            int removed = 0;
            for (int i = 0; i < _beforeItems.Count; i++)
            {
                Item item = _beforeItems[i];
                if (item == null) continue;                        // 已被游戏 Clear 销毁（Unity 重载的 == null）
                if (PlayerCarry.IsCarriedBy(item, body)) continue; // 玩家身上的旧物品不动
                UnityEngine.Object.Destroy(item.gameObject);
                removed++;
            }
            _before.Clear();
            _beforeItems.Clear();
            return removed;
        }

        /// <summary>放弃快照（观察窗提前结束）：只丢引用，不碰任何游戏对象。</summary>
        internal void DiscardItems()
        {
            _before.Clear();
            _beforeItems.Clear();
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
