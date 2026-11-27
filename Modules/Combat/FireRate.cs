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
            _multiplier = Add(new SliderSetting("multiplier", L.T("射速倍率", "Fire rate multiplier"), 2.0, 1.0, 5.0, 1, "x"));
        }

        public override string Name => "CustomFireRate";

        public override string DisplayName => L.T("自定义射速", "Custom Fire Rate");

        public override string Description => L.T(
            "开火时把 desiredGasTime（枪机复进间隔）按倍率缩短，适用于半自动/全自动枪械；泵动枪节奏由拉栓决定。",
            "Scales down desiredGasTime during Fire for semi-auto and automatic guns; pump guns are gated by racking.");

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
        private static GunScript _gun;
        private static float _desired;
        private static bool _saved;

        [HarmonyPrefix]
        private static bool Prefix(GunScript __instance)
        {
            if (!CustomFireRate.Active) return true;
            float mult = CustomFireRate.Multiplier;
            if (mult <= 1.0001f) return true;
            try
            {
                _gun = __instance;
                _desired = __instance.desiredGasTime;
                _saved = true;

                // 至少留 1.25 帧：缩到一帧以内的话 Fire 写完 gasTime，同一帧 Update 的归零块就会把它打成负值。
                float scaled = _desired / mult;
                float floor = Time.deltaTime * 1.25f;
                if (scaled < floor) scaled = floor;
                __instance.desiredGasTime = scaled;
            }
            catch (Exception e)
            {
                CombatLog.Once("CustomFireRate.Prefix", e);
            }
            return true;
        }

        [HarmonyFinalizer]
        private static void Finalizer(Exception __exception)
        {
            if (!_saved) return;
            _saved = false;
            GunScript gun = _gun;
            _gun = null;
            if (gun == null) return;
            try
            {
                gun.desiredGasTime = _desired;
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
