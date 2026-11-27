using System;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 保持体温。AsmScan 复核：
    ///   · 字段是 Body::temperature（public Single），量纲就是摄氏：Body::HandlePeriodicChecks
    ///     IL_0869 把温度 MoveTowards(37, 0.05)，Body::HandleBodyTemperature IL_00c0 以 37.5 为出汗阈值。
    ///   · 自然变化在 Body::HandleBodyTemperature（Body::Update IL_002f 每帧调用）：IL_005a
    ///     Mathf.Lerp(temperature, WorldGeneration::ambientTemperature, get_baseTemperatureLerpRate()/绝缘值) 写回，
    ///     再按 wetness / hunger / 鳃 / 止痛药继续加减；IL_011c/IL_0154 以 36.5 / 32 为产热与饥饿阈值，
    ///     IL_01b5/IL_01da 以 42 / 41 为脑损伤与失血阈值 —— 故滑块取 32..41 这段不自我伤害的区间。
    ///   · 写入点分散在 HandleBodyTemperature / HandlePeriodicChecks / Limb::Update / Heal / Attack / Liquids 等十余处，
    ///     而 Body::Update 依次调用 HandleBody → HandleBodyTemperature → HandlePeriodicChecks（IL_0028/002f/0041），
    ///     所以补丁挂在 Body::Update 之后，一处覆盖同一帧内的全部体温写入。
    /// </summary>
    public sealed class Temperature : Live.Core.ModuleBase
    {
        internal static bool Active;
        internal static float Target = 37f;

        /// <summary>开启时抓到的原始体温，关闭时写回。</summary>
        internal static float Saved = 37f;
        internal static bool Captured;

        /// <summary>抓到 Saved 的那具身体；换体/重开后重新取样，避免把旧身体的数值写回去。</summary>
        internal static Body Bound;

        private readonly Live.Core.SliderSetting _target =
            new Live.Core.SliderSetting("target", Live.Core.L.T("目标体温", "Target temperature"), 37, 32, 41, 1, "\u00b0C");

        public Temperature()
        {
            Add(_target);
        }

        public override string Name => "Temperature";

        public override string DisplayName => Live.Core.L.T("保持体温", "Keep Temperature");

        public override string Description => Live.Core.L.T(
            "每帧把玩家体温钉在设定值（游戏量纲为摄氏，正常 37；32 以下掉饥饿、41 以上开始失血，滑块已限制在该安全区间）。关闭时还原开启前的体温。",
            "Pins body temperature to the chosen value every frame (the game's unit is Celsius; 37 is normal, below 32 drains hunger and above 41 starts blood loss, so the slider is limited to that safe band). Disabling restores the temperature from before it was enabled.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            Target = _target.ValueF;
            Captured = false;
            Bound = null;
            Active = true;
        }

        public override void OnUpdate()
        {
            Target = _target.ValueF;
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
                body.temperature = Saved;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Temperature.Restore", e);
            }
        }
    }

    [HarmonyPatch(typeof(Body), "Update")]
    internal static class TemperaturePatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!Temperature.Active) return;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance)) return;
                if (!Temperature.Captured || Temperature.Bound != __instance)
                {
                    Temperature.Captured = true;
                    Temperature.Bound = __instance;
                    Temperature.Saved = __instance.temperature;
                }
                __instance.temperature = Temperature.Target;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Temperature.Postfix", e);
            }
        }
    }
}
