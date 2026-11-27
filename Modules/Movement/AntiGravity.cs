using System;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 反重力。AsmScan 复核：Body 没有 gravityScale 字段（同名 fld TOTAL=0），重力只存在于
    ///   Rigidbody2D.gravityScale，而游戏每帧在 Body::FixedUpdate 的 IL_008c（常规 1 / 起跳回弹 2.5）
    ///   与 IL_0472（清醒分支 1）把它改写，因此只能在 FixedUpdate 之后（postfix）覆盖。
    /// 只写 gravityScale、不写 velocity：水平移动与起跳完全交给游戏本身，与 Flight（唯一的 velocity 写入者）不冲突。
    /// </summary>
    public sealed class AntiGravity : ModuleBase
    {
        internal static bool Active;

        public override string Name => "AntiGravity";

        public override string DisplayName => L.T("反重力", "Anti Gravity");

        public override string Description => L.T(
            "关闭玩家重力（不影响其它角色）。不写速度，因此仍可用原有键位水平移动、也还能正常起跳。",
            "Grants the player zero gravity without overriding velocity. Other bodies are unaffected.");

        public override ModuleCategory Category => ModuleCategory.Movement;

        public override void OnEnable()
        {
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            try
            {
                Body body = MovementUtil.PlayerBody;
                if (body != null && body.rb != null) body.rb.gravityScale = Flight.Active ? 0f : 1f;
            }
            catch (Exception e)
            {
                MovementLog.Once("AntiGravity.Disable", e);
            }
        }
    }

    [HarmonyPatch(typeof(Body), "FixedUpdate")]
    internal static class AntiGravityPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!AntiGravity.Active) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                Rigidbody2D rb = __instance.rb;
                if (rb == null) return;
                rb.gravityScale = 0f;
            }
            catch (Exception e)
            {
                MovementLog.Once("AntiGravity.Postfix", e);
            }
        }
    }
}
