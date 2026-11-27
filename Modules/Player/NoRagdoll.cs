using System;
using HarmonyLib;

namespace Live.Modules.Player
{
    /// <summary>
    /// 不倒地。AsmScan 复核：进入布娃娃的唯一入口是 Body::Ragdoll()（Body::standing 只有 Stand/Ragdoll 会写），
    /// 调用方 40 处（陷阱/攻击/休克/死亡等）。只对玩家生效，且 alive == false 时放行，避免改到死亡流程。
    /// 补丁不写任何游戏状态，关闭后行为立刻恢复原样。
    /// </summary>
    public sealed class NoRagdoll : Live.Core.ModuleBase
    {
        internal static bool Active;

        public override string Name => "NoRagdoll";

        public override string DisplayName => Live.Core.L.T("不倒地", "No Ragdoll");

        public override string Description => Live.Core.L.T(
            "玩家永不进入布娃娃状态：陷阱、爆炸冲击、休克击倒都会被忽略（死亡时仍然正常倒地）。",
            "The player never enters ragdoll from traps, impacts or shock; the death ragdoll is left untouched.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable() => Active = true;

        public override void OnDisable() => Active = false;
    }

    [HarmonyPatch(typeof(Body), "Ragdoll")]
    internal static class NoRagdollPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Body __instance)
        {
            if (!NoRagdoll.Active) return true;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance)) return true;
                if (!__instance.alive) return true;
                return false;
            }
            catch (Exception e)
            {
                PlayerLog.Once("NoRagdoll.Prefix", e);
                return true;
            }
        }
    }
}
