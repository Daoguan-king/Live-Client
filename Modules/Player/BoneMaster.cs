using System;
using System.Reflection;
using HarmonyLib;

namespace Live.Modules.Player
{
    /// <summary>
    /// 正骨大师。AsmScan 复核：DislocationMinigame::Update 末尾按骨头与 FinishSpot 的距离写
    /// Limb::dislocationTimer，&lt; 3f 时调用 Limb::UnDislocate() + MinigameBase::EndMinigame()。
    /// 这里直接调用同一对游戏方法并跳过后置逻辑，骨骼关节复位，无自定义状态。
    /// </summary>
    public sealed class BoneMaster : Live.Core.ModuleBase
    {
        internal static bool Active;

        public override string Name => "BoneMaster";

        public override string DisplayName => Live.Core.L.T("正骨大师", "Bone Master");

        public override string Description => Live.Core.L.T(
            "正骨小游戏瞬间完成：打开即复位脱臼关节并关闭小游戏。",
            "Relocation minigame completes instantly: the joint is reset and the minigame closes.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable() => Active = true;

        public override void OnDisable() => Active = false;
    }

    [HarmonyPatch(typeof(DislocationMinigame), "Update")]
    internal static class BoneMasterPatch
    {
        private static FieldInfo _limb;

        [HarmonyPrefix]
        private static bool Prefix(DislocationMinigame __instance)
        {
            if (!BoneMaster.Active) return true;
            try
            {
                if (__instance == null) return true;
                if (_limb == null) _limb = AccessTools.Field(typeof(DislocationMinigame), "limb");
                Limb limb = _limb != null ? _limb.GetValue(__instance) as Limb : null;
                if (limb != null && limb.dislocated) limb.UnDislocate();
                if (MinigameBase.main != null) MinigameBase.main.EndMinigame();
                return false;
            }
            catch (Exception e)
            {
                PlayerLog.Once("BoneMaster.Prefix", e);
                return true;
            }
        }
    }
}
