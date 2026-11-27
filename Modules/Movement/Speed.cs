using System;
using HarmonyLib;
using Live.Core;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 移动速度。AsmScan 复核：
    ///   Body::get_actualMoveForce 是水平加速度（FixedUpdate IL_00c7/IL_010d 用 AddForce 施加）；
    ///   Body::get_actualMaxSpeed 是游戏自己的限速，FixedUpdate IL_00a1/IL_00e7/IL_0135/IL_017b/IL_018a
    ///   用它把 rb.velocity.x 夹住——只放大 moveForce 会被这层夹取吃掉，所以两者同时缩放。
    /// </summary>
    public sealed class Speed : ModuleBase
    {
        internal static bool Active;
        internal static float Multiplier = 1f;

        private readonly SliderSetting _multiplier;

        public Speed()
        {
            _multiplier = Add(new SliderSetting("multiplier", L.T("速度倍率", "Speed multiplier"), 2.0, 0.5, 5.0, 1, "x"));
        }

        public override string Name => "Speed";

        public override string DisplayName => L.T("移动速度", "Speed");

        public override string Description => L.T(
            "按倍率同时放大水平加速度与游戏限速（只放大加速度会被限速夹回）。仅玩家生效。",
            "Scales the player's horizontal acceleration and the game's own speed cap together. Player only.");

        public override ModuleCategory Category => ModuleCategory.Movement;

        public override void OnEnable()
        {
            Multiplier = (float)_multiplier.Value;
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            Multiplier = 1f;
        }

        public override void OnUpdate()
        {
            Multiplier = (float)_multiplier.Value;
        }
    }

    [HarmonyPatch(typeof(Body), "get_actualMoveForce")]
    internal static class SpeedMoveForcePatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance, ref float __result)
        {
            if (!Speed.Active) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                __result *= Speed.Multiplier;
            }
            catch (Exception e)
            {
                MovementLog.Once("Speed.MoveForce", e);
            }
        }
    }

    [HarmonyPatch(typeof(Body), "get_actualMaxSpeed")]
    internal static class SpeedMaxSpeedPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance, ref float __result)
        {
            if (!Speed.Active) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                __result *= Speed.Multiplier;
            }
            catch (Exception e)
            {
                MovementLog.Once("Speed.MaxSpeed", e);
            }
        }
    }
}
