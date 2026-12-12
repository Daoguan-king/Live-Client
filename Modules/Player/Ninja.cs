using System;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 忍者（Ninja）：陷阱「看不见」玩家。默认关闭。
    /// AsmScan 复核（Assembly-CSharp.dll）出五个触发入口：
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
    /// 做法：Turret 在扫描之前把 didBeep 置真、beepTime 压到 -999 —— Update 于是走「已发现」分支（跳过视线扫描），
    /// 又够不到 0.5 秒开火线；Postfix 原样还原两个字段。其余四个在触发器入口判定「这个碰撞体属于玩家」再吞掉。
    /// 全部判定只对 PlayerCamera.main.body 生效，其它生物照旧 —— 同一帧里如果第一个被看到的是生物，Turret 照常开火。
    /// 例外（已核实，故意不做）：CeilingTurret 的 get_body IL_0000-000a 直接返回 PlayerCamera.main.body、
    /// OnWillRenderObject IL_0044-01a3 拿它做 Linecast 追踪并开火 —— 整段没有「是否玩家」的分支，
    /// 要静音它只能整段跳过（连瞄准/警示音一起停），故留作已知例外；
    /// LaserDrone/Sawblade/SpikeStabber/FanTrap 是物理接触伤害，辐射区走 Body 的辐射累加 —— 都不是「检测玩家」。
    /// </summary>
    public sealed class Ninja : ModuleBase
    {
        internal static bool Active;
        internal static bool Turrets = true;
        internal static bool Contact = true;

        private readonly BoolSetting _turrets = new BoolSetting("turrets", L.K("ninja_turrets"), true);
        private readonly BoolSetting _contact = new BoolSetting("contact", L.K("ninja_contact"), true);

        public Ninja()
        {
            Add(_turrets);
            Add(_contact);
        }

        public override string Name => "Ninja";

        public override string DisplayName => L.K("ninja");

        public override string Description => L.K("ninja_des");

        public override ModuleCategory Category => ModuleCategory.Player;

        public override void OnEnable()
        {
            Turrets = _turrets.Value;
            Contact = _contact.Value;
            Active = true;
        }

        public override void OnUpdate()
        {
            Turrets = _turrets.Value;
            Contact = _contact.Value;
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
}
