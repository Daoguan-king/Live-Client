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

        public override string DisplayName => Live.Core.L.K("bonemaster");

        public override string Description => Live.Core.L.K("tooltip_bonemaster");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Medical;

        public override void OnEnable() => Active = true;

        public override void OnDisable() => Active = false;
    }

    [HarmonyPatch(typeof(DislocationMinigame), "Update")]
    internal static class BoneMasterPatch
    {
        private static FieldInfo _limb;
        private static bool _missingLogged;

        [HarmonyPrefix]
        private static bool Prefix(DislocationMinigame __instance)
        {
            if (!BoneMaster.Active) return true;
            try
            {
                if (__instance == null) return true;
                if (_limb == null) _limb = AccessTools.Field(typeof(DislocationMinigame), "limb");
                Limb limb = _limb != null ? _limb.GetValue(__instance) as Limb : null;
                // M34：反射失败（limb == null）时不要结束小游戏、不要跳过原 Update——照 ShardMaster 放行原逻辑，
                // 否则开着正骨大师反而永远无法正骨。
                if (limb == null)
                {
                    if (!_missingLogged)
                    {
                        _missingLogged = true;
                        PlayerLog.Info("BoneMaster: DislocationMinigame.limb 未取到，放行原 Update（正骨加速不生效）");
                    }
                    return true;
                }
                if (limb.dislocated) limb.UnDislocate();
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
