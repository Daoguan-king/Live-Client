using System;
using HarmonyLib;

namespace Live.Modules.Player
{
    /// <summary>
    /// 无昏迷。AsmScan 复核：Body::get_conscious() = alive &amp;&amp; consciousness &gt; 30f，
    /// 死亡由 alive 决定，与 consciousness 无关；consciousness 每帧在 Body::HandleBody 里被写（含痛觉/休克/失血）。
    /// 因此只回填 consciousness（仅 alive 时），不动 get_conscious 也不动死亡流程。
    /// </summary>
    public sealed class NoBlackout : Live.Core.ModuleBase
    {
        internal static bool Active;

        public override string Name => "NoBlackout";

        public override string DisplayName => Live.Core.L.T("无昏迷", "No Blackout");

        public override string Description => Live.Core.L.T(
            "consciousness 恒定 100，疼痛与休克再也不会让你昏迷（死亡判定不看该值，死亡流程不受影响）。",
            "Consciousness stays at 100, so pain and shock never knock you out (death uses alive, so the death flow is untouched).");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable() => Active = true;

        public override void OnDisable() => Active = false;
    }

    [HarmonyPatch(typeof(Body), "HandleBody")]
    internal static class NoBlackoutPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!NoBlackout.Active) return;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance)) return;
                if (!__instance.alive) return;
                __instance.consciousness = 100f;
            }
            catch (Exception e)
            {
                PlayerLog.Once("NoBlackout.Postfix", e);
            }
        }
    }
}
