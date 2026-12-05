using System;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 反重力（重力倍率可调）。AsmScan 复核（Assembly-CSharp.dll）：
    ///   · 世界重力的唯一写入点是 WorldGeneration::Start IL_0000–IL_000f：
    ///     ldc.r4 0 / ldc.r4 -55 / newobj Vector2 / call Physics2D::set_gravity —— 即 Physics2D.gravity = (0, -55)，
    ///     不是 Unity 默认的 -9.81（Physics2D::set_gravity 全程序集只有 WorldGeneration::Start 与 TurbulentModifier）；
    ///   · Body 没有 gravityScale 字段（同名 fld TOTAL=0）。角色重力 = Physics2D.gravity.y × Rigidbody2D.gravityScale，
    ///     Rigidbody2D::set_gravityScale 的 9 个调用点里作用于角色的只有 Body::FixedUpdate；
    ///   · Body::FixedUpdate 每帧改写 scale：IL_008c（standing 分支：站立时按 jumpSpeed 判 2.5 / 否则 1）与
    ///     IL_0472（非站立但清醒分支写 1；IL_0455 conscious 为假则 brfalse IL_05eb 跳过，昏迷时一帧都不写）。
    /// 所以只能在 postfix 覆盖，且必须写「绝对目标值」——昏迷帧游戏不写 scale，乘法/增量会叠在自己的上一帧值上。
    /// 只写 gravityScale、不写 velocity：水平移动与起跳完全交给游戏本身，与 Flight（唯一的 velocity 写入者）不冲突。
    /// 关闭时写回开启瞬间实测到的 gravityScale（不是硬编码 1），重复关闭无副作用。
    /// </summary>
    public sealed class AntiGravity : ModuleBase
    {
        internal static bool Active;

        /// <summary>目标重力倍率：0 = 悬浮，1 = 原版（不接管），负数 = 反重力上升。实际加速度 = -55 × 本值。</summary>
        internal static float TargetScale;

        /// <summary>开启瞬间实测到的 gravityScale，关闭时写回它。</summary>
        private static float _savedScale;
        private static bool _captured;
        private static bool _overridden;

        private readonly SliderSetting _gravity;

        public AntiGravity()
        {
            _gravity = Add(new SliderSetting("gravity",
                L.T("目标重力倍率（0 = 悬浮，1 = 原版）", "Target gravity scale (0 = float, 1 = vanilla)"),
                0.0, -1.0, 1.0, 2));
        }

        public override string Name => "AntiGravity";

        public override string DisplayName => L.T("反重力", "Anti Gravity");

        public override string Description => L.T(
            "把玩家自己的重力倍率改成滑条值（不影响其它角色）：0 = 悬浮，1 = 原版，负数 = 反重力上升（游戏世界重力为 -55 m/s²，故 -1 约等于向上 55 m/s²）。不写速度，因此仍可用原有键位水平移动、也还能正常起跳。关闭时恢复开启前的重力值。",
            "Replaces the player's own gravity scale with the slider value (other bodies untouched): 0 floats, 1 is vanilla, negative pushes upward (world gravity is -55 m/s², so -1 ≈ 55 m/s² upward). Velocity is never written, so normal movement and jumping still work. Turning it off restores the gravity value measured when it was turned on.");

        public override ModuleCategory Category => ModuleCategory.Movement;

        public override void OnEnable()
        {
            TargetScale = _gravity.ValueF;
            _captured = false;
            _overridden = false;
            try
            {
                // 开启瞬间就写一次，不必等下一次 FixedUpdate；同时在这里取「进入前」的重力值。
                Body body = MovementUtil.PlayerBody;
                if (body != null && body.rb != null) Apply(body.rb);
            }
            catch (Exception e)
            {
                MovementLog.Once("AntiGravity.Enable", e);
            }
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            try
            {
                Restore();
            }
            catch (Exception e)
            {
                MovementLog.Once("AntiGravity.Disable", e);
            }
        }

        public override void OnUpdate() => TargetScale = _gravity.ValueF;

        /// <summary>
        /// postfix 每帧调用。1 = 原版：直接不接管，让游戏自己逐帧写入的 1 / 2.5（起跳蓄力窗口）保持原样；
        /// 其余值写绝对值，并在第一次接管前记下游戏这一帧刚写进去的值作为恢复目标。
        /// </summary>
        internal static void Apply(Rigidbody2D rb)
        {
            if (rb == null) return;
            if (TargetScale >= 1f)
            {
                // 滑条回到 1（原版）：把之前接管时改过的值还回去，之后不再介入游戏自己的逐帧写入。
                // 必须还：昏迷且非站立时游戏整帧不写 scale（IL_045b brfalse IL_05eb），否则会一直停在旧目标值。
                if (_overridden)
                {
                    _overridden = false;
                    _captured = false;
                    rb.gravityScale = _savedScale;
                }
                return;
            }
            if (!_captured)
            {
                _savedScale = rb.gravityScale;
                _captured = true;
            }
            _overridden = true;
            rb.gravityScale = TargetScale;
        }

        /// <summary>写回开启前实测的重力值；没接管过（或已经恢复过）直接返回，重复调用幂等。</summary>
        private static void Restore()
        {
            if (!_overridden) return;
            _overridden = false;
            float saved = _savedScale;
            _captured = false;
            Body body = MovementUtil.PlayerBody;
            if (body == null || body.rb == null) return;
            body.rb.gravityScale = saved;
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
                AntiGravity.Apply(__instance.rb);
            }
            catch (Exception e)
            {
                MovementLog.Once("AntiGravity.Postfix", e);
            }
        }
    }
}
