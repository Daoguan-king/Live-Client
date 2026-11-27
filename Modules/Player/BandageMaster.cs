using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 包扎大师。AsmScan 复核：BandageMinigame::PhysicsUpdate(Single) 是小游戏每帧驱动点
    /// （MinigameBase::.cctor IL_0000 把 PHYSICS_UPDATE_RATE 设为 60，故每帧最多一次 PhysicsUpdate），
    /// 真正生效的动作是 private BandageMinigame::DoBandageAction()，IL_0000-IL_000b 调 OnUse.Invoke(0.055555556f)。
    /// 药用绷带的委托 Item/&lt;&gt;c__DisplayClass43_4::&lt;SetupItems&gt;b__12 里 v = angle/15，一次缠绕的净效果是
    ///   item.condition -= v; limb.skinHealAmount += v*20; limb.bandageSlowAmount += v*50;
    ///   limb.pain -= v*300; Painkillers.opiateAmount += v*28
    /// 代入 v = 1/18/15 → bandageSlowAmount += 0.185185，opiateAmount += 0.103704。
    ///
    /// 「缠多少次」不靠常数硬编码，而是用游戏自己的止血模型现场判定：
    ///   Limb::Update IL_036a-IL_03d9：bandageSlowAmount &gt; 0 时 bleedAmount 额外 -dt*1.25；
    ///   Limb::Update IL_03de-IL_03fb：bandageSlowAmount 自身按 -dt*1.25 衰减。
    /// 两者速率完全相同，因此 bandageSlowAmount 与 bleedAmount 是 1:1 的「已覆盖出血量」，
    /// 只要 bandageSlowAmount &gt;= bleedAmount，出血必定先归零。小出血一两次缠绕即够，大出血要缠更多次，
    /// 缠够了立刻停手，剩余绷带（condition）留给人手，无伤可缠（bleedAmount 与 bandageSlowAmount 均接近 0）时
    /// 一个动作都不做，不会空转。
    ///
    /// 阿片：上面每次缠绕还会叠 0.1037 的阿片，故沿用旧版基线钳制——进入会话时记住 Painkillers.opiateAmount，
    /// 每帧动作后只要高于基线就钳回去，包扎本身不给玩家制造阿片。玩家自己先前的摄入不受影响，自然衰减照常。
    /// </summary>
    public sealed class BandageMaster : Live.Core.ModuleBase
    {
        internal static bool Active;
        internal static int CallsPerFrame = 1;
        internal static bool ConsumeItem;
        internal static bool SmartStop = true;

        private readonly Live.Core.SliderSetting _calls =
            new Live.Core.SliderSetting("calls", Live.Core.L.T("每帧最多缠绕", "Max wraps per frame"), 1, 1, 3, 0);

        private readonly Live.Core.BoolSetting _consume =
            new Live.Core.BoolSetting("consume", Live.Core.L.T("消耗绷带", "Consume bandage"), false);

        private readonly Live.Core.BoolSetting _smart =
            new Live.Core.BoolSetting("smart", Live.Core.L.T("缠到止住出血就停", "Stop once bleeding is covered"), true);

        public BandageMaster()
        {
            Add(_calls);
            Add(_consume);
            Add(_smart);
        }

        public override string Name => "BandageMaster";

        public override string DisplayName => Live.Core.L.T("包扎大师", "Bandage Master");

        public override string Description => Live.Core.L.T(
            "包扎按该部位出血量缠：缠到覆盖当前出血（小出血一两次、大出血多次）立即停手，剩余绷带留给人手；无伤可缠时不做任何动作。关闭「缠到止住出血就停」则恢复旧行为（每帧固定缠绕到绷带用完）。包扎本身不再让玩家摄入阿片。",
            "Wraps only as much as the limb's bleeding needs: it stops as soon as the current bleed is covered (one or two wraps for light bleeding, many for heavy), leaving the rest of the bandage for manual use, and does nothing when there is nothing to wrap. Turning off \"Stop once bleeding is covered\" restores the old behaviour (fixed wraps per frame until the bandage is used up). Bandaging adds no opiates.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            Active = true;
            Refresh();
            BandageMasterPatch.ResetSession();
        }

        public override void OnUpdate() => Refresh();

        public override void OnDisable()
        {
            Active = false;
            BandageMasterPatch.ResetSession();
        }

        private void Refresh()
        {
            CallsPerFrame = (int)_calls.Value;
            ConsumeItem = _consume.Value;
            SmartStop = _smart.Value;
        }
    }

    [HarmonyPatch(typeof(BandageMinigame), "PhysicsUpdate")]
    internal static class BandageMasterPatch
    {
        private static MethodInfo _doBandage;
        private static bool _resolved;

        /// <summary>本次包扎会话开始时玩家身上的阿片值；NaN = 没有会话，不做任何钳制。</summary>
        private static float _opiateBaseline = float.NaN;

        private static float _lastAction = float.NegativeInfinity;

        /// <summary>作废基线：模块开关切换、WorldGeneration 重建后都不会残留任何钳制。</summary>
        internal static void ResetSession()
        {
            _opiateBaseline = float.NaN;
            _lastAction = float.NegativeInfinity;
        }

        /// <summary>
        /// Limb::Update 里 bandageSlowAmount 与 bleedAmount 的止血/衰减速率都是 1.25/s（IL_036a-IL_03fb），
        /// 因此 bandageSlowAmount 覆盖住 bleedAmount 就意味着出血会先停下。
        /// </summary>
        private static bool Covered(Limb limb) => limb.bandageSlowAmount >= limb.bleedAmount - 0.01f;

        [HarmonyPostfix]
        private static void Postfix(BandageMinigame __instance)
        {
            if (!BandageMaster.Active) return;
            try
            {
                if (__instance == null) return;
                if (!_resolved)
                {
                    _resolved = true;
                    _doBandage = AccessTools.Method(typeof(BandageMinigame), "DoBandageAction");
                    if (_doBandage == null) PlayerLog.Info("BandageMinigame::DoBandageAction 未找到，包扎加速失效");
                }
                if (_doBandage == null) return;

                Limb limb = __instance.limb;
                bool smart = BandageMaster.SmartStop;

                // 进会话前先看一眼：没出血或已被覆盖就一个动作都不做（不空转、不吃绷带、不叠阿片）。
                if (smart && limb != null && Covered(limb)) return;

                Body owner = limb != null ? limb.body : PlayerUtil.PlayerBody;
                Painkillers painkillers = owner != null ? owner.GetComponent<Painkillers>() : null;

                // 会话的第一帧（或中断 >3s 后的第一帧）记录进入时值，之后整段会话都钳到它。
                float now = Time.unscaledTime;
                if (float.IsNaN(_opiateBaseline) || now - _lastAction > 3f)
                    _opiateBaseline = painkillers != null ? painkillers.opiateAmount : float.NaN;
                _lastAction = now;

                Item item = MinigameBase.main != null ? MinigameBase.main.currentItem : null;
                float condition = item != null ? item.condition : 0f;

                int calls = Mathf.Max(1, BandageMaster.CallsPerFrame);
                for (int i = 0; i < calls; i++)
                {
                    _doBandage.Invoke(__instance, null);
                    // 每次缠绕后重新读，缠够当前出血量就收手，剩下的绷带留给人手。
                    if (smart && limb != null && Covered(limb)) break;
                    // 绷带已经用完（condition 见底）就不再动作，避免把 condition 压成负数。
                    if (item != null && item.condition <= 0f) break;
                }

                if (item != null && !BandageMaster.ConsumeItem) item.condition = condition;

                if (float.IsNaN(_opiateBaseline)) return;
                painkillers = owner != null ? owner.GetComponent<Painkillers>() : null;
                if (painkillers == null) return;
                if (painkillers.opiateAmount > _opiateBaseline) painkillers.opiateAmount = _opiateBaseline;
            }
            catch (Exception e)
            {
                PlayerLog.Once("BandageMaster.Postfix", e);
            }
        }
    }
}
