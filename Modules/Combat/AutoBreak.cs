using System;
using System.Collections.Generic;
using System.Text;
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
    ///   BuildingEntity::health &gt; 0、!indestructible、!cantHit、!animal，物体上没有激活的 Body，
    ///   玩家自用的固定装置（Heater/LifepodPump/LifepodShower/LifepodButton/LampScript）不打。
    ///   **判据作用在「瞄点碰撞体自己的 BuildingEntity」上，不是候选物体上的那个**：扣血只认命中体自己的
    ///   组件（TurretScript::Shoot IL_01fb / Body::Attack IL_08a8 都是 hit.collider.TryGetComponent&lt;BuildingEntity&gt;），
    ///   父物体有 BuildingEntity、碰撞体却在子物体上时两者不是同一个物体 —— 判据落在父物体上就会漏掉子物体的
    ///   排除（维生舱 BACKGROUND 借子物体 lifepodheater 的碰撞体正是这样，见 AimHost 与 PlayerUtility）。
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
        internal static bool EmptyHands;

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
        private readonly BoolSetting _empty;

        private float _nextAttempt;
        private float _nextExtraScan;

        public AutoBreak()
        {
            _range = Add(new SliderSetting("range", L.K("autobreak_range_m"), 10.0, 5.0, 60.0, 1));
            _interval = Add(new SliderSetting("interval", L.K("autobreak_attack_interval"), 0.25, 0.05, 2.0, 2, " s"));
            _targets = Add(new EnumSetting("targets", L.K("autobreak_target_type"), new[]
            {
                L.K("autobreak_all_breakables"),
                L.K("autobreak_hazards_only"),
                L.K("autobreak_containers_only")
            }, 0));
            _visible = Add(new BoolSetting("visibleOnly", L.K("autobreak_line_of_sight_only"), true));
            _turn = Add(new BoolSetting("turn", L.K("autobreak_turn_to_target"), true));
            _empty = Add(new BoolSetting("emptyHands", L.K("autobreak_break_with_empty_hands"), false));
        }

        public override string Name => "AutoBreak";

        public override string DisplayName => L.K("autobreak");

        public override string Description => L.K("tooltip_autobreak");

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
                if (held == null && !EmptyHands) return;     // 只有「空手也破坏」开着才允许空手

                EntityCache.Ensure();                            // 0.5s 节流在 SnapshotScheduler 内

                if (_targets.Index == ModeAll && Time.time >= _nextExtraScan)
                {
                    _nextExtraScan = Time.time + ExtraScanInterval;
                    RefreshExtra();
                }

                Vector2 from = (Vector2)body.transform.position + Vector2.up * CombatUtil.HeightOffset;
                Vector2 point;
                if (!TryPick(from, out point)) return;

                // 近战/空手够不着就不空挥（枪没有这条限制，距离由滑条管）。reach 取保守 2.2m，MeleeRange 开时跟随其倍率。
                bool gun = held != null && held.GetComponent<GunScript>() != null;
                if (!gun)
                {
                    float reach = CombatUtil.MeleeReach;
                    if ((point - from).sqrMagnitude > reach * reach) return;
                }

                if (held == null)
                {
                    // 空手：Body::UseItemInHand() 的 IL_005d 空手分支 → Body::DoUnarmedAttack()（证据在 CombatUtil）。
                    if (!CombatUtil.TryAttackEmptyHands(body, point, Turn)) return;
                }
                else if (!CombatUtil.TryAttack(body, held, point, Turn, CombatUtil.Source.AutoBreak))
                {
                    return;
                }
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
            EmptyHands = _empty.Value;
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
                    if (bld == null) continue;

                    // 判据落在「瞄点碰撞体自己的 BuildingEntity」上，不是 EntityCache 条目的那个（见 AimHost）。
                    Collider2D col = e.Collider != null ? e.Collider : bld.GetComponent<Collider2D>();
                    BuildingEntity host;
                    if (!AimHost(col, bld, out host)) continue;

                    Vector2 p;
                    if (!CombatUtil.TryAimPointBuilding(col, from, out p)) continue;
                    if (!CombatUtil.BetterShot(from, p, host.transform, VisibleOnly, ref bestSqr)) continue;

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
                    if (bld == null) continue;

                    Collider2D col = bld.GetComponent<Collider2D>();
                    if (col == null) col = t.GetComponent<Collider2D>();
                    if (col == null) col = t.GetComponentInChildren<Collider2D>();
                    BuildingEntity host;
                    if (!AimHost(col, bld, out host)) continue;   // 判据落在碰撞体自己的 BuildingEntity 上

                    Vector2 p;
                    if (!CombatUtil.TryAimPointBuilding(col, from, out p)) continue;
                    if (!CombatUtil.BetterShot(from, p, host.transform, VisibleOnly, ref bestSqr)) continue;

                    point = p;
                    found = true;
                }
            }

            if (mode == ModeAll)
            {
                for (int i = 0; i < _extra.Count; i++)
                {
                    BuildingEntity bld = _extra[i];

                    // 1s 一次重建，这期间物体可能已被打掉/被世界清理：Unity 的伪 null 只在比较时成立，
                    // 直接 GetComponent 会抛 NullReferenceException（实测日志 [Combat] AutoBreak.OnUpdate）。
                    if (bld == null) continue;

                    // 只用自己的碰撞体：RefreshExtra 已按这条收人，这里再挡一次 —— 父物体借子物体的碰撞体瞄点，
                    // 打中的就是子物体（维生舱 BACKGROUND → lifepodheater 那条，见 AimHost）。
                    Collider2D col = bld.GetComponent<Collider2D>();
                    BuildingEntity host;
                    if (!AimHost(col, bld, out host)) continue;

                    Vector2 p;
                    if (!CombatUtil.TryAimPointBuilding(col, from, out p)) continue;
                    if (!CombatUtil.BetterShot(from, p, host.transform, VisibleOnly, ref bestSqr)) continue;

                    point = p;
                    found = true;
                }
            }

            return found;
        }

        /// <summary>
        /// 补充扫描（1s 一次）：共享快照不收的可破坏装饰物（尖刺藤/地菱树/铅灌丛这类纯装饰 BuildingEntity）。
        /// 与危险装置/容器层可能重叠的实例不单独去重：同一物体被考虑两次时第二次因距离相等被 Better 拒掉。
        ///
        /// 只收「自己带 Collider2D」的物体（不再回落到 GetComponentInChildren）：回落时拿到的是子物体的碰撞体，
        /// 打中的也是子物体的 BuildingEntity，而判据已经在这个父物体上过了 —— 维生舱 BACKGROUND 就是这样被打成
        /// 「瞄加热器」的（见 AimHost）。判据本身也由 Breakable 换成按命中宿主算。
        /// </summary>
        private void RefreshExtra()
        {
            _extra.Clear();
            BuildingEntity[] all = UnityEngine.Object.FindObjectsOfType<BuildingEntity>();
            for (int i = 0; i < all.Length; i++)
            {
                BuildingEntity bld = all[i];
                if (bld.GetComponent<Collider2D>() == null)
                {
                    // 诊断：自身没有碰撞体、只有子物体有 —— 旧版本正是借子物体碰撞体把它当目标（见 AimHost）。
                    Collider2D child = bld.GetComponentInChildren<Collider2D>();
                    if (child != null && _diagKeys.Add("nocol:" + Key(bld)))
                    {
                        CombatLog.Line("AutoBreak 跳过 " + Key(bld) + "：自身无 Collider2D，旧判据会拿子物体 "
                            + child.gameObject.name + " 的碰撞体当瞄点");
                    }
                    continue;
                }
                if (!Breakable(bld)) continue;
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
        /// 目标 = 瞄点碰撞体自己的 BuildingEntity（扣血记在它身上），判据也作用在它身上；可疑固定装置每次会话
        /// 每个 prefab 记一条判定，实机一眼可查（DiagTarget）。
        /// </summary>
        private static bool Breakable(BuildingEntity bld)
        {
            if (bld == null) return false;
            string why = NotBreakable(bld);
            if (why == null)
            {
                if (Suspicious(bld)) DiagTarget(bld, "攻击");
                return true;
            }
            if (Suspicious(bld)) DiagTarget(bld, "排除：" + why);
            return false;
        }

        /// <summary>
        /// 「可破坏」判据（全部读字段，不按名字）；返回 null = 可打，否则是被哪一条拒掉（诊断日志用）：
        ///   · indestructible —— BuildingEntity::CheckDamage IL_0022-0030：为真时直接 health=0 后 return，
        ///     不播破坏粒子、不掉落，等于打不动；
        ///   · cantHit —— TurretScript::Shoot IL_020e 命中后先读它，为真直接跳过扣血；Body::Attack IL_054e/08bb
        ///     近战同样先读它。维生舱器材（lifepodheater 300 / lifepodpump 2000 / lifepodshower 150 /
        ///     lifepodbuttonheat 100）的预制体里这个字段就是 True，所以它们本来就扣不到血；
        ///   · health &gt; 0 —— CheckDamage IL_0006 以 _health &lt; 0.5 判死，已销毁的实例不再当目标；
        ///   · animal —— Shoot IL_0222-023a 对 animal 取 animalDamage，这类是生物（血量宿主相同），归 KillAura；
        ///   · 身上有激活的 Body 的也是生物（BodySnapshot 已把玩家剔除，这里挡 NPC）；
        ///   · 玩家自用的固定装置不打，见 PlayerUtility。
        /// </summary>
        private static string NotBreakable(BuildingEntity bld)
        {
            if (bld.indestructible) return "indestructible";
            if (bld.cantHit) return "cantHit";
            if (bld.animal) return "animal";
            if (bld.health <= 0f) return "health<=0";

            Body body = bld.GetComponent<Body>();
            if (body != null && body.isActiveAndEnabled) return "Body";
            if (PlayerUtility(bld)) return "PlayerUtility";
            return null;
        }

        /// <summary>
        /// 瞄点碰撞体 → 这一发真正扣血的 BuildingEntity，并对**它**做判据。
        ///
        /// 这是「排除判据漏掉维生舱加热器」的根因：扣血只认命中体自己的组件（TurretScript::Shoot IL_01fb-0207 /
        /// Body::Attack IL_08a8-08b4 都是 hit.collider.TryGetComponent&lt;BuildingEntity&gt;）。旧代码把判据作用在
        /// 候选物体（EntityCache 条目 / FindObjectsOfType 命中的那个 BuildingEntity）上，而瞄点碰撞体可能属于
        /// 另一个物体：BACKGROUND(3811, id "background", health 5000, cantHit=False) 自己一个 Collider2D 都没有，
        /// 它下面第一个带碰撞体的子物体就是 lifepodheater(CircleCollider2D) —— 于是「BACKGROUND 是可打目标」通过了
        /// 判据，瞄点落在加热器的碰撞体上，子弹/近战打在加热器身上（而加热器 cantHit=True，打不坏，就是白打）。
        /// UnityPy 读 resources.assets：BACKGROUND 子级顺序 = lifepodscreenbackdrop(无碰撞体) → lifepodheater
        /// (CircleCollider2D) → lifepodshower → HeatButton → DisinfectButton → lifepodpump。
        /// </summary>
        private static bool AimHost(Collider2D col, BuildingEntity candidate, out BuildingEntity host)
        {
            host = null;
            if (col == null) return false;
            host = col.GetComponent<BuildingEntity>();
            if (host == null) return false;                       // 命中体不带 BuildingEntity：这一发扣不到血
            if (host != candidate) DiagMismatch(candidate, host, col);
            return Breakable(host);
        }

        /// <summary>
        /// 玩家自用的固定装置：不是陷阱、不是容器/生物，打掉只会让基地或照明停摆，必须排除。
        /// 判据按**组件**、不按名字；作用对象是「瞄点碰撞体自己的 BuildingEntity」（见 AimHost）。
        ///
        /// 组件证据（UnityPy 读 resources.assets 的预制体，GO path_id；BuildingEntity 的序列化字段按
        /// AsmScan members 的声明顺序手解，12 个预制体解析消耗与原始字节数逐一对齐，布局可信）：
        ///   lifepodheater(3594 / 4201) = SpriteRenderer + CircleCollider2D + BuildingEntity + Heater
        ///                                id=lifepodheater health=300 cantHit=True indestructible=False
        ///   lifepodpump(3625 / 5519)   = SpriteRenderer + BoxCollider2D + BuildingEntity + LifepodPump
        ///                                id=lifepodpump health=2000 cantHit=True
        ///   lifepodshower(3743 / 5008) = SpriteRenderer + BoxCollider2D + BuildingEntity + LifepodShower
        ///                                id=lifepodshower health=150 cantHit=True
        ///   HeatButton(5311) / DisinfectButton(4763) = BuildingEntity + UsableObject + LifepodButton + BoxCollider2D
        ///                                id=lifepodbuttonheat health=100 cantHit=True
        ///   LifePodLight(4354 等 61 个) = BuildingEntity + CircleCollider2D + LampScript + Light2D，health=50
        /// 它们各自的碰撞体都与 BuildingEntity 同一个 GameObject，所以「命中体不带 BuildingEntity」那条门禁挡不住；
        /// cantHit=True 又让 TurretScript::Shoot IL_020e 与 Body::Attack IL_054e/08bb 都不扣血 —— 真正的现场现象
        /// 不是「打得掉」，而是「一直对着它打、打不掉、也轮不到别的目标」：BACKGROUND(3811, id "background",
        /// health 5000, cantHit=False) 自己没有碰撞体，借子物体 lifepodheater 的 CircleCollider2D 当瞄点，
        /// 判据却落在 BACKGROUND 上（见 AimHost）。这条才是用户看到的「自动破坏照样去打维生舱加热器」。
        ///
        /// 反面证据（别照抄「排除 UsableObject」）：物资箱 lifepodchest(4950) = BuildingEntity + Openable +
        /// **UsableObject** + BoxCollider2D —— UsableObject 挂的是容器，当「不可打」标志会把物资箱一起屏蔽。
        /// cantHit 也不能当「运行时才置」处理：全程序集只有 CorpseScript::Start / TraderScript::OnWillRenderObject
        /// 写它（AsmScan fld "BuildingEntity::cantHit"），预制体里的 True 就是序列化值。
        ///
        /// Heater 的适用范围（用户会问 spaceheater）：Heater 还挂在 spaceheater(3835, health 400)、heatfern、
        /// lavalamp、campfire(Item) 上，前几个是取暖/装饰固定装置，一并排除；**dropcapsule(4705, health 2500)
        /// 是补给舱（Openable + UsableObject），「打容器」模式要靠它开箱，所以带 Openable/Container 的 Heater
        /// 不排除**。玩家自己放的 spaceheater 与维生舱器材走同一条 Heater 判据，因此同样被排除：它是取暖设备，
        /// 打掉只会让自己失温，AutoBreak 的用途是清陷阱/拆容器，不缺这一件；真要拆就手动拆。
        /// </summary>
        private static bool PlayerUtility(BuildingEntity bld)
        {
            if (bld.GetComponent<LifepodPump>() != null) return true;
            if (bld.GetComponent<LifepodShower>() != null) return true;
            if (bld.GetComponent<LifepodButton>() != null) return true;   // 维生舱面板上的 Heat / Disinfect 按钮
            if (bld.GetComponent<LampScript>() != null) return true;      // 灯：照明固定装置，打掉只会变暗
            if (bld.GetComponent<Heater>() == null) return false;
            return bld.GetComponent<Openable>() == null && bld.GetComponent<Container>() == null;
        }

        // ── 一次性诊断（实机取证用，不参与判定） ────────────────────────

        /// <summary>诊断去重：每个 prefab 一条（"target:" / "mis:" 两类分开记）。</summary>
        private static readonly HashSet<string> _diagKeys = new HashSet<string>();

        /// <summary>
        /// 一次性诊断：可疑固定装置（带维生舱/加热/泵/淋浴/灯组件，或 id、名字里带这些词）每次会话、每个 prefab
        /// 只记一条，实机一眼看出「这装置被判成什么、为什么」，不必再猜序列化字段。形如：
        ///   [Combat] AutoBreak 目标 lifepodheater 组件=BuildingEntity+Heater health=300 cantHit=True indestructible=False 判定=排除：cantHit
        /// </summary>
        private static void DiagTarget(BuildingEntity bld, string verdict)
        {
            try
            {
                if (!_diagKeys.Add("target:" + Key(bld))) return;
                CombatLog.Line("AutoBreak 目标 " + Key(bld) + " 组件=" + CompList(bld)
                    + " health=" + bld.health.ToString("0.#")
                    + " cantHit=" + bld.cantHit
                    + " indestructible=" + bld.indestructible
                    + " 判定=" + verdict);
            }
            catch (Exception e)
            {
                CombatLog.Once("AutoBreak.Diag", e);
            }
        }

        /// <summary>
        /// 一次性诊断：候选物体的瞄点碰撞体属于**另一个** BuildingEntity —— 扣血记在后者身上，判据却在前者身上。
        /// 这正是「判据漏掉维生舱加热器」的形状：「候选 background 的瞄点碰撞体(CircleCollider2D@lifepodheater)属于 lifepodheater」。
        /// </summary>
        private static void DiagMismatch(BuildingEntity candidate, BuildingEntity host, Collider2D col)
        {
            try
            {
                if (candidate == null) return;
                if (!_diagKeys.Add("mis:" + Key(candidate))) return;
                CombatLog.Line("AutoBreak 候选 " + Key(candidate) + " 的瞄点碰撞体("
                    + col.GetType().Name + "@" + col.gameObject.name + ")属于 " + Key(host)
                    + "，扣血记在后者上");
            }
            catch (Exception e)
            {
                CombatLog.Once("AutoBreak.Diag", e);
            }
        }

        /// <summary>prefab 级 key：优先 BuildingEntity::id（预制体上就是 "lifepodheater" 这类值），退回物体名。</summary>
        private static string Key(BuildingEntity bld)
        {
            if (bld == null) return "?";
            string id = bld.id;
            if (!string.IsNullOrEmpty(id)) return id;
            return bld.gameObject != null ? bld.gameObject.name : "?";
        }

        /// <summary>诊断用的组件摘要：只列与判定有关的类型，避免整串组件表刷屏。</summary>
        private static string CompList(BuildingEntity bld)
        {
            StringBuilder sb = new StringBuilder("BuildingEntity");
            if (bld.GetComponent<Heater>() != null) sb.Append("+Heater");
            if (bld.GetComponent<LifepodPump>() != null) sb.Append("+LifepodPump");
            if (bld.GetComponent<LifepodShower>() != null) sb.Append("+LifepodShower");
            if (bld.GetComponent<LifepodButton>() != null) sb.Append("+LifepodButton");
            if (bld.GetComponent<LampScript>() != null) sb.Append("+LampScript");
            if (bld.GetComponent<Openable>() != null) sb.Append("+Openable");
            if (bld.GetComponent<Container>() != null) sb.Append("+Container");
            if (bld.GetComponent<UsableObject>() != null) sb.Append("+UsableObject");
            return sb.ToString();
        }

        /// <summary>「有血量但可疑不该打」的集合：带上述组件，或 id/名字里带维生舱/加热/泵/淋浴字样的。</summary>
        private static bool Suspicious(BuildingEntity bld)
        {
            if (bld == null) return false;
            if (bld.GetComponent<Heater>() != null
                || bld.GetComponent<LifepodPump>() != null
                || bld.GetComponent<LifepodShower>() != null
                || bld.GetComponent<LifepodButton>() != null
                || bld.GetComponent<LampScript>() != null) return true;
            string n = Key(bld).ToLowerInvariant();
            return n.Contains("lifepod") || n.Contains("heater") || n.Contains("pump") || n.Contains("shower");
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
