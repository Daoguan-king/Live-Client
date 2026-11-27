using System;
using HarmonyLib;

namespace Live.Modules.Player
{
    /// <summary>
    /// 小狗抖水（保持干燥）。AsmScan 复核（Assembly-CSharp.dll）：
    ///   · 字段是 Body::wetness（public Single），量纲 0–100：Body::HandleBody IL_1113-116b
    ///     wetness = Clamp(wetness - dt * (wetness &gt; 75 ? 0.35 : 0.2) * (!hasFur &amp;&amp; temperature &lt;= 37 ? 16 : 1), 0, 100)
    ///     —— 75 与 100 两个常量就是量纲与「湿透」的证据。
    ///   · 影响体温：Body::HandleBodyTemperature IL_00ba-00f8 出汗把 wetness 加到 (temperature-37.5)*20 封顶，
    ///     紧接着 IL_00fd-0111 temperature -= wetness * 0.001f（每帧扣，湿透时约 -0.1°C/帧）。
    ///   · 影响毛发甩水：Body::HandleDogWaterShaking IL_0021-0086 仅在 hasFur &amp;&amp; wetness &gt; 30 &amp;&amp;
    ///     temperature &lt;= 36.6 时累计 wetShakeTime，满 12s 播 "WaterShake" 动画 ⇒ 压到 0 就既不冷也不甩水。
    ///   · 其余读取点都只是外观：Limb::FurBloodUpdate IL_0230-0274 把 wetness*0.01 写进材质 _Wetness
    ///     （有毛才写），Limb::Update IL_0280-02b0 用 wetness*0.01 当滴水粒子的发射率 ⇒ 压到 0 连滴水粒子都不出。
    ///   · 挂在 Body::Update 之后（与 Temperature 同一位置）：Body::Update 依次调用
    ///     HandleBody → HandleBodyTemperature → HandlePeriodicChecks，两处 wetness 写入都在其内；
    ///     LiquidAffect::FixedUpdate / WorldGeneration::Update 等外部写点会在下一帧被回填。
    /// </summary>
    public sealed class Wet : Live.Core.ModuleBase
    {
        internal static bool Active;

        /// <summary>开启时抓到的原始湿度，关闭时写回。</summary>
        internal static float Saved;
        internal static bool Captured;

        /// <summary>抓到 Saved 的那具身体；换体/重开后重新取样，避免把旧身体的数值写回去。</summary>
        internal static Body Bound;

        public override string Name => "Wet";

        public override string DisplayName => Live.Core.L.T("小狗抖水", "Shake Off Water");

        public override string Description => Live.Core.L.T(
            "每帧把玩家湿度（Body.wetness，0–100）压到 0，落水、淋雨、出汗都不会再湿。" +
            "湿度按 wetness × 0.001/帧 拉低体温，湿透（&gt;30）还会让毛茸茸的身体抖水；保持 0 就都不发生。" +
            "关闭时还原开启前的湿度。",
            "Keeps the player dry by clamping wetness (0-100) to 0 every frame, so water, rain and sweat never " +
            "stick. Wetness drains body temperature by wetness x 0.001 per frame, and being wet (>30) makes furry " +
            "bodies shake themselves dry; at 0 neither happens. Disabling restores the wetness from before it was " +
            "enabled.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            Captured = false;
            Bound = null;
            Active = true;
        }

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
                body.wetness = Saved;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Wet.Restore", e);
            }
        }
    }

    [HarmonyPatch(typeof(Body), "Update")]
    internal static class WetPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!Wet.Active) return;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance)) return;
                if (!Wet.Captured || Wet.Bound != __instance)
                {
                    Wet.Captured = true;
                    Wet.Bound = __instance;
                    Wet.Saved = __instance.wetness;
                }
                __instance.wetness = 0f;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Wet.Postfix", e);
            }
        }
    }
}
