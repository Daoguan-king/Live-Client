using System;
using HarmonyLib;
using Live.Core;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 不脚滑。AsmScan 复核 Body::HandleGroundedState 末尾：
    ///   IL_04f7 读 grounded，IL_0516 stfld Body::slippery = grounded &amp;&amp; standingOn != null &amp;&amp; standingOn.slippery
    ///   （slippery 来自 BlockInfo.slippery，即冰面）。该字段随后被 Body::get_actualMoveForce（乘 0.2）
    ///   与 Body::FixedUpdate（IL_0278/IL_03b2）读取，所以在这里清掉即可，不必改 BlockInfo/物理材质。
    /// slippery 是 private 字段，用 Harmony 的 FieldRef 访问（懒创建：名字若变只记一次日志，不炸类型初始化）。
    /// 液态打滑来自另一个字段 liquidSlipTime（由液体触发），本模块不动它，避免影响湿身/冰水逻辑。
    /// </summary>
    public sealed class NoSlippery : ModuleBase
    {
        internal static bool Active;

        public override string Name => "NoSlippery";

        public override string DisplayName => L.T("不脚滑", "No Slippery");

        public override string Description => L.T(
            "站在冰面等 slippery 方块上不再打滑（清除游戏每帧算出的 slippery 状态）。液体造成的打滑不受影响。",
            "Removes the ice/slippery movement penalty. Liquid slip is untouched.");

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

    [HarmonyPatch(typeof(Body), "HandleGroundedState")]
    internal static class NoSlipperyPatch
    {
        private static AccessTools.FieldRef<Body, bool> _slippery;
        private static bool _failed;

        private static AccessTools.FieldRef<Body, bool> Slippery
        {
            get
            {
                if (_slippery == null && !_failed)
                {
                    try
                    {
                        _slippery = AccessTools.FieldRefAccess<Body, bool>("slippery");
                    }
                    catch (Exception e)
                    {
                        _failed = true;
                        MovementLog.Once("NoSlippery.FieldRef", e);
                    }
                }
                return _slippery;
            }
        }

        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!NoSlippery.Active) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                AccessTools.FieldRef<Body, bool> field = Slippery;
                if (field == null) return;
                field(__instance) = false;
            }
            catch (Exception e)
            {
                _failed = true;
                MovementLog.Once("NoSlippery.Postfix", e);
            }
        }
    }
}
