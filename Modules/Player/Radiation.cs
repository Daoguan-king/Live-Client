using System;
using HarmonyLib;

namespace Live.Modules.Player
{
    /// <summary>
    /// 抗辐射。AsmScan 复核（Assembly-CSharp.dll）：
    ///   · 字段是 Body::radiationSickness（public Single），量纲 0–100：Body::HandleRadiationSickness
    ///     IL_01f7-0201 每帧 Mathf.Clamp(0, 100)，IL_01e4-01f7 以 0.033/s 自然衰减。
    ///   · 「gy」= radiationSickness * 0.3f：WoundView::UpdateView IL_0bf8-0c09（ldc.r4 0.3 / mul / stloc.2）
    ///     就是这个换算，随后 IL_0c34/0c56 用 "{0}gy"/"{0:0.0}gy" 写成界面读数 ⇒ 30gy 即满格 100。
    ///     界面里没有第二个辐射字段（AsmScan find "radiation" 只给出 radiationSickness 与 radGlow 灯）。
    ///   · 增量：RadioactiveObject::Update IL_0054-0068 按 radAtZero / max(1,(0.3*d)^2) * dt 累加，
    ///     RadiationLine::Update 也写同一字段；衰减只有 0.033/s，靠自然衰减等不起。
    ///   · 伤害全部由该值驱动：IL_0071-008b 扣脑健康、&gt;30 扣皮肤/肌肉健康（IL_0090-0101 / 015f-01d2）、
    ///     &gt;10 扣血容量（IL_0102-0129）、IL_012e-0148 扣口渴 ⇒ 钉住它就等于关掉辐射伤害。
    ///   · 挂在 Body::Update 之后：HandleRadiationSickness 的唯一调用点就是 Body::Update（calls 输出），
    ///     所以一处 Postfix 覆盖同一帧内的全部读写；场景物体（RadioactiveObject/RadiationLine）的写入
    ///     发生在它们自己的 Update，最多残留一帧就被回填。
    /// </summary>
    public sealed class Radiation : Live.Core.ModuleBase
    {
        internal static bool Active;

        /// <summary>目标值（gy）。默认 0 = 无辐射。</summary>
        internal static float TargetGy;

        /// <summary>1 点 radiationSickness = 0.3gy（即 1gy ≈ 3.33 点）；见 WoundView::UpdateView IL_0bf8-0c09。</summary>
        internal const float GyPerUnit = 0.3f;

        /// <summary>开启时抓到的原始辐射值，关闭时写回。</summary>
        internal static float Saved;
        internal static bool Captured;

        /// <summary>抓到 Saved 的那具身体；换体/重开后重新取样，避免把旧身体的数值写回去。</summary>
        internal static Body Bound;

        private readonly Live.Core.SliderSetting _target =
            new Live.Core.SliderSetting("target", Live.Core.L.T("辐射值", "Radiation"), 0, 0, 30, 1, "gy");

        public Radiation()
        {
            Add(_target);
        }

        public override string Name => "Radiation";

        public override string DisplayName => Live.Core.L.T("抗辐射", "Radiation Shield");

        public override string Description => Live.Core.L.T(
            "每帧把玩家辐射值钉在设定值：界面读数单位是 gy（= radiationSickness × 0.3，30gy 即满格 100），默认 0 即无辐射。" +
            "辐射造成的掉血、掉脑健康、掉皮肤/肌肉健康都由这个值驱动，钉住它就等于关掉辐射。" +
            "关闭时还原开启前的值。",
            "Pins the player's radiation to the chosen value every frame. The in-game readout is in gy " +
            "(radiationSickness x 0.3, so 30 gy is a full 100); the default 0 means no radiation. Radiation " +
            "damage to blood, brain, skin and muscle is all driven by this value, so pinning it disables the " +
            "radiation damage. Disabling restores the value from before it was enabled.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            TargetGy = _target.ValueF;
            Captured = false;
            Bound = null;
            Active = true;
        }

        public override void OnUpdate() => TargetGy = _target.ValueF;

        public override void OnDisable()
        {
            Active = false;
            if (!Captured) return;
            Captured = false;
            try
            {
                Body body = PlayerUtil.PlayerBody;
                if (body == null || !PlayerUtil.IsPlayer(body)) return;
                if (body != Bound) return;
                body.radiationSickness = Saved;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Radiation.Restore", e);
            }
        }
    }

    [HarmonyPatch(typeof(Body), "Update")]
    internal static class RadiationPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!Radiation.Active) return;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance)) return;
                if (!Radiation.Captured || Radiation.Bound != __instance)
                {
                    Radiation.Captured = true;
                    Radiation.Bound = __instance;
                    Radiation.Saved = __instance.radiationSickness;
                }
                __instance.radiationSickness = Radiation.TargetGy / Radiation.GyPerUnit;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Radiation.Postfix", e);
            }
        }
    }
}
