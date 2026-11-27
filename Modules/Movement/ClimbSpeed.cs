using System;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 攀爬速度。AsmScan 复核：程序集内没有 climbSpeed 倍率字段，攀爬实现在
    ///   Body::HandleClimbing（143 条 IL）：climbVelocity = Lerp(climbVelocity, moveDir.y*12*legSpeedMult - downwardsVelocity, ...)
    ///   → climbableProgress += climbVelocity*dt → rb.MovePosition(GetPositionAtDistance(climbableProgress))。
    /// 位置与进度都由 climbVelocity 推出，所以缩放“输入”moveDir.y 会让两者同步缩放；
    /// 方法返回前用 finalizer 还原 moveDir，异常路径也不会留下被改过的输入。
    /// </summary>
    public sealed class ClimbSpeed : ModuleBase
    {
        internal static bool Active;
        internal static float Multiplier = 1f;

        private readonly SliderSetting _multiplier;

        public ClimbSpeed()
        {
            _multiplier = Add(new SliderSetting("multiplier", L.T("攀爬倍率", "Climb multiplier"), 2.0, 0.5, 3.0, 1, "x"));
        }

        public override string Name => "ClimbSpeed";

        public override string DisplayName => L.T("攀爬速度", "Climb Speed");

        public override string Description => L.T(
            "按倍率缩放攀爬时的垂直输入（上下都受影响），攀爬进度与位移同步缩放。仅玩家生效。",
            "Scales the player's climbing input, so both progress and position scale. Player only.");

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

    [HarmonyPatch(typeof(Body), "HandleClimbing")]
    internal static class ClimbSpeedPatch
    {
        private static float _savedY;

        [HarmonyPrefix]
        private static void Prefix(Body __instance, out bool __state)
        {
            __state = false;
            if (!ClimbSpeed.Active) return;
            float mult = ClimbSpeed.Multiplier;
            if (mult == 1f) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                Vector2 dir = __instance.moveDir;
                if (dir.y == 0f) return;
                _savedY = dir.y;
                __instance.moveDir = new Vector2(dir.x, dir.y * mult);
                __state = true;
            }
            catch (Exception e)
            {
                MovementLog.Once("ClimbSpeed.Prefix", e);
            }
        }

        [HarmonyFinalizer]
        private static void Finalizer(Body __instance, bool __state, Exception __exception)
        {
            if (!__state) return;
            try
            {
                if (__instance == null) return;
                Vector2 dir = __instance.moveDir;
                __instance.moveDir = new Vector2(dir.x, _savedY);
            }
            catch (Exception e)
            {
                MovementLog.Once("ClimbSpeed.Finalizer", e);
            }
        }
    }
}
