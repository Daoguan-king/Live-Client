using System;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 保持心情。AsmScan 复核：
    ///   · 程序集里没有 mood / morale / sanity / mental 字段（fld 只命中 Body::censorMood 与 Moodle* 界面类）；
    ///     游戏内“心情”就是 Body::happiness（public Single），量纲 -100..100。
    ///   · 界面/判定读的一律是推导值 Body::get_totalHappiness，不是 happiness 本身：
    ///     RPCManager::GetCurrentRichPresence 的 " ({0:0.0} mood)"、WoundView::UpdateView 的心情条、
    ///     MoodleManager::AddAllMoodles 取的都是它。所以只写 happiness 时，显示值仍会被下列修正拉低，
    ///     这正是用户报的「设 100 实际 96」。
    ///   · Body::get_totalHappiness 的完整公式（IL_0001-IL_0160）：
    ///       base = happiness
    ///       - (happiness &lt; -50 ? totalBleedSpeed*15 : 0)    疼痛/失血相关的极端惩罚（IL_0007-IL_0026）
    ///       - averagePain*0.1                                  IL_0028-IL_0033
    ///       - sicknessAmount*0.1                               IL_0035-IL_0040
    ///       - (1 - Clamp01(hunger*0.01 + 0.6))*18              IL_0041-IL_0064
    ///       - (1 - Clamp01(Min(thirst,100)*0.01 + 0.6))*18     IL_0065-IL_0092
    ///       - radiationSickness*0.1                            IL_0094-IL_009f
    ///       - hearingLoss*0.2                                  IL_00a1-IL_00ac
    ///       - (100 - Min(bloodVolume,100))*0.2                 IL_00ad-IL_00c9
    ///       - traumaAmount*0.525                               IL_00cb-IL_00d6
    ///       - wetness*0.05*(hasGills ? -1 : 1)                 IL_00d8-IL_00fa
    ///       + opiateHappiness + antidepressantHappiness + layerModifierHappiness  IL_00fa-IL_010d
    ///       然后 *(charType == 2 ? 0.66 : 1)                    IL_010f-IL_0123
    ///       Mathf.Clamp(-100, 100)                             IL_0124-IL_012e
    ///       *(mindWipe ? 0 : 1)                                IL_0134-IL_014c
    ///       *(1 - horrifiedLevel*0.005)                        IL_014d-IL_015f
    ///   · 因此「界面显示值 = 目标值」必须 postfix 这个 getter（MoodTotalPatch），
    ///     只钉 happiness 做不到。旧的 Body::Update 后写 happiness 保留：它同时挡住 HandleBody IL_08e8-IL_0929
    ///     的朝 0 漂移与饥饿/疾病的扣减，让存档里的底层值也符合设定。
    ///
    /// 副作用（getter 被改成常量后，所有读它的游戏判定都按目标值走，模块 Description 里向用户说明）：
    ///   · Body::get_actualMoveForce IL_004d-IL_005e 把 Clamp01(totalHappiness*0.01 + 1.2) 乘进移速 —— 心情高则移速更快；
    ///   · Body::get_allowUseItem（> -20 直接放行）与 Body::get_aboveMedicalCutoff（> -75）—— 恒过，不会因抑郁随机失败；
    ///   · Body::HandleBody IL_099d 的 (1 - Clamp(totalHappiness*0.01,-1,0)) 系数、HandleVisuals、FacialExpression、
    ///     MoodleManager、MusicManager、Talker、SelfHarmer 等表现层也会跟着变；
    ///   · mindWipe 与 horrifiedLevel 的折扣被绕过（洗脑/惊恐期也能保持满心情）。
    /// 关闭模块即撤销 postfix，显示值恢复游戏公式；同时把开启前记下的 happiness 写回。
    /// </summary>
    public sealed class Mood : Live.Core.ModuleBase
    {
        internal static bool Active;
        internal static float Target = 100f;

        /// <summary>开启时抓到的心情基数，关闭时写回。</summary>
        internal static float Saved;
        internal static bool Captured;

        /// <summary>抓到 Saved 的那具身体；换体/重开后重新取样，避免把旧身体的数值写回去。</summary>
        internal static Body Bound;

        private readonly Live.Core.SliderSetting _target =
            new Live.Core.SliderSetting("target", Live.Core.L.T("目标心情", "Target mood"), 100, -100, 100, 1);

        public Mood()
        {
            Add(_target);
        }

        public override string Name => "Mood";

        public override string DisplayName => Live.Core.L.T("保持心情", "Keep Mood");

        public override string Description => Live.Core.L.T(
            "把玩家心情钉在设定值，界面显示值与设定值完全一致（-100 到 100）：不仅写 Body::happiness，还接管推导值 Body::get_totalHappiness，疼痛/失血/饥饿/惊恐等修正不再拉低显示值。副作用：这些修正同样作用于游戏判定（心情高时移速加成、不会因抑郁用不了物品、洗脑/惊恐期也保持满心情）。关闭时还原开启前的心情。",
            "Pins the player's mood to the chosen value so the HUD shows exactly that number (-100 to 100): it drives both Body::happiness and the derived Body::get_totalHappiness, so pain / blood loss / hunger / horror deductions no longer pull the displayed value down. Side effects: those deductions also feed gameplay checks (higher movement speed, no depression-based item lockout, full mood even while mind-wiped or horrified). Disabling restores the mood from before it was enabled.");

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
                body.happiness = Saved;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Mood.Restore", e);
            }
        }
    }

    /// <summary>钉住底层值 happiness（挡掉漂移与饥饿扣减），同时保持开关还原语义。</summary>
    [HarmonyPatch(typeof(Body), "Update")]
    internal static class MoodPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!Mood.Active) return;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance)) return;
                if (!Mood.Captured || Mood.Bound != __instance)
                {
                    Mood.Captured = true;
                    Mood.Bound = __instance;
                    Mood.Saved = __instance.happiness;
                }
                __instance.happiness = Mood.Target;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Mood.Postfix", e);
            }
        }
    }

    /// <summary>
    /// 钉住界面显示的推导值：Body::get_totalHappiness 叠加疼痛/失血/饥饿/惊恐等修正后 Clamp，
    /// 只写 happiness 时显示值仍会偏离目标，故直接改返回值。
    /// </summary>
    [HarmonyPatch(typeof(Body), "get_totalHappiness")]
    internal static class MoodTotalPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance, ref float __result)
        {
            if (!Mood.Active) return;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance)) return;
                __result = Mood.Target;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Mood.TotalPostfix", e);
            }
        }
    }
}
