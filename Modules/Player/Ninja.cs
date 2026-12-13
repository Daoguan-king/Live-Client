using System;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 忍者（Ninja）：陷阱「看不见」玩家。默认关闭。
    /// AsmScan 复核（Assembly-CSharp.dll）出六个触发入口：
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
    /// 做法：Turret 在扫描之前把 didBeep 置真、beepTime 压到 -999 —— Update 于是走「已发现」分支（跳过视线扫描），
    /// 又够不到 0.5 秒开火线；Postfix 原样还原两个字段。钟乳石只拦「倒数开始」：counting 为假且射线第一命中是玩家时
    /// 整段跳过（连 lastVel 也不记），已经开始倒数的（别的东西触发的）不干预。其余四个在触发器入口判定
    /// 「这个碰撞体属于玩家」再吞掉。全部判定只对 PlayerCamera.main.body 生效，其它生物照旧 ——
    /// 同一帧里如果第一个被看到的是生物，Turret 照常开火、钟乳石照常砸生物。
    /// 例外（已核实，故意不做）：CeilingTurret 的 get_body IL_0000-000a 直接返回 PlayerCamera.main.body、
    /// OnWillRenderObject IL_0044-01a3 拿它做 Linecast 追踪并开火 —— 整段没有「是否玩家」的分支，
    /// 要静音它只能整段跳过（连瞄准/警示音一起停），故留作已知例外。
    /// 纯物理接触/触发，不做：DamagingCrate（落石/箱子砸中，OnCollisionEnter2D IL_0000-0010 先看 prevFrameSpeed
    /// 的模 &gt; 6 再按 type 分支扣血）、StalactiteDropper::OnCollisionEnter2D 的「物品高速砸中 → 50% 掉落」
    /// （IL_0061-00d7，那是物理触发不是检测玩家）、LaserDrone/Sawblade/SpikeStabber/FanTrap 的接触伤害、
    /// 辐射区走 Body 的辐射累加。
    /// </summary>
    public sealed class Ninja : ModuleBase
    {
        internal static bool Active;
        internal static bool Turrets = true;
        internal static bool Contact = true;
        internal static bool Droppers = true;

        private readonly BoolSetting _turrets = new BoolSetting("turrets", L.K("ninja_turrets"), true);
        private readonly BoolSetting _contact = new BoolSetting("contact", L.K("ninja_contact"), true);
        private readonly BoolSetting _droppers = new BoolSetting("droppers", L.K("ninja_droppers"), true);

        public Ninja()
        {
            Add(_turrets);
            Add(_contact);
            Add(_droppers);
        }

        public override string Name => "Ninja";

        public override string DisplayName => L.K("ninja");

        public override string Description => L.K("ninja_des");

        public override ModuleCategory Category => ModuleCategory.Player;

        public override void OnEnable()
        {
            Turrets = _turrets.Value;
            Contact = _contact.Value;
            Droppers = _droppers.Value;
            Active = true;
        }

        public override void OnUpdate()
        {
            Turrets = _turrets.Value;
            Contact = _contact.Value;
            Droppers = _droppers.Value;
        }

        public override void OnDisable()
        {
            Active = false;
        }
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

        [HarmonyPrefix]
        private static void Prefix(TurretScript __instance, out Saved __state)
        {
            __state = new Saved();
            if (!Ninja.Active) return;
            if (!Ninja.Turrets || __instance == null || BeepTime == null || __instance.didBeep) return;
            try
            {
                if (!SeesPlayer(__instance)) return;
                __state.Touched = true;
                __state.Beep = __instance.didBeep;
                __state.BeepTime = (float)BeepTime.GetValue(__instance);
                __instance.didBeep = true;
                BeepTime.SetValue(__instance, -999f);
            }
            catch (Exception e)
            {
                __state = new Saved();
                PlayerLog.Once("Ninja.TurretPrefix", e);
            }
        }

        [HarmonyPostfix]
        private static void Postfix(TurretScript __instance, Saved __state)
        {
            if (!__state.Touched || __instance == null) return;
            try
            {
                __instance.didBeep = __state.Beep;
                BeepTime.SetValue(__instance, __state.BeepTime);
            }
            catch (Exception e)
            {
                PlayerLog.Once("Ninja.TurretPostfix", e);
            }
        }

        /// <summary>复刻 TurretScript::Update IL_01cb-0341 的扫描顺序，返回「第一个会挨打的目标是不是玩家」。</summary>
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
}
