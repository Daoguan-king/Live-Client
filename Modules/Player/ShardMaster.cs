using System;
using System.Reflection;
using HarmonyLib;

namespace Live.Modules.Player
{
    /// <summary>
    /// 拔片大师。AsmScan 复核：ShrapnelMinigame::Update 的唯一收尾动作是按“仍在屏幕内的碎片数”
    /// 写 Limb::shrapnel，数量为 0 时调用 MinigameBase::EndMinigame()（IL_02bc / IL_02c9）。
    /// 这里照同一对游戏方法直接收尾：碎片清零 + 结束小游戏，位置判定被跳过，无自定义状态。
    /// </summary>
    public sealed class ShardMaster : Live.Core.ModuleBase
    {
        internal static bool Active;

        public override string Name => "ShardMaster";

        public override string DisplayName => Live.Core.L.T("拔片大师", "Shard Master");

        public override string Description => Live.Core.L.T(
            "拔弹片小游戏打开即完成：碎片一次性清空，小游戏自动关闭。",
            "The shrapnel minigame finishes on open: shards are cleared and the minigame closes.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable() => Active = true;

        public override void OnDisable() => Active = false;
    }

    [HarmonyPatch(typeof(ShrapnelMinigame), "Update")]
    internal static class ShardMasterPatch
    {
        private static FieldInfo _limb;

        [HarmonyPrefix]
        private static bool Prefix(ShrapnelMinigame __instance)
        {
            if (!ShardMaster.Active) return true;
            try
            {
                if (__instance == null) return true;
                if (_limb == null) _limb = AccessTools.Field(typeof(ShrapnelMinigame), "limb");
                Limb limb = _limb != null ? _limb.GetValue(__instance) as Limb : null;
                if (limb == null) return true;
                limb.shrapnel = 0;
                if (MinigameBase.main != null) MinigameBase.main.EndMinigame();
                return false;
            }
            catch (Exception e)
            {
                PlayerLog.Once("ShardMaster.Prefix", e);
                return true;
            }
        }
    }
}
