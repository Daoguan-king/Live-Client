using System;
using Live.Core;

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

        public Immortal()
        {
            _everything = Add(new BoolSetting("everything",
                L.T("包括体重、饱食度等", "Include weight, hunger, ..."), false));
        }

        public override string Name => "Immortal";

        public override string DisplayName => L.T("万灵药", "Panacea");

        public override string Description => L.T(
            "开启后立刻治愈玩家：四肢的皮肤/肌肉伤、骨折与脱臼（计时器归零后由游戏自行接骨/复位）、断肢再接、" +
            "体内外出血、气胸、感染与败血症、弹片、疼痛、辐射病、脑损伤、血容量/血氧/血压/心率/呼吸，以及毁容与眼球缺失。" +
            "默认不改动常规数值：饥饿、口渴、体温、体重、精力、心情、体力、意识、脏污/潮湿、咖啡因/肾上腺素/" +
            "毒素/休克等身体状态一律保持原样（唯一例外是骨折：游戏自己的 Limb::MendBone 接骨时会 +5 心情）；" +
            "也不会移除止痛药/安眠药/抗抑郁药或打断正在生效的持续效果。" +
            "勾选「包括体重、饱食度等」后改为走游戏自己的 Body::Heal(false)（连饥饿/口渴/体温/体重/精力/心情一并重置，" +
            "并移除上述药物组件），与旧版完全一致。治愈后本模块自动关闭；治愈不可逆，关掉模块也不会回到受伤状态。",
            "Instantly heals the player: limb skin/muscle injuries, fractures and dislocations (timers zeroed so the game " +
            "mends the bone and relocates the joint itself), dismembered limbs reattached, internal/external bleeding, " +
            "hemothorax, infection and septic shock, shrapnel, pain, radiation sickness, brain damage, blood volume/oxygen/" +
            "pressure, heart rate and respiration, disfigurement and missing eyes. By default ordinary values are left " +
            "untouched: hunger, thirst, temperature, weight, energy, happiness, stamina, consciousness, dirt/wetness, " +
            "caffeine, adrenaline, venom and shock all keep their current values, and painkiller / sleeping pill / antidepressant " +
            "components stay on the body. Ticking \"Include weight, hunger, ...\" switches to the game's own Body::Heal(false) " +
            "instead (which also resets hunger/thirst/temperature/weight/energy/happiness and removes those drug components), " +
            "exactly like the old version. The module switches itself off afterwards; healing is irreversible.");

        public override ModuleCategory Category => ModuleCategory.Player;

        public override void OnEnable()
        {
            _pending = true;
            _noted = false;
            Apply();
        }

        public override void OnUpdate()
        {
            if (!_pending) return;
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

            if (_everything.Value)
            {
                try
                {
                    body.Heal(false);
                }
                catch (Exception e)
                {
                    // 旧版累计失败 5 次就静默自关；现在只记一次、保持待命，下一帧再试，不会永久停用。
                    PlayerLog.Once("Immortal.Heal", e);
                    return;
                }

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

            _pending = false;
            try { SetEnabled(false); }
            catch (Exception e) { PlayerLog.Once("Immortal.Disable", e); }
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
                catch (Exception e) { PlayerLog.Once("Immortal.Limb", e); }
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
