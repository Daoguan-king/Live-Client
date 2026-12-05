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
    /// 自动破坏：自动对准并打掉角色周围的可破坏地面物件（陷阱、尖刺/尖刺藤、铅灌丛、物资箱这类
    /// BuildingEntity 装饰物），默认关闭。
    ///
    /// 目标来源（优先共享快照，只有共享层覆盖不到的那一类才自带一次 1s 节流的补充扫描）：
    ///   ① EntityCache.Traps       ← 危险装置层（尖刺/碎颅者/炮塔/地雷/锯片…，判据 TrapRules/HazardScan）；
    ///   ② EntityCache.Containers  ← 容器层（物资箱、球舱…），取物体上的 BuildingEntity；
    ///   ③ 补充扫描 FindObjectsOfType&lt;BuildingEntity&gt;（1s 一次，不是每帧）—— 尖刺藤/地菱树/铅灌丛这类
    ///      「既不是危险装置、也不是容器/物品」的 BuildingEntity 装饰物不在任何共享层里，EntityCache 的
    ///      分层判据（TrapRules.IsTrap / ContainerSnapshot / ItemSnapshot）都不收它们，而边界不允许改
    ///      EntityCache 加层，所以只能在本模块内补一次节流扫描。共享层先出结果，补充扫描只是兜底。
    ///   ④ EntityCache.Items 与 Bodies 有意不用：Item 没有血量字段（AsmScan members Item：condition /
    ///      decayMultiplier…，「打坏」是 condition 归零，不是世界可破坏物）；Body 是生物，归 KillAura。
    ///
    /// 「可破坏」判据全部读组件字段，不按名字清单（证据见各分支注释）：
    ///   BuildingEntity::health &gt; 0、!indestructible、!cantHit、!animal，且物体上没有被激活的 Body。
    ///
    /// 出手：复用玩家当前的枪 / 近战（CombatUtil.TryAttack）。枪走 GunScript::Fire(false)，方向由本模块的
    /// TurretScript::Shoot prefix 改写到瞄点；近战走 Body::UseItemInHand()（游戏自己的 ItemInfo.useAction →
    /// Body::Attack），挥击方向来自 Body::targetLookPos，所以先把目标写进去。带冷却（攻击间隔）。
    /// </summary>
    public sealed class AutoBreak : ModuleBase
    {
        /// <summary>功能总开关：补丁内第一行判定。</summary>
        internal static bool Active;

        internal static float Range = 6f;
        internal static bool VisibleOnly = true;
        internal static bool Turn = true;

        /// <summary>补充扫描的节拍（共享快照覆盖不到的可破坏装饰物）。1s，不是每帧。</summary>
        private const float ExtraScanInterval = 1.0f;

        private const int ModeAll = 0;
        private const int ModeHazards = 1;
        private const int ModeContainers = 2;

        private readonly List<BuildingEntity> _extra = new List<BuildingEntity>();

        private readonly SliderSetting _range;
        private readonly SliderSetting _interval;
        private readonly EnumSetting _targets;
        private readonly BoolSetting _visible;
        private readonly BoolSetting _turn;

        private float _nextAttempt;
        private float _nextExtraScan;

        public AutoBreak()
        {
            _range = Add(new SliderSetting("range", L.T("范围 (m)", "Range (m)"), 6.0, 1.0, 15.0, 1));
            _interval = Add(new SliderSetting("interval", L.T("攻击间隔", "Attack interval"), 0.25, 0.05, 2.0, 2, " s"));
            _targets = Add(new EnumSetting("targets", L.T("目标类型", "Target type"), new[]
            {
                L.T("全部可破坏物", "All breakables"),
                L.T("仅危险装置", "Hazards only"),
                L.T("仅容器", "Containers only")
            }, 0));
            _visible = Add(new BoolSetting("visibleOnly", L.T("只打视线内的", "Line of sight only"), true));
            _turn = Add(new BoolSetting("turn", L.T("转向目标", "Turn to target"), true));
        }

        public override string Name => "AutoBreak";

        public override string DisplayName => L.T("自动破坏", "Auto Break");

        public override string Description => L.T(
            "自动对准并攻击范围内的可破坏地面物件（陷阱、尖刺藤/地菱树、铅灌丛、物资箱等）：" +
            "「可破坏」按 BuildingEntity 的 health / indestructible / cantHit / animal 字段判定，不按名字清单。" +
            "目标优先取共享快照（危险装置层 + 容器层），共享层没有的可破坏装饰物由 1s 一次的补充扫描补齐；" +
            "枪用手里的枪开火并改写弹道方向，近战用手里的近战武器挥击（需要「转向目标」）。" +
            "「只打视线内的」按 Ground 层视线判定，关闭后可打被墙挡住的目标。",
            "Automatically aims at and attacks breakable ground props in range (traps, spike plants, lead bushes, crates...): " +
            "breakability is read from BuildingEntity health / indestructible / cantHit / animal, never from a name list. " +
            "Candidates come from the shared hazard and container snapshots first; breakable props no snapshot carries are " +
            "picked up by a 1-second supplementary scan. Guns fire your own gun with the shot direction redirected, melee " +
            "weapons swing via the game's own attack path (requires 'Turn to target'). 'Line of sight only' uses a Ground-layer " +
            "line check; turn it off to hit targets behind walls.");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable()
        {
            Active = true;
            _nextAttempt = 0f;
            _nextExtraScan = 0f;
            _extra.Clear();
            Sync();
            // 引用计数共享快照：危险装置/容器/物品/生物层才有内容（SnapshotScheduler 归零即清空）。
            EntityCache.Acquire();
        }

        public override void OnDisable()
        {
            Active = false;
            _extra.Clear();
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
                if (CombatUtil.AttackedThisFrame) return;       // 本帧 KillAura 已出手，不叠第二枪

                Item held = body.GetItem(body.handSlot);
                if (held == null) return;

                EntityCache.Ensure();                            // 0.5s 节流在 SnapshotScheduler 内

                if (_targets.Index == ModeAll && Time.time >= _nextExtraScan)
                {
                    _nextExtraScan = Time.time + ExtraScanInterval;
                    RefreshExtra();
                }

                Vector2 from = (Vector2)body.transform.position + Vector2.up * CombatUtil.HeightOffset;
                Vector2 point;
                if (!TryPick(from, out point)) return;

                // 近战够不着就不空挥（枪没有这条限制，距离由滑条管）。reach 取保守 2.2m，MeleeRange 开时跟随其倍率。
                if (held.GetComponent<GunScript>() == null)
                {
                    float reach = CombatUtil.MeleeReach;
                    if ((point - from).sqrMagnitude > reach * reach) return;
                }

                if (!CombatUtil.TryAttack(body, held, point, Turn, CombatUtil.Source.AutoBreak)) return;
                CombatUtil.MarkAttack();
            }
            catch (Exception e)
            {
                CombatLog.Once("AutoBreak.OnUpdate", e);
            }
        }

        private void Sync()
        {
            Range = _range.ValueF;
            VisibleOnly = _visible.Value;
            Turn = _turn.Value;
        }

        /// <summary>候选 = 共享危险装置层 → 共享容器层 → 补充扫描（仅「全部可破坏物」模式）。取最近的一个。</summary>
        private bool TryPick(Vector2 from, out Vector2 point)
        {
            point = default(Vector2);
            float bestSqr = Range * Range;
            bool found = false;
            int mode = _targets.Index;

            if (mode != ModeContainers)
            {
                List<Entity> traps = EntityCache.Traps;
                for (int i = 0; i < traps.Count; i++)
                {
                    Entity e = traps[i];
                    BuildingEntity bld = e.Building;
                    if (!Breakable(bld)) continue;

                    Collider2D col = e.Collider != null ? e.Collider : bld.GetComponent<Collider2D>();
                    Vector2 p;
                    if (!CombatUtil.TryAimPoint(col, from, out p)) continue;
                    if (!CombatUtil.Better(from, p, e.Transform, VisibleOnly, ref bestSqr)) continue;

                    point = p;
                    found = true;
                }
            }

            if (mode != ModeHazards)
            {
                List<Entity> containers = EntityCache.Containers;
                for (int i = 0; i < containers.Count; i++)
                {
                    Entity e = containers[i];
                    Transform t = e.Transform;
                    if (t == null) continue;

                    BuildingEntity bld = BuildingOf(t);
                    if (!Breakable(bld)) continue;

                    Collider2D col = bld.GetComponent<Collider2D>();
                    if (col == null) col = t.GetComponent<Collider2D>();
                    if (col == null) col = t.GetComponentInChildren<Collider2D>();

                    Vector2 p;
                    if (!CombatUtil.TryAimPoint(col, from, out p)) continue;
                    if (!CombatUtil.Better(from, p, t, VisibleOnly, ref bestSqr)) continue;

                    point = p;
                    found = true;
                }
            }

            if (mode == ModeAll)
            {
                for (int i = 0; i < _extra.Count; i++)
                {
                    BuildingEntity bld = _extra[i];
                    if (!Breakable(bld)) continue;

                    Collider2D col = bld.GetComponent<Collider2D>();
                    if (col == null) col = bld.GetComponentInChildren<Collider2D>();

                    Vector2 p;
                    if (!CombatUtil.TryAimPoint(col, from, out p)) continue;
                    if (!CombatUtil.Better(from, p, bld.transform, VisibleOnly, ref bestSqr)) continue;

                    point = p;
                    found = true;
                }
            }

            return found;
        }

        /// <summary>
        /// 补充扫描（1s 一次）：共享快照不收的可破坏装饰物（尖刺藤/地菱树/铅灌丛这类纯装饰 BuildingEntity）。
        /// 与危险装置/容器层可能重叠的实例不单独去重：同一物体被考虑两次时第二次因距离相等被 Better 拒掉。
        /// </summary>
        private void RefreshExtra()
        {
            _extra.Clear();
            BuildingEntity[] all = UnityEngine.Object.FindObjectsOfType<BuildingEntity>();
            for (int i = 0; i < all.Length; i++)
            {
                BuildingEntity bld = all[i];
                if (!Breakable(bld)) continue;
                if (bld.GetComponent<Collider2D>() == null && bld.GetComponentInChildren<Collider2D>() == null) continue;
                _extra.Add(bld);
            }
        }

        /// <summary>容器层条目上的血量宿主：自身 → 父链 → 子链。</summary>
        private static BuildingEntity BuildingOf(Transform t)
        {
            if (t == null) return null;
            BuildingEntity bld = t.GetComponent<BuildingEntity>();
            if (bld != null) return bld;
            bld = t.GetComponentInParent<BuildingEntity>();
            if (bld != null) return bld;
            return t.GetComponentInChildren<BuildingEntity>();
        }

        /// <summary>
        /// 「可破坏」判据（全部读字段，不按名字）：
        ///   · indestructible —— BuildingEntity::CheckDamage IL_0022-0030：为真时直接 health=0 后 return，
        ///     不播破坏粒子、不掉落，等于打不动；
        ///   · cantHit —— TurretScript::Shoot IL_020e 命中后先读它，为真直接跳过扣血；
        ///   · health &gt; 0 —— CheckDamage IL_0006 以 _health &lt; 0.5 判死，已销毁的实例不再当目标；
        ///   · animal —— Shoot IL_0222-023a 对 animal 取 animalDamage，这类是生物（血量宿主相同），归 KillAura；
        ///   · 身上有激活的 Body 的也是生物（BodySnapshot 已把玩家剔除，这里挡 NPC）。
        /// </summary>
        private static bool Breakable(BuildingEntity bld)
        {
            if (bld == null) return false;
            if (bld.indestructible) return false;
            if (bld.cantHit) return false;
            if (bld.animal) return false;
            if (bld.health <= 0f) return false;

            Body body = bld.GetComponent<Body>();
            if (body != null && body.isActiveAndEnabled) return false;
            return true;
        }
    }

    /// <summary>
    /// 弹道改写：只改「AutoBreak 自己发起的那一枪」。排在 Aim 的 Shoot prefix（默认 Normal 优先级）之后执行，
    /// 所以两模块同开时这一枪的最终方向仍由这里决定；玩家手动开的枪 pending 为空，本补丁一行不动。
    /// </summary>
    [HarmonyPatch(typeof(TurretScript), "Shoot")]
    [HarmonyPriority(Priority.Last)]
    internal static class AutoBreakShootPatch
    {
        [HarmonyPrefix]
        private static void Prefix(FireInfo info)
        {
            if (!AutoBreak.Active) return;
            if (info == null || !info.ignoreBody) return;      // ignoreBody=true 只出现在非自杀枪的 GunScript::Fire（IL_01f4-01f9）

            Vector2 point;
            if (!CombatUtil.TryPending(CombatUtil.Source.AutoBreak, out point)) return;

            try
            {
                Vector2 dir = point - info.pos;
                if (dir.sqrMagnitude <= 0.0001f) return;
                info.dir = dir.normalized;
            }
            catch (Exception e)
            {
                CombatLog.Once("AutoBreak.Shoot", e);
            }
        }
    }
}
