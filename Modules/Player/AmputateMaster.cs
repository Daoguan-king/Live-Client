using System;
using HarmonyLib;

namespace Live.Modules.Player
{
    /// <summary>
    /// 截肢大师。AsmScan 复核：AmputationMinigame::PhysicsUpdate(Single) 按手刀速度累加 cutProgress，
    /// 而 AmputationMinigame::Update 在 cutProgress &gt;= 1f 时调用 Limb::Dismember() 并 EndMinigame()。
    /// 因此只需把 cutProgress 抬到 1f，后续全部走游戏自己的流程（消毒/止血/创伤扣减）。
    /// </summary>
    public sealed class AmputateMaster : Live.Core.ModuleBase
    {
        internal static bool Active;

        public override string Name => "AmputateMaster";

        public override string DisplayName => Live.Core.L.T("截肢大师", "Amputate Master");

        public override string Description => Live.Core.L.T(
            "截肢小游戏瞬间完成：切到第一刀就判定断肢，后续清理流程仍由游戏执行。",
            "The amputation minigame completes instantly; the game still runs its own cleanup steps.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable() => Active = true;

        public override void OnDisable() => Active = false;
    }

    [HarmonyPatch(typeof(AmputationMinigame), "PhysicsUpdate")]
    internal static class AmputateMasterPatch
    {
        [HarmonyPostfix]
        private static void Postfix(AmputationMinigame __instance)
        {
            if (!AmputateMaster.Active) return;
            try
            {
                if (__instance == null) return;
                __instance.cutProgress = 1f;
            }
            catch (Exception e)
            {
                PlayerLog.Once("AmputateMaster.Postfix", e);
            }
        }
    }
}
