using System;
using HarmonyLib;
using Live.Core;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 不卡壳。AsmScan 复核：三处卡壳判定全部读 GunScript::JamChance()——
    /// Fire IL_00ec（开火后的自动循环）、Update IL_0160（上膛）、Update IL_0234（拉栓抛壳）。
    /// 把返回值压成 0 只是堵住判定源头；卡壳真正留下的伤害是状态残留：
    /// 开火卡壳分支（Fire IL_0108–0x143）只写 racked = Random.value > 0.5、并且不给 gasTime 赋值，
    /// 抛壳卡壳（Update IL_0234）则让枪膛一直留着 Casing，而抛壳块只在 lastRacked→racked 跳变的那一帧执行，
    /// 之后再也不会重试 —— 这两种残留都会让枪永久哑火，所以这里再补两处状态修复。
    /// </summary>
    public sealed class NoJam : ModuleBase
    {
        internal static bool Active;

        public override string Name => "NoJam";

        public override string DisplayName => L.T("不卡壳", "No Jam");

        public override string Description => L.T(
            "枪械永不卡壳：卡壳判定恒为 0，并修复已经发生的卡壳残留（枪机停在半程、枪膛里留着抛不出的弹壳）。",
            "Guns never jam: the jam roll is forced to 0 and leftover jam states (half-cycled bolt, casing stuck in the chamber) are repaired.");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable() => Active = true;

        public override void OnDisable() => Active = false;
    }

    /// <summary>判定源头：JamChance() 恒为 0 ⇒ Random.value &lt;= 0 永假（三处调用全部失效）。</summary>
    [HarmonyPatch(typeof(GunScript), "JamChance")]
    internal static class NoJamChancePatch
    {
        [HarmonyPostfix]
        private static void Postfix(ref float __result)
        {
            if (!NoJam.Active) return;
            try
            {
                __result = 0f;
            }
            catch (Exception e)
            {
                CombatLog.Once("NoJam.JamChance", e);
            }
        }
    }

    /// <summary>
    /// 开火后的自动循环状态。正常分支与卡壳分支的唯一差别就是 racked 与 gasTime，
    /// 所以对非泵动枪把它们归一到「成功上膛」的取值，Update 的 gasTime 块就会照常卸栓、抛壳、上膛。
    /// </summary>
    [HarmonyPatch(typeof(GunScript), "Fire")]
    internal static class NoJamFirePatch
    {
        private static AccessTools.FieldRef<GunScript, float> _gasTime;
        private static bool _failed;

        private static AccessTools.FieldRef<GunScript, float> GasTime
        {
            get
            {
                if (_gasTime == null && !_failed)
                {
                    try
                    {
                        _gasTime = AccessTools.FieldRefAccess<GunScript, float>("gasTime");
                    }
                    catch (Exception e)
                    {
                        _failed = true;
                        CombatLog.Once("NoJam.GasTimeField", e);
                    }
                }
                return _gasTime;
            }
        }

        [HarmonyPostfix]
        private static void Postfix(GunScript __instance)
        {
            if (!NoJam.Active || __instance == null) return;
            try
            {
                if (__instance.firingMode == GunScript.FiringMode.Pump) return;
                if (__instance.roundInChamber != GunScript.RoundInChamber.Casing) return;

                AccessTools.FieldRef<GunScript, float> gasTime = GasTime;
                if (gasTime == null) return;

                gasTime(__instance) = __instance.desiredGasTime;
                __instance.racked = true;
            }
            catch (Exception e)
            {
                _failed = true;
                CombatLog.Once("NoJam.FirePostfix", e);
            }
        }
    }

    /// <summary>
    /// 抛壳卡壳残留：枪机停在全开位（racked）而枪膛里还留着弹壳（Casing）。
    /// 正常抛壳成功的同一帧会把 roundInChamber 置成 None，所以这个组合只可能是「抛壳被卡住了」。
    /// 清掉弹壳后，下一帧的上膛块（roundInChamber == None &amp;&amp; roundsInMag &gt; 0）就会正常补弹。
    /// </summary>
    [HarmonyPatch(typeof(GunScript), "Update")]
    internal static class NoJamUpdatePatch
    {
        [HarmonyPostfix]
        private static void Postfix(GunScript __instance)
        {
            if (!NoJam.Active || __instance == null) return;
            try
            {
                // lastRacked 在 Update 末尾才被同步成 racked，所以这里为 true 说明
                // 本帧的抛壳块（条件是 !lastRacked && racked）已经跑过并且拒绝了抛壳 —— 正是卡壳残留。
                // 只清弹壳；枪机还停在开位（racked == true），要靠下一帧的归零块才卸栓，而它要求 roundsInMag > 0。
                if (__instance.lastRacked && __instance.racked &&
                    __instance.roundInChamber == GunScript.RoundInChamber.Casing)
                    __instance.roundInChamber = GunScript.RoundInChamber.None;

                // 剩下的收尾交给 GunCycle（幂等：状态正常或引擎还在倒计时时立即返回，绝不重复递减）。
                GunCycle.Repair(__instance);
            }
            catch (Exception e)
            {
                CombatLog.Once("NoJam.UpdatePostfix", e);
            }
        }
    }
}
