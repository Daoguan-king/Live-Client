using System;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 万灵药（一次性）。名字沿用内部标识 "Immortal"（ConfigStore 的段名是 "Module." + Name，
    /// 见 Live/Core/ConfigStore.cs:183，改名会丢旧配置里的开关状态与快捷键），只有显示名/描述叫「万灵药」。
    ///
    /// 躯干字段不再硬写在方法体里：21 个字段集中在 Live/Modules/Player/BodyFields.cs 的一张表
    /// （名字 / 类型 / 期望值 / 是否只在存活时写）。字段名只在那张表出现一次，写入器按名字反射并逐行对账类型；
    /// 表里名字或类型对不上只跳过那一个字段并记一条警告——不会再静默写出一份「活着但数值荒谬」的存档。
    ///
    /// 路径 A（默认）：只治伤。
    ///   四肢：游戏自己的 Limb::Heal()（肌/皮=100，骨折/脱臼/感染/出血/疼痛/弹片清零，四个计时器归零后由
    ///     Limb::Update 调 Limb::UnDislocate / Limb::MendBone 收尾；MendBone 会 broken=false、happiness += 5，
    ///     骨折时还解锁成就 "GOODASNEW"），本模块另补 Limb::Heal 不写的 Limb::bandageSlowAmount = 0，
    ///     断肢照 Body::Heal 的做法调 Limb::Reattach()。
    ///   躯干：BodyFields 表里 21 个伤/生命体征字段（含辐射病 —— 它持续扣脑/血/皮肤，
    ///     自愈仅 0.033/s（100 点约 50 分钟），按「伤」而不是「状态」处理）。
    ///   常规数值与身体状态（饥饿/口渴/体温/体重/精力/心情/体力/意识/脏污/毒素/休克/气压伤/药物计时器…）
    ///   不在表里，即一律不写；也不 Destroy 身上的止痛药/安眠药/抗抑郁药，不打断正在生效的持续效果。
    ///
    /// 路径 B（勾选「包括体重、饱食度等」）：直接 body.Heal(false)，与旧版逐字段等价（连常规数值一并重置，
    ///   并移除上述药物组件、调 CoUtils::CancelAll()）。
    ///
    /// 触发条件（唯一的）：OnEnable 置 pending → 之后第一帧拿到「活着的玩家身体」时执行一次 → 立刻 SetEnabled(false)
    ///   自关；OnUpdate 只在 pending 时动作，没有定时或持续写入。玩家未生成、或玩家已死亡时一个字段都不写，
    ///   模块保持待命（状态不变、不计数、不自关）。
    /// </summary>
    public sealed class Immortal : ModuleBase
    {
        private readonly BoolSetting _everything;

        private bool _pending;
        private bool _noted;
        private int _healFailures;
        private float _nextAttempt;

        /// <summary>M35：失败后的退避上限步长（秒），退避序列 1s / 2s / 3s。</summary>
        private const float RetryStepSeconds = 1f;
        private const int MaxConsecutiveFailures = 3;

        public Immortal()
        {
            _everything = Add(new BoolSetting("everything",
                L.K("immortal_include_weight_hunger"), false));
        }

        public override string Name => "Immortal";

        public override string DisplayName => L.K("immortal");

        public override string Description => L.K("tooltip_immortal");

        public override ModuleCategory Category => ModuleCategory.Medical;

        public override void OnEnable()
        {
            _pending = true;
            _noted = false;
            _healFailures = 0;
            _nextAttempt = 0f;
            Apply();
        }

        public override void OnUpdate()
        {
            if (!_pending) return;
            if (Time.unscaledTime < _nextAttempt) return;
            Apply();
        }

        public override void OnDisable()
        {
            _pending = false;
        }

        private void Apply()
        {
            Body body = PlayerUtil.PlayerBody;
            if (body == null || !PlayerUtil.IsPlayer(body))
            {
                // 还没进游戏：保持待命，等玩家身体出现后的第一帧治愈。
                Note("Immortal: 玩家身体尚未出现，进入游戏后立即治愈");
                return;
            }

            if (!body.alive)
            {
                // 死亡：一个字段都不写——Body::alive 就是「脑健康 > 0」，把脑健康写回 100 会把尸体重判成活的。
                // 也不累计失败、不自关：模块保持待命，换成活着的玩家身体（新开一局/读档）后的第一帧照常治愈。
                Note("Immortal: 玩家已死亡，跳过本次治愈");
                return;
            }

            try
            {
                if (_everything.Value)
                {
                    body.Heal(false);
                    PlayerLog.Info("Immortal: Body::Heal(false) 已执行（含体重/饱食度，等价旧版）");
                }
                else
                {
                    HealLimbs(body);
                    BodyFieldReport report = BodyFields.Apply(body);
                    PlayerLog.Info("Immortal: 躯干字段本次实际写入 " + report.Written + " / 声明 " + report.Declared
                        + (report.Skipped == 0 ? "" : "（跳过 " + report.Skipped + " 个：" + report.SkippedNames + "）")
                        + "；饥饿/口渴/体温/体重/精力/心情与药物组件未改动");
                }
            }
            catch (Exception e)
            {
                // M35：不再每帧无限重试抛异常风暴。1s/2s/3s 线性退避；连续 3 次失败放弃本次并 Warn。
                _healFailures++;
                if (_healFailures >= MaxConsecutiveFailures)
                {
                    _pending = false;
                    PlayerLog.Warn("Immortal: 治愈连续 " + _healFailures + " 次失败，放弃本次: " + e);
                    DisableSelf();
                }
                else
                {
                    float delay = RetryStepSeconds * _healFailures;
                    _nextAttempt = Time.unscaledTime + delay;
                    PlayerLog.Info("Immortal: 治愈第 " + _healFailures + " 次失败，" + delay + " 秒后重试: " + e.Message);
                }
                return;
            }

            _healFailures = 0;
            _pending = false;
            DisableSelf();   // M35：走 ModuleManager（StateChanged 才能通知 GUI/配置）
        }

        /// <summary>自关走 Manager；拿不到 Manager（测试/早期）时才退回直接 SetEnabled。</summary>
        private void DisableSelf()
        {
            try
            {
                ModuleManager manager = LivePlugin.Instance != null ? LivePlugin.Instance.Modules : null;
                if (manager != null) manager.SetEnabled(this, false);
                else SetEnabled(false);
            }
            catch (Exception e)
            {
                PlayerLog.Once("Immortal.Disable", e);
            }
        }

        /// <summary>路径 A 的第一段：四肢走游戏自己的 Limb::Heal，再补它不写的字段与断肢再接。</summary>
        private static void HealLimbs(Body body)
        {
            Limb[] limbs = body.limbs;
            if (limbs == null) return;

            for (int i = 0; i < limbs.Length; i++)
            {
                Limb limb = limbs[i];
                if (limb == null) continue;
                try
                {
                    limb.Heal();                 // muscleHealth/skinHealth=100，四个计时器与感染/出血/疼痛/碎片清零
                    limb.bandageSlowAmount = 0f; // Limb::Heal 不写：包扎造成的减速残留
                    if (limb.dismembered) limb.Reattach();
                }
                catch (Exception e) { PlayerLog.Once("Immortal.Limb." + i, e); }   // M35：逐肢日志 key 分开
            }
        }

        /// <summary>待命原因只记一次（OnUpdate 每帧都会走到这里）。</summary>
        private void Note(string message)
        {
            if (_noted) return;
            _noted = true;
            PlayerLog.Info(message);
        }
    }
}
