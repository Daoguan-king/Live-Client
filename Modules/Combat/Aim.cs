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
    /// 自瞄（AIM.md §4 rank1）。
    ///
    /// 证据（AIM.md §4.1 / §9）：FireInfo::dir 全程序集只有 1 个 READ 点，即 TurretScript::Shoot 本身
    /// （IL_0001 ldfld FireInfo::pos / IL_0007 ldfld FireInfo::dir → IL_003c Physics2D::RaycastAll）；
    /// GunScript::Fire 在 newobj FireInfo 之后立刻调用 Shoot（IL_021d），中间没有任何其它写 dir 的代码。
    /// 因此 prefix 改写 info.dir 是最后一手，不动视觉、不动朝向。
    ///
    /// 只对玩家开的枪生效（门禁 v2，见 AimFireGunPatch）：
    ///   ① FireInfo::ignoreBody 在 GunScript::Fire IL_01f4-01f9 恒为 (suicide == false)；
    ///   ② Shoot 必须发生在 GunScript::Fire 的调用栈里（_firing != null）。GunScript::Fire 的调用点只有两个
    ///      （AsmScan calls GunScript::Fire TOTAL=2）：GunScript::Update IL_005b（玩家扣扳机，triggerPressed
    ///      由输入置位）与 SelfHarmer/&lt;GunSuicide&gt;d__8（自杀枪，suicide=true 被 ① 挡掉）。
    ///      炮塔 / 天花板炮塔 / 枪雷 / 守卫走的是另外四个 Shoot 调用点（AsmScan calls TurretScript::Shoot
    ///      TOTAL=5：TurretScript::Update、CeilingTurret::OnWillRenderObject、GunmineScript::OnWillRenderObject、
    ///      GuardScript::Fire），它们的 Shoot 不在 GunScript::Fire 的调用栈里，因此不可能通过 ②。
    ///
    /// 旧版第二道门禁是「枪口 info.pos 距玩家 limbs[1] &lt;= 3m」的几何猜测，已删除。它错在两处：
    ///   · info.pos 不是手心，是 GunScript.barrel.transform.position（IL_017c-01a1：suicide 为假时取 barrel）；
    ///   · barrel 是枪械预制体的子物体，自身长度 pistol 0.958m / rifle 1.932m / shotgun 3.207m
    ///     （UnityPy 读 resources.assets 的 Transform m_LocalPosition：3524/3444/4703），
    ///     3m 的预算被枪身长度吃光 —— 这就是「只有手枪能自瞄」的来源。现在每类枪首次开火会打一条
    ///     含「枪口→limbs[1]」实测距离的门禁取证日志（NoteMuzzle），可对照确认。
    ///
    /// 目标枚举没有游戏自带注册表（AIM.md §4.2），FindObjectsOfType&lt;Body&gt; 走 0.5s 缓存，
    /// 照 Modules/Render/EntityCache.cs 的范式：绝不每帧扫描。
    /// 「不是 Body 的敌人」（守卫 / shadecrawler / 显现体 CrystalEnemy）读 EntityCache.Hostiles，
    /// 「不是 Body 的装置」（尖刺 / 碎颅者 / 炮塔 / 地雷…）读 EntityCache.Traps —— 两张表都与 Esp 共用
    /// 同一张 0.5s 快照，判据见 EntityCache.RefreshHostiles / RefreshTraps 的 AsmScan + 预制体证据链。
    ///
    /// FOV 的轴 = info.dir，即玩家这一枪当前的真实朝向（源 Body::targetLookPos →
    /// Body::HandleVisuals 转手持物 → GunScript::Fire 取 transform.right，AIM.md §3）；
    /// fov >= 180 时不限角度。
    /// </summary>
    public sealed class Aim : ModuleBase
    {
        /// <summary>功能总开关：补丁内第一行判定。</summary>
        internal static bool Active;

        internal static float Range = 20f;
        internal static float Fov = 30f;

        /// <summary>0 = 最近，1 = 最靠近准星。</summary>
        internal static int Priority;

        /// <summary>true = 仅守卫 / tag "Scientist"（AIM.md §4.2 的可用敌我判据）。</summary>
        internal static bool HostileOnly = true;

        /// <summary>
        /// 瞄准陷阱（默认开）：候选来自 EntityCache.Traps 整层 —— 炮塔 / 天花板炮塔 / 激光无人机 / 枪雷 /
        /// 地雷 / 捕兽夹 / 风扇 / 尖刺 / 锯片 / 碎颅者（StalactiteDropper）等，判据见 EntityCache.RefreshTraps。
        /// 旧实现只收 TurretScript/CeilingTurret/LaserDroneScript/GunmineScript 四个类型，且默认关，
        /// 这正是「自瞄瞄不到陷阱」的两个直接原因。
        /// </summary>
        internal static bool AimTraps;

        private readonly SliderSetting _range;
        private readonly SliderSetting _fov;
        private readonly EnumSetting _priority;
        private readonly EnumSetting _targets;
        private readonly BoolSetting _traps;

        public Aim()
        {
            _range = Add(new SliderSetting("range", L.T("距离上限 (m)", "Max range (m)"), 20.0, 1.0, 40.0, 1));
            _fov = Add(new SliderSetting("fov", L.T("视野角度 (°)", "Aim cone (°)"), 30.0, 1.0, 180.0, 0));
            _priority = Add(new EnumSetting("priority", L.T("选靶优先级", "Target priority"), new[]
            {
                L.T("最近", "Nearest"),
                L.T("最靠近准星", "Closest to crosshair")
            }, 0));
            _targets = Add(new EnumSetting("targets", L.T("目标筛选", "Target filter"), new[]
            {
                L.T("仅敌对", "Hostiles only"),
                L.T("所有非本人生物", "All other bodies")
            }, 0));
            // key 从 "traps" 改成 "aimTraps"：旧配置里残留的 traps=0（老默认值）会把新默认值盖掉，
            // 正是「用户以为自瞄坏了」的来源。换 key 让新默认值对已存在的配置文件也生效（一次性重置）。
            _traps = Add(new BoolSetting("aimTraps", L.T("瞄准陷阱", "Aim at traps"), true));
        }

        public override string Name => "Aim";

        public override string DisplayName => L.T("自瞄", "Aim Assist");

        public override string Description => L.T(
            "玩家开火瞬间把弹丸方向改向视野锥内最近/最贴近准星的敌人（含不是 Body 的守卫与「显现体」这类生物）。门禁：ignoreBody 为真且这一枪来自玩家自己的 GunScript::Fire，炮塔/地雷/守卫的射击不受影响。「瞄准陷阱」默认开，候选是整层危险装置（尖刺、碎颅者、炮塔、地雷、锯片…），只挑射线打得到的 collider。",
            "Redirects the player's own shots to the best target inside the cone (guards and non-Body creatures such as Manifestations included). Gated on ignoreBody plus the shot being fired from the player's own GunScript::Fire, so turrets, mines and guards' own shots are untouched. 'Aim at traps' is on by default and covers the whole hazard layer (spikes, skull crushers, turrets, mines, sawblades…), restricted to colliders the shot ray can actually hit.");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable()
        {
            Sync();
            Invalidate();
            LoggedOnce.Clear();
            _firing = null;
            EntityCache.Acquire();     // 非 Body 敌对层（守卫/生物）只在缓存有引用计数时刷新
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            _firing = null;
            EntityCache.Release();
            _bodies = Empty;
            LoggedOnce.Clear();
            _nextScan = float.NegativeInfinity;
        }

        public override void OnUpdate() => Sync();

        private void Sync()
        {
            Range = _range.ValueF;
            Fov = _fov.ValueF;
            Priority = _priority.Index;
            HostileOnly = _targets.Index == 0;
            AimTraps = _traps.Value;
        }

        // ── 门禁 v2：玩家这一枪的来源 ────────────────────────────────────
        /// <summary>
        /// 当前正在执行的 GunScript::Fire 所属的枪械（null = 不在玩家开枪的调用栈里）。
        /// 由 AimFireGunPatch 的 prefix 登记、finalizer 清除，只在 TurretScript::Shoot 的 prefix 里读。
        /// </summary>
        private static GunScript _firing;

        internal static bool IsPlayerShot => _firing != null;

        internal static void EnterGun(GunScript gun) => _firing = gun;

        internal static void ExitGun() => _firing = null;

        // ── 目标快照（0.5s，EntityCache 范式）────────────────────────────
        private const float ScanInterval = 0.5f;

        /// <summary>瞄准点相对 Body 根节点的抬高量：瞄胸口而不是脚底（AIM.md §4.3）。</summary>
        internal const float HeightOffset = 1.1f;

        /// <summary>
        /// 旧版门禁的 3m 预算。现在不再用于拦截（门禁 v2 用调用栈判来源），只用于 NoteMuzzle 的取证对比：
        /// 枪口到 limbs[1] 超过这个距离的枪，旧版一定会把它自己开的枪拒掉。
        /// </summary>
        internal const float LegacyMuzzleRange = 3f;

        private static readonly Body[] Empty = new Body[0];

        private static Body[] _bodies = Empty;
        private static float _nextScan = float.NegativeInfinity;

        /// <summary>让下一次 PickPoint 重新扫描（开关切换 / 击杀后由 0.5s 自愈兜底）。</summary>
        internal static void Invalidate()
        {
            _nextScan = float.NegativeInfinity;
            EntityCache.Invalidate();
        }

        private static Body[] Snapshot()
        {
            float now = Time.unscaledTime;
            if (now < _nextScan) return _bodies;
            _nextScan = now + ScanInterval;
            try { _bodies = UnityEngine.Object.FindObjectsOfType<Body>(); }
            catch (Exception e)
            {
                CombatLog.Once("Aim.Scan", e);
                _bodies = Empty;
            }
            return _bodies;
        }

        /// <summary>
        /// TurretScript::Shoot（全程序集唯一的 FireInfo::dir 消费点）的射线层：
        /// IL_0011 ldc.i4.4 + newarr + "Ground"/"Body"/"Limb"/"Descriptor" + LayerMask::GetMask，
        /// 然后 Physics2D::RaycastAll(pos, dir, 200, mask)。命中后靠 collider.TryGetComponent&lt;BuildingEntity&gt;() 扣血
        /// （IL_0202 / IL_023c）。所以「瞄得准」= 瞄点必须落在这些层上的 collider 里，否则子弹穿过去。
        /// 层号（UnityPy 读 globalgamemanagers 的 TagManager）：Ground=6、Item=7、Limb=8、Body=9、Descriptor=10。
        /// 注意 Item(7) 不在 mask 里 —— 手里/地上的枪械本身打不中。
        /// </summary>
        private static int _shootMask = -1;

        private static int ShootMask
        {
            get
            {
                if (_shootMask < 0) _shootMask = LayerMask.GetMask(new[] { "Ground", "Body", "Limb", "Descriptor" });
                return _shootMask;
            }
        }

        private static bool InShootMask(int layer)
        {
            return (ShootMask & (1 << layer)) != 0;
        }

        /// <summary>
        /// 只认射线打得到的 collider：装置自己的 collider 不在 Ground/Body/Limb/Descriptor 时，
        /// 先沿父链、再沿子链找同一装置上可命中的那个（天花板炮塔/枪雷的碰撞体常挂在子物体上）。
        /// 都找不到返回 null —— 这种装置瞄得再准也打不中，调用方跳过并计数。
        /// </summary>
        private static Collider2D ShotCollider(Collider2D col)
        {
            if (col == null) return null;
            if (InShootMask(col.gameObject.layer)) return col;

            Collider2D[] candidates = col.GetComponentsInParent<Collider2D>(true);
            for (int i = 0; i < candidates.Length; i++)
            {
                Collider2D c = candidates[i];
                if (c != null && c.enabled && InShootMask(c.gameObject.layer)) return c;
            }

            candidates = col.GetComponentsInChildren<Collider2D>(true);
            for (int i = 0; i < candidates.Length; i++)
            {
                Collider2D c = candidates[i];
                if (c != null && c.enabled && InShootMask(c.gameObject.layer)) return c;
            }
            return null;
        }

        /// <summary>
        /// 瞄点 + 命中点校正：默认瞄 collider.bounds.center；当中心点不在 collider 形状内
        /// （凹多边形 collider / 多段碰撞体，bounds 是 AABB，中心可能落在形状外）时，
        /// 射线瞄中心必然打空，改用 Collider2D::ClosestPoint(枪口) —— collider 上离枪口最近的点。
        /// </summary>
        private static Vector2 AimPoint(Collider2D col, Vector2 muzzle)
        {
            Vector2 center = col.bounds.center;
            if (col.OverlapPoint(center)) return center;
            return col.ClosestPoint(muzzle);
        }

        // ── 自证日志（每类只打一条，不刷屏）──────────────────────────────
        private static readonly HashSet<string> LoggedOnce = new HashSet<string>();

        private static void LogOnce(string key, string message)
        {
            if (LoggedOnce.Add(key)) CombatLog.Line(message);
        }

        // ── 选靶 ────────────────────────────────────────────────────────
        private static int _groundMask = -1;

        /// <summary>视线检查，照抄 Body::Attack IL_0582–0595：只被 Ground 挡。</summary>
        private static int GroundMask
        {
            get
            {
                if (_groundMask < 0) _groundMask = LayerMask.GetMask(new[] { "Ground" });
                return _groundMask;
            }
        }

        private enum Reject
        {
            None,
            Distance,
            Fov,
            Ranking,
            Line,
            /// <summary>候选没有 collider（瞄准点只能猜 transform 上方，射线大概率打空）。</summary>
            NoCollider,
            /// <summary>候选的 collider 全部不在 Ground/Body/Limb/Descriptor（子弹会直接穿过去）。</summary>
            Mask
        }

        /// <summary>一次 PickPoint 的拒绝计数：每个候选只记一次，记在第一个挡住它的环节。</summary>
        private struct Tally
        {
            public int Candidates;
            public int Distance;
            public int Fov;
            public int Ranking;
            public int Line;
            public int NoCollider;
            public int Mask;
        }

        /// <summary>瞄准点距 Ground 命中点在这么多米以内，就算「目标自己贴着的墙/天花板」，不算遮挡。</summary>
        private const float LineTolerance = 0.35f;

        private static readonly RaycastHit2D[] HitBuffer = new RaycastHit2D[8];

        /// <summary>
        /// 视线检查，照抄 Body::Attack IL_0582–0595：只被 Ground 挡。
        /// 两处豁免，否则 Ground 层上的目标会「被自己挡住」：
        ///   · 命中点落在目标点 LineTolerance 以内 → 目标自己贴着的墙/天花板（天花板炮塔的安装面）；
        ///   · 命中物属于目标自己的层级（Owned）→ 目标自身就在 Ground 层（shadecrawler = Layer 6 Ground）。
        /// </summary>
        private static bool LineBlocked(Vector2 origin, Vector2 point, Transform owner)
        {
            int mask = GroundMask;
            if (mask == 0) return false;
            int count = Physics2D.LinecastNonAlloc(origin, point, HitBuffer, mask);
            float tolSqr = LineTolerance * LineTolerance;
            for (int i = 0; i < count; i++)
            {
                RaycastHit2D hit = HitBuffer[i];
                if (hit.collider == null) continue;
                if ((hit.point - point).sqrMagnitude <= tolSqr) continue;          // 目标自身的安装面
                if (Owned(owner, hit.collider.transform)) continue;                // 目标自己的碰撞体
                return true;
            }
            return false;
        }

        /// <summary>
        /// 命中物是不是目标自己的碰撞体（本体 / 子物体 / 父链）。
        ///
        /// 为什么必须跳过（「暗影爬行者瞄不到」的精确原因）：
        ///   · shadecrawler 预制体（UnityPy 读 resources.assets，GO path_id 3641）= SpiderHandler +
        ///     BuildingEntity + BoxCollider2D(0.75 × 1.0，offset 0) + Rigidbody2D，**Layer 6 Ground**；
        ///     它的 collider 就在根节点上（所以 EntityCache.Hostiles 里 Collider 非空、ShotCollider 也认它）。
        ///   · 瞄点 = collider.bounds.center（身体正中）。从枪口沿 Ground 层 Linecast 到「身体正中」，
        ///     第一下必然命中它自己的近侧表面，命中点离瞄点约半个身位：侧向 0.375m、上下 0.5m。
        ///   · LineTolerance 只有 0.35m → 0.375 > 0.35，于是被判成「墙挡」（Reject.Line）而永远选不中。
        ///   · Body 生物不受影响：它们的四肢在 Limb(8)/Body(9) 层，Ground 层 Linecast 根本打不到自己，
        ///     这正是「人形敌人能瞄、爬行者不能瞄」的分界。
        /// </summary>
        private static bool Owned(Transform owner, Transform hit)
        {
            if (owner == null || hit == null) return false;
            return hit == owner || hit.IsChildOf(owner) || owner.IsChildOf(hit);
        }

        /// <summary>所有候选共用的取舍规则：距离 / 视野锥 / 选靶优先级 / Ground 视线。</summary>
        private static bool Consider(Vector2 origin, Vector2 aim, Vector2 point, bool anyAim, bool rankedByAngle,
            float maxSqr, ref float bestSqr, ref float bestAngle, Transform owner, out Reject reject)
        {
            reject = Reject.Distance;
            Vector2 to = point - origin;
            float sqr = to.sqrMagnitude;
            if (sqr <= 0.0001f || sqr > maxSqr) return false;

            reject = Reject.Fov;
            float angle = anyAim ? Vector2.Angle(aim, to) : 0f;
            if (Fov < 180f && angle > Fov) return false;

            reject = Reject.Ranking;
            if (rankedByAngle)
            {
                if (angle > bestAngle) return false;
                if (angle >= bestAngle && sqr >= bestSqr) return false;
            }
            else if (sqr >= bestSqr) return false;

            reject = Reject.Line;
            if (LineBlocked(origin, point, owner)) return false;                    // 被墙挡

            bestSqr = sqr;
            bestAngle = angle;
            reject = Reject.None;
            return true;
        }

        private static void CountReject(Reject reject, ref Tally tally)
        {
            switch (reject)
            {
                case Reject.Distance: tally.Distance++; break;
                case Reject.Fov: tally.Fov++; break;
                case Reject.Ranking: tally.Ranking++; break;
                case Reject.Line: tally.Line++; break;
                case Reject.NoCollider: tally.NoCollider++; break;
                case Reject.Mask: tally.Mask++; break;
            }
        }

        /// <summary>在 origin 处、以 aim 为轴挑一个瞄准点（生物 / 员工 / 陷阱三类候选）；没有合适目标返回 false。</summary>
        internal static bool PickPoint(Vector2 origin, Vector2 aim, out Vector2 point)
        {
            point = default(Vector2);

            PlayerCamera camera = PlayerCamera.main;
            Body player = camera == null ? null : camera.body;
            if (player == null) return false;

            float maxSqr = Range * Range;      // 硬距离上限，与下面的"当前最优"分开
            float bestSqr = maxSqr;
            float bestAngle = 180f;
            bool rankedByAngle = Priority == 1;
            bool anyAim = aim.sqrMagnitude > 0.0001f;
            bool found = false;

            int kind = 0;                 // 1 = Body 生物，2 = 非 Body 敌对（守卫/生物），3 = 陷阱
            string hitLabel = null;
            int hitLayer = -1;
            Tally tally = new Tally();
            Reject reject;

            Body[] bodies = Snapshot();
            tally.Candidates += bodies.Length;
            for (int i = 0; i < bodies.Length; i++)
            {
                Body b = bodies[i];
                if (b == null) continue;
                if (b == player) continue;
                if (b.transform == player.transform) continue;
                if (!b.conscious) continue;                                       // 倒/死
                if (HostileOnly && b.GetComponent<GuardScript>() == null && !b.CompareTag("Scientist")) continue;

                Vector2 p = (Vector2)b.transform.position + Vector2.up * HeightOffset;
                // Body 的四肢在 Limb(8)/Body(9) 层，Ground 层视线打不到自己，owner 传 null 就够；
                // 传上去也不会有副作用，这里照样传，规则只写在一处。
                if (!Consider(origin, aim, p, anyAim, rankedByAngle, maxSqr, ref bestSqr, ref bestAngle, b.transform, out reject))
                {
                    CountReject(reject, ref tally);
                    continue;
                }
                point = p;
                found = true;
                kind = 1;
            }

            // 守卫与「暗影爬行者」这类生物都不是 Body（证据链见 EntityCache.RefreshHostiles），
            // 统一走共享层：Esp / Radar / Aim 同一张 0.5s 快照，扫描节流在缓存内部，这里只取样。
            EntityCache.EnsureHostiles();
            List<Entity> hostiles = EntityCache.Hostiles;
            tally.Candidates += hostiles.Count;
            for (int i = 0; i < hostiles.Count; i++)
            {
                Entity h = hostiles[i];
                Transform t = h.Transform;
                if (t == null) continue;

                // EntityCache.AddHostile 只取根节点上的 collider。碰撞体挂在子物体上的生物在这里补一次查找
                // （不写回缓存：缓存归 EntityCache 所有，本模块只读）。
                Collider2D col = h.Collider;
                if (col == null) col = t.GetComponent<Collider2D>();
                if (col == null) col = t.GetComponentInChildren<Collider2D>();
                if (col == null)
                {
                    CountReject(Reject.NoCollider, ref tally);
                    continue;
                }
                if (!col.enabled)
                {
                    // GuardScript::Die IL_0015-001c：尸体只关 collider，留下的是一个打不中的目标。
                    CountReject(Reject.Mask, ref tally);
                    continue;
                }

                // 优先挑射线层内的 collider（守卫/生物在 Ground(6)，显现体在 Descriptor(10)），再按形状做瞄点校正。
                Collider2D shot = ShotCollider(col);
                if (shot == null)
                {
                    // collider 全部落在 Ground/Body/Limb/Descriptor 之外：TurretScript::Shoot 的 RaycastAll 打不到它，
                    // 瞄得再准子弹也是穿过去。这不是参数问题，是这一层候选本身不可命中。
                    CountReject(Reject.Mask, ref tally);
                    continue;
                }

                Vector2 p = AimPoint(shot, origin);
                if (!Consider(origin, aim, p, anyAim, rankedByAngle, maxSqr, ref bestSqr, ref bestAngle, t, out reject))
                {
                    CountReject(reject, ref tally);
                    continue;
                }
                point = p;
                found = true;
                kind = 2;
                hitLabel = h.Label;
                hitLayer = shot.gameObject.layer;
            }

            if (AimTraps)
            {
                // 陷阱层与 ESP 共用同一张 0.5s 快照（EntityCache.RefreshTraps）：一次
                // FindObjectsOfType<BuildingEntity> + HazardScan 判据（碎颅者/尖刺/炮塔/地雷…全覆盖），
                // 不再在这里维护第二张「装置类型表」。节流在缓存内部，这里只取样。
                EntityCache.EnsureTraps();
                List<Entity> traps = EntityCache.Traps;
                tally.Candidates += traps.Count;
                for (int i = 0; i < traps.Count; i++)
                {
                    Entity e = traps[i];
                    Transform t = e.Transform;
                    if (t == null) continue;
                    // 打不动的装置（吸血巢等 indestructible）不值得占准星：射线能命中但血量不掉。
                    if (e.Building != null && e.Building.indestructible) continue;

                    Collider2D col = ShotCollider(e.Collider);
                    if (col == null)
                    {
                        // collider 不在 Ground/Body/Limb/Descriptor：TurretScript::Shoot 的射线打不到它。
                        CountReject(Reject.Mask, ref tally);
                        continue;
                    }

                    Vector2 p = AimPoint(col, origin);
                    if (!Consider(origin, aim, p, anyAim, rankedByAngle, maxSqr, ref bestSqr, ref bestAngle, t, out reject))
                    {
                        CountReject(reject, ref tally);
                        continue;
                    }
                    point = p;
                    found = true;
                    kind = 3;
                    hitLabel = e.Label;
                    hitLayer = col.gameObject.layer;
                }
            }

            if (found) NoteHit(kind, point, hitLabel, hitLayer);
            else NoteMiss(tally);

            return found;
        }

        /// <summary>
        /// 首次命中某类目标时打一条 [Combat] 日志（每类每次开启只打一条）。
        /// 陷阱/敌对那类会把显示名和 collider 层一起打出来，便于核对「是不是瞄在了射线打得到的层上」。
        /// </summary>
        private static void NoteHit(int kind, Vector2 point, string label, int layer)
        {
            string what = kind == 2
                ? L.T("非 Body 敌对", "non-Body hostile") + (string.IsNullOrEmpty(label) ? string.Empty : " " + label)
                : kind == 3 ? L.T("陷阱", "trap") + (string.IsNullOrEmpty(label) ? string.Empty : " " + label)
                : L.T("生物", "body");

            string where = layer < 0
                ? string.Empty
                : " (" + L.T("命中层", "hit layer") + "=" + layer + " " + LayerMask.LayerToName(layer) +
                  (InShootMask(layer) ? L.T("，在 Shoot 射线层内", ", in Shoot mask") : L.T("，不在 Shoot 射线层内", ", NOT in Shoot mask")) + ")";

            LogOnce("hit" + kind,
                L.T("自瞄：首次命中", "Aim: first redirect to") + " " + what + " @ " +
                point.x.ToString("0.0") + ", " + point.y.ToString("0.0") + where);
        }

        /// <summary>
        /// 一次都没选中但有候选时，打一条分类统计，便于判断是距离/视野/优先级/墙挡哪一环把它们全拒了。
        /// 「无射线层collider / 无collider」两条是「这类目标根本打不中」的判据，不再靠猜参数。
        /// </summary>
        private static void NoteMiss(Tally tally)
        {
            if (tally.Candidates <= 0) return;
            LogOnce("miss",
                L.T("自瞄：有候选但全被拒", "Aim: candidates rejected") + " (" +
                L.T("候选", "candidates") + "=" + tally.Candidates +
                " " + L.T("距离", "dist") + "=" + tally.Distance +
                " " + L.T("视野", "fov") + "=" + tally.Fov +
                " " + L.T("优先级", "rank") + "=" + tally.Ranking +
                " " + L.T("墙挡", "line") + "=" + tally.Line +
                " " + L.T("无射线层collider", "no shootable collider") + "=" + tally.Mask +
                " " + L.T("无collider", "no collider") + "=" + tally.NoCollider +
                " range=" + Range.ToString("0.0") + " fov=" + Fov.ToString("0.0") + "°)");
        }

        /// <summary>
        /// 每类枪（弹种）首次开火时打一条门禁取证：弹丸数 / 散布 / 枪口到 limbs[1] 的实测距离，
        /// 并标注旧版 3m 几何门禁会不会拒掉这一枪。三类各一条，之后不再刷。
        /// 为什么用 ammoType 做键：GunScript::Fire 对 pistol/rifle/shotgun 走的是同一条 IL（无 ammoType 分支），
        /// 三者的差别只有 barrel 位置、shotsPerFire、verticalSpread，所以「每弹种一条」正好覆盖三类枪。
        /// </summary>
        internal static void NoteMuzzle(FireInfo info)
        {
            GunScript gun = _firing;
            if (gun == null) return;

            string key = "muzzle" + gun.ammoType;
            if (LoggedOnce.Contains(key)) return;

            float hand = -1f;
            PlayerCamera camera = PlayerCamera.main;
            Body player = camera == null ? null : camera.body;
            if (player != null && player.limbs != null && player.limbs.Length > 1 && player.limbs[1] != null)
                hand = Vector2.Distance(info.pos, player.limbs[1].transform.position);

            string legacy = hand < 0f
                ? L.T("旧门禁：无法测量", "legacy gate: unmeasurable")
                : hand > LegacyMuzzleRange
                    ? L.T("旧 3m 几何门禁会拒掉这一枪", "legacy 3 m muzzle-to-hand gate WOULD reject this shot")
                    : L.T("旧 3m 几何门禁放行", "legacy 3 m gate would pass");

            LogOnce(key,
                L.T("自瞄门禁", "Aim gate") + ": ammo=" + gun.ammoType +
                " " + L.T("弹丸数", "pellets") + "=" + gun.shotsPerFire +
                " " + L.T("散布", "spread") + "=" + gun.verticalSpread.ToString("0.###") +
                " " + L.T("枪口→limbs[1]", "muzzle→limbs[1]") + "=" + hand.ToString("0.00") + "m (" + legacy + ")");
        }

        /// <summary>把 info.dir 指向 point。</summary>
        internal static void Redirect(FireInfo info, Vector2 point)
        {
            Vector2 dir = point - info.pos;
            if (dir.sqrMagnitude <= 0.0001f) return;
            info.dir = dir.normalized;
        }
    }

    /// <summary>
    /// 门禁 v2 的来源登记：GunScript::Fire 执行期间登记当前枪械，TurretScript::Shoot 的 prefix 只认这段区间。
    ///
    /// AsmScan 证据：GunScript::Fire 的调用点 TOTAL=2 —— GunScript::Update IL_005b（triggerPressed &&
    /// !firingPinStruck && roundInChamber == Round && !racked && !safe → Fire(false)，即玩家扣扳机）与
    /// SelfHarmer/&lt;GunSuicide&gt;d__8（自杀，Fire(true)，其 ignoreBody=false 被门禁 ① 挡掉）。
    /// 炮塔/天花板炮塔/枪雷/守卫的 Shoot 不在这个调用栈里，所以门禁 ② 对它们是恒假的。
    /// 这样就不再依赖「枪口离手 3 米内」这种几何猜测 —— 那个猜测对 rifle(barrel 1.932m)/
    /// shotgun(barrel 3.207m) 天然失效，正是「只有手枪能自瞄」的根因。
    /// </summary>
    [HarmonyPatch(typeof(GunScript), "Fire")]
    internal static class AimFireGunPatch
    {
        [HarmonyPrefix]
        private static void Prefix(GunScript __instance)
        {
            if (!Aim.Active) return;
            Aim.EnterGun(__instance);
        }

        [HarmonyFinalizer]
        private static void Finalizer()
        {
            if (!Aim.Active) return;
            Aim.ExitGun();
        }
    }

    /// <summary>rank1 补丁点：TurretScript::Shoot(FireInfo info)，参数是 class，直接改字段即可。</summary>
    [HarmonyPatch(typeof(TurretScript), "Shoot")]
    internal static class AimPatch
    {
        [HarmonyPrefix]
        private static void Prefix(FireInfo info)
        {
            if (!Aim.Active) return;
            if (info == null) return;

            try
            {
                // 门禁 ①：ignoreBody —— GunScript::Fire IL_01f4-01f9 里恒等于 (suicide == false)，即"玩家自己开的枪"。
                if (!info.ignoreBody) return;
                // 门禁 ②：这一枪必须在玩家自己的 GunScript::Fire 调用栈里（炮塔/枪雷/守卫/天花板炮塔的 Shoot
                // 不在这段区间）。旧版这里比的是「枪口距 limbs[1] <= 3m」，对长枪恒假，已删除。
                if (!Aim.IsPlayerShot) return;
                // GUI 打开时游戏侧输入已失效，不介入。
                if (GameInputBlocker.Blocked) return;

                Aim.NoteMuzzle(info);   // 每弹种一条门禁取证（含旧 3m 门禁的对照结论）

                Vector2 point;
                if (!Aim.PickPoint(info.pos, info.dir, out point)) return;

                Aim.Redirect(info, point);
            }
            catch (Exception e)
            {
                CombatLog.Once("Aim.Prefix", e);
            }
        }
    }
}
