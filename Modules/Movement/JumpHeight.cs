using System;
using HarmonyLib;
using Live.Core;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 跳跃高度。AsmScan 复核：Body::Jump IL_016x 用 Body::get_actualJumpSpeed 组装起跳速度
    ///   （rb.velocity = new Vector2(rb.velocity.x, actualJumpSpeed * loc0)），
    ///   而 actualJumpSpeed 自身为 legSpeedMult*jumpSpeed*Clamp01(1.45-liquidSlipTime)（19 条 IL）。
    /// 因此在属性 getter 上乘倍率即可，不改任何字段。
    /// </summary>
    public sealed class JumpHeight : ModuleBase
    {
        internal static bool Active;
        internal static float Multiplier = 1f;

        private readonly SliderSetting _multiplier;

        public JumpHeight()
        {
            _multiplier = Add(new SliderSetting("multiplier", L.K("jumpheight_jump_multiplier"), 1.5, 0.5, 5.0, 1, "x"));
        }

        public override string Name => "JumpHeight";

        public override string DisplayName => L.K("jumpheight");

        public override string Description => L.K("tooltip_jumpheight");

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

    [HarmonyPatch(typeof(Body), "get_actualJumpSpeed")]
    internal static class JumpHeightPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance, ref float __result)
        {
            if (!JumpHeight.Active) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                __result *= JumpHeight.Multiplier;
            }
            catch (Exception e)
            {
                MovementLog.Once("JumpHeight.Postfix", e);
            }
        }
    }
}
