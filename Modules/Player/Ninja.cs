using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Live.Core;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 忍者（Ninja）：陷阱「看不见」玩家。默认关闭。
    /// AsmScan 复核（Assembly-CSharp.dll）出九个触发入口：
    ///   · TurretScript::Update —— IL_01cb-0203 先拿 PlayerCamera.main.body 的距离平方当门禁（&lt; 10000，即 100 单位）；
    ///     IL_0203-0260 从 barrel 沿 transform.right * localScale.x 做 200 单位的 RaycastAll（Ground/Body/Limb）；
    ///     IL_026d-0341 逐条命中：跳过自己 → 命中层 6（地形）就 break → Utils::GetBody → temperature &lt;= 32℃ 跳过
    ///     （顺带解锁 THERMALCAMOUFLAGE）→ 第一个「热」身体即目标，播 "turretsee"、说 "..!"、beepTime 起算，
    ///     0.5 秒后 TurretScript::Shoot。
    ///   · GunmineScript::OnWillRenderObject —— IL_0000-0040 从自身向上 1 单位 Raycast（Body/Limb）；
    ///     IL_00b4-0162 命中且 cooldown &lt;= 0 就 TurretScript::Shoot（之后 6 秒冷却）。
    ///   · MineScript::OnCollisionEnter2D —— IL_0000-0065：碰撞体挂着非运动学刚体、且玩家距离 &lt; 50 → pressed = true；
    ///     MineScript::Update IL_0000-0076 在 pressed 0.8 秒后 CreateExplosion。
    ///   · CoilScript::OnCollisionEnter2D —— IL_0000-0038：碰撞体上的 Body → Ragdoll()，Limb → Shock(limb)。
    ///   · BearTrap::OnTriggerEnter2D —— IL_000b-020b：Body → shock 20 + Ragdoll；Limb → shock 100、pain、
    ///     50% 断骨、夹住（constraints = 7）。
    ///   · StalactiteDropper::OnWillRenderObject —— 钟乳石 stalactite / 冰锥 icestalactite / 碎颅者 skullcrusher /
    ///     落盖菇 mushroomdropper 共用这一个脚本（WorldPlaceEntities 给这些预制体挂的就是它：GetComponent&lt;StalactiteDropper&gt;
    ///     + CheckSeating 监听 IL_1509-151e / IL_2d31-2d41）。IL_0000-0035 向下 40 单位 Raycast（Body/Limb）；
    ///     命中且 !counting → counting = true（IL_003b-004d）；IL_0071-00a1 在 counting 时 countTime -= dt，
    ///     归零且 !dropped → Drop() 把刚体放成动态（Drop IL_0000-0059）。Start IL_0018-0056 把 countTime 随机成 0–3 秒
    ///     （behaviour 2 再 ×0.2，即「先追着你的横向速度再砸」的那一种）。
    ///   · SoundCannon::Update —— IL_0038-00a5：checkTime/charging/spent/世界就绪之后取 PlayerCamera.main.body 的位置，
    ///     Distance &lt; maxDistance（IL_008c-009c）且 CanSeePos（LinecastAll 只打 Ground，IL_0000-005e）→ charging = true、
    ///     播 "sonarcharge"、PlayerCamera.WarnSoundCannon；chargeTime &gt; 5（IL_0197-01a2）→ spent = true，
    ///     loc.3 = PlayerCamera.main.body（IL_01b5-01bf），再看一次 CanSeePos → 一口气扣 hearingLoss / internalBleeding /
    ///     shock / brainHealth / globalMuteTime / consciousness / 全肢体 muscleHealth（IL_0204-0466）。
    ///     结算对象永远是玩家本体，没有别的生物分支 —— 所以对它「静音」就等于整台停摆。
    ///   · LaserDroneScript::FireShot（冷冻无人机）—— Update IL_0102-0118 把 shootTarget 设成 PlayerCamera.main.body 的
    ///     位置、IL_01b5-01d8 每 0.01–2.3 秒调一次 FireShot；FireShot IL_0014-005c 从 barrel 沿 barrel.up 做 64 单位
    ///     RaycastAll（Ground/Body/Limb），IL_008c-00a9 取 Random(0.85,1.15)，建筑扣 r*50、肢体扣 r*15；
    ///     IL_025b-02ec 对命中的 Body 加 pain/adrenaline、扣 skin/muscle、DamageWearables(0.015)、stamina +35、
    ///     **temperature −0.5**（「冷冻」就是这一行）。命中顺序：跳过自己 → 建筑（cantHit 为假就扣血并继续）
    ///     → 层 6 地形则停 → 第一个 Body/Limb 结算后停（IL_0160 / IL_01bf / IL_02f9 的跳转）。
    ///     伪装态（hidden，未 Open）不射击：Update IL_00c3 的 if (open) 为假就整段跳过开火逻辑，
    ///     IL_01f3-025c 只在 hidden 为假、transformTime ≤ 0、与玩家距离 &lt; 64、未过热时 Open()；
    ///     Open() IL_0009-00b5 清 hidden、bld 改名 laserdrone2/laserdronedsc2、body 转动态并给 +6 向上速度。
    ///     伪装态的伤害走另一条：OnCollisionEnter2D IL_0000-0094 —— !open + collision.transform == 玩家 +
    ///     relativeVelocity &gt; 8 + 自身 y 更高 → Body.Ragdoll()（目标写死 get_body() = PlayerCamera.main.body）。
    ///   · CeilingTurret::OnWillRenderObject —— IL_035b-0366 只有 timeSawMovement &gt; 0.7 才进开火段；
    ///     IL_036b-0408 再看 body.conscious（get_body IL_0000-000a 直接返回 PlayerCamera.main.body）→ 播 "rifleshot"、
    ///     new FireInfo{pos = lowerGun, dir = −lowerGun.up, ignoreTrans = 自身} → TurretScript::Shoot。
    ///     它同样没有「是否玩家」的分支，只打玩家，所以对它静音 = 完全静音。
    /// 做法：Turret 在扫描之前把 didBeep 置真、beepTime 压到 -999 —— Update 于是走「已发现」分支（跳过视线扫描），
    /// 又够不到 0.5 秒开火线；Postfix 原样还原两个字段。钟乳石只拦「倒数开始」：counting 为假且射线第一命中是玩家时
    /// 整段跳过（连 lastVel 也不记），已经开始倒数的（别的东西触发的）不干预。地雷/电圈/捕兽夹/枪雷在触发器入口判定
    /// 「这个碰撞体属于玩家」再吞掉。音波炮整段跳过 Update（它只结算玩家，等于整台停摆）；
    /// 冷冻无人机（`drone` 默认开）三条路径全拦：① 发现 —— Open() 只被 Update（玩家&lt;64）与
    ///     OnWillRenderObject（hidden 且玩家&lt;10）调用，没有其它开壳入口，忍者生效时整段吞掉，伪装态不现形、闭合态不开壳；
    ///     ② 射击 —— 复刻 FireShot 的命中顺序，第一个结算对象是玩家才跳过这一次射击（生物挡在前面时照常打生物）；
    ///     ③ 伪装成物资箱时的「砸头扑倒」。各路径记一次 [Player] Ninja drone：跳过/放行 诊断日志；
    /// 顶置炮塔每帧把 timeSawMovement 归零，本帧最多只能长到 dt，永远到不了 0.7 —— 不开火也不播枪声，
    /// 瞄准、警示灯、嗡鸣照旧。全部判定只对 PlayerCamera.main.body 生效，其它生物照旧 ——
    /// 同一帧里如果第一个被看到的是生物，Turret 照常开火、钟乳石照常砸生物、无人机照常打生物。
    /// 两个排查用开关：`diag`（默认关）在玩家 temperature/consciousness/肢体 skin/muscle/pain 变化时打一行上下文；
    /// `raycast`（默认开）拦「射线结算型」陷阱：SpikeStabberScript::CheckStab（向上 6 单位 RaycastAll → 直接写 Limb 血量）
    /// 与 FanTrap::OnWillRenderObject（两片扇叶 6.5 单位 RaycastAll → 写血量/断肢）；判据都是「射线里第一个 Limb 命中是玩家」。
    /// `follow`（默认开）跳过 LaserDroneScript::FixedUpdate 的追随推力并清零速度 —— 它不再贴上来顶人；
    /// 伪装/闭合态本来就不飞行（FixedUpdate 整体在 if (open) 内），这一路对 !open 放行、行为不变。
    /// OnEnable 会打一条 `Ninja 生效：turrets=… diag=…` 自检日志，确认配置是否真的读进来了。
    /// 纯物理接触/触发，不做：DamagingCrate（落石/箱子砸中，OnCollisionEnter2D IL_0000-0010 先看 prevFrameSpeed
    /// 的模 &gt; 6 再按 type 分支扣血）、StalactiteDropper::OnCollisionEnter2D 的「物品高速砸中 → 50% 掉落」
    /// （IL_0061-00d7，那是物理触发不是检测玩家）、Sawblade/SpikeStabber/FanTrap 的接触伤害、
    /// 辐射区走 Body 的辐射累加。
    /// </summary>
    public sealed class Ninja : ModuleBase
    {
        internal static bool Active;
        internal static bool Turrets = true;
        internal static bool Contact = true;
        internal static bool Droppers = true;
        internal static bool SoundCannons = true;
        internal static bool Drones = true;      // L30：与 _drone 默认值 true 对齐
        internal static bool Ceilings = true;
        internal static bool Diagnostic;
        internal static bool Follow = true;      // L30：与 _follow 默认值 true 对齐
        internal static bool RaycastDamage = true;

        private readonly BoolSetting _turrets = new BoolSetting("turrets", L.K("ninja_turrets"), true);
        private readonly BoolSetting _contact = new BoolSetting("contact", L.K("ninja_contact"), true);
        private readonly BoolSetting _droppers = new BoolSetting("droppers", L.K("ninja_droppers"), true);
        private readonly BoolSetting _soundCannon = new BoolSetting("soundcannon", L.K("ninja_soundcannon"), true);
        private readonly BoolSetting _drone = new BoolSetting("drone", L.K("ninja_drone"), true);
        private readonly BoolSetting _ceiling = new BoolSetting("ceiling", L.K("ninja_ceiling"), true);
        private readonly BoolSetting _diag = new BoolSetting("diag", L.K("ninja_diag"), false);
        private readonly BoolSetting _follow = new BoolSetting("follow", L.K("ninja_follow"), true);
        private readonly BoolSetting _raycast = new BoolSetting("raycast", L.K("ninja_raycast"), true);

        public Ninja()
        {
            Add(_turrets);
            Add(_contact);
            Add(_droppers);
            Add(_soundCannon);
            Add(_drone);
            Add(_ceiling);
            Add(_diag);
            Add(_follow);
            Add(_raycast);
        }

        public override string Name => "Ninja";

        public override string DisplayName => L.K("ninja");

        public override string Description => L.K("tooltip_ninja");

        public override ModuleCategory Category => ModuleCategory.Player;

        public override void OnEnable()
        {
            Turrets = _turrets.Value;
            Contact = _contact.Value;
            Droppers = _droppers.Value;
            SoundCannons = _soundCannon.Value;
            Drones = _drone.Value;
            Ceilings = _ceiling.Value;
            Diagnostic = _diag.Value;
            Follow = _follow.Value;
            RaycastDamage = _raycast.Value;
            Active = true;
            // 启动自检：开关到底读成什么，一条日志看清（排查「配置写了却没生效」的第一步）。
            PlayerLog.Info("Ninja 生效：turrets=" + B(Turrets) + " contact=" + B(Contact) + " droppers=" + B(Droppers)
                + " soundcannon=" + B(SoundCannons) + " drone=" + B(Drones) + " ceiling=" + B(Ceilings)
                + " diag=" + B(Diagnostic) + " follow=" + B(Follow)
                + " raycast=" + B(RaycastDamage));
            // M31：自检不只看开关——三处反射字段是否真的取到要单独报，取不到时给 Warn（不再假装生效）。
            bool turretReady = NinjaTurretPatch.Ready;
            bool dropperReady = NinjaDropperPatch.Ready;
            bool ceilingReady = NinjaCeilingPatch.Ready;
            PlayerLog.Info("Ninja 补丁健康：turret=" + (turretReady ? "ok" : "missing(beepTime)")
                + " dropper=" + (dropperReady ? "ok" : "missing(counting)")
                + " ceiling=" + (ceilingReady ? "ok" : "missing(timeSawMovement)"));
            if (!turretReady) PlayerLog.Warn("Ninja: TurretScript.beepTime 字段未找到，炮塔屏蔽失效（游戏字段可能改名）");
            if (!dropperReady) PlayerLog.Warn("Ninja: StalactiteDropper.counting 字段未找到，掉落式陷阱屏蔽失效（游戏字段可能改名）");
            if (!ceilingReady) PlayerLog.Warn("Ninja: CeilingTurret.timeSawMovement 字段未找到，顶置炮塔屏蔽失效（游戏字段可能改名）");
        }

        public override void OnUpdate()
        {
            Turrets = _turrets.Value;
            Contact = _contact.Value;
            Droppers = _droppers.Value;
            SoundCannons = _soundCannon.Value;
            Drones = _drone.Value;
            Ceilings = _ceiling.Value;
            Diagnostic = _diag.Value;
            Follow = _follow.Value;
            RaycastDamage = _raycast.Value;
            if (Diagnostic) NinjaDiagnostics.Sample();
            else NinjaDiagnostics.Reset();
        }

        public override void OnDisable()
        {
            Active = false;
        }

        private static string B(bool v) => v ? "1" : "0";
    }

    /// <summary>
    /// 「这个碰撞体/物体属于玩家吗」。判定语义与 Utils::GetBody(GameObject, out Body) 完全一致
    /// （IL_0000-0020：先试 Body，再试 Limb.body），只是不依赖游戏类的可见性。
    /// </summary>
    internal static class NinjaTargets
    {
        internal static Body PlayerBody => PlayerUtil.PlayerBody;

        internal static bool IsPlayer(Body body) => body != null && PlayerUtil.IsPlayer(body);

        internal static Body BodyOf(GameObject go)
        {
            if (go == null) return null;
            Body body;
            if (go.TryGetComponent(out body) && body != null) return body;
            Limb limb;
            if (go.TryGetComponent(out limb) && limb != null) return limb.body;
            return null;
        }

        internal static Body BodyOf(Collider2D col)
        {
            if (col == null) return null;
            Body body = BodyOf(col.gameObject);
            if (body != null) return body;
            Rigidbody2D rb = col.attachedRigidbody;
            return rb != null ? BodyOf(rb.gameObject) : null;
        }
    }

    /// <summary>炮塔视线：只在「第一个被看到的热身体就是玩家」时压制，被挡在生物后面/被地形挡住都不算。</summary>
    [HarmonyPatch(typeof(TurretScript), "Update")]
    internal static class NinjaTurretPatch
    {
        private struct Saved
        {
            public bool Touched;
            public bool Beep;
            public float BeepTime;
        }

        private static readonly FieldInfo BeepTime = AccessTools.Field(typeof(TurretScript), "beepTime");
        private static int _sightMask;

        /// <summary>M31：反射字段取到 = 补丁真能生效；OnEnable 自检据此输出。</summary>
        internal static bool Ready => BeepTime != null;

        [HarmonyPrefix]
        private static void Prefix(TurretScript __instance, out Saved __state)
        {
            __state = new Saved();
            if (!Ninja.Active) return;
            if (!Ninja.Turrets || __instance == null || BeepTime == null || __instance.didBeep) return;
            try
            {
                if (!SeesPlayer(__instance)) return;
                __state.Beep = __instance.didBeep;
                __state.BeepTime = (float)BeepTime.GetValue(__instance);
                __state.Touched = true;
                __instance.didBeep = true;
                BeepTime.SetValue(__instance, -999f);
            }
            catch (Exception e)
            {
                // 保留已经写下的 __state.Touched，让 Finalizer 负责还原部分写入的字段。
                PlayerLog.Once("Ninja.TurretPrefix", e);
            }
        }

        /// <summary>M32：还原放 Finalizer —— 原方法抛异常时 Harmony 也会跑 Finalizer，炮塔不会永久停在 didBeep=true。</summary>
        [HarmonyFinalizer]
        private static void Finalizer(TurretScript __instance, Saved __state)
        {
            if (!__state.Touched || __instance == null) return;
            try
            {
                __instance.didBeep = __state.Beep;
                if (BeepTime != null) BeepTime.SetValue(__instance, __state.BeepTime);
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.TurretFinalizer", e);
            }
        }

        /// <summary>
        /// 复刻 TurretScript::Update IL_01cb-0341 的扫描顺序，返回「第一个会挨打的目标是不是玩家」。
        /// SYNC-WITH IL: TurretScript::Update（门禁平方 10000、200 单位 RaycastAll、层 6 地形 break、首个热身体）。
        /// 注意：本版 UnityEngine.Physics2DModule 的 RaycastAll 没有 List/NonAlloc 重载（AsmScan 已核对，
        /// 只有 Raycast 单命中有 List），全量命中仍返回数组。
        /// </summary>
        private static bool SeesPlayer(TurretScript turret)
        {
            Body player = NinjaTargets.PlayerBody;
            if (player == null) return false;

            Transform tr = turret.transform;
            if (tr == null || player.transform == null) return false;
            if (((Vector2)tr.position - (Vector2)player.transform.position).sqrMagnitude >= 10000f) return false;

            if (_sightMask == 0) _sightMask = LayerMask.GetMask("Ground", "Body", "Limb");
            if (_sightMask == 0) return false;

            Transform barrel = turret.barrel != null ? turret.barrel : tr;
            Vector2 dir = tr.right * tr.localScale.x;
            RaycastHit2D[] hits = Physics2D.RaycastAll(barrel.position, dir, 200f, _sightMask);
            for (int i = 0; i < hits.Length; i++)
            {
                RaycastHit2D hit = hits[i];
                if (hit.transform == tr) continue;
                if (hit.collider == null) continue;
                if (hit.collider.gameObject.layer == 6) break;
                Body body = NinjaTargets.BodyOf(hit.transform.gameObject);
                if (body == null) continue;
                if (body.temperature <= 32f) continue;
                return body == player;
            }
            return false;
        }
    }

    /// <summary>枪雷：向上 1 单位的射线命中玩家才吞掉，命中生物时原样开火。</summary>
    [HarmonyPatch(typeof(GunmineScript), "OnWillRenderObject")]
    internal static class NinjaGunminePatch
    {
        private static int _beamMask;

        [HarmonyPrefix]
        private static bool Prefix(GunmineScript __instance)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Turrets || __instance == null) return true;
            try
            {
                if (_beamMask == 0) _beamMask = LayerMask.GetMask("Body", "Limb");
                if (_beamMask == 0) return true;
                Transform tr = __instance.transform;
                if (tr == null) return true;
                RaycastHit2D hit = Physics2D.Raycast(tr.position, tr.up, 1f, _beamMask);
                if (!hit || hit.collider == null) return true;
                return !NinjaTargets.IsPlayer(NinjaTargets.BodyOf(hit.collider.gameObject));
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.Gunmine", e);
                return true;
            }
        }
    }

    /// <summary>地雷：踩上来的是玩家就不压按钮，其它生物照常压爆。</summary>
    [HarmonyPatch(typeof(MineScript), "OnCollisionEnter2D")]
    internal static class NinjaMinePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Collision2D collision)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Contact) return true;
            try
            {
                if (collision == null) return true;
                return !NinjaTargets.IsPlayer(NinjaTargets.BodyOf(collision.collider));
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.Mine", e);
                return true;
            }
        }
    }

    /// <summary>电圈：碰到玩家肢体不放电，其它生物照常 Ragdoll/Shock。</summary>
    [HarmonyPatch(typeof(CoilScript), "OnCollisionEnter2D")]
    internal static class NinjaCoilPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Collision2D collision)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Contact) return true;
            try
            {
                if (collision == null) return true;
                return !NinjaTargets.IsPlayer(NinjaTargets.BodyOf(collision.collider));
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.Coil", e);
                return true;
            }
        }
    }

    /// <summary>捕兽夹：玩家踩上不夹，其它生物照常夹断。</summary>
    [HarmonyPatch(typeof(BearTrap), "OnTriggerEnter2D")]
    internal static class NinjaBearTrapPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Collider2D other)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Contact) return true;
            try
            {
                return !NinjaTargets.IsPlayer(NinjaTargets.BodyOf(other));
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.BearTrap", e);
                return true;
            }
        }
    }

    /// <summary>
    /// 掉落式陷阱（钟乳石/冰锥/碎颅者/落盖菇共用 StalactiteDropper）：向下 40 单位射线第一命中是玩家就不开始倒数。
    /// 已经在倒数的（别的东西触发）不干预 —— 那时射线可能刚好打到玩家，压住会让别人的陷阱永远不落。
    /// </summary>
    [HarmonyPatch(typeof(StalactiteDropper), "OnWillRenderObject")]
    internal static class NinjaDropperPatch
    {
        private static readonly FieldInfo Counting = AccessTools.Field(typeof(StalactiteDropper), "counting");
        private static int _dropMask;

        /// <summary>M31：反射字段取到 = 补丁真能生效；OnEnable 自检据此输出。</summary>
        internal static bool Ready => Counting != null;

        [HarmonyPrefix]
        private static bool Prefix(StalactiteDropper __instance)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Droppers || __instance == null || Counting == null) return true;
            try
            {
                if ((bool)Counting.GetValue(__instance)) return true;
                Transform tr = __instance.transform;
                if (tr == null) return true;
                if (_dropMask == 0) _dropMask = LayerMask.GetMask("Body", "Limb");
                if (_dropMask == 0) return true;
                RaycastHit2D hit = Physics2D.Raycast(tr.position, Vector2.down, 40f, _dropMask);
                if (!hit || hit.collider == null) return true;
                return !NinjaTargets.IsPlayer(NinjaTargets.BodyOf(hit.collider.gameObject));
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.Dropper", e);
                return true;
            }
        }
    }

    /// <summary>
    /// 音波炮：整段跳过 Update。它的结算对象永远是 PlayerCamera.main.body（IL_01b5-01bf），没有别的生物分支，
    /// 所以「对玩家静音」就等于整台停摆 —— 不蓄力、不播 "sonarcharge"、不 WarnSoundCannon、不扣任何数值。
    /// </summary>
    [HarmonyPatch(typeof(SoundCannon), "Update")]
    internal static class NinjaSoundCannonPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            if (!Ninja.Active) return true;
            return !Ninja.SoundCannons;
        }
    }

    /// <summary>
    /// 冷冻无人机·开火态：复刻 LaserDroneScript::FireShot 的命中顺序，第一个结算对象是玩家才跳过这一次射击。
    /// 生物挡在枪口前时第一个命中是生物 → 照常开火（玩家在它背后反而安全）；建筑与地形照原样处理。
    /// 伪装（hidden）时它根本不进开火分支（Update IL_00c3 先判 if (open)，为假就走伪装/开壳逻辑），
    /// 所以这里的判据与伪装无关；伪装态另有 NinjaDroneContactPatch 兜底。
    /// 一次性诊断日志：[Player] Ninja drone：跳过/放行 reason=...（含 hidden/open），方便实机确认。
    /// </summary>
    [HarmonyPatch(typeof(LaserDroneScript), "FireShot")]
    internal static class NinjaDronePatch
    {
        private static int _beamMask;
        private static bool _loggedSkip;
        private static bool _loggedPass;

        /// <summary>最近一次「跳过/放行」的时间与原因，给 NinjaDiagnostics 报上下文用（不是日志，每次都更新）。</summary>
        internal static double LastSkipTime;
        internal static double LastPassTime;
        internal static string LastPassReason = "";

        [HarmonyPrefix]
        private static bool Prefix(LaserDroneScript __instance)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Drones || __instance == null || __instance.barrel == null) return true;
            try
            {
                Body player = NinjaTargets.PlayerBody;
                if (player == null) return true;
                if (_beamMask == 0) _beamMask = LayerMask.GetMask("Ground", "Body", "Limb");
                if (_beamMask == 0) return true;
                Transform tr = __instance.transform;
                // SYNC-WITH IL: LaserDroneScript::FireShot IL_0014-02ec（64 单位 RaycastAll、建筑 continue、层 6 break、首个身体结算）
                RaycastHit2D[] hits = Physics2D.RaycastAll(__instance.barrel.position, __instance.barrel.up, 64f, _beamMask);
                for (int i = 0; i < hits.Length; i++)
                {
                    RaycastHit2D hit = hits[i];
                    if (hit.transform == tr) continue;
                    if (hit.collider == null) continue;
                    BuildingEntity build;
                    if (hit.collider.TryGetComponent(out build) && build != null && !build.cantHit) continue;
                    if (hit.collider.gameObject.layer == 6) break;
                    Body body = NinjaTargets.BodyOf(hit.collider.gameObject);
                    if (body == null) continue;
                    if (body != player)
                    {
                        LogPass(__instance, "第一个命中是生物(" + body.name + ")");
                        return true;
                    }
                    LogSkip(__instance, "第一个命中是玩家");
                    return false;
                }
                LogPass(__instance, "64 单位射线内没有身体");
                return true;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.Drone", e);
                return true;
            }
        }

        private static void LogSkip(LaserDroneScript drone, string reason)
        {
            LastSkipTime = Time.realtimeSinceStartup;
            if (_loggedSkip) return;
            _loggedSkip = true;
            PlayerLog.Info("Ninja drone：跳过（reason=" + reason + "，hidden=" + drone.hidden + "，open=" + drone.open + "）");
        }

        private static void LogPass(LaserDroneScript drone, string reason)
        {
            LastPassTime = Time.realtimeSinceStartup;
            LastPassReason = reason;
            if (_loggedPass) return;
            _loggedPass = true;
            PlayerLog.Info("Ninja drone：放行（reason=" + reason + "，hidden=" + drone.hidden + "，open=" + drone.open + "）");
        }
    }

    /// <summary>
    /// 冷冻无人机·伪装态：它会伪装成物资箱（hidden），不射击；砸到玩家头上时直接 Body.Ragdoll()
    /// （OnCollisionEnter2D IL_0000-0094：!open + collision.transform == 玩家 + relativeVelocity &gt; 8 + 自身 y 更高，
    /// 目标写死是 get_body() = PlayerCamera.main.body，没有别的生物分支）。这条用同一个开关拦，其它生物本来就不受影响。
    /// </summary>
    [HarmonyPatch(typeof(LaserDroneScript), "OnCollisionEnter2D")]
    internal static class NinjaDroneContactPatch
    {
        private static bool _logged;

        internal static double LastSkipTime;

        [HarmonyPrefix]
        private static bool Prefix(LaserDroneScript __instance, Collision2D collision)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Drones || __instance == null || __instance.open) return true;
            try
            {
                if (collision == null) return true;
                if (!NinjaTargets.IsPlayer(NinjaTargets.BodyOf(collision.collider))) return true;
                LastSkipTime = Time.realtimeSinceStartup;
                if (!_logged)
                {
                    _logged = true;
                    PlayerLog.Info("Ninja drone：跳过（reason=伪装态扑倒，hidden=" + __instance.hidden + "，open=" + __instance.open + "）");
                }
                return false;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.DroneContact", e);
                return true;
            }
        }
    }


    /// <summary>
    /// 冷冻无人机·发现：Open() 只被两处调用，且都只以玩家为触发源 ——
    /// Update 的 !open 分支（玩家 &lt; 64 单位）与 OnWillRenderObject 的 hidden 分支（玩家 &lt; 10 单位）。
    /// 没有任何「被攻击 / 其它生物」的开壳入口（AsmScan calls 复核：Open 的 caller 只有这两处）。
    /// 所以忍者生效时直接吞掉 Open()：伪装态永远不现形、闭合态永远不开壳，等于「发现不了玩家」。
    /// 已经开壳的（启用忍者前就 open）不受影响 —— 它的射击 / 扑倒 / 追随另有三条补丁拦，随后自然 Close。
    /// </summary>
    [HarmonyPatch(typeof(LaserDroneScript), "Open")]
    internal static class NinjaDroneOpenPatch
    {
        private static bool _logged;

        internal static double LastSkipTime;

        [HarmonyPrefix]
        private static bool Prefix(LaserDroneScript __instance)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Drones || __instance == null) return true;
            LastSkipTime = Time.realtimeSinceStartup;
            if (!_logged)
            {
                _logged = true;
                PlayerLog.Info("Ninja drone：跳过（reason=开壳发现，hidden=" + __instance.hidden + "，open=" + __instance.open + "）");
            }
            return false;
        }
    }

    /// <summary>
    /// 冷冻无人机·追随：FixedUpdate 整个方法体都包在 `if (open)` 里（IL_0000-0006 `brfalse IL_014e`），
    /// 伪装/闭合态本来就不飞行 —— 所以这里对 !open 直接放行，行为与游戏完全一致。
    /// open 时它的推力是 IL_00c7-0149：`rb.velocity += dir*75*fixedDeltaTime`、末尾 `velocity *= 0.98`；
    /// 跳过整段后它不再朝玩家加速，同时把速度清零让它真的「悬停在原地」（否则没有阻尼会带着旧速度继续飘/落）。
    /// 只动 FixedUpdate 的位移，不碰 Update 的开壳/瞄准/开火（开火另有 NinjaDronePatch 拦截）。
    /// </summary>
    [HarmonyPatch(typeof(LaserDroneScript), "FixedUpdate")]
    internal static class NinjaDroneFollowPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(LaserDroneScript __instance)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Follow || __instance == null) return true;
            try
            {
                if (!__instance.open) return true;
                Rigidbody2D rb = __instance.GetComponent<Rigidbody2D>();
                if (rb != null)
                {
                    rb.velocity = Vector2.zero;
                    rb.angularVelocity = 0f;
                }
                return false;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.Follow", e);
                return true;
            }
        }
    }

    /// <summary>
    /// 顶置炮塔：每帧把 timeSawMovement 归零。开火判据是「timeSawMovement &gt; 0.7」（IL_035b-0366），
    /// 归零后本帧最多只能长到 dt，永远进不了开火段 —— 连 "rifleshot" 都不会播；
    /// 瞄准（desiredAngle/gunAngle）、警示灯与 audio 音量/音调照旧，视觉上看不出被停用。
    /// </summary>
    [HarmonyPatch(typeof(CeilingTurret), "OnWillRenderObject")]
    internal static class NinjaCeilingPatch
    {
        private static readonly FieldInfo SawMovement = AccessTools.Field(typeof(CeilingTurret), "timeSawMovement");

        /// <summary>M31：反射字段取到 = 补丁真能生效；OnEnable 自检据此输出。</summary>
        internal static bool Ready => SawMovement != null;

        [HarmonyPrefix]
        private static bool Prefix(CeilingTurret __instance)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Ceilings || __instance == null || SawMovement == null) return true;
            try
            {
                SawMovement.SetValue(__instance, 0f);
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.Ceiling", e);
            }
            return true;
        }
    }


    /// <summary>
    /// 尖刺（射线结算）：SpikeStabberScript::CheckStab 从自身向上 RaycastAll 6 单位（无 mask，IL_0000-0025），
    /// 遍历全部命中：跳过自己、只认带 Limb 的命中（IL_003c-0061），每一项 50% 概率（IL_0066-007a）后结算 ——
    /// skinHealth -= Random(50,80)/armor*damageMult（IL_00b1-00d8，实机那两行 -14.4 就是它）、muscleHealth、
    /// bleed、pain、shock=70*dmg、adrenaline=100、DamageWearables、BreakBone、爆头则 consciousness=0（IL_01e2-01ee）、
    /// 致命肢体则 internalBleeding（IL_026d-0299）、Scream + Shaker.Shake(50)（IL_02ac-02bb）。
    /// 循环里没有 break，所以一次会打多条肢体 —— 判据按「第一个肢体命中是不是玩家」：是就整段跳过。
    /// </summary>
    [HarmonyPatch(typeof(SpikeStabberScript), "CheckStab")]
    internal static class NinjaSpikeStabPatch
    {
        private static bool _logged;

        [HarmonyPrefix]
        private static bool Prefix(SpikeStabberScript __instance)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.RaycastDamage || __instance == null) return true;
            try
            {
                Body player = NinjaTargets.PlayerBody;
                if (player == null) return true;
                Transform tr = __instance.transform;
                RaycastHit2D[] hits = Physics2D.RaycastAll(tr.position, tr.up, 6f);
                for (int i = 0; i < hits.Length; i++)
                {
                    RaycastHit2D hit = hits[i];
                    if (hit.transform == tr) continue;
                    if (hit.transform == null) continue;
                    Limb limb;
                    if (!hit.transform.gameObject.TryGetComponent(out limb) || limb == null) continue;
                    if (limb.body != player) return true;
                    if (!_logged)
                    {
                        _logged = true;
                        PlayerLog.Info("Ninja raycast：跳过（reason=尖刺 CheckStab 第一个命中肢体是玩家，limb=" + limb.fullName + "）");
                    }
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.SpikeStab", e);
                return true;
            }
        }
    }

    /// <summary>
    /// 风扇（射线结算）：FanTrap::OnWillRenderObject 每片扇叶从风扇中心沿「扇叶 right * localScale.x」
    /// 做 6.5 单位 RaycastAll（Ground|Item|Body|Limb，IL_0194-021f），逐条命中里先打建筑、再打 Limb：
    /// skinHealth -= 9*spinSpeed、muscle -= 7.5*spinSpeed、bleed += 4*spinSpeed、pain += 7*spinSpeed（IL_05ea-064d），
    /// spinSpeed &gt; 4.15 还会 Dismember/BreakBone（IL_0678-0699）。判据同尖刺：某片扇叶射线的第一个 Limb 命中是玩家就整段跳过。
    /// </summary>
    [HarmonyPatch(typeof(FanTrap), "OnWillRenderObject")]
    internal static class NinjaFanPatch
    {
        private static int _fanMask;
        private static bool _logged;

        [HarmonyPrefix]
        private static bool Prefix(FanTrap __instance)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.RaycastDamage || __instance == null) return true;
            try
            {
                Body player = NinjaTargets.PlayerBody;
                if (player == null) return true;
                if (_fanMask == 0) _fanMask = LayerMask.GetMask("Ground", "Item", "Body", "Limb");
                if (_fanMask == 0) return true;
                Vector2 origin = __instance.transform.position;
                if (!BladeHitsPlayer(__instance.fan1, origin, player) && !BladeHitsPlayer(__instance.fan2, origin, player))
                    return true;
                if (!_logged)
                {
                    _logged = true;
                    PlayerLog.Info("Ninja raycast：跳过（reason=风扇扇叶第一个命中肢体是玩家）");
                }
                return false;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.Fan", e);
                return true;
            }
        }

        private static bool BladeHitsPlayer(SpriteRenderer blade, Vector2 origin, Body player)
        {
            if (blade == null) return false;
            Transform bt = blade.transform;
            Vector2 dir = bt.right * bt.localScale.x;
            if (dir == Vector2.zero) dir = Vector2.right;
            RaycastHit2D[] hits = Physics2D.RaycastAll(origin, dir, 6.5f, _fanMask);
            for (int i = 0; i < hits.Length; i++)
            {
                RaycastHit2D hit = hits[i];
                if (hit.collider == null) continue;
                BuildingEntity build;
                if (hit.collider.TryGetComponent(out build) && build != null) continue;
                Limb limb;
                if (!hit.transform.gameObject.TryGetComponent(out limb) || limb == null) continue;
                return limb.body == player;
            }
            return false;
        }
    }

    /// <summary>
    /// 尖刺·接触：OnTriggerEnter2D 在碰到非运动学刚体且未激活时调 Stab()（动画+音效+改描述），
    /// 随后若带 Body 就 Body.Ragdoll()、带 Item 就 SetCondition(0)（IL_0000-004d）。按「接触式陷阱」开关拦玩家。
    /// </summary>
    [HarmonyPatch(typeof(SpikeStabberScript), "OnTriggerEnter2D")]
    internal static class NinjaSpikeContactPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Collider2D collision)
        {
            if (!Ninja.Active) return true;
            if (!Ninja.Contact) return true;
            try
            {
                return !NinjaTargets.IsPlayer(NinjaTargets.BodyOf(collision));
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.SpikeContact", e);
                return true;
            }
        }
    }

    /// <summary>
    /// 忍者诊断（设置里叫「忍者诊断」，默认关）：玩家 Limb/Body 的关键字段一有变化就打一行上下文，
    /// 用来回答「到底是谁扣的、扣了什么」。采样点在 Ninja.OnUpdate（模块启用时每帧），不额外挂 Harmony。
    /// 每行包含：字段名、前后值、40 单位内所有 LaserDroneScript 的 open/hidden/血量、冷雾数量，
    /// 以及我方两条无人机补丁最近一次跳过/放行的时间与原因 —— 一眼能分清「是被拦的还是别的东西」。
    /// </summary>
    internal static class NinjaDiagnostics
    {
        private const float TempEps = 0.02f;
        private const float ConsEps = 0.5f;
        private const float HealthEps = 0.05f;
        private const float PainEps = 5f;
        private const float NearbyRange = 40f;

        private static Body _body;
        private static float _temp;
        private static float _cons;
        private static float[] _skin;
        private static float[] _muscle;
        private static float[] _pain;
        private static double _nextLog;
        private static double _nextTrapRefresh;
        private static bool _announced;

        internal static void Reset()
        {
            _body = null;
            _skin = null;
            _muscle = null;
            _pain = null;
        }

        internal static void Sample()
        {
            if (!_announced)
            {
                _announced = true;
                PlayerLog.Info("Ninja 诊断已开启：每帧采样 temperature/consciousness/每肢体 skinHealth/muscleHealth/pain，有变化才打行");
            }
            Body body = NinjaTargets.PlayerBody;
            if (body == null)
            {
                Reset();
                return;
            }
            Limb[] limbs = body.limbs;
            if (limbs == null || limbs.Length == 0) return;
            if (body != _body || _skin == null || _skin.Length != limbs.Length)
            {
                _body = body;
                int n = limbs.Length;
                _skin = new float[n];
                _muscle = new float[n];
                _pain = new float[n];
                for (int i = 0; i < n; i++)
                {
                    Limb l = limbs[i];
                    if (l == null) continue;
                    _skin[i] = l.skinHealth;
                    _muscle[i] = l.muscleHealth;
                    _pain[i] = l.pain;
                }
                _temp = body.temperature;
                _cons = body.consciousness;
                return;
            }
            for (int i = 0; i < limbs.Length; i++)
            {
                Limb l = limbs[i];
                if (l == null) continue;
                if (l.skinHealth < _skin[i] - HealthEps) Report("limb" + i + ".skinHealth", _skin[i], l.skinHealth, body);
                if (l.muscleHealth < _muscle[i] - HealthEps) Report("limb" + i + ".muscleHealth", _muscle[i], l.muscleHealth, body);
                if (l.pain > _pain[i] + PainEps) Report("limb" + i + ".pain", _pain[i], l.pain, body);
                _skin[i] = l.skinHealth;
                _muscle[i] = l.muscleHealth;
                _pain[i] = l.pain;
            }
            if (body.temperature < _temp - TempEps) Report("temperature", _temp, body.temperature, body);
            if (body.consciousness < _cons - ConsEps) Report("consciousness", _cons, body.consciousness, body);
            _temp = body.temperature;
            _cons = body.consciousness;
        }

        private static void Report(string field, float before, float after, Body body)
        {
            double now = Time.realtimeSinceStartup;
            if (now < _nextLog) return;
            _nextLog = now + 0.25;
            try
            {
                PlayerLog.Info("Ninja 诊断：" + field + " " + F(before) + " → " + F(after) + "（Δ" + F(after - before) + "）；" + Context(body, now));
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.Diag", e);
            }
        }

        private static string F(float v) => v.ToString("F2", CultureInfo.InvariantCulture);

        private static string Context(Body body, double now)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("40 单位内：");
            Vector2 pos = body.transform.position;
            LaserDroneScript[] drones = UnityEngine.Object.FindObjectsOfType<LaserDroneScript>();
            int total = 0;
            int shown = 0;
            for (int i = 0; i < drones.Length; i++)
            {
                LaserDroneScript d = drones[i];
                if (d == null) continue;
                float dist = Vector2.Distance(pos, d.transform.position);
                if (dist > NearbyRange) continue;
                total++;
                if (shown >= 3) continue;
                if (shown > 0) sb.Append("；");
                sb.Append("无人机 d=").Append(F(dist)).Append(" open=").Append(d.open).Append(" hidden=").Append(d.hidden);
                shown++;
            }
            if (total == 0) sb.Append("没有 LaserDroneScript");
            else if (total > shown) sb.Append("…共 ").Append(total).Append(" 台");
            int puffs = 0;
            ColdPuffScript[] cold = UnityEngine.Object.FindObjectsOfType<ColdPuffScript>();
            for (int i = 0; i < cold.Length; i++)
            {
                ColdPuffScript c = cold[i];
                if (c == null) continue;
                if (Vector2.Distance(pos, c.transform.position) <= NearbyRange) puffs++;
            }
            if (puffs > 0) sb.Append("；冷雾 ").Append(puffs).Append(" 个");
            try
            {
                if (now >= _nextTrapRefresh)
                {
                    _nextTrapRefresh = now + 0.5;
                    EntityCache.RefreshTraps();
                }
                List<Entity> traps = EntityCache.Traps;
                int trapTotal = 0;
                int trapShown = 0;
                StringBuilder trapText = new StringBuilder();
                for (int i = 0; i < traps.Count; i++)
                {
                    Entity e = traps[i];
                    if (e.Transform == null) continue;
                    float dist = Vector2.Distance(pos, e.Transform.position);
                    if (dist > NearbyRange) continue;
                    trapTotal++;
                    if (trapShown >= 5) continue;
                    if (trapShown > 0) trapText.Append("；");
                    trapText.Append(e.Label).Append("(d=").Append(F(dist)).Append(",").Append(CompNames(e.Building)).Append(")");
                    trapShown++;
                }
                sb.Append("；陷阱：");
                if (trapTotal == 0) sb.Append("无");
                else
                {
                    sb.Append(trapText);
                    if (trapTotal > trapShown) sb.Append("…共 ").Append(trapTotal).Append(" 个");
                }
            }
            catch (Exception)
            {
                sb.Append("；陷阱：读取失败");
            }
            sb.Append("；补丁：");
            if (!Ninja.Active || !Ninja.Drones)
            {
                sb.Append("无人机开关已关");
            }
            else
            {
                sb.Append("FireShot 跳过 ").Append(Age(now, NinjaDronePatch.LastSkipTime));
                sb.Append("，放行 ").Append(Age(now, NinjaDronePatch.LastPassTime));
                if (!string.IsNullOrEmpty(NinjaDronePatch.LastPassReason)) sb.Append("（").Append(NinjaDronePatch.LastPassReason).Append("）");
                sb.Append("，接触跳过 ").Append(Age(now, NinjaDroneContactPatch.LastSkipTime));
                sb.Append("，开壳跳过 ").Append(Age(now, NinjaDroneOpenPatch.LastSkipTime));
            }
            return sb.ToString();
        }

        private static string CompNames(BuildingEntity bld)
        {
            if (bld == null) return "?";
            Component[] comps = bld.GetComponents<Component>();
            StringBuilder sb = new StringBuilder();
            int n = 0;
            for (int i = 0; i < comps.Length; i++)
            {
                Component c = comps[i];
                if (c == null) continue;
                string type = c.GetType().Name;
                if (type == "Transform" || type == "SpriteRenderer" || type == "Rigidbody2D") continue;
                if (n > 0) sb.Append("/");
                sb.Append(type);
                if (++n >= 3) break;
            }
            return n == 0 ? "BuildingEntity" : sb.ToString();
        }

        private static string Age(double now, double t)
        {
            if (t <= 0d) return "无记录";
            return F((float)(now - t)) + "s 前";
        }
    }
}
