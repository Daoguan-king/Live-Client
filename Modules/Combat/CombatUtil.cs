using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// AutoBreak / KillAura 共用的瞄准与出手底座。只放「两份实现会分叉」的东西。
    ///
    /// 1) 瞄准点计算：与 AimTargets.cs 同一套判据 ——
    ///    · 生物瞄 transform.position + up * 1.1（AimTargets.HeightOffset 同值）；
    ///    · collider 瞄 bounds.center，中心落在形状外（凹多边形/多段碰撞体，AABB 中心不在形状内）时改用
    ///      ClosestPoint(枪口)；
    ///    · 只认 TurretScript::Shoot 射线真正会打到的层（Ground/Body/Limb/Descriptor，见 AimTargets.ShootMask
    ///      的 IL 证据 IL_0011-003c），装置/生物的 collider 不在这些层时先沿父链再沿子链找；
    ///    · 视线照抄 Body::Attack IL_0582-0595：只被 Ground 挡，命中点距瞄点 0.35m 内算目标自身的安装面，
    ///      命中物属于目标自己的层级（本体/子物体/父链）也算豁免。
    ///    这些方法在 AimTargets 里全是 private（PickPoint 虽是 internal，但它把 Aim.Range/Fov/HostileOnly/
    ///    AimTraps 写死在内部且只返回坐标、不返回目标身份，无法按本模块的目标类型/忽略尸体筛选），所以这里
    ///    按同一公式实现一份供两个模块共用。候选实体仍然只来自 EntityCache 的共享快照，本文件没有任何扫描。
    ///
    /// 2) 方向改写协议（与自瞄共存的关键）：pending 只在「本模块自己调 GunScript::Fire 的那一段同步调用里」
    ///    非空，Shoot 的 prefix 据此改写 info.dir。玩家手动开的枪、炮塔/枪雷/守卫的射击期间 pending 恒为空，
    ///    本文件的补丁一律原样放行，方向改写留给 Aim 自己。两个模块同时开启时也只有一个 Source 能拿到 pending，
    ///    所以同一发子弹永远只有一个最终改写者。
    /// </summary>
    internal static class CombatUtil
    {
        /// <summary>与 AimTargets.HeightOffset 同值：瞄胸口而不是脚底。</summary>
        internal const float HeightOffset = 1.1f;

        /// <summary>与 AimTargets.LineTolerance 同值：瞄点 0.35m 内的 Ground 命中算目标自己的安装面。</summary>
        private const float LineTolerance = 0.35f;

        /// <summary>
        /// 近战够得着的保守距离。AttackInfo.distance 只在 Body::Attack 内部被读（MeleeRange 的 prefix 读它），
        /// 物品上没有公开的 reach 字段，所以取 2.2m；MeleeRange 模块开启时按其倍率放大。
        /// </summary>
        private const float BaseMeleeReach = 2.2f;

        /// <summary>本发子弹由哪个模块发起（None = 玩家自己开的枪，谁都不改）。</summary>
        internal enum Source
        {
            None = 0,
            AutoBreak = 1,
            KillAura = 2
        }

        private static Source _source = Source.None;
        private static Vector2 _point;

        private static int _attackFrame = -1;

        private static readonly RaycastHit2D[] HitBuffer = new RaycastHit2D[8];

        private static int _shootMask = -1;
        private static int _groundMask = -1;

        /// <summary>TurretScript::Shoot IL_0011-003c 的射线层（Ground/Body/Limb/Descriptor）。</summary>
        internal static int ShootMask
        {
            get
            {
                if (_shootMask < 0) _shootMask = LayerMask.GetMask(new[] { "Ground", "Body", "Limb", "Descriptor" });
                return _shootMask;
            }
        }

        private static int GroundMask
        {
            get
            {
                if (_groundMask < 0) _groundMask = LayerMask.GetMask(new[] { "Ground" });
                return _groundMask;
            }
        }

        /// <summary>Ground 层的层号（=2 不成立时 NameToLayer 返回 -1，用 -2 作「未取」哨兵）。</summary>
        private static int _groundLayer = -2;

        private static int GroundLayer
        {
            get
            {
                if (_groundLayer == -2) _groundLayer = LayerMask.NameToLayer("Ground");
                return _groundLayer;
            }
        }

        internal static bool InShootMask(int layer)
        {
            return (ShootMask & (1 << layer)) != 0;
        }

        /// <summary>当前帧是否已有模块出过手（两个模块同帧只允许一发，避免后坐力/弹药双倍消耗）。</summary>
        internal static bool AttackedThisFrame => _attackFrame == Time.frameCount;

        internal static void MarkAttack() => _attackFrame = Time.frameCount;

        /// <summary>近战触及距离：MeleeRange 开启时按它的倍率放大（同程序集内的 internal 字段，不改它的值）。</summary>
        internal static float MeleeReach => MeleeRange.Active ? BaseMeleeReach * MeleeRange.Multiplier : BaseMeleeReach;

        // ── 瞄准点与射线层 ────────────────────────────────────────────

        /// <summary>
        /// 只认射线打得到的 collider：装置自己的 collider 不在 Ground/Body/Limb/Descriptor 时，
        /// 先沿父链、再沿子链找同一装置上可命中的那个（天花板炮塔/枪雷的碰撞体常挂在子物体上）。
        /// 都找不到返回 null —— 这种目标瞄得再准子弹也会穿过去。
        /// </summary>
        internal static Collider2D ShotCollider(Collider2D col)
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

        /// <summary>瞄点校正：默认 bounds.center；中心不在 collider 形状内时用离枪口最近的形状点。</summary>
        internal static Vector2 AimPoint(Collider2D col, Vector2 muzzle)
        {
            Vector2 center = col.bounds.center;
            if (col.OverlapPoint(center)) return center;
            return col.ClosestPoint(muzzle);
        }

        /// <summary>目标 collider 上的瞄准点；collider 为空或不在射线层时返回 false。</summary>
        internal static bool TryAimPoint(Collider2D col, Vector2 muzzle, out Vector2 point)
        {
            point = default(Vector2);
            Collider2D shot = ShotCollider(col);
            if (shot == null) return false;
            point = AimPoint(shot, muzzle);
            return true;
        }

        /// <summary>
        /// 瞄准点 + 「这一发真的能扣到血」的碰撞体门禁。游戏扣血只认**命中碰撞体自己所在
        /// GameObject** 上的 BuildingEntity：
        ///   · TurretScript::Shoot IL_01fb-0207：hit.collider.TryGetComponent&lt;BuildingEntity&gt;(out V_6)，
        ///     brfalse IL_031c —— 拿不到就跳到「只有 Ground 方块才 DamageBlock」的分支，装饰物一点血都不掉；
        ///   · Body::Attack IL_08a8-08b4：hit.transform.TryGetComponent&lt;BuildingEntity&gt;(out V_19)，同一条。
        /// 所以「BuildingEntity 挂父物体、可命中碰撞体挂子物体」这类目标有 health 却打不坏（子弹打在子物体
        /// 碰撞体上，TryGetComponent 为空）。这种候选必须在选靶阶段就丢掉，否则本模块只是对着它空放。
        /// collider 为空 / 不在射线层 / 命中体不带自己的 BuildingEntity 时返回 false。
        /// </summary>
        internal static bool TryAimPointBuilding(Collider2D col, Vector2 muzzle, out Vector2 point)
        {
            point = default(Vector2);
            Collider2D shot = ShotCollider(col);
            if (shot == null) return false;
            if (shot.GetComponent<BuildingEntity>() == null) return false;
            point = AimPoint(shot, muzzle);
            return true;
        }

        /// <summary>
        /// 视线检查（照抄 AimTargets.LineBlocked / Body::Attack IL_0582-0595）：只被 Ground 挡。
        /// 命中点落在瞄点 LineTolerance 内 → 目标自己贴着的墙/天花板；命中物属于目标自己的层级 → 目标自身
        /// 就在 Ground 层（shadecrawler 这类）。两条都放行。
        /// </summary>
        internal static bool LineBlocked(Vector2 origin, Vector2 point, Transform owner)
        {
            int mask = GroundMask;
            if (mask == 0) return false;
            int count = Physics2D.LinecastNonAlloc(origin, point, HitBuffer, mask);
            float tolSqr = LineTolerance * LineTolerance;
            Transform shooter = ShooterRoot();
            for (int i = 0; i < count; i++)
            {
                RaycastHit2D hit = HitBuffer[i];
                if (hit.collider == null) continue;
                if (Owned(shooter, hit.collider.transform)) continue;   // 起点在自己的碰撞体里：滤掉自己
                if ((hit.point - point).sqrMagnitude <= tolSqr) continue;
                if (Owned(owner, hit.collider.transform)) continue;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 射手自己（玩家 Body）的根 transform：子弹从枪口/身体中心起算，起点常常就在自己的 Body/Limb
        /// 碰撞体内部。ShootMask 含 Body/Limb，Physics2D 默认又会让"起点在碰撞体内"的射线命中它自己，
        /// 于是每一发都被判"被遮挡"——两个模块都表现为完全不出手。视线判定必须先把自己滤掉。
        /// </summary>
        private static Transform ShooterRoot()
        {
            Body body = Live.Modules.Movement.MovementUtil.PlayerBody;
            return body != null ? body.transform : null;
        }

        private static bool Owned(Transform owner, Transform hit)
        {
            if (owner == null || hit == null) return false;
            return hit == owner || hit.IsChildOf(owner) || owner.IsChildOf(hit);
        }

        /// <summary>
        /// 两个模块共用的取舍规则：距离上限内、且比当前最优更近；needLos 时还要视线不被 Ground 挡。
        /// bestSqr 由调用方用距离上限初始化，命中后写回。
        /// </summary>
        internal static bool Better(Vector2 from, Vector2 point, Transform owner, bool needLos, ref float bestSqr)
        {
            Vector2 to = point - from;
            float sqr = to.sqrMagnitude;
            if (sqr <= 0.0001f || sqr >= bestSqr) return false;
            if (needLos && LineBlocked(from, point, owner)) return false;
            bestSqr = sqr;
            return true;
        }

        /// <summary>
        /// 弹道视线检查：口径照抄 TurretScript::Shoot 的伤害循环，判据是「这发子弹会不会停在这里」，
        /// 不是「射线 hit 到了什么」。
        ///
        /// 射线层仍是 Ground/Body/Limb/Descriptor（IL_0011-003c，与 ShootMask 同源），但 Shoot 遍历
        /// RaycastAll 的全部命中时只在一处结束射线：
        ///   · Ground(6)：WorldGeneration::DamageBlock + hitPoint = hit.point，随后 br IL_06c1 退出整个循环
        ///     （两条分支各有一份同样的判据：IL_0302-0317 与 IL_031c-037d 的 ldc.i4.6 / bne.un / br IL_06c1）；
        ///   · 其余层：结算完继续下一条命中（IL_06b1 是循环自增）。玩家开枪时 Body/Limb 连伤害都不结算：
        ///     GunScript::Fire 的 ignoreBody = !suicide（IL_01f4-01f9），Shoot 在 IL_03b0-03b6 据此直接跳过。
        /// 所以**只有 Ground 层的命中会挡住子弹**。沙藤/攀爬绳这类 Climbable 的根物体在 Descriptor(10)、
        /// BoxCollider2D 非 trigger（resources.assets：sandvinerope path_id 3790、spicevine 4012、
        /// mushroomrope 3791、spicevineceiling 3427），射线打得到它但它不是 Ground，Shoot 直接穿过去。
        /// 旧实现把 Body/Limb/Descriptor 命中一律当遮挡，这就是「沙藤后方的目标被跳过」的根因。
        ///
        /// trigger 不单独作为放行条件：Shoot 只比较 layer（ldc.i4.6），Ground 层上的 trigger（捕兽夹/
        /// 尖刺 stabber/铁丝网这类 27 个实例）同样会结束射线；非 Ground 的 trigger 已被 layer 判据放行。
        /// 反过来按 isTrigger 放行，会在这类贴地陷阱上造成「以为能打、子弹其实停在陷阱」的新误判。
        ///
        /// 两条豁免保留且只对 Ground 生效：命中点距瞄点 0.35m 内的是目标贴着的安装面（地板/墙）；
        /// 目标自身的层级（本体/子物体/父链）永远放行，否则线会撞在目标自己身上（shadecrawler 整只在
        /// Ground 层，命中它的近侧表面不是遮挡）。射手自身最先过滤（起点常在自己的碰撞体内部）。
        /// </summary>
        internal static bool LineBlockedShot(Vector2 origin, Vector2 point, Transform owner)
        {
            int mask = ShootMask;
            if (mask == 0) return false;
            int count = Physics2D.LinecastNonAlloc(origin, point, HitBuffer, mask);
            float tolSqr = LineTolerance * LineTolerance;
            int ground = GroundLayer;
            if (ground < 0) return false;
            Transform shooter = ShooterRoot();
            for (int i = 0; i < count; i++)
            {
                RaycastHit2D hit = HitBuffer[i];
                if (hit.collider == null) continue;
                if (Owned(shooter, hit.collider.transform)) continue;   // 先滤自己，再滤目标自身
                if (Owned(owner, hit.collider.transform)) continue;
                // 非 Ground 命中（Body 9 / Limb 8 / Descriptor 10，含 Climbable）不结束 Shoot 的射线。
                if (hit.collider.gameObject.layer != ground) continue;
                if ((hit.point - point).sqrMagnitude <= tolSqr) continue; // 目标贴着的安装面
                return true;
            }
            return false;
        }

        /// <summary>Better 的弹道版：距离上限 + 更近 + （needLos 时）LineBlockedShot 不挡。给打枪的模块用。</summary>
        internal static bool BetterShot(Vector2 from, Vector2 point, Transform owner, bool needLos, ref float bestSqr)
        {
            Vector2 to = point - from;
            float sqr = to.sqrMagnitude;
            if (sqr <= 0.0001f || sqr >= bestSqr) return false;
            if (needLos && LineBlockedShot(from, point, owner)) return false;
            bestSqr = sqr;
            return true;
        }

        // ── 出手 ────────────────────────────────────────────────────

        /// <summary>
        /// 用玩家手里的东西打 point：
        ///   枪 → GunScript::Fire(false)。门禁照抄 GunScript::Update IL_0000-0059 的开火条件
        ///        （triggerPressed && !firingPinStruck，然后 roundInChamber == Round && !racked && !safe → Fire(false)），
        ///        这里只取后三条里与「能不能打出这一发」有关的：膛里是实弹、枪机已闭、保险关闭。
        ///        没有实弹时不动手（拉栓/装填交给游戏自己的状态机、AutoRack、AutoReload）。
        ///   近战 → Body::UseItemInHand()，由游戏自己的 ItemInfo.useAction 调 Body::Attack。
        ///       需要物品 Stats.autoAttack（= 按住左键连击的近战武器/工具，Item::SetupItems 里
        ///       primitivediggingtool / machete 的 autoAttack=1 且 useAction 指向 Body::Attack），
        ///       以及 body.attackCooldown <= 0（Body::Attack IL_000c-0016 的同一条门禁）。
        /// 返回 true = 真的把这一发打出去了。
        /// </summary>
        internal static bool TryAttack(Body body, Item held, Vector2 point, bool turn, Source source)
        {
            if (body == null || held == null) return false;
            if (!body.conscious) return false;

            GunScript gun = held.GetComponent<GunScript>();
            if (gun != null)
            {
                if (!CanFire(gun)) return false;
                if (turn) Look(body, point);
                FireGun(gun, point, source);
                return true;
            }

            ItemInfo info = held.Stats;
            if (info == null || !info.usable || !info.usableWithLMB || !info.autoAttack) return false;
            if (body.attackCooldown > 0f) return false;

            // 近战方向 = (targetLookPos - limbs[1]).normalized（Body::Attack IL_00be-00e8），
            // 不写 targetLookPos 就成了朝鼠标方向空挥，所以「转向目标」关掉时近战直接不出手。
            if (!turn) return false;
            Look(body, point);
            body.UseItemInHand();
            return true;
        }

        /// <summary>
        /// 空手出手（AutoBreak「空手也破坏」用）。走 Body::UseItemInHand() 的空手分支：
        ///   IL_0007 conscious → IL_0011 HoldingItem(handSlot) brfalse IL_005d → Body::DoUnarmedAttack()。
        /// 也就是游戏自己的空手攻击，不是本模块另造一套：DoUnarmedAttack 组一个 AttackInfo
        /// （IL_0008 damage 30、IL_0013 structuralDamage 20、IL_001e distance 4.5、IL_0034 cooldown 0.2、
        /// IL_005a piercing false）再调 Body::Attack；Body::Attack 是 BuildingEntity::set_health 的写点之一
        /// （AsmScan calls "BuildingEntity::set_health" 列出 Body::Attack），所以空手真能打掉建筑血量。
        /// 门禁：conscious（IL_0008）+ attackCooldown &lt;= 0（Body::Attack IL_000c-0016）+ 必须转向目标，
        /// 因为挥击方向 = (targetLookPos - limbs[1]).normalized（IL_00be-00e8），不转就是朝鼠标空挥。
        /// </summary>
        internal static bool TryAttackEmptyHands(Body body, Vector2 point, bool turn)
        {
            if (body == null) return false;
            if (!body.conscious) return false;
            if (!turn) return false;
            if (body.attackCooldown > 0f) return false;
            Look(body, point);
            body.UseItemInHand();
            return true;
        }

        /// <summary>把 targetLookPos 指向 point（Body::HandleVisuals 用它转手持物；近战用它算挥击方向）。</summary>
        internal static void Look(Body body, Vector2 point)
        {
            if (body == null) return;
            Vector3 look = body.targetLookPos;
            look.x = point.x;
            look.y = point.y;
            body.targetLookPos = look;
        }

        /// <summary>枪能不能打出这一发：门禁与 GunScript::Update IL_0041-0057 一致（膛内实弹、枪机已闭、保险关闭）。</summary>
        internal static bool CanFire(GunScript gun)
        {
            if (gun == null) return false;
            if (gun.safe) return false;
            if (gun.racked) return false;
            return gun.roundInChamber == GunScript.RoundInChamber.Round;
        }

        /// <summary>带来源登记地开一枪：pending 只在这段同步调用里非空，Shoot prefix 靠它改写方向。</summary>
        internal static void FireGun(GunScript gun, Vector2 point, Source source)
        {
            if (gun == null) return;
            Begin(source, point);
            try
            {
                gun.Fire(false);        // false = 非自杀枪：FireInfo.ignoreBody = true（IL_01f4-01f9）
            }
            finally
            {
                End();
            }
        }

        // ── pending 协议 ────────────────────────────────────────────

        internal static void Begin(Source source, Vector2 point)
        {
            _source = source;
            _point = point;
        }

        internal static void End() => _source = Source.None;

        internal static bool TryPending(Source source, out Vector2 point)
        {
            point = _point;
            return _source == source;
        }
    }
}
