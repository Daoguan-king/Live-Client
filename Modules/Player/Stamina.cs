using System;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 无限体力。AsmScan 复核：Body::stamina（Single，0..100，get_actualStaminaStrength 走
    /// staminaStrength.Evaluate(stamina * 0.01f)），由 Body::HandleBody 每帧写（IL_0815/0977/0fa9/1004），
    /// 另有 Attack/Jump/ThrowItem 等零散扣减；HandleBody 后置补丁每帧回填即可覆盖全部消耗点。
    /// </summary>
    public sealed class Stamina : Live.Core.ModuleBase
    {
        internal static bool Active;
        internal static float HoldValue = 100f;

        private readonly Live.Core.SliderSetting _keep =
            new Live.Core.SliderSetting("keep", Live.Core.L.T("保持体力值", "Kept stamina"), 100, 1, 100, 0);

        public Stamina()
        {
            Add(_keep);
        }

        public override string Name => "Stamina";

        public override string DisplayName => Live.Core.L.T("无限体力", "Infinite Stamina");

        public override string Description => Live.Core.L.T(
            "每帧把玩家体力回填到设定值，跑跳、攻击、手摇都不再消耗。",
            "Refills player stamina every frame; sprinting, attacks and cranking never drain it.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            Active = true;
            HoldValue = (float)_keep.Value;
        }

        public override void OnUpdate()
        {
            HoldValue = (float)_keep.Value;
        }

        public override void OnDisable() => Active = false;
    }

    [HarmonyPatch(typeof(Body), "HandleBody")]
    internal static class StaminaPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!Stamina.Active) return;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance)) return;
                __instance.stamina = Stamina.HoldValue;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Stamina.Postfix", e);
            }
        }
    }
}
