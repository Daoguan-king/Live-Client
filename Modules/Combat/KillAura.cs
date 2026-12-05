using System;
using System.Collections.Generic;
using HarmonyLib;
using Live.Core;
using Live.Modules.Render;
using Live.Patches;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 杀戮光环：自动瞄准并攻击实体（敌对 / 幸存者 / 商人 / 动物 / 全部），默认关闭。
    ///
    /// 选靶复用 Aim 的实体层，不另写扫描：
    ///   · Body 实体的候选表 = EntityCache.Bodies   （BodySnapshot.Refresh：FindObjectsOfType&lt;Body&gt;，已剔除玩家）；
    ///   · 非 Body 实体（守卫 / 蜘蛛 / 显现体 / 生物）= EntityCache.Hostiles（HostileSnapshot.Refresh）。
    ///   两张表与 Esp / Radar / Aim 是同一张 0.5s 快照，本模块只取样，节流由 SnapshotScheduler 负责。
    ///   瞄准点计算与 AimTargets 同一套公式（生物 = 位置 + up*1.1；非 Body = 射线层内 collider 的
    ///   bounds.center / ClosestPoint；Ground 层视线），放在 CombatUtil 里与 AutoBreak 共用 —— 原因见
    ///   CombatUtil 的类注释（AimTargets 的 ShotCollider/AimPoint/LineBlocked 是 private，PickPoint 又把
    ///   Aim 自己的 Range/Fov/HostileOnly 写死且不返回目标身份，无法按本模块的类型筛选与忽略尸体过滤）。
    ///
    /// 攻击入口就是玩家自己的武器（CombatUtil.TryAttack）：
    ///   · 枪 → GunScript::Fire(false)。门禁照抄 GunScript::Update IL_0041-0057（膛内实弹、枪机已闭、保险关闭），
    ///     方向由本模块的 TurretScript::Shoot prefix 改写到瞄点（ignoreBody 由 Fire IL_01f4-01f9 置真）；
    ///   · 近战 → Body::UseItemInHand()，游戏自己的 ItemInfo.useAction → Body::Attack（方向来自 targetLookPos）。
    ///
    /// 与自瞄共存：本模块不碰 Aim 的任何字段，也不改玩家的瞄准状态；方向改写只在「本模块自己调 Fire 的
    /// 那段同步调用」里生效（CombatUtil.Source.KillAura 的 pending），玩家手动开的枪 pending 为空、
    /// 本模块的补丁原样放行，方向仍归 Aim；即使 Aim 的 prefix 先写了一次，本补丁排在它之后
    /// （Priority.Last）且只认自己的 pending，所以同一发子弹只有一个最终改写者，不会互相覆盖。
    /// </summary>
    public sealed class KillAura : ModuleBase
    {
        /// <summary>功能总开关：补丁内第一行判定。</summary>
        internal static bool Active;

        internal static float Range = 20f;
        internal static bool IgnoreCorpses = true;
        internal static bool Turn = true;

        // 与 EnumSetting 的下标一一对应（0 敌对 / 1 幸存者 / 2 商人 / 3 动物 / 4 全部）。
        private const int KindHostile = 0;
        private const int KindSurvivor = 1;
        private const int KindTrader = 2;
        private const int KindAnimal = 3;
        private const int KindAll = 4;

        private readonly SliderSetting _range;
        private readonly SliderSetting _interval;
        private readonly EnumSetting _targets;
        private readonly BoolSetting _corpses;
        private readonly BoolSetting _turn;

        private float _nextAttempt;

        public KillAura()
        {
            _range = Add(new SliderSetting("range", L.T("范围 (m)", "Range (m)"), 20.0, 3.0, 40.0, 1));
            _interval = Add(new SliderSetting("interval", L.T("攻击间隔", "Attack interval"), 0.2, 0.05, 2.0, 2, " s"));
            _targets = Add(new EnumSetting("targets", L.T("目标类型", "Target type"), new[]
            {
                L.T("敌对", "Hostiles"),
                L.T("幸存者", "Survivors"),
                L.T("商人", "Traders"),
                L.T("动物", "Animals"),
                L.T("全部", "All")
            }, 0));
            _corpses = Add(new BoolSetting("ignoreCorpses", L.T("忽略尸体", "Ignore corpses"), true));
            _turn = Add(new BoolSetting("turn", L.T("转向目标", "Turn to target"), true));
        }

        public override string Name => "KillAura";

        public override string DisplayName => L.T("杀戮光环", "Kill Aura");

        public override string Description => L.T(
            "自动瞄准并攻击范围内的实体，目标类型可选敌对 / 幸存者 / 商人 / 动物 / 全部。" +
            "候选来自与自瞄、ESP 共用的实体快照（Body 生物层 + 非 Body 敌对层），不额外扫描；" +
            "攻击用玩家手里的枪（改写这一枪的方向）或近战武器（游戏自己的挥击路径），带攻击间隔。" +
            "「忽略尸体」关闭后会连昏迷/倒地但仍存活的生物一起打；「转向目标」关掉后只对枪械生效，" +
            "近战因缺少挥击方向不会出手。与自瞄同开时，本模块只改写自己发起的那一枪，玩家手动射击仍由自瞄处理。",
            "Automatically aims at and attacks entities in range; target type can be hostiles, survivors, traders, animals " +
            "or all. Candidates come from the entity snapshots shared with Aim and ESP (Body layer plus the non-Body hostile " +
            "layer) with no extra scanning. Attacks use your own gun (this shot's direction is redirected) or melee weapon " +
            "(the game's own swing path), throttled by the attack interval. Turning 'Ignore corpses' off also targets " +
            "unconscious but living bodies; turning 'Turn to target' off only works for guns, melee cannot swing without a " +
            "direction. With Aim enabled, only shots this module initiates are redirected; manual shots stay with Aim.");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable()
        {
            Active = true;
            _nextAttempt = 0f;
            Sync();
            // 引用计数共享快照：Bodies / Hostiles 才有内容；关闭时 Release 归零即清空。
            EntityCache.Acquire();
        }

        public override void OnDisable()
        {
            Active = false;
            EntityCache.Release();
        }

        public override void OnUpdate()
        {
            Sync();
            if (GameInputBlocker.Blocked) return;

            try
            {
                if (Time.time < _nextAttempt) return;
                _nextAttempt = Time.time + (float)_interval.Value;

                PlayerCamera cam = PlayerCamera.main;
                Body body = cam == null ? null : cam.body;
                if (body == null) return;
                if (CombatUtil.AttackedThisFrame) return;       // 本帧 AutoBreak 已出手，不叠第二枪

                Item held = body.GetItem(body.handSlot);
                if (held == null) return;

                EntityCache.Ensure();                            // 0.5s 节流在 SnapshotScheduler 内

                Vector2 from = (Vector2)body.transform.position + Vector2.up * CombatUtil.HeightOffset;
                Vector2 point;
                if (!TryPick(body, from, out point)) return;

                // 近战够不着就不空挥（枪的距离由滑条管）。reach 取保守 2.2m，MeleeRange 开时跟随其倍率。
                if (held.GetComponent<GunScript>() == null)
                {
                    float reach = CombatUtil.MeleeReach;
                    if ((point - from).sqrMagnitude > reach * reach) return;
                }

                if (!CombatUtil.TryAttack(body, held, point, Turn, CombatUtil.Source.KillAura)) return;
                CombatUtil.MarkAttack();
            }
            catch (Exception e)
            {
                CombatLog.Once("KillAura.OnUpdate", e);
            }
        }

        private void Sync()
        {
            Range = _range.ValueF;
            IgnoreCorpses = _corpses.Value;
            Turn = _turn.Value;
        }

        /// <summary>Body 层 + 非 Body 敌对层里挑最近的一个可命中目标；没有返回 false。</summary>
        private bool TryPick(Body player, Vector2 from, out Vector2 point)
        {
            point = default(Vector2);
            float bestSqr = Range * Range;
            bool found = false;
            int mode = _targets.Index;

            List<Entity> bodies = EntityCache.Bodies;
            for (int i = 0; i < bodies.Count; i++)
            {
                Body b = bodies[i].Body;
                if (!BodyAllowed(b, player, mode)) continue;

                // 生物瞄胸口（与 AimTargets 的 HeightOffset 同一规则），四肢在 Limb/Body 层，射线打得到。
                Vector2 p = (Vector2)b.transform.position + Vector2.up * CombatUtil.HeightOffset;
                // 杀戮光环用枪开火，视线判据必须与子弹一致（四层 mask），不能沿用近战那条只挡地形的视线。
                if (!CombatUtil.BetterShot(from, p, b.transform, true, ref bestSqr)) continue;

                point = p;
                found = true;
            }

            List<Entity> hostiles = EntityCache.Hostiles;
            for (int i = 0; i < hostiles.Count; i++)
            {
                Entity h = hostiles[i];
                if (!HostileAllowed(h, mode)) continue;

                Transform t = h.Transform;
                Collider2D col = h.Collider;
                if (col == null) col = t.GetComponent<Collider2D>();
                if (col == null) col = t.GetComponentInChildren<Collider2D>();
                if (col == null || !col.enabled) continue;          // GuardScript::Die IL_0015-001c 死后只关 collider

                Vector2 p;
                if (!CombatUtil.TryAimPoint(col, from, out p)) continue;   // 不在射线层的 collider 打不中，跳过
                if (!CombatUtil.BetterShot(from, p, t, true, ref bestSqr)) continue;

                point = p;
                found = true;
            }

            return found;
        }

        private static bool ModeAllows(int kind, int mode)
        {
            return mode == KindAll || mode == kind;
        }

        /// <summary>
        /// Body 的取舍：玩家自己不算；健康判定用游戏自己的属性 ——
        ///   Body::get_alive IL_0000-000d = brainHealth &gt; 0（脑死亡 = 尸体）；
        ///   Body::get_conscious IL_0001-0016 = alive &amp;&amp; consciousness &gt; 30（昏迷/倒地）。
        /// 「忽略尸体」开时只打清醒的；关时仍要求 brainHealth &gt; 0（真尸体打不出伤害）。
        /// </summary>
        private static bool BodyAllowed(Body b, Body player, int mode)
        {
            if (b == null || b == player) return false;
            if (b.transform == player.transform) return false;
            if (IgnoreCorpses)
            {
                if (!b.conscious) return false;
            }
            else if (!b.alive) return false;
            return ModeAllows(KindOf(b), mode);
        }

        /// <summary>非 Body 实体：血量宿主是 BuildingEntity::health，health ≤ 0 的（尸体/残骸）不选。</summary>
        private static bool HostileAllowed(Entity h, int mode)
        {
            Transform t = h.Transform;
            if (t == null) return false;
            if (h.Building != null && h.Building.health <= 0f) return false;
            return ModeAllows(KindOf(t, h.Building), mode);
        }

        /// <summary>
        /// 身份细分按挂载的组件判（与 EntityNames.BodyLabel 同一套依据，不按名字）：
        ///   商人 = TraderScript；敌对 = GuardScript / SpiderHandler（/ CrystalEnemy，仅非 Body 层有）；
        ///   动物 = BuildingEntity::animal（TurretScript::Shoot IL_0222-023a 用它选 animalDamage，
        ///          BuildingEntity::CheckDamage IL_00c6-00dd 只在 animal 为真时发 AnimalDeath）。
        /// 敌对 AI 优先于 animal 标记：蜘蛛/shadecrawler 这类也带 animal 标记，但它们首先是敌对。
        /// </summary>
        private static int KindOf(Body b)
        {
            if (b.GetComponent<TraderScript>() != null) return KindTrader;
            if (b.GetComponent<GuardScript>() != null || b.GetComponent<SpiderHandler>() != null) return KindHostile;
            BuildingEntity bld = b.GetComponent<BuildingEntity>();
            if (bld != null && bld.animal) return KindAnimal;
            return KindSurvivor;
        }

        private static int KindOf(Transform t, BuildingEntity bld)
        {
            if (t.GetComponent<TraderScript>() != null) return KindTrader;
            if (t.GetComponent<GuardScript>() != null
                || t.GetComponent<SpiderHandler>() != null
                || t.GetComponent<CrystalEnemy>() != null) return KindHostile;
            if (bld != null && bld.animal) return KindAnimal;
            return KindSurvivor;
        }
    }

    /// <summary>
    /// 弹道改写：只改「KillAura 自己发起的那一枪」。排在 Aim 的 Shoot prefix（默认 Normal 优先级）之后执行，
    /// 所以两模块同开时这一枪的最终方向仍由这里决定；玩家手动开的枪 pending 为空，本补丁一行不动。
    /// </summary>
    [HarmonyPatch(typeof(TurretScript), "Shoot")]
    [HarmonyPriority(Priority.Last)]
    internal static class KillAuraShootPatch
    {
        [HarmonyPrefix]
        private static void Prefix(FireInfo info)
        {
            if (!KillAura.Active) return;
            if (info == null || !info.ignoreBody) return;      // ignoreBody=true 只出现在非自杀枪的 GunScript::Fire（IL_01f4-01f9）

            Vector2 point;
            if (!CombatUtil.TryPending(CombatUtil.Source.KillAura, out point)) return;

            try
            {
                Vector2 dir = point - info.pos;
                if (dir.sqrMagnitude <= 0.0001f) return;
                info.dir = dir.normalized;
            }
            catch (Exception e)
            {
                CombatLog.Once("KillAura.Shoot", e);
            }
        }
    }
}
