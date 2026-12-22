using System;
using HarmonyLib;
using Live.Core;
using UnityEngine;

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

        public override string DisplayName => L.K("cargowalk");

        public override string Description => L.K("tooltip_cargowalk");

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

        /// <summary>字段解析失败后的重试间隔（秒）：只对字段查找失败限时重试，不再被运行时异常永久闩死。</summary>
        private const float LookupRetrySeconds = 60f;

        private static AccessTools.FieldRef<Body, float> _weight;
        private static float _nextLookup;

        private static AccessTools.FieldRef<Body, float> WeightField
        {
            get
            {
                if (_weight != null) return _weight;
                if (Time.unscaledTime < _nextLookup) return null;
                try
                {
                    _weight = AccessTools.FieldRefAccess<Body, float>("<currentWeightMovementMult>k__BackingField");
                    if (_weight == null)
                    {
                        _nextLookup = Time.unscaledTime + LookupRetrySeconds;
                        MovementLog.Info("CargoWalk: currentWeightMovementMult 后备字段解析为空，" + LookupRetrySeconds + " 秒后重试");
                    }
                }
                catch (Exception e)
                {
                    _nextLookup = Time.unscaledTime + LookupRetrySeconds;
                    MovementLog.Info("CargoWalk: currentWeightMovementMult 后备字段解析失败，" + LookupRetrySeconds + " 秒后重试: " + e.Message);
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
                // 运行时异常只记日志，不再当作字段解析失败的永久闩。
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
