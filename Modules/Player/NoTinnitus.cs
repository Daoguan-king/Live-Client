using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 永不耳鸣。AsmScan 复核（程序集里没有 tinnitus / hearing 类型，只有这些载体）：
    ///   · 听力损伤字段就是 Body::hearingLoss（public Single）。写点 10 处（Body::HandleBody、
    ///     Body::HandlePeriodicChecks、Body::Heal、GunScript::Fire、Item/&lt;&gt;c::&lt;SetupItems&gt;b__43_103、
    ///     MindwipeScript/&lt;WipeRoutine&gt;d__5、SoundCannon::Update、TurretScript::Shoot、
    ///     WorldGeneration::CreateExplosion、WorldGeneration/&lt;FinishWorldGeneration&gt;d__215），
    ///     读点 14 处（含 get_totalHappiness、MoodleManager::AddAllMoodles、HearDamageSound::Update、
    ///     GunScript::Fire、TraderScript::MeetPlayer 等）。
    ///   · 闷响/低通：PlayerCamera::HandleAmbientSound IL_0148-IL_01f7 取
    ///     Max(hearingLoss*0.01, 1-Clamp(consciousness*0.01,0.3,1), 1-brainHealth*0.01) 平方后
    ///     AudioMixer.SetFloat("SoundCutoff", Lerp(50, 22000, value)) —— hearingLoss 归零后回到游戏在该
    ///     意识/脑健康下的正常截止频率。
    ///   · 永久性「爆炸致聋」计时器：PlayerCamera::globalMuteTime（public Single）。
    ///     SoundCannon::Update IL_039c-IL_03a7 把它 += 30（同时 brainHealth -= 5、bonusAbber = -30），
    ///     PlayerCamera::HandleAmbientSound IL_0000-IL_0016 每帧 MoveTowards(0, unscaledDeltaTime) 递减，
    ///     PlayerCamera::get_muteTimeVolume IL_0000-IL_001c 返回 Clamp(-globalMuteTime*15, -80, 0) dB，
    ///     再经 SetFloat("Volume", ...) 把全局音量压到 -80dB（全聋）。
    ///   · 耳鸣音效：str "tinnitus" 只有 3 个播放点，全部走 Sound::Play(String, Vector2, Boolean, Boolean,
    ///     Transform, Single, Single, Boolean, Boolean)：WorldGeneration::CreateExplosion IL_0111
    ///     （距离 &lt; range*2.5 且玩家 Body::HasHearingProtection() 为 false 才播）、TurretScript::Shoot IL_00aa
    ///     （距离 &lt; 20 同样条件）、SoundCannon::Update IL_03ac。
    ///
    /// 因此「保证玩家听力正常」= 每帧把玩家 hearingLoss 归零（Body::Update 之后，一处覆盖 HandleBody 与
    /// HandlePeriodicChecks 两条写路径）+ 清零 globalMuteTime（爆炸致聋计时器）+ 吞掉 "tinnitus" 音效。
    /// 关闭模块只是让三个补丁全部放行，字段由游戏自己重新计算，无需还原。
    /// 副作用：听力相关的游戏惩罚一并消失（get_totalHappiness 的 -0.2/点、GunScript::Fire 的听力影响、
    /// MoodleManager 的耳鸣 moodle 都不再出现），这些是玩家要求的「听力正常」的直接结果。
    /// </summary>
    public sealed class NoTinnitus : Live.Core.ModuleBase
    {
        internal static bool Active;
        internal static bool MuteSound = true;

        private readonly Live.Core.BoolSetting _muteSound =
            new Live.Core.BoolSetting("mutesound", Live.Core.L.K("notinnitus_mute_tinnitus_sound"), true);

        public NoTinnitus()
        {
            Add(_muteSound);
        }

        public override string Name => "NoTinnitus";

        public override string DisplayName => Live.Core.L.K("notinnitus");

        public override string Description => Live.Core.L.K("tooltip_notinnitus");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            MuteSound = _muteSound.Value;
            Active = true;
        }

        public override void OnUpdate()
        {
            MuteSound = _muteSound.Value;
        }

        public override void OnDisable()
        {
            Active = false;
        }
    }

    /// <summary>玩家听力损伤归零。挂在 Body::Update 之后，同一帧内 HandleBody / HandlePeriodicChecks 的写入都被覆盖。</summary>
    [HarmonyPatch(typeof(Body), "Update")]
    internal static class NoTinnitusHearingPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!NoTinnitus.Active) return;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance)) return;
                if (!__instance.alive) return;
                if (__instance.hearingLoss == 0f) return;
                __instance.hearingLoss = 0f;
            }
            catch (Exception e)
            {
                PlayerLog.Once("NoTinnitus.Hearing", e);
            }
        }
    }

    /// <summary>清零爆炸致聋计时器；该字段每帧在 HandleAmbientSound 里递减，之后才被换算成音量。</summary>
    [HarmonyPatch(typeof(PlayerCamera), "HandleAmbientSound")]
    internal static class NoTinnitusDeafnessPatch
    {
        [HarmonyPostfix]
        private static void Postfix(PlayerCamera __instance)
        {
            if (!NoTinnitus.Active) return;
            try
            {
                if (__instance == null) return;
                Body body = __instance.body;
                if (body == null || !PlayerUtil.IsPlayer(body)) return;
                if (__instance.globalMuteTime == 0f) return;
                __instance.globalMuteTime = 0f;
            }
            catch (Exception e)
            {
                PlayerLog.Once("NoTinnitus.Deafness", e);
            }
        }
    }

    /// <summary>吞掉耳鸣音效。三个播放点都走 Sound::Play(String, ...)，只拦这一个字符串，其它音效放行。</summary>
    [HarmonyPatch]
    internal static class NoTinnitusSoundPatch
    {
        /// <summary>
        /// L26：按形状选重载（静态、名为 Play、首参 string、次参 Vector2），不再硬绑 9 元签名；
        /// 形状没命中时退回旧的 9 元签名查找（找不到仍由 Harmony 记录挂载失败，行为与旧版一致）。
        /// </summary>
        [HarmonyTargetMethod]
        private static MethodBase TargetMethod()
        {
            try
            {
                MethodInfo shaped = AccessTools.FirstMethod(typeof(Sound), m =>
                {
                    if (!m.IsStatic || m.Name != "Play") return false;
                    ParameterInfo[] ps = m.GetParameters();
                    return ps.Length >= 2
                        && ps[0].ParameterType == typeof(string)
                        && ps[1].ParameterType == typeof(Vector2);
                });
                if (shaped != null) return shaped;
            }
            catch (Exception e)
            {
                PlayerLog.Once("NoTinnitus.SoundTarget", e);
            }
            PlayerLog.Info("NoTinnitus: Sound::Play(string, Vector2, ...) 未找到，尝试旧签名");
            return AccessTools.Method(typeof(Sound), "Play", new[]
            {
                typeof(string), typeof(Vector2), typeof(bool), typeof(bool), typeof(Transform),
                typeof(float), typeof(float), typeof(bool), typeof(bool)
            });
        }

        [HarmonyPrefix]
        private static bool Prefix(ref string __0)
        {
            if (!NoTinnitus.Active) return true;
            if (!NoTinnitus.MuteSound) return true;
            return __0 != "tinnitus";
        }
    }
}
