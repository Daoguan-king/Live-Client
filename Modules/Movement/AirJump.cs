using System;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 空中跳跃。AsmScan 复核：
    ///   PlayerCamera::HandleInput IL_04b0 用 KeyBinds::GetBind("jump") 判键，按下时 Body::Jump()；
    ///   Body::Jump 的滞空分支只处理蹬墙（IL_0090 的 grounded/currentClimbable/timeSinceGrounded 判定），
    ///   普通滞空按跳跃键不会起跳（这正是需要本模块的原因）。
    /// 这里不改 Body 状态机（不动 grounded/stamina/jumpCooldown——jumpCooldown 还是 private），
    /// 只在滞空且按下跳跃键时把 velocity.y 设为玩家自身起跳速度，因此关闭模组后不留任何残留状态，
    /// 并且会自动叠加“跳跃高度”的倍率（读的是被 patch 过的 actualJumpSpeed）。
    /// </summary>
    public sealed class AirJump : ModuleBase
    {
        private readonly BoolSetting _once;
        private bool _used;

        public AirJump()
        {
            _once = Add(new BoolSetting("once", L.T("每次滞空只跳一次", "One air jump per airtime"), true));
        }

        public override string Name => "AirJump";

        public override string DisplayName => L.T("空中跳跃", "Air Jump");

        public override string Description => L.T(
            "滞空时按跳跃键再跳一次（用玩家自身起跳速度）。不消耗体力、不改游戏跳跃状态；GUI 打开时自动不响应。",
            "Press jump while airborne for one extra jump using the player's own take-off speed. No stamina cost, and it stays idle while the GUI is open.");

        public override ModuleCategory Category => ModuleCategory.Movement;

        public override void OnEnable()
        {
            _used = false;
        }

        public override void OnDisable()
        {
            _used = false;
        }

        public override void OnUpdate()
        {
            try
            {
                if (MovementUtil.InputBlocked) return;
                Body body = MovementUtil.PlayerBody;
                if (body == null) return;
                if (body.grounded)
                {
                    _used = false;
                    return;
                }
                if (_used) return;
                if (!body.standing || body.currentClimbable != null) return;
                if (!MovementUtil.KeyPressed("jump")) return;
                Rigidbody2D rb = body.rb;
                if (rb == null) return;
                rb.velocity = new Vector2(rb.velocity.x, body.actualJumpSpeed);
                _used = _once.Value;
            }
            catch (Exception e)
            {
                MovementLog.Once("AirJump.Update", e);
            }
        }
    }
}
