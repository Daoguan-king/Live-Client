using System.Collections.Generic;
using Live.Core;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 选靶：从共享快照里挑一个瞄准点（生物 / 非 Body 敌对 / 陷阱）。拆自 Aim.cs（原 666 行里 308 行是选靶），
    /// 判据逐条照搬，只换了候选表的来源 —— 本文件不含任何 FindObjectsOfType，也没有自己的扫描节拍：
    ///   Bodies   ← BodySnapshot.Refresh：FindObjectsOfType&lt;Body&gt;，已剔除 PlayerCamera.main.body；
    ///   Hostiles ← HostileSnapshot.Refresh：守卫 / BuildingEntity::animal 生物 / 水晶敌人；
    ///   Traps    ← TrapSnapshot.Refresh：HazardScan 判据（尖刺 / 碎颅者 / 炮塔 / 地雷 / 锯片…）。
    /// 三者与 Esp / Radar / Search 共用同一张快照，所以「锁靶用的样本」和「ESP 画出来的」来自同一次扫描。
    /// 节拍归 SnapshotScheduler 所有：PickPoint 开头一次 EntityCache.Ensure()（内部 0.5s 判定，未到期直接返回），
    /// 到期时整份刷新并把 hostile / trap 两个子节拍一起推到下一个周期，所以不会触发第二次扫描，
    /// 也不存在一层比另一层旧的情况。
    /// </summary>
    internal static class AimTargets
    {
        /// <summary>瞄准点相对 Body 根节点的抬高量：瞄胸口而不是脚底（AIM.md §4.3）。</summary>
        internal const float HeightOffset = 1.1f;

        /// <summary>瞄准点距 Ground 命中点在这么多米以内，就算「目标自己贴着的墙/天花板」，不算遮挡。</summary>
        private const float LineTolerance = 0.35f;

        private static readonly RaycastHit2D[] HitBuffer = new RaycastHit2D[8];

        // ── 射线层（TurretScript::Shoot 真正会打到的层）─────────────────────
        /// <summary>
        /// TurretScript::Shoot（全程序集唯一的 FireInfo::dir 消费点）的射线层：IL_0011 ldc.i4.4 + newarr +
        /// "Ground"/"Body"/"Limb"/"Descriptor" + LayerMask::GetMask，然后 Physics2D::RaycastAll(pos, dir, 200, mask)；
        /// 命中后靠 collider.TryGetComponent&lt;BuildingEntity&gt;() 扣血（IL_0202 / IL_023c）。所以「瞄得准」=
        /// 瞄点必须落在这些层上的 collider 里，否则子弹穿过去。层号（UnityPy 读 globalgamemanagers 的 TagManager）：
        /// Ground=6、Item=7、Limb=8、Body=9、Descriptor=10；Item(7) 不在 mask 里 —— 手里/地上的枪械本身打不中。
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
        /// 偏移不在这里加：FinalPoint 才是三类目标共用的最后一步（见下）。
        /// </summary>
        private static Vector2 AimPoint(Collider2D col, Vector2 muzzle)
        {
            Vector2 center = col.bounds.center;
            if (col.OverlapPoint(center)) return center;
            return col.ClosestPoint(muzzle);
        }

        /// <summary>
        /// 最终瞄点：bounds.center / ClosestPoint（或 Body 的 transform + HeightOffset）算出之后，
        /// 统一叠加「瞄点纵向偏移」。生物 / 非 Body 敌对 / 陷阱三条分支都经过这里，
        /// 所以偏移对所有目标类型生效，而不是只改某一处调用点。
        /// 参与 Consider 的距离 / 视野 / 视线判定用的也是偏移后的点（偏了还打得到才算数）。
        /// </summary>
        private static Vector2 FinalPoint(Vector2 p)
        {
            return p + Vector2.up * Aim.AimOffsetY;
        }

        // ── 拒绝统计（只影响自证日志，不影响选中谁）─────────────────────────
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

        // ── 视线 ────────────────────────────────────────────────────────
        private static int _groundMask = -1;

        private static int GroundMask
        {
            get
            {
                if (_groundMask < 0) _groundMask = LayerMask.GetMask(new[] { "Ground" });
                return _groundMask;
            }
        }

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
        /// 为什么必须跳过（「暗影爬行者瞄不到」的精确原因）：shadecrawler 预制体（UnityPy 读 resources.assets，
        /// GO path_id 3641）= SpiderHandler + BuildingEntity + BoxCollider2D(0.75 × 1.0) + Rigidbody2D，
        /// **Layer 6 Ground**，collider 就在根节点上（所以 Hostiles 里 Collider 非空、ShotCollider 也认它）。
        /// 瞄点 = bounds.center（身体正中），从枪口沿 Ground 层 Linecast 过去第一下必然命中它自己的近侧表面，
        /// 命中点离瞄点约半个身位（侧向 0.375m、上下 0.5m）；LineTolerance 只有 0.35m → 判成「墙挡」永远选不中。
        /// Body 生物不受影响：四肢在 Limb(8)/Body(9) 层，Ground 层 Linecast 打不到自己，这就是两者的分界。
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
            if (Aim.Fov < 180f && angle > Aim.Fov) return false;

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

        // ── 选靶 ────────────────────────────────────────────────────────
        /// <summary>在 origin 处、以 aim 为轴挑一个瞄准点（生物 / 员工 / 陷阱三类候选）；没有合适目标返回 false。</summary>
        internal static bool PickPoint(Vector2 origin, Vector2 aim, out Vector2 point)
        {
            point = default(Vector2);

            PlayerCamera camera = PlayerCamera.main;
            Body player = camera == null ? null : camera.body;
            if (player == null) return false;

            // 三层候选一起保鲜：Ensure() 内部按 0.5s 节流（未到期直接返回），到期时整份刷新并把
            // hostile / trap 两个子节拍一起推到下一个周期，所以下面读到的三张表同帧，也没有第二次扫描。
            EntityCache.Ensure();

            float maxSqr = Aim.Range * Aim.Range;      // 硬距离上限，与下面的"当前最优"分开
            float bestSqr = maxSqr;
            float bestAngle = 180f;
            bool rankedByAngle = Aim.Priority == 1;
            bool anyAim = aim.sqrMagnitude > 0.0001f;
            bool found = false;

            int kind = 0;                 // 1 = Body 生物，2 = 非 Body 敌对（守卫/生物），3 = 陷阱
            string hitLabel = null;
            int hitLayer = -1;
            Tally tally = new Tally();
            Reject reject;

            List<Entity> bodies = EntityCache.Bodies;
            tally.Candidates += bodies.Count;
            for (int i = 0; i < bodies.Count; i++)
            {
                Body b = bodies[i].Body;
                if (b == null) continue;
                if (b == player) continue;
                if (b.transform == player.transform) continue;
                if (!b.conscious) continue;                                       // 倒/死
                if (Aim.HostileOnly && b.GetComponent<GuardScript>() == null && !b.CompareTag("Scientist")) continue;

                Vector2 p = FinalPoint((Vector2)b.transform.position + Vector2.up * HeightOffset);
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

                Vector2 p = FinalPoint(AimPoint(shot, origin));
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

            if (Aim.AimTraps)
            {
                // 陷阱层与 ESP 共用同一张快照（TrapSnapshot.Refresh）：一次 FindObjectsOfType&lt;BuildingEntity&gt;
                // + HazardScan 判据（碎颅者/尖刺/炮塔/地雷…全覆盖），不在 Aim 里维护第二张「装置类型表」。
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

                    Vector2 p = FinalPoint(AimPoint(col, origin));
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

            Aim.LogOnce("hit" + kind,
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
            Aim.LogOnce("miss",
                L.T("自瞄：有候选但全被拒", "Aim: candidates rejected") + " (" +
                L.T("候选", "candidates") + "=" + tally.Candidates +
                " " + L.T("距离", "dist") + "=" + tally.Distance +
                " " + L.T("视野", "fov") + "=" + tally.Fov +
                " " + L.T("优先级", "rank") + "=" + tally.Ranking +
                " " + L.T("墙挡", "line") + "=" + tally.Line +
                " " + L.T("无射线层collider", "no shootable collider") + "=" + tally.Mask +
                " " + L.T("无collider", "no collider") + "=" + tally.NoCollider +
                " range=" + Aim.Range.ToString("0.0") + " fov=" + Aim.Fov.ToString("0.0") + "°)");
        }
    }
}
