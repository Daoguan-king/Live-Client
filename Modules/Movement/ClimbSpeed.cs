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
            _multiplier = Add(new SliderSetting("multiplier", L.K("climbspeed_climb_multiplier"), 2.0, 0.5, 3.0, 1, "x"));
        }

        public override string Name => "ClimbSpeed";

        public override string DisplayName => L.K("climbspeed");

        public override string Description => L.K("tooltip_climbspeed");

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
        private struct Saved
        {
            public bool Applied;
            public float Y;
        }

        [HarmonyPrefix]
        private static void Prefix(Body __instance, out Saved __state)
        {
            __state = new Saved();
            if (!ClimbSpeed.Active || __instance == null) return;
            float mult = ClimbSpeed.Multiplier;
            if (mult == 1f) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                Vector2 dir = __instance.moveDir;
                if (dir.y == 0f) return;
                __state.Y = dir.y;
                __state.Applied = true;
                __instance.moveDir = new Vector2(dir.x, dir.y * mult);
            }
            catch (Exception e)
            {
                MovementLog.Once("ClimbSpeed.Prefix", e);
            }
        }

        [HarmonyFinalizer]
        private static void Finalizer(Body __instance, Saved __state, Exception __exception)
        {
            if (!__state.Applied) return;
            try
            {
                if (__instance == null) return;
                Vector2 dir = __instance.moveDir;
                __instance.moveDir = new Vector2(dir.x, __state.Y);
            }
            catch (Exception e)
            {
                MovementLog.Once("ClimbSpeed.Finalizer", e);
            }
        }
    }
}
