using System;
using Live.Core;

namespace Live.Modules.Player
{
    /// <summary>
    /// 万灵药（一次性）。名字沿用内部标识 "Immortal"（ConfigStore 的段名是 "Module." + Name，
    /// 见 Live/Core/ConfigStore.cs:183，改名会丢旧配置里的开关状态与快捷键），只有显示名/描述改成「万灵药」。
    ///
    /// 背景：旧版直接调 Body::Heal(false)，把体重/饱食度/口渴一起重置。现在分两条路径。
    ///
    /// ── 路径 A（默认）：只治伤 ──
    /// 单肢复用游戏自己的 Limb::Heal()（public，IL 全量）：
    ///   Limb::muscleHealth = 100、Limb::skinHealth = 100、Limb::boneHealTimer = 0、
    ///   Limb::dislocationTimer = 0、Limb::infectionAmount = 0、Limb::bleedAmount = 0、
    ///   Limb::pain = 0、Limb::shrapnel = 0、Limb::infected = false（IL_0000-005b）。
    ///   计时器归零后由 Limb::Update 自行收尾：IL_033d/0342 判 dislocationTimer &lt;= 0 → Limb::UnDislocate()，
    ///   IL_0358/035d 判 boneHealTimer &lt;= 0 → Limb::MendBone()（MendBone IL_0027-0039 会 broken = false 并
    ///   Body::happiness += 5，IL_003e-0044 还会解锁 Steam 成就 "GOODASNEW"）——这是游戏自己的接骨收尾，
    ///   默认路径唯一的「非伤势字段」副作用就是这 +5 心情（骨折时）。
    /// 本模块在其上补一个字段：Limb::bandageSlowAmount = 0（Single，Limb::Heal 不写它，它是包扎减速残留）。
    /// 断肢沿用 Body::Heal 的做法：Limb::dismembered 为真时调 Limb::Reattach()（Body::Heal IL_0027）。
    /// 躯干只写「伤势/生命体征」字段（全部 public Single/Boolean，取自 Body::Heal 的 stfld 清单）：
    ///   Body::brainHealth = 100、bloodVolume = 100、bloodOxygen = 100、bloodPressure = 120、heartRate = 70、
    ///   bloodVesselSize = 1、bloodViscosity = 0、respiratoryRate = 100、strokeAmount = 0、
    ///   fibrillationProgress = 0、septicShock = 0、sicknessAmount = 0、radiationSickness = 0、
    ///   internalBleeding = 0、hemothorax = 0、traumaAmount = 0、hearingLoss = 0、clawHealth = 100；
    ///   Body::hasPulmonaryEmbolism = false、disfigured = false、eyeGone = false。
    ///
    /// 【radiationSickness 为什么算「伤」、进默认清单】上一轮把它当「身体状态」排除，本批按用户裁决纠正。
    ///   证据（Body::HandleRadiationSickness）：
    ///     · 自己在持续扣血：brainHealth -= dt*radiationSickness*0.0003（IL_0071-008b）；
    ///       > 10 时 bloodVolume -= dt*radiationSickness*0.00025（IL_0102-0122）；
    ///       > 30 时逐肢 skinHealth -= dt*0.2（IL_0090-00f8）。
    ///     · 四级 moodle（MoodleManager::AddAllMoodles 阈值 0/30/50/80，Lang zh-CN irradiated1-4：
    ///       不适 / 辐射病 / 重度辐射病 / 切尔诺贝利模仿者），是界面上的病程而不是 buff。
    ///     · 自愈只有 0.033/s（IL_01e4-0206，100 点要 ~50 分钟），实战等同不可逆；唯一解药是抗辐射药（antirad）。
    ///   ⇒ 会留下组织损伤且不会自行消退，属「伤」。Body::Heal 也清它（见下路径 B 的 IL 清单）。
    ///
    /// 【不写】常规数值与身体状态：Body::hunger / thirst / temperature / weightOffset / energy / happiness /
    ///   stamina / consciousness / dirtyness / wetness / badSleepAmount / caffeinated /
    ///   adrenaline / curAdrenaline / venomCurrent / venomTotal / venomFake / shock / barotrauma /
    ///   antidepressantHappiness / opiateHappiness / antibioticImmunityTime / brainGrowSickness /
    ///   lastStandTime / triedRollingLastStand / succesfullyRolledLastStand / bloodPressureChangeFromMedicine /
    ///   clawRegrowTime。逐条判「状态」而非「伤」的依据（全部 AsmScan 取证）：
    ///   · venomCurrent/venomTotal/venomFake：血液毒素，Body::HandleBody 里 MoveTowards 归零
    ///     （venomTotal 10.5s 清完 IL_047d-0497；venomCurrent 跟随 venomTotal IL_049e-04b3；venomFake 0.35/s
    ///     IL_04b8-04d4），moodle 中毒 1-4 级、解药抗毒血清 —— 会自己代谢掉的瞬时中毒，不是残留损伤。
    ///   · shock：全身瞬时反应，写它的是 BearTrap/CoilScript/CrystalElectric/Sawblade/TurretScript/爆炸/
    ///     Ragdoll/Disfigure 等 20+ 处（AsmScan fld 'Body::shock'），FixedUpdate IL_053e 只拿它做 <10 的
    ///     移动限制，没有「伤」的语义。
    ///   · barotrauma：深度气压读数，Body::HandlePeriodicChecks 在水下（sleeping 为假）每 tick +0.066
    ///     （IL_0c2a-0c5a），回到浅层 biomeDepth <= 1 自动归零（IL_0d0a-0d1d）；> 65 才牵连 hearingLoss/pain。
    ///     成因是环境，清 0 后原地立即回补，属状态而非可治愈的伤。
    ///   · brainGrowSickness：神经元快速再生症（Lang rnrs/rnrsdsc），Body::HandleBody 每帧 -deltaTime
    ///     （IL_005c-0073）—— 再生药物的倒计时副作用，自己会消。
    ///   · clawRegrowTime：角蛋白增强剂「加速再生」倒计时（Lang keratinbooster），Body::HandleVariableUpdates
    ///     每帧递减（IL_00b7-00ce），Body::get_clawGrowthRate 读它 —— buff 计时器。
    ///   · caffeinated / adrenaline / curAdrenaline / antibioticImmunityTime / bloodPressureChangeFromMedicine /
    ///     lastStandTime / triedRollingLastStand / succesfullyRolledLastStand：药物、肾上腺素、复活判定冷却等
    ///     纯状态量，与「伤」无关。
    ///
    /// 【文档一致性】Live/docs/MODULES.md:39 仍写「再写 20 个躯干字段」——docs 属别的批次冻结，本批不改；
    ///   以本注释为准：现在是 21 个，差异就是新增的 Body::radiationSickness。docs:149 的「默认路径不写
    ///   饥饿/口渴/体温/体重/精力/心情，也不 Destroy 药物组件」依然成立。
    /// 【不做】Body::Heal 的两个副作用也不做：不 Destroy 身上的 Painkillers / SleepingPills / Antidepressants
    ///   （Body::Heal IL_0243-026b），不调 CoUtils::CancelAll()（IL_0270-0275）—— 药效与持续效果保持原样。
    ///
    /// ── 路径 B：勾选「包括体重、饱食度等」 ──
    /// 直接 body.Heal(false)，与改动前的行为逐字段等价。Body::Heal IL（按 stfld 顺序）：
    ///   foreach limb { Limb::Heal(); if (dismembered &amp;&amp; !ignoreDismembered) Limb::Reattach(); }（IL_0014/0027），
    ///   brainHealth=100、bloodVolume=100、bloodOxygen=100、bloodPressure=120、heartRate=70、bloodVesselSize=1、
    ///   bloodViscosity=0、respiratoryRate=100、strokeAmount=0、hasPulmonaryEmbolism=false、fibrillationProgress=0、
    ///   hunger=100、thirst=100、septicShock=0、temperature=37、sicknessAmount=0、consciousness=100、stamina=100、
    ///   energy=100、happiness=0、weightOffset=0、radiationSickness=0、disfigured=false、eyeGone=false、
    ///   internalBleeding=0、hemothorax=0、traumaAmount=0、dirtyness=0、wetness=0、badSleepAmount=0、hearingLoss=0、
    ///   antidepressantHappiness=0、opiateHappiness=0、antibioticImmunityTime=0、brainGrowSickness=0、
    ///   triedRollingLastStand=false、succesfullyRolledLastStand=false、lastStandTime=-1000、adrenaline=0、
    ///   curAdrenaline=0、venomCurrent=0、venomTotal=0、shock=0、clawHealth=100、bloodPressureChangeFromMedicine=0、
    ///   caffeinated=0、clawRegrowTime=0、venomFake=0、barotrauma=0，随后 Destroy 身上的
    ///   Painkillers / SleepingPills / Antidepressants（IL_0243-026b）并 CoUtils::CancelAll()（IL_0270-0275）。
    ///
    /// 一次性：治愈成功后立刻 SetEnabled(false)（与 Live/Modules/Movement/Blink.cs:43 的自关闭写法一致）。
    /// </summary>
    public sealed class Immortal : ModuleBase
    {
        private readonly BoolSetting _everything;

        private bool _pending;
        private bool _noted;
        private int _failures;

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
                if (!_noted)
                {
                    _noted = true;
                    PlayerLog.Info("Immortal: 玩家身体尚未出现，进入游戏后立即治愈");
                }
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
                    HealInjuries(body);
                    PlayerLog.Info("Immortal: 仅写入伤势字段（含辐射病）；饥饿/口渴/体温/体重/精力/心情与药物组件未改动");
                }
            }
            catch (Exception e)
            {
                PlayerLog.Once("Immortal.Heal", e);
                // 失败时保留待命，下一帧重试；连续失败 5 次才放弃并自关闭。
                if (++_failures < 5) return;
            }

            _failures = 0;
            _pending = false;
            try { SetEnabled(false); }
            catch (Exception e) { PlayerLog.Once("Immortal.Disable", e); }
        }

        /// <summary>只治伤：单肢走游戏自己的 Limb::Heal，躯干只写伤势/生命体征字段（清单见类注释）。</summary>
        private static void HealInjuries(Body body)
        {
            Limb[] limbs = body.limbs;
            if (limbs != null)
            {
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

            body.brainHealth = 100f;
            body.bloodVolume = 100f;
            body.bloodOxygen = 100f;
            body.bloodPressure = 120f;
            body.heartRate = 70f;
            body.bloodVesselSize = 1f;
            body.bloodViscosity = 0f;
            body.respiratoryRate = 100f;
            body.strokeAmount = 0f;
            body.hasPulmonaryEmbolism = false;
            body.fibrillationProgress = 0f;
            body.septicShock = 0f;
            body.sicknessAmount = 0f;
            body.radiationSickness = 0f; // 辐射病：会持续扣脑/血/皮肤，自愈仅 0.033/s（见类注释）
            body.internalBleeding = 0f;
            body.hemothorax = 0f;
            body.traumaAmount = 0f;
            body.hearingLoss = 0f;
            body.clawHealth = 100f;
            body.disfigured = false;
            body.eyeGone = false;
        }
    }
}
