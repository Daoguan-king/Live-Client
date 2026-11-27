using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 刷好感。AsmScan 复核：TraderScript::reputation（public Single）是商人的好感度存储，直接写该字段即可。
    /// game 自身的写点：TraderScript::Start（写成 100）、MeetPlayer（Random.Range(75,135) + INT*4 +
    /// runSetting "traderrepoffset"，再按口齿/毁容/污垢/持枪扣减）、TryHaggle/TryHug/Threaten/TryPurchase 等。
    ///
    /// 量纲取证（AsmScan，Assembly-CSharp.dll）—— reputation 是 0..200 的好感点，不是 0..100：
    ///   · TraderScript::Start IL_000b-0011 把 reputation 写成 100（中性起步值）。
    ///   · 玩家真正看到的读数在 PlayerCamera::UpdateTradeTexts：
    ///     IL_001f-003d  traderRepText.text = "&lt;sprite index=18&gt;" + Math.Clamp((int)reputation, 0, 200)；
    ///     IL_00ab-00c2  traderRepBar.fillAmount = reputation / 200f ⇒ 200 才是满条、满读数。
    ///   · TraderScript::PromptResponse IL_000b-002d 的对话判据也是 reputation 与 200 / 30 比较，
    ///     与「200 是上限」一致。
    ///   · ValueMultiplier() IL_0000-0017 = valueMultiplierCurve.Evaluate(reputation * 0.01f)：
    ///     游戏自己用 ×0.01 把好感归一到曲线横轴（100 → 1.0）；曲线形状在 prefab 里，这里不依赖它。
    ///   · get_actualReputation = reputation - (100 - 意识) * 0.5f，但 calls 'TraderScript::get_actualReputation'
    ///     在整个程序集里 TOTAL=0（零调用点）⇒ 它不是界面读数，界面读的是原生 reputation，本模块不需要换算意识惩罚。
    /// ⇒ 滑条按百分比工作：写入 reputation = 百分比 × 2（100% = 200 = 满条）。
    /// 原实现的三处越权缺陷：
    /// 1) 基线只在「第一次看到该商人」时抓取，之后每秒无条件覆盖，商人 MeetPlayer 得到的新值被抹平，
    ///    还原时写回的是很久以前的旧值（通常是 Start 的 100，即交易界面的半条），于是关闭后好感永远停在 reputation 100；
    /// 2) 还原用 PlayerUtil.All&lt;TraderScript&gt;()（Object.FindObjectsOfType 只返回激活对象），
    ///    关闭瞬间不在视野/失活建筑里的商人被悄悄跳过，随后 Originals.Clear() 把基线丢掉 —— 写进去的 100 永久残留；
    /// 3) 基线以 GetInstanceID 为键，对象销毁后 ID 复用会张冠李戴。
    /// 现在：只在 Active 时写入；用活体引用表；发现游戏自己改过好感就把它当作新基线；
    /// 还原时只在「当前值仍是我们写的值」时才写回基线（游戏更新的值原样保留），失活/远处商人也能还原。
    /// </summary>
    public sealed class MerchantFavor : Live.Core.ModuleBase
    {
        internal static bool Active;

        private sealed class Entry
        {
            public TraderScript Trader;
            public float Baseline;
            public float Written;
        }

        private static readonly List<Entry> Tracked = new List<Entry>();

        /// <summary>交易界面按 reputation / 200 画满条、文本 Clamp 到 0..200（PlayerCamera::UpdateTradeTexts），所以滑条就是 0..200 的实际值。</summary>
        private readonly Live.Core.SliderSetting _rep =
            new Live.Core.SliderSetting("rep", Live.Core.L.T("好感度", "Reputation"), 200, 0, 200, 0);

        private float _timer;

        public MerchantFavor()
        {
            Add(_rep);
        }

        public override string Name => "MerchantFavor";

        public override string DisplayName => Live.Core.L.T("刷好感", "Merchant Favor");

        public override string Description => Live.Core.L.T(
            "把场景内所有商人的好感度写成滑条值（每秒刷新）。量纲就是游戏自己的 reputation：" +
            "0–200，200 是交易界面的满条与满读数（PlayerCamera::UpdateTradeTexts 按 reputation / 200 画条、文本 Clamp 0..200）；" +
            "关闭后恢复游戏自己的数值。",
            "Sets every trader's reputation to the slider value each second. The scale is the game's own reputation: " +
            "0-200, where 200 fills the trade-screen bar (PlayerCamera::UpdateTradeTexts divides by 200 and clamps the text to 0..200). " +
            "The game's own value is restored on disable.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            Active = true;
            Tracked.Clear();
            Apply();
        }

        public override void OnUpdate()
        {
            if (!Active) return;
            _timer += Time.deltaTime;
            if (_timer < 1f) return;
            _timer = 0f;
            Apply();
        }

        public override void OnDisable()
        {
            Active = false;
            Restore();
        }

        private void Apply()
        {
            if (!Active) return;
            try
            {
                TraderScript[] all = PlayerUtil.All<TraderScript>();
                float value = (float)_rep.Value;
                for (int i = 0; i < all.Length; i++)
                {
                    TraderScript trader = all[i];
                    if (trader == null) continue;

                    Entry entry = Find(trader);
                    if (entry == null)
                    {
                        entry = new Entry { Trader = trader, Baseline = trader.reputation, Written = trader.reputation };
                        Tracked.Add(entry);
                    }
                    else if (!Mathf.Approximately(trader.reputation, entry.Written))
                    {
                        // 游戏自己改过（MeetPlayer / 砍价 / 拥抱 ...），把它的值当成新的还原点。
                        entry.Baseline = trader.reputation;
                    }

                    trader.reputation = value;
                    entry.Written = value;
                }

                for (int i = Tracked.Count - 1; i >= 0; i--)
                {
                    if (Tracked[i].Trader == null) Tracked.RemoveAt(i);
                }
            }
            catch (Exception e)
            {
                PlayerLog.Once("MerchantFavor.Apply", e);
            }
        }

        private static void Restore()
        {
            try
            {
                for (int i = 0; i < Tracked.Count; i++)
                {
                    Entry entry = Tracked[i];
                    TraderScript trader = entry.Trader;
                    if (trader == null) continue;
                    // 只在当前值仍是我们写入的值时还原；游戏在最后一秒内更新过就原样保留。
                    if (Mathf.Approximately(trader.reputation, entry.Written)) trader.reputation = entry.Baseline;
                }
                Tracked.Clear();
            }
            catch (Exception e)
            {
                PlayerLog.Once("MerchantFavor.Restore", e);
            }
        }

        private static Entry Find(TraderScript trader)
        {
            for (int i = 0; i < Tracked.Count; i++)
            {
                if (Tracked[i].Trader == trader) return Tracked[i];
            }
            return null;
        }
    }
}
