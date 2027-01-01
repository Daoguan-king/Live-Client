using System;
using HarmonyLib;
using Live.Core;

namespace Live.Modules.Player
{
    /// <summary>
    /// 水下呼吸。AsmScan 复核当前程序集：
    ///   · 血氧的「水下环境」扣减项只在 Body::HandleCirculation IL_0000-0045：
    ///       bloodOxygen += dt * (respiratoryRate * 0.01f * ((breathing &amp;&amp; (!inWater || hasScubaGear)) ? 1f : 0f) - 0.5f)
    ///     水下未戴潜水装备时 flag=0，只剩 -0.5/s；戴了潜水装备（或不在水下）flag=1，按 respiratoryRate*0.01 - 0.5 变化。
    ///   · hasScubaGear 唯一写入点在 Body::HandlePeriodicChecks IL_0f1b-0f27（AsmScan fld hasScubaGear：WRITE 仅此一处）：
    ///     每 0.5 秒的 halfSecondCheckTime 块里执行 hasScubaGear = HasWearable("scubadivinggear")。
    ///   · hasScubaGear 并不只用于氧气：还有 5 个读取点——Body::HandleBody IL_0f2f（水下体力恢复闸门）、
    ///     LiquidAffect::FixedUpdate IL_00b3（水中阻力/速度）、MusicManager::Update IL_0416（低氧音乐）、
    ///     Talker::Talk IL_0304（水下说话含混）、WaterPusher::OnTriggerStay2D IL_0061（水流推力）。
    ///     所以不能常驻写 hasScubaGear = true，否则会把整套潜水装备效果都送给玩家。
    ///
    /// 做法：在 Body::HandleCirculation 的 prefix 里，对「水下 + 玩家本体」临时把 hasScubaGear 置 true，
    /// finalizer 立即写回原值（异常路径也还原）。这样只有 HandleCirculation 的氧气公式按「戴了潜水装备」计算，
    /// 呼吸项从 flag=0 变 flag=1，水下不再因呼吸受限掉氧；同方法里其余氧气逻辑全部照游戏原样执行：
    /// 血量上限 IL_004a-009f、体力消耗 IL_009f-00c5、血液黏度上限 IL_00ca-0117、血胸上限 IL_0117-015f、
    /// Clamp(0,100) IL_015f-0175，以及低氧导致的脑损伤 IL_098a-09bf；5 个外部读取点也看不到这个临时值。
    /// 开关即时生效：Active 在 OnEnable/OnDisable 里切换，下一帧 HandleCirculation 立即按新状态走；
    /// hasScubaGear 每次调用结束都被 finalizer 还原，不会残留。
    /// </summary>
    public sealed class WaterBreath : ModuleBase
    {
        internal static bool Active;

        public override string Name => "WaterBreath";

        public override string DisplayName => L.K("water_breath");

        public override string Description => L.K("tooltip_water_breath");

        public override ModuleCategory Category => ModuleCategory.Player;

        public override void OnEnable() => Active = true;

        public override void OnDisable() => Active = false;
    }

    [HarmonyPatch(typeof(Body), "HandleCirculation")]
    internal static class WaterBreathPatch
    {
        private struct Saved
        {
            public bool Original;
            public bool Applied;
        }

        [HarmonyPrefix]
        private static void Prefix(Body __instance, out Saved __state)
        {
            __state = new Saved();
            if (!WaterBreath.Active || __instance == null) return;
            try
            {
                // 不在水下：!inWater 已让 flag=1，改不改一样；只服务玩家本体，NPC/其他身体照旧。
                if (!__instance.inWater) return;
                if (!PlayerUtil.IsPlayer(__instance)) return;
                __state.Original = __instance.hasScubaGear;
                __state.Applied = true;
                __instance.hasScubaGear = true;
            }
            catch (Exception e)
            {
                PlayerLog.Once("WaterBreath.Prefix", e);
            }
        }

        [HarmonyFinalizer]
        private static void Finalizer(Body __instance, Saved __state, Exception __exception)
        {
            if (!__state.Applied) return;
            try
            {
                if (__instance == null) return;
                __instance.hasScubaGear = __state.Original;
            }
            catch (Exception e)
            {
                PlayerLog.Once("WaterBreath.Finalizer", e);
            }
        }
    }
}
