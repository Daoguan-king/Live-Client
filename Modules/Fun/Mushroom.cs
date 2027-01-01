using System;
using HarmonyLib;
using Live.Core;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.Fun
{
    /// <summary>
    /// 蘑菇（好玩分类）：开启后让游戏画面像吃了云南蘑菇一样弯曲、扭动（迷幻视觉效果）。
    ///
    /// 取证（AsmScan 当前 Assembly-CSharp.dll；shader 来自 UnityPy 解包 + D3DDisassemble）：
    ///   · PlayerCamera::HandleScreenShaders() 每帧写 bonusPass 三个 float：
    ///       IL_0741 "_Intensity" = num2 + num4（阿片戒断 / 脑损伤项，量级可达几十）
    ///       IL_0755 "_Distort"   = -clamp01((averagePain - 50) * 0.0025)
    ///                              - max(1 - (bloodOxygen * 0.01 - 0.3) / 0.5, 阿片项) * 0.1（约 [-0.3, 0]）
    ///       IL_0798 "_FlipScreen"= body.reversedControls ? 1 : 0（反控镜像，本模块不碰）
    ///   · bonusPass 材质是 AberMat（globalgamemanagers.assets: Material 3 → Shader 70），
    ///     shader 名 "Shader Graphs/AberrationShader"（m_ParsedForm.m_Name）；其 ps_4_0 反汇编表明：
    ///       t0 = aberrationTex（径向渐变：屏幕中心 0，四角 1），t1 = _BlitTexture（屏幕副本）；
    ///       G = aberrationTex(uv)，A = 2*uv - 1；输出 RGB 分别在三个偏移后的 uv 采样屏幕：
    ///         G 通道: uv + A * G * (_Distort - 0.075 * _Intensity)
    ///         B 通道: uv + A * G * (_Distort + 0.075 * _Intensity, _Distort - 0.075 * _Intensity)
    ///         R 通道: uv + A * G * (_Distort, _Distort + 0.1 * _Intensity)
    ///     ⇒ _Distort 把画面按径向「弯曲」（屏幕中心 0，越靠边幅度越大：A*G 在边缘中点约 0.707）；
    ///        _Intensity 制造 RGB 通道错位/扭曲（色散）。两者为 0 时 shader 原样拷贝屏幕。
    ///     游戏自己只在低血氧 / 疼痛 / 阿片 / 脑损伤 / 洗脑过场里写它们
    ///     （PlayerCamera.cs:3446-3447；bonusAbber 由 MindwipeScript、SoundCannon 写）。
    ///   · mainScreenPass 的 _SaturationMult：HandleScreenShaders IL_05c7 / IL_05d2 每帧由 satSmooth 写入
    ///     （1 = 正常，强兴奋剂时 4），本模块借它给「菌子劲儿」加一层轻微的色彩涌动。
    ///
    /// 实现：Harmony Postfix 挂 PlayerCamera::HandleScreenShaders（与 AntiEffects 同一挂钩点），
    /// [HarmonyPriority(Priority.Last)] 保证排在 AntiEffects 之后（与 NightVision 的约定一致）。
    /// 三个参数游戏每帧都会重写，所以关闭模块（或强度调到 0）后停止写入，下一帧游戏自己的数值
    /// 就回来了：不缓存、不还原、无残留。不改相机 transform（主相机可能挂着 PixelPerfectCamera，
    /// 它会在 beginCameraRendering 里覆写 worldToCameraMatrix），不写 _FlipScreen（留给反控镜像）。
    /// 动画用 Time.unscaledTime：游戏暂停 / 慢动作时依然按真实时间缓慢扭动。
    /// </summary>
    public sealed class Mushroom : ModuleBase
    {
        internal static Mushroom Current;
        internal static bool Active;

        internal readonly SliderSetting Intensity;
        internal readonly SliderSetting Speed;

        public Mushroom()
        {
            Intensity = Add(new SliderSetting("intensity", L.K("mushroom_intensity"), 1.0, 0.0, 2.0, 2));
            Speed = Add(new SliderSetting("speed", L.K("mushroom_speed"), 1.0, 0.25, 3.0, 2, "x"));
        }

        public override string Name => "Mushroom";

        public override string DisplayName => L.K("mushroom");

        public override string Description => L.K("tooltip_mushroom");

        public override ModuleCategory Category => ModuleCategory.Fun;

        public override void OnEnable()
        {
            Active = true;
            Current = this;
        }

        public override void OnDisable()
        {
            Active = false;
            Current = null;
            // 不主动写回任何值：HandleScreenShaders 下一帧会重写 _Distort / _Intensity / _SaturationMult；
            // 这里若写死一个「中性值」反而会覆盖游戏自己的状态（例如轻度低氧的形变）。
        }

        internal void Apply(PlayerCamera camera)
        {
            if (camera == null) return;
            float intensity = Intensity.ValueF;
            // 强度 0 = 完全不干预，画面交还游戏自己（等同关闭）。
            if (intensity <= 0f) return;

            float t = Time.unscaledTime * Speed.ValueF;

            // 主形变：三个不可通约频率的正弦叠加（峰值约 1.08），避免机械的周期感。
            float warp = 0.60f * Mathf.Sin(t * 1.00f)
                       + 0.30f * Mathf.Sin(t * 1.73f + 1.10f)
                       + 0.18f * Mathf.Sin(t * 2.91f + 0.40f);

            // 色散：较慢的拍频，与形变错开相位，避免 RGB 分裂与弯曲同相。
            float split = 0.65f * Mathf.Sin(t * 0.83f + 0.70f)
                        + 0.35f * Mathf.Sin(t * 1.57f + 2.00f);

            Material bonus = camera.bonusPass;
            if (bonus != null)
            {
                // 符号跟随游戏自己的习惯（低氧 / 疼痛时 _Distort 为负）；量级见类注释的推导：
                // 强度 1 时 _Distort 峰值约 0.24（屏幕边缘中点位移约 17% 画宽），_Intensity 峰值 1.6；强度 2 时翻倍。
                bonus.SetFloat("_Distort", -intensity * 0.22f * warp);
                bonus.SetFloat("_Intensity", intensity * 1.60f * split);
                // _FlipScreen 不写：那是 reversedControls（反控 / 中风）的镜像开关，交给游戏。
            }

            Material main = camera.mainScreenPass;
            if (main != null)
            {
                // 1 = 正常饱和度（游戏强兴奋剂会推到 4）；这里只做轻微色彩呼吸，下限 1，不灰屏。
                main.SetFloat("_SaturationMult", 1f + intensity * (0.35f + 0.35f * Mathf.Sin(t * 0.61f + 1.70f)));
            }
        }
    }

    /// <summary>
    /// 与 AntiEffects 同一个挂钩点的 Postfix。Priority.Last 保证在 AntiEffects 之后执行：
    /// 两者同开时，bonusPass 与 _SaturationMult 以蘑菇为准（与 NightVision 对 AntiEffects 的约定相同）。
    /// </summary>
    [HarmonyPatch(typeof(PlayerCamera), "HandleScreenShaders")]
    internal static class MushroomScreenPatch
    {
        [HarmonyPriority(Priority.Last)]
        [HarmonyPostfix]
        private static void Postfix(PlayerCamera __instance)
        {
            if (!Mushroom.Active) return;
            Mushroom module = Mushroom.Current;
            if (module == null) return;
            try
            {
                module.Apply(__instance);
            }
            catch (Exception e)
            {
                RenderLog.Once("Mushroom.Screen", e);
            }
        }
    }
}
