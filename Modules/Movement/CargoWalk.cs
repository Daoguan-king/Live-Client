using System;
using HarmonyLib;
using Live.Core;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 负重行走。AsmScan 复核：
    ///   fld "Body::hasCargo" TOTAL=14，读取点只有 get_actualJumpSpeed / Jump / HandlePeriodicChecks 与 UI、任务脚本，
    ///   行走链路（get_actualMoveForce / get_actualMaxSpeed / get_legSpeedMult）里没有 hasCargo。
    ///   真正“负重变慢”来自 get_legSpeedMult 的公式（127 条 IL）：
    ///     Min(...) * (1 - overEncumberance*overEncumberance) * ...，Min(...) 的第 6 项是 currentWeightMovementMult
    ///     （由 HandlePeriodicChecks 的 weightMovementCurve.Evaluate(weightOffset) 写入）。
    ///   所以这里在 get_legSpeedMult 调用期间把这两个量临时置成“无惩罚”，finalizer 还原（异常路径也还原）。
    /// currentWeightMovementMult 的 setter 是 private，写后备字段 &lt;currentWeightMovementMult&gt;k__BackingField。
    /// </summary>
    public sealed class CargoWalk : ModuleBase
    {
        internal static bool Active;

        public override string Name => "CargoWalk";

        public override string DisplayName => L.T("负重行走", "Cargo Walk");

        public override string Description => L.T(
            "不再因为负重/超重而减速（临时清除 overEncumberance 与负重速度系数，逐帧计算不写存档）。" +
            "注意：游戏本来就不会因为手持集装箱(hasCargo)而降低行走速度，那部分无需处理。",
            "Removes the weight/over-encumbrance movement penalty. Carrying cargo itself never slowed walking in this game.");

        public override ModuleCategory Category => ModuleCategory.Movement;

        public override void OnEnable()
        {
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
        }
    }

    [HarmonyPatch(typeof(Body), "get_legSpeedMult")]
    internal static class CargoWalkPatch
    {
        private struct Saved
        {
            public float Over;
            public float Weight;
            public bool Applied;
        }

        private static AccessTools.FieldRef<Body, float> _weight;
        private static bool _failed;

        private static AccessTools.FieldRef<Body, float> WeightField
        {
            get
            {
                if (_weight == null && !_failed)
                {
                    try
                    {
                        _weight = AccessTools.FieldRefAccess<Body, float>("<currentWeightMovementMult>k__BackingField");
                    }
                    catch (Exception e)
                    {
                        _failed = true;
                        MovementLog.Once("CargoWalk.FieldRef", e);
                    }
                }
                return _weight;
            }
        }

        [HarmonyPrefix]
        private static void Prefix(Body __instance, out Saved __state)
        {
            __state = new Saved();
            if (!CargoWalk.Active) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                AccessTools.FieldRef<Body, float> weight = WeightField;
                __state.Over = __instance.overEncumberance;
                __state.Weight = weight != null ? weight(__instance) : 1f;
                __state.Applied = true;
                __instance.overEncumberance = 0f;
                if (weight != null) weight(__instance) = 1f;
            }
            catch (Exception e)
            {
                _failed = true;
                MovementLog.Once("CargoWalk.Prefix", e);
            }
        }

        [HarmonyFinalizer]
        private static void Finalizer(Body __instance, Saved __state, Exception __exception)
        {
            if (!__state.Applied) return;
            try
            {
                if (__instance == null) return;
                __instance.overEncumberance = __state.Over;
                AccessTools.FieldRef<Body, float> weight = WeightField;
                if (weight != null) weight(__instance) = __state.Weight;
            }
            catch (Exception e)
            {
                MovementLog.Once("CargoWalk.Finalizer", e);
            }
        }
    }
}
