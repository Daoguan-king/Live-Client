using System;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 自定义射速。AsmScan 复核：GunScript::gasTime 是私有字段，唯一写入点 GunScript::Fire
    /// （gasTime = desiredGasTime）与 GunScript::Update（每帧递减、归零释放枪机），
    /// 因此不反射私有字段，而是在 Fire 前后把公开字段 desiredGasTime 按倍率缩小再还原。
    /// Pump 模式下 Fire 不设置 gasTime，故泵动枪的射速由拉栓节奏决定（见自动拉栓）。
    ///
    /// 「有概率卡壳」的根因（GunScript::Update 完整 IL）：Fire 写 gasTime = desiredGasTime（IL_00f3–0101），
    /// 而 Update 的 gasTime 递减块（IL_0077–00ce）就排在拉栓/抛壳两块之前、同一帧继续跑：
    /// 只要 desiredGasTime/mult &lt; Time.deltaTime（掉帧到 30–40fps 或倍率高时必然发生），
    /// 这一帧 gasTime 就已经 &lt; 0，归零块要求 roundsInMag &gt; 0 才清 racked —— 打空那一刻不清，
    /// 于是 racked 停在 true、gasTime 被钉成 -100，开火门禁要求 !racked 永远不成立，枪永久哑火。
    /// 两道修法：prefix 给缩放后的间隔加一个 ≥ 1.25 帧的下限（保证至少跨过一帧），
    /// 再让 Update 末尾用 GunCycle.Repair 把已经冻结的状态推回「已上膛待击发」。
    /// 与 NoJam 的分工：NoJam 管判定源头（JamChance 恒 0）+ 抛壳残留；这里只管射速缩放和状态兜底，
    /// 两者都只写公开字段与 gasTime，Repair 是幂等的（修好后立即返回 false，不会重复递减）。
    /// </summary>
    public sealed class CustomFireRate : ModuleBase
    {
        internal static bool Active;
        internal static float Multiplier = 1f;

        private readonly SliderSetting _multiplier;

        public CustomFireRate()
        {
            _multiplier = Add(new SliderSetting("multiplier", L.K("customfirerate_fire_rate_multiplier"), 2.0, 1.0, 5.0, 1, "x"));
        }

        public override string Name => "CustomFireRate";

        public override string DisplayName => L.K("customfirerate");

        public override string Description => L.K("tooltip_customfirerate");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable()
        {
            Active = true;
            Multiplier = (float)_multiplier.Value;
        }

        public override void OnDisable()
        {
            Active = false;
            Multiplier = 1f;
        }

        public override void OnUpdate() => Multiplier = (float)_multiplier.Value;
    }

    [HarmonyPatch(typeof(GunScript), "Fire")]
    internal static class CustomFireRatePatch
    {
        private struct Saved
        {
            public GunScript Gun;
            public float Desired;
            public bool Applied;
        }

        [HarmonyPrefix]
        private static void Prefix(GunScript __instance, out Saved __state)
        {
            __state = new Saved();
            if (!CustomFireRate.Active || __instance == null) return;
            float mult = CustomFireRate.Multiplier;
            if (mult <= 1.0001f) return;
            try
            {
                __state.Gun = __instance;
                __state.Desired = __instance.desiredGasTime;
                __state.Applied = true;

                // 至少留 1.25 帧：缩到一帧以内的话 Fire 写完 gasTime，同一帧 Update 的归零块就会把它打成负值。
                float scaled = __state.Desired / mult;
                float floor = Time.deltaTime * 1.25f;
                if (scaled < floor) scaled = floor;
                __instance.desiredGasTime = scaled;
            }
            catch (Exception e)
            {
                CombatLog.Once("CustomFireRate.Prefix", e);
            }
        }

        [HarmonyFinalizer]
        private static void Finalizer(Saved __state, Exception __exception)
        {
            if (!__state.Applied || __state.Gun == null) return;
            try
            {
                __state.Gun.desiredGasTime = __state.Desired;
            }
            catch (Exception e)
            {
                CombatLog.Once("CustomFireRate.Finalizer", e);
            }
        }
    }

    /// <summary>
    /// 射速加快带来的状态兜底：Update 跑完后，如果这把枪已经停摆（gasTime == -100）却卡在
    /// 「枪机开、膛里有弹壳」或「打空那一发、枪机停在开位」，由 GunCycle.Repair 推回可开火状态。
    /// 只在倍率 &gt; 1 时生效，泵动枪与守卫的枪由 GunCycle 自己挡掉。
    /// </summary>
    [HarmonyPatch(typeof(GunScript), "Update")]
    internal static class CustomFireRateUpdatePatch
    {
        [HarmonyPostfix]
        private static void Postfix(GunScript __instance)
        {
            if (!CustomFireRate.Active || __instance == null) return;
            if (CustomFireRate.Multiplier <= 1.0001f) return;
            try
            {
                GunCycle.Repair(__instance);
            }
            catch (Exception e)
            {
                CombatLog.Once("CustomFireRate.UpdatePostfix", e);
            }
        }
    }
}
