using System;
using System.Globalization;
using Live.Core;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 讲价高手：在商人交易界面里自动讲价，只讲到「刚好吃惩罚之前」。
    /// AsmScan 取证：
    ///   · 讲价的唯一入口是 PlayerCamera::TraderTryHaggle() → if (currentTrader) currentTrader.TryHaggle()；
    ///     calls TryHaggle 全程序集只有它一个调用者。所以本模块直接调 TraderScript::TryHaggle()，
    ///     名声/价格/技能/UI 刷新（UpdateTradeTexts + RefreshTraderInventories + PlayUISound）都由游戏自己处理。
    ///   · TraderScript::TryHaggle() 正常分支的 IL：haggleAmount = haggleAmount + 1；
    ///     float delta = Random.Range(-25f, 25f) / haggleAmount；reputation += delta；
    ///     if (delta &gt; 0 &amp;&amp; haggleAmount &lt; 8) body.skills.AddExp(2, 2.5f)；
    ///     台词 haggleAmount &gt;= 8 ? "..." : (delta &lt;= 0 ? "traderhagglefail" : "traderhagglesuccess")。
    ///     → 惩罚阈值就是 haggleAmount &gt;= 8（ldc.r4 8; bge.un），从第 8 次起台词变 "..." 且不再给经验。
    ///     因此本模块只在 haggleAmount &lt; 7 时再讲，最多把 haggleAmount 推到 7。
    ///   · character == 2（食人族商人）时 TryHaggle 走「咬人」分支：挑 limbs.Skip(3) 的随机肢体扣 muscleHealth/skinHealth、
    ///     加流血/疼痛/肾上腺素，还把 valueGiven 加上去 —— 那不是讲价，所以 character == 2 直接拒绝。
    ///   · 价格 = TraderScript::ItemPrice = value * ValueMultiplier()，而 ValueMultiplier() = valueMultiplierCurve.Evaluate(reputation * 0.01f)。
    ///     曲线是场景里的序列化资源，单调方向无法静态确定，所以每一步都用 ValueMultiplier() 前后对比：
    ///     变差就把 reputation / haggleAmount 回滚并停手（不猜方向、也不留一次白吃的让步）。
    ///   · 交易界面是否打开：PlayerCamera::ToggleTradeMenu 用 tradeMenu.SetActive(!activeSelf)，
    ///     RefreshTraderInventories 第一句就判 tradeMenu.activeSelf —— 所以 tradeMenu.activeSelf 就是判据。
    ///   · 每次 TryHaggle 都会重建交易界面物品列表，故按 StepInterval 隔帧推进（不是同一帧连点），
    ///     避免一帧内多次重建 UI、也避免 7 个音效/台词叠在一起。
    /// </summary>
    public sealed class Bargain : ModuleBase
    {
        /// <summary>安全上限：haggleAmount 推到 7 就停；游戏惩罚从 haggleAmount &gt;= 8 开始。</summary>
        private const float SafeLimit = 7f;

        /// <summary>每步间隔，留给游戏刷新交易界面与台词。</summary>
        private const float StepInterval = 0.25f;

        private const float MultEpsilon = 1e-4f;

        private readonly ActionSetting _bargain;

        private bool _running;
        private float _nextStep;
        private float _startMultiplier;
        private TraderScript _trader;

        public Bargain()
        {
            _bargain = Add(new ActionSetting("bargain", () => ButtonText, Click));
        }

        public override string Name => "Bargain";

        public override string DisplayName => L.K("bargain");

        public override string Description => L.K("tooltip_bargain");

        public override ModuleCategory Category => ModuleCategory.World;

        private string ButtonText => _running
            ? L.K("bargain_bargaining_click_to_stop")
            : L.K("bargain_bargain_best_price_in_one_click");

        public override void OnEnable() => Stop(null);

        public override void OnDisable() => Stop(null);

        public override void OnUpdate()
        {
            if (!_running) return;
            if (Time.unscaledTime < _nextStep) return;

            try
            {
                Step();
            }
            catch (Exception e)
            {
                Stop(null);
                WorldLog.Once("Bargain.Step", e);
                Notifications.Show(L.T("讲价出错：" + e.GetType().Name + "（详见日志）", "Bargain failed: " + e.GetType().Name), false);
            }
        }

        private void Click()
        {
            if (!Enabled) return;
            if (_running)
            {
                Stop(L.K("bargain_bargaining_stopped"));
                return;
            }

            PlayerCamera cam = PlayerCamera.main;
            if (cam == null || cam.body == null)
            {
                Notifications.Show(L.K("bargain_not_in_a_game_yet"), false);
                return;
            }
            if (cam.tradeMenu == null || !cam.tradeMenu.activeSelf)
            {
                Notifications.Show(L.K("bargain_open_a_trader_s_trade_menu_first"), false);
                return;
            }

            TraderScript trader = cam.currentTrader;
            if (trader == null)
            {
                Notifications.Show(L.K("bargain_no_trader_to_bargain_with"), false);
                return;
            }
            if (trader.character == 2)
            {
                Notifications.Show(
                    L.K("bargain_cannibal_traders_don_t_haggle_the_game_s_haggle_is_a_bite"),
                    false);
                return;
            }
            if (trader.haggleAmount >= SafeLimit)
            {
                Notifications.Show(
                    L.T("已经讲到安全上限（让步 " + SafeLimit.ToString("F0", CultureInfo.InvariantCulture) + " 次），再讲就吃惩罚",
                        "Already at the safe limit (" + SafeLimit.ToString("F0", CultureInfo.InvariantCulture) + " concessions)"),
                    false);
                return;
            }

            _trader = trader;
            _running = true;
            _nextStep = Time.unscaledTime;
            _startMultiplier = trader.ValueMultiplier();
            Notifications.Show(L.K("bargain_bargaining_safe_limit_7_concessions"), true);
        }

        private void Step()
        {
            PlayerCamera cam = PlayerCamera.main;
            TraderScript trader = _trader;
            if (cam == null || trader == null || cam.currentTrader != trader
                || cam.tradeMenu == null || !cam.tradeMenu.activeSelf)
            {
                Stop(L.K("bargain_trade_menu_closed_bargaining_stopped"));
                return;
            }

            if (trader.haggleAmount >= SafeLimit)
            {
                Finish(trader, true);
                return;
            }

            float beforeMultiplier = trader.ValueMultiplier();
            float beforeReputation = trader.reputation;
            float beforeHaggleAmount = trader.haggleAmount;

            trader.TryHaggle();

            float afterMultiplier = trader.ValueMultiplier();
            if (afterMultiplier > beforeMultiplier + MultEpsilon)
            {
                // 这一步把价格抬高了：回滚这次议价，当作没发生。
                trader.reputation = beforeReputation;
                trader.haggleAmount = beforeHaggleAmount;
                Finish(trader, false);
                return;
            }
            if (afterMultiplier > beforeMultiplier - MultEpsilon)
            {
                // 价格没有任何变化：继续讲也没有收益，把这一步一起回滚后停手。
                trader.reputation = beforeReputation;
                trader.haggleAmount = beforeHaggleAmount;
                Finish(trader, false);
                return;
            }

            _nextStep = Time.unscaledTime + StepInterval;
        }

        private void Finish(TraderScript trader, bool reachedLimit)
        {
            _running = false;
            _trader = null;

            string haggle = "?";
            string multiplier = "?";
            bool improved = false;
            try
            {
                if (trader != null)
                {
                    haggle = trader.haggleAmount.ToString("F0", CultureInfo.InvariantCulture);
                    float current = trader.ValueMultiplier();
                    multiplier = current.ToString("F2", CultureInfo.InvariantCulture);
                    improved = current < _startMultiplier - MultEpsilon;
                    PlayerCamera cam = PlayerCamera.main;
                    if (cam != null) cam.UpdateTradeTexts();
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("Bargain.Finish", e);
            }

            if (reachedLimit)
                Notifications.Show(L.T("已讲到安全上限：让步 " + haggle + " 次，价格倍率 x" + multiplier,
                    "At the safe limit: " + haggle + " concessions, price x" + multiplier), true);
            else if (improved)
                Notifications.Show(L.T("讲价结束：让步 " + haggle + " 次，价格倍率 x" + multiplier + "（下一次会变差/无收益，已停手）",
                    "Bargain done: " + haggle + " concessions, price x" + multiplier + " (further haggling is not worth it)"), true);
            else
                Notifications.Show(L.T("讲价没有收益：这个商人当前报价已是最优（让步 " + haggle + " 次，倍率 x" + multiplier + "）",
                    "No gain: this trader's price is already as good as it gets (" + haggle + " concessions, x" + multiplier + ")"), false);
        }

        private void Stop(string text)
        {
            _running = false;
            _trader = null;
            if (text != null) Notifications.Show(text, false);
        }
    }
}
