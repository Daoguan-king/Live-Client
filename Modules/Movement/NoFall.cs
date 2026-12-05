using System;
using HarmonyLib;
using Live.Core;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 无摔落伤害。AsmScan 复核：calls "Limb::ImpactDamage" TOTAL=1，唯一调用点是
    ///   Limb::OnCollisionEnter2D（32 条 IL，除算冲击力并调用 ImpactDamage 外没有别的副作用）：
    ///   IL_0058 call Limb::ImpactDamage(V_0, body.lastTimeStepVelocity.normalized); IL_005d ret。
    /// 因此 prefix 返回 false 等于只跳过摔落伤害，不会漏掉别的游戏逻辑。
    /// </summary>
    public sealed class NoFall : ModuleBase
    {
        internal static bool Active;
        internal static bool PlayerOnly = true;

        private readonly BoolSetting _playerOnly;

        public NoFall()
        {
            _playerOnly = Add(new BoolSetting("playeronly", L.K("nofall_player_only"), true));
        }

        public override string Name => "NoFall";

        public override string DisplayName => L.K("nofall");

        public override string Description => L.K("tooltip_nofall");

        public override ModuleCategory Category => ModuleCategory.Movement;

        public override void OnEnable()
        {
            PlayerOnly = _playerOnly.Value;
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            PlayerOnly = true;
        }

        public override void OnUpdate()
        {
            PlayerOnly = _playerOnly.Value;
        }
    }

    [HarmonyPatch(typeof(Limb), "OnCollisionEnter2D")]
    internal static class NoFallPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Limb __instance)
        {
            if (!NoFall.Active) return true;
            try
            {
                if (NoFall.PlayerOnly && !MovementUtil.IsPlayer(__instance.body)) return true;
                return false;
            }
            catch (Exception e)
            {
                MovementLog.Once("NoFall.Prefix", e);
                return true;
            }
        }
    }
}
