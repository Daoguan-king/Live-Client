using System;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 我有洁癖。AsmScan 复核：游戏没有 Body::Clean()，污垢值是 Body::dirtyness（Single），
    /// 写点有 Body::HandleBody / Body::Attack / Limb::ImpactDamage / LiquidAffect::FixedUpdate /
    /// LifepodShower::Update / PusSackScript，读点有 MoodleManager::AddAllMoodles、PlayerCamera::HandleScreenShaders、
    /// WoundView、TraderScript::MeetPlayer/TryHug。HandleBody 每帧后置清零即可覆盖全部来源。
    /// </summary>
    public sealed class AutoClean : Live.Core.ModuleBase
    {
        internal static bool Active;

        public override string Name => "AutoClean";

        public override string DisplayName => Live.Core.L.K("autoclean");

        public override string Description => Live.Core.L.K("tooltip_autoclean");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            Active = true;
            Body body = PlayerUtil.PlayerBody;
            if (body != null) body.dirtyness = 0f;
        }

        public override void OnDisable() => Active = false;
    }

    [HarmonyPatch(typeof(Body), "HandleBody")]
    internal static class AutoCleanPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!AutoClean.Active) return;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance)) return;
                __instance.dirtyness = 0f;
            }
            catch (Exception e)
            {
                PlayerLog.Once("AutoClean.Postfix", e);
            }
        }
    }
}
