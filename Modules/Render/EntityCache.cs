using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 缓存快照里的一条实体：位置来源 + 显示名。
    /// 血条有两种宿主：Body 生物用 Body（HealthBar::Fraction），非 Body 生物用 Building + Health01。
    /// Collider 在非 Body 层填（自瞄瞄点/命中点校正，见 Aim.PickPoint）：Hostiles 与 Traps 有，物品/容器表里为 null。
    /// </summary>
    internal struct Entity
    {
        public Transform Transform;
        public string Label;
        public Body Body;
        /// <summary>非 Body 生物的血量宿主（BuildingEntity::health）；其余实体为 null。</summary>
        public BuildingEntity Building;
        /// <summary>真正会被子弹打到的 collider（BuildingEntity 所在物体上的那个）；没有则为 null。</summary>
        public Collider2D Collider;
        /// <summary>血量比例 0..1，仅在 Building != null 时有意义（分母见 RefreshHostiles 的高水位说明）。</summary>
        public float Health01;
    }

    /// <summary>
    /// 实体扫描缓存。
    ///
    /// 只有 Item::allItems 是游戏自带的全局表；其余类型没有注册表，必须自己扫，因此：
    ///   · 扫描只发生在 Ensure()，最短间隔 RefreshInterval（0.5s），绝不每帧 FindObjectsOfType；
    ///   · 用引用计数（Acquire/Release）共享给 Esp / Radar / Aim / Search：全部关掉后立即清空，零残留开销；
    ///   · WorldGeneration::RegenerateWorld 会重建场景层（清空 Item::allItems、重建 PlayerCamera.body），
    ///     是唯一的缓存失效点，用 HarmonyPostfix 立即 Invalidate（即便漏掉也会在 0.5s 内自愈）。
    /// NoPhysics2D：本程序集未引用 Physics2DModule，禁止触碰 Body::rb，位置一律取 transform.position。
    /// </summary>
    internal static class EntityCache
    {
        internal const float RefreshInterval = 0.5f;

        internal static readonly List<Entity> Items = new List<Entity>();
        internal static readonly List<Entity> Bodies = new List<Entity>();
        internal static readonly List<Entity> Traps = new List<Entity>();
        internal static readonly List<Entity> Containers = new List<Entity>();

        /// <summary>
        /// 特殊水晶层（Esp 的水晶分类）：场景里每个 CrystalBehaviour，标签 = 水晶名 + 「·」+ 效果名
        /// （效果名照抄游戏 CrystalBehaviour::OnUse 的取名方式，见 RefreshCrystals）。
        /// </summary>
        internal static readonly List<Entity> Crystals = new List<Entity>();

        /// <summary>非 Body 敌对实体：GuardScript 守卫 + BuildingEntity::animal 生物（shadecrawler 等，见 RefreshHostiles）。</summary>
        internal static readonly List<Entity> Hostiles = new List<Entity>();

        /// <summary>非 Body 生物的血量分母高水位（实例 id → 见过的最大 health），每轮重建，销毁的实例自动出列。</summary>
        private static Dictionary<int, float> _hostileMax = new Dictionary<int, float>();

        private static int _users;
        private static float _nextRefresh = float.NegativeInfinity;

        /// <summary>非 Body 敌对层单独一个节拍：Aim 只关心这一层，不该为它跑整份 Refresh（物品/陷阱/容器）。</summary>
        private static float _nextHostiles = float.NegativeInfinity;

        /// <summary>陷阱层单独一个节拍：Aim 的「瞄准陷阱」只读这一层，不该为它跑整份 Refresh。</summary>
        private static float _nextTraps = float.NegativeInfinity;

        internal static bool Active => _users > 0;

        /// <summary>玩家本体（唯一"自己"判据：与 PlayerCamera.main.body 引用相等）。</summary>
        internal static Body PlayerBody
        {
            get
            {
                PlayerCamera pc = PlayerCamera.main;
                return pc == null ? null : pc.body;
            }
        }

        internal static void Acquire()
        {
            _users++;
            _nextRefresh = float.NegativeInfinity;
        }

        internal static void Release()
        {
            if (_users > 0) _users--;
            if (_users > 0) return;
            Clear();
        }

        internal static void Invalidate()
        {
            _nextRefresh = float.NegativeInfinity;
            _nextHostiles = float.NegativeInfinity;
            _nextTraps = float.NegativeInfinity;
        }

        internal static void Ensure()
        {
            if (_users <= 0) return;

            float now = Time.unscaledTime;
            if (now < _nextRefresh) return;
            _nextRefresh = now + RefreshInterval;
            _nextHostiles = now + RefreshInterval;   // 这次 Refresh 已经把敌对层带上，别让 EnsureHostiles 再扫一遍
            _nextTraps = now + RefreshInterval;      // 陷阱层同理


            try { Refresh(); }
            catch (Exception e) { RenderLog.Once("EntityCache.Refresh", e); }
        }

        /// <summary>
        /// 只保鲜非 Body 敌对层（Aim 用，与 Ensure() 共用同一个节拍）：代价是 3 次 FindObjectsOfType，
        /// 不牵动物品/陷阱/容器表。Esp / Radar 走 Ensure() 时这一层已经刷新过，这里直接返回。
        /// </summary>
        internal static void EnsureHostiles()
        {
            if (_users <= 0) return;

            float now = Time.unscaledTime;
            if (now < _nextHostiles) return;
            _nextHostiles = now + RefreshInterval;

            try { RefreshHostiles(); }
            catch (Exception e) { RenderLog.Once("EntityCache.RefreshHostiles", e); }
        }

        /// <summary>
        /// 只保鲜陷阱层（Aim 的「瞄准陷阱」用，与 Ensure() 共用同一个节拍）：代价是一次
        /// FindObjectsOfType&lt;BuildingEntity&gt;，不牵动物品/生物/容器表。
        /// </summary>
        internal static void EnsureTraps()
        {
            if (_users <= 0) return;

            float now = Time.unscaledTime;
            if (now < _nextTraps) return;
            _nextTraps = now + RefreshInterval;

            try { RefreshTraps(); }
            catch (Exception e) { RenderLog.Once("EntityCache.RefreshTraps", e); }
        }

        private static void Clear()
        {
            Items.Clear();
            Bodies.Clear();
            Traps.Clear();
            Containers.Clear();
            Crystals.Clear();
            Hostiles.Clear();
            _hostileMax.Clear();
            _nextHostiles = float.NegativeInfinity;
            _nextTraps = float.NegativeInfinity;
        }

        private static void Refresh()
        {
            Step("Items", RefreshItems);
            Step("Bodies", RefreshBodies);
            Step("Traps", RefreshTraps);
            Step("Containers", RefreshContainers);
            Step("Crystals", RefreshCrystals);
            Step("Hostiles", RefreshHostiles);
        }

        /// <summary>
        /// 每一层各跑各的兜底：旧实现整份 Refresh 只有一个 catch，物品层（Item::allItems 里任何一个
        /// 实例的 Stats 取不到就会抛）一出异常，后面的陷阱 / 容器 / 水晶 / 敌对层整轮都不刷新。
        /// 自瞄的 EnsureTraps 只跑陷阱层、不受连坐，于是出现「自瞄锁得到、ESP 看不见」这种
        /// 同一张表两个消费者的差异 —— 差异来源是刷新顺序，不是判据。
        /// </summary>
        private static void Step(string key, Action refresh)
        {
            try { refresh(); }
            catch (Exception e) { RenderLog.Once("EntityCache.Refresh" + key, e); }
        }

        private static void RefreshItems()
        {
            Items.Clear();

            List<Item> all = Item.allItems;
            if (all == null) return;

            for (int i = 0; i < all.Count; i++)
            {
                Item item = all[i];
                if (item == null) continue;
                Items.Add(new Entity
                {
                    Transform = item.transform,
                    Label = ItemLabel(item),
                    Body = null
                });
            }
        }

        private static void RefreshBodies()
        {
            Bodies.Clear();

            Body player = PlayerBody;
            Body[] found = UnityEngine.Object.FindObjectsOfType<Body>();
            for (int i = 0; i < found.Length; i++)
            {
                Body body = found[i];
                if (body == null) continue;
                // 玩家自己不是「实体」：唯一判据是与 PlayerCamera.main.body 引用相等（Body 的 prefab 名就叫
                // "Body"，不剔除的话关注列表里会出现一条冒充实体的 "Body"，ESP 也只是靠 DrawOne 的 exclude 挡掉）。
                if (body == player) continue;
                Bodies.Add(new Entity
                {
                    Transform = body.transform,
                    Label = BodyLabel(body),
                    Body = body
                });
            }
        }

        /// <summary>
        /// 陷阱/危险装置层（0.5s 一次）。旧实现逐个 FindObjectsOfType&lt;具体脚本&gt;，只覆盖 8 个类型，
        /// 「碎颅者」这类 BuildingEntity + 另一个危险脚本的预制体永远进不来。现在只扫一次
        /// FindObjectsOfType&lt;BuildingEntity&gt;，「是不是陷阱」交给两道判据（见 IsTrap / HazardScan）。
        /// </summary>
        private static void RefreshTraps()
        {
            Traps.Clear();

            BuildingEntity[] found = UnityEngine.Object.FindObjectsOfType<BuildingEntity>();
            for (int i = 0; i < found.Length; i++)
            {
                BuildingEntity bld = found[i];
                if (bld == null) continue;
                if (!IsTrap(bld)) continue;

                // 瞄点/命中用：根上的 collider 优先，陷阱的碰撞体常挂在子物体（风扇/天花板炮塔）。
                Collider2D col = bld.GetComponent<Collider2D>();
                if (col == null) col = bld.GetComponentInChildren<Collider2D>();

                Traps.Add(new Entity
                {
                    Transform = bld.transform,
                    Label = TrapLabel(bld),
                    Body = null,
                    Building = bld,
                    Collider = col,
                    Health01 = 1f
                });
            }

            LogTrapsOnce();
        }

        /// <summary>
        /// 本次游戏第一次刷完陷阱层时打一条日志（层里到底有哪几条 id）。Esp 与 Aim 读的是同一张表
        /// （Esp.cs 的陷阱分支、Aim.cs 的陷阱循环都直接取样 EntityCache.Traps），所以「自瞄锁得到、
        /// ESP 看不见」只可能来自三处：本表内容、ESP 的范围/屏幕判定、或某一层刷新把整表带崩。
        /// 有了这一行，下一次这类反馈可以直接对名单，不必再靠猜。
        /// </summary>
        private static void LogTrapsOnce()
        {
            if (_trapsLogged) return;
            _trapsLogged = true;

            try
            {
                BepInEx.Logging.ManualLogSource log = LivePlugin.Log;
                if (log == null) return;

                string ids = string.Empty;
                for (int i = 0; i < Traps.Count; i++)
                {
                    BuildingEntity bld = Traps[i].Building;
                    string id = bld == null || string.IsNullOrEmpty(bld.id) ? "?" : bld.id;
                    ids = ids.Length == 0 ? id : ids + "," + id;
                }
                log.LogInfo("[Render] 陷阱层 " + Traps.Count + " 条: " + ids);
            }
            catch (Exception e) { RenderLog.Once("EntityCache.LogTrapsOnce", e); }
        }

        private static bool _trapsLogged;

        /// <summary>
        /// 「这是陷阱」判据（三层，全部按行为判定，不按类名白名单）：
        ///   ① 结构：BuildingEntity 存在、health &gt; 0、可破坏（!indestructible）、不是生物、不是交互物；
        ///   ② 伤害/控制行为：物体**自己或子物体**上至少有一个组件命中 HazardScan 的 IL 判据
        ///      （子物体这一条是「老旧机械漏判」的一半原因，见 HazardScan.Damages）；
        ///   ③ 没有伤害字段的机关另补两条实例判据：辐射源（RadiationSource）与液体喷发器（LiquidErupter）。
        /// 生物与容器的归属：生物 → Hostiles（Esp 也画在生物层），容器/交互物 → Containers。
        /// </summary>
        private static bool IsTrap(BuildingEntity bld)
        {
            if (bld.animal || bld.indestructible) return false;
            if (bld.health <= 0f) return false;

            Body body = bld.GetComponent<Body>();
            if (body != null && body.isActiveAndEnabled) return false;       // 有 Body 的是生物
            if (IsCreature(bld.gameObject)) return false;                     // 守卫/蜘蛛/显现体/商人
            if (IsInteractive(bld.gameObject)) return false;                  // 容器/可交互/水晶/灯/加热器

            return HazardOf(bld) || RadiationSource(bld.gameObject) || LiquidErupter(bld.gameObject);
        }

        /// <summary>
        /// 非 Body 生物：它们的伤害脚本同样会被 HazardScan 命中，必须先去重到 Hostiles 层。
        /// 吸血巢（bloodsuckerden = BuildingEntity + CircleCollider2D + BloodSuckerScript，health 10000，
        /// cantHit 1）不在这里排除：全程序集只有它一个预制体挂 BloodSuckerScript，它不是生物而是静止的巢
        /// （wiki 把「吸血巢」列进陷阱总览），BloodSuckerScript::BeginSucc 写 Limb::skinHealth 会被
        /// 伤害判据命中，所以让它进陷阱层。
        /// </summary>
        private static bool IsCreature(GameObject go)
        {
            return go.GetComponent<GuardScript>() != null
                || go.GetComponent<SpiderHandler>() != null
                || go.GetComponent<CrystalEnemy>() != null
                || go.GetComponent<TraderScript>() != null;
        }

        /// <summary>
        /// 辐射源判据（实例级，按剂量而不是按类名）：RadioactiveObject::Update IL_0031-0068 每帧把
        /// radAtZero / max(1, (0.3·距离)²) · deltaTime 累加到 Body::radiationSickness，即 radAtZero 就是
        /// 零距离剂量率。预制体实测（UnityPy 读序列化字段，GO path_id）：radbarrel(3528) 4.25、spentfuel(4145) 6.0
        /// —— wiki 的两种辐射型陷阱；glowshroom(5193) 0.325、fungalibungali(4659) 0.30 —— zh-CN.json 的
        /// glowshroomdsc 写的是「散发微量辐射」，wiki 陷阱总览也没把它们列进去（该页只说明辐蚀岩释放辐射但不算陷阱）。
        /// 取 1.0 作阈值，两类相距 4 倍以上，没有踩线实例。
        /// </summary>
        private const float RadiationTrapDose = 1f;

        private static bool RadiationSource(GameObject go)
        {
            RadioactiveObject rad = go.GetComponentInChildren<RadioactiveObject>(true);
            return rad != null && rad.radAtZero >= RadiationTrapDose;
        }

        /// <summary>
        /// 液体喷发机关（只此一条按组件类型补）：GeyserScript::Update IL_00fb-0107 直接往世界的液体字节网格
        /// 写格子（WorldToBlockPos + Random.Range + Byte[,]::Set），自己一个伤害字段都不写 —— 伤害来自它喷出的
        /// 液体（LiquidAffect::FixedUpdate 才写 Limb::muscleHealth / Limb::skinHealth），IL 伤害判据命中不了。
        /// 预制体证据：geyser(4888) / lavageyser(4889) = BuildingEntity(health 250) + 子物体 imbouttablow(GeyserScript)，
        /// 两者在 wiki 里属于「位移与控制型陷阱」。
        /// </summary>
        private static bool LiquidErupter(GameObject go)
        {
            return go.GetComponentInChildren<GeyserScript>(true) != null;
        }

        /// <summary>可交互/装饰/资源类：不是陷阱（容器、可拾取水晶、梯子、灯、加热器、尸体）。</summary>
        private static bool IsInteractive(GameObject go)
        {
            return go.GetComponent<Container>() != null
                || go.GetComponent<UsableObject>() != null
                || go.GetComponent<Openable>() != null
                || go.GetComponent<Climbable>() != null
                || go.GetComponent<CrystalBehaviour>() != null
                || go.GetComponent<CorpseScript>() != null
                || go.GetComponent<LampScript>() != null
                || go.GetComponent<Heater>() != null
                || go.GetComponent<Talker>() != null          // 医疗站/充电站/商人：对话组件写 consciousness 是演出，不是伤害
                || go.GetComponent<TechballScript>() != null; // 投掷用道具，不是固定装置
        }

        /// <summary>按预制体 id 缓存危险判定：同一 prefab 的实例只做一次组件/IL 扫描。</summary>
        private static readonly Dictionary<string, bool> _hazardByPrefab = new Dictionary<string, bool>();

        private static bool HazardOf(BuildingEntity bld)
        {
            string key = string.IsNullOrEmpty(bld.id) ? bld.gameObject.name : bld.id;
            bool hazard;
            if (_hazardByPrefab.TryGetValue(key, out hazard)) return hazard;

            try { hazard = HazardScan.Damages(bld.gameObject); }
            catch (Exception e)
            {
                RenderLog.Once("EntityCache.HazardScan", e);
                hazard = LegacyHazard(bld);      // IL 扫描不可用时至少不比旧版更差
            }
            _hazardByPrefab[key] = hazard;
            return hazard;
        }

        /// <summary>
        /// 兜底判据：HazardScan 本身抛异常（反射被裁剪/IL 读不到）时退回旧版那批装置类型，
        /// 避免整层突然变空。正常路径永远走 HazardScan，这里只用于异常兜底。
        /// </summary>
        private static bool LegacyHazard(BuildingEntity bld)
        {
            return bld.GetComponent<MineScript>() != null
                || bld.GetComponent<BearTrap>() != null
                || bld.GetComponent<FanTrap>() != null
                || bld.GetComponent<SpikeStabberScript>() != null
                || bld.GetComponent<CeilingTurret>() != null
                || bld.GetComponent<GunmineScript>() != null
                || bld.GetComponent<SawbladeScript>() != null
                || bld.GetComponent<LaserDroneScript>() != null
                || bld.GetComponent<TurretScript>() != null
                || bld.GetComponent<StalactiteDropper>() != null   // 碎颅者 / 钟乳石 / 落盖菇的菌盖
                || bld.GetComponent<DamagingCrate>() != null;
        }

        private static void RefreshContainers()
        {
            Containers.Clear();

            Container[] found = UnityEngine.Object.FindObjectsOfType<Container>();
            for (int i = 0; i < found.Length; i++)
            {
                Container c = found[i];
                if (c == null) continue;
                // 玩家身上/背包里的容器（穿在身上的背包、拿在手里的箱子）不算世界容器：
                // 父链里有 Body / InventorySlot，或已被 ItemNames 记为携带物。与物品层同一个开关。
                if (ItemNames.Carried(c.transform)) continue;
                Containers.Add(new Entity
                {
                    Transform = c.transform,
                    Label = ContainerLabel(c),
                    Body = null
                });
            }

            // 「球舱」(techball)：ESP/查找都找不到它的精确原因 —— 它身上**没有 Container 组件**。
            // UnityPy 读 resources.assets 的组件表（GO path_id 5274）= Transform + SpriteRenderer +
            // Rigidbody2D + BuildingEntity(id "techball", health 300) + DamagingCrate + CircleCollider2D +
            // TechballScript + Light2D，一个 Container 都没有；而 FindObjectsOfType<Container> 是容器层的唯一来源。
            // 它也不是陷阱：IsInteractive 把 TechballScript 排除掉（见该类注释），于是它在任何层都不出现。
            // 归到容器层的依据：prefab 的 BuildingEntity.fullName = "Medical crate"、description =
            // "Has medical items in it."，运行时 BuildingEntity::Start IL_002d-0039 换成 Locale 名
            // （zh-CN.json:732 "techball": "球舱"）；TechballScript 自己没有任何物品逻辑（AsmScan members：
            // 只有 rb 字段 + 弹跳 Update），内容物走 BuildingEntity::CheckDamage 的掉落表。
            // 位置乱飞不影响 WorldToScreenPoint：位置一律取 transform.position（TechballScript::Update 只改
            // Rigidbody2D.velocity），不读 Body::rb。
            TechballScript[] balls = UnityEngine.Object.FindObjectsOfType<TechballScript>();
            for (int i = 0; i < balls.Length; i++)
            {
                TechballScript ball = balls[i];
                if (ball == null) continue;
                if (ball.GetComponent<Container>() != null) continue;   // 万一运行期又挂了 Container，别列两次
                BuildingEntity bld = ball.GetComponent<BuildingEntity>();
                Containers.Add(new Entity
                {
                    Transform = ball.transform,
                    Label = bld == null ? ball.gameObject.name : BuildingLabel(bld),
                    Body = null
                });
            }
        }

        /// <summary>
        /// 特殊水晶层（与其余表同节拍，0.5s 一次）。证据链（AsmScan + UnityPy）：
        ///   · 生成：WorldGeneration/&lt;WorldGenerateTerrain&gt;d__204::MoveNext 用 Resources.Load 取
        ///     "crystalmini"/"crystalsmall"/"crystalmedium"/"crystalbig"/"crystalmassive"（str 模式全命中），
        ///     预制体组件表 = Transform + SpriteRenderer + BuildingEntity(health 25/50/150/350/600) +
        ///     BoxCollider2D|PolygonCollider2D + CrystalBehaviour(crystalSize 0.33/0.66/1.0/1.66/3.0) + Light2D
        ///     (+ UsableObject)；corecrystal 没有 CrystalBehaviour，crystalenemy 是生物（Hostiles 层）。
        ///   · 效果：CrystalBehaviour::GenerationFinished 调 SetUpEffects；SetUpEffects IL_0001 建
        ///     List&lt;CrystalEffect&gt; effects，IL_008a GetRandomEffect 取一个，IL_00b9 effects.Add，
        ///     IL_00d5 以 Random.value &lt; 0.66 决定再加一个（所以一颗水晶 1..N 个效果）；
        ///     IL_019f-01b2 effects.Count == 0 → Destroy(gameObject)，因此「effects 非空」正是「这颗水晶带效果」，
        ///     不需要自己复制它的 Random/crystalSize/深度筛选。
        ///   · 效果名：游戏自己在 CrystalBehaviour::OnUse IL_0066-0082 对每个 effect 做
        ///     Locale::GetBuilding(effect.GetType().Name.ToLower())，这里照抄同一套映射（zh-CN.json:758-774
        ///     的 crystalirradiated/crystalgravity/… 键），取不到才退回去掉 Crystal 前缀的类型名。
        /// </summary>
        private static void RefreshCrystals()
        {
            Crystals.Clear();

            CrystalBehaviour[] found = UnityEngine.Object.FindObjectsOfType<CrystalBehaviour>();
            for (int i = 0; i < found.Length; i++)
            {
                CrystalBehaviour crystal = found[i];
                if (crystal == null) continue;

                // effects 读不到（字段改了名 / 世界还没生成完）时只显示水晶名，不隐藏整类：
                // 没有任何效果的水晶在生成期就被 Destroy（SetUpEffects IL_019f-01b2），所以留下来的
                // 实例要么带效果、要么是生成未完成或控制台刷出来的，两种都值得标出来。
                string effects = CrystalEffects(crystal);

                BuildingEntity bld = crystal.build != null ? crystal.build : crystal.GetComponent<BuildingEntity>();
                string name = bld == null ? crystal.gameObject.name : BuildingLabel(bld);
                Crystals.Add(new Entity
                {
                    Transform = crystal.transform,
                    // 名字一行、效果各占一行：Esp 的多行标签按行绘制，不再把整串压成一行喂给 Draw.Fit。
                    Label = effects.Length == 0 ? name : name + "\n" + effects,
                    Body = null
                });
            }
        }

        /// <summary>
        /// 标签里最多列几行效果名（一颗水晶可有 1..17 个效果）。超出部分折叠成一行「… +N 种」，
        /// **不截断任何名字**：Esp 的标签改成多行绘制，每行单独 Fit，长中文名（「不稳定」「温度异常」）
        /// 不会再被逐字切掉。8 行 × 行高 ≈ 上限，标签宽仍是 170px。
        /// </summary>
        private const int MaxCrystalEffectLines = 8;

        /// <summary>effects 是 private List&lt;CrystalEffect&gt;（AsmScan members CrystalBehaviour）：反射读列表，0.5s 一次。</summary>
        private static readonly FieldInfo CrystalEffectsField =
            typeof(CrystalBehaviour).GetField("effects", BindingFlags.Instance | BindingFlags.NonPublic);

        private static string CrystalEffects(CrystalBehaviour crystal)
        {
            if (CrystalEffectsField == null) return string.Empty;

            string text = string.Empty;
            try
            {
                System.Collections.IList effects = CrystalEffectsField.GetValue(crystal) as System.Collections.IList;
                if (effects == null) return string.Empty;

                int named = 0;
                for (int i = 0; i < effects.Count; i++)
                {
                    object effect = effects[i];
                    if (effect == null) continue;
                    string part = CrystalEffectName(effect.GetType());
                    if (part.Length == 0) continue;

                    named++;
                    if (named > MaxCrystalEffectLines) continue;      // 先只数，最后补一行「… +N 种」
                    text = text.Length == 0 ? part : text + "\n" + part;
                }
                if (named > MaxCrystalEffectLines) text += L.T("\n… +" + (named - MaxCrystalEffectLines) + " 种", "\n… +" + (named - MaxCrystalEffectLines) + " more");
            }
            catch (Exception e) { RenderLog.Once("EntityCache.CrystalEffects", e); }
            return text;
        }

        /// <summary>
        /// 与 CrystalBehaviour::OnUse IL_0066-0082 同一套取名：Locale::GetBuilding(类型名小写)。
        /// 注意 Locale::GetString IL_0058 在词典查不到时**返回 key 本身**（不是空串），所以「结果等于 key」
        /// 才代表没有本地化名；这时用去掉 Crystal 前缀的类型名，避免标签里出现 "crystalxxx"。
        /// </summary>
        private static string CrystalEffectName(Type type)
        {
            string key = type.Name.ToLowerInvariant();
            try
            {
                string name = ItemNames.Strip(Locale.GetBuilding(key));
                if (name.Length > 0 && !string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) return name;
            }
            catch (Exception e) { RenderLog.Once("EntityCache.CrystalEffectName", e); }

            return key.StartsWith("crystal", StringComparison.Ordinal) ? type.Name.Substring(7) : type.Name;
        }

        /// <summary>
        /// 非 Body 敌对实体（与其余表同节拍，0.5s 一次）：守卫 + 生物。
        ///
        /// AsmScan 证据链：
        ///   · 它们没有 Body。生物 prefab 由 WorldGeneration::WorldPlaceEntities 直接
        ///     Resources.Load("shadecrawler") 交给 DistributeEntities（IL_102b / IL_1c40 / IL_265e / IL_2efc）；
        ///     「暗影爬行者」= Locale 里 id 为 shadecrawler 的条目（zh-CN.json:683 "暗影爬行者" / EN.json:683 "Shade crawler"），
        ///     FindObjectsOfType&lt;Body&gt;（RefreshBodies）因此永远扫不到它们 —— 与守卫同一个漏点：有血量但不是 Body。
        ///   · 血量 = 同物体上的 BuildingEntity：SpiderHandler::Start IL_00d3 GetComponent&lt;BuildingEntity&gt;()，
        ///     IL_00df 把当时的 health 记为 maxHealth；BuildingEntity::CheckDamage IL_0000-000b 以 _health &lt; 0.5 判死。
        ///   · 「生物 vs 建筑」的游戏判据是 BuildingEntity::animal：CheckDamage IL_00c6-00dd 只在 animal 为真时
        ///     SendMessage("AnimalDeath")（接收端 SpiderHandler::AnimalDeath），TurretScript::Shoot IL_0222 用它选
        ///     animalDamage / structureDamage。animal 是 prefab 序列化值（全程序集 5 处 READ、0 处 WRITE），IL 读不到
        ///     具体 prefab 的取值，所以再补一层 SpiderHandler 兜底：挂着生物 AI 且带 BuildingEntity 的物体照样计入。
        ///   · 死亡：生物走 BuildingEntity::CheckDamage IL_0432-0438 Destroy(gameObject) 立即消失；守卫死后留下禁用了
        ///     collider 的尸体（GuardScript::Die IL_0015-001c），因此统一用 health &gt; 0 过滤，残留不超过一个刷新周期。
        ///   · 显示名 = BuildingEntity::fullName（BuildingEntity::Start IL_002d-0039 用 Locale::GetBuilding(id) 填），
        ///     即游戏内本地化名；守卫沿用既有写法 L.T("守卫","Guard")。
        /// </summary>
        private static void RefreshHostiles()
        {
            Hostiles.Clear();
            Dictionary<int, float> next = new Dictionary<int, float>();

            GuardScript[] guards = UnityEngine.Object.FindObjectsOfType<GuardScript>();
            for (int i = 0; i < guards.Length; i++)
            {
                GuardScript guard = guards[i];
                if (guard == null) continue;
                AddHostile(guard.transform, L.T("守卫", "Guard"), guard.GetComponent<BuildingEntity>(), next);
            }

            BuildingEntity[] builds = UnityEngine.Object.FindObjectsOfType<BuildingEntity>();
            for (int i = 0; i < builds.Length; i++)
            {
                BuildingEntity bld = builds[i];
                if (bld == null || !bld.animal) continue;
                AddHostile(bld.transform, BuildingLabel(bld), bld, next);
            }

            // 兜底层：animal 没勾生物的 prefab（序列化值不可从 IL 证实，见上面的注释）。
            SpiderHandler[] spiders = UnityEngine.Object.FindObjectsOfType<SpiderHandler>();
            for (int i = 0; i < spiders.Length; i++)
            {
                SpiderHandler spider = spiders[i];
                if (spider == null) continue;

                BuildingEntity bld = spider.GetComponent<BuildingEntity>();
                if (bld == null) continue;
                if (next.ContainsKey(bld.gameObject.GetInstanceID())) continue;   // 上一层已收
                AddHostile(spider.transform, BuildingLabel(bld), bld, next);
            }

            // 第三类载体：「显现体」（crystalenemy）既不是 Body，也没有 SpiderHandler / animal 标记，
            // 前两层都扫不到。预制体证据（UnityPy 读 resources.assets）：crystalenemy =
            // BuildingEntity + CrystalEnemy + Light2D + BoxCollider2D，Layer 10 (Descriptor)，
            // BuildingEntity.health = 400；CrystalEnemy 的 build 字段（private BuildingEntity build）就是血量宿主，
            // CrystalEnemy::AnimalDeath 收 BuildingEntity::CheckDamage 的 SendMessage —— 与生物同一条死亡链。
            CrystalEnemy[] crystals = UnityEngine.Object.FindObjectsOfType<CrystalEnemy>();
            for (int i = 0; i < crystals.Length; i++)
            {
                CrystalEnemy crystal = crystals[i];
                if (crystal == null) continue;

                BuildingEntity bld = crystal.GetComponent<BuildingEntity>();
                if (bld == null) continue;
                if (next.ContainsKey(bld.gameObject.GetInstanceID())) continue;
                AddHostile(crystal.transform, BuildingLabel(bld), bld, next);
            }

            _hostileMax = next;
        }

        private static void AddHostile(Transform t, string label, BuildingEntity bld, Dictionary<int, float> next)
        {
            if (t == null || bld == null) return;
            // 已经挂 Body 的实体由 RefreshBodies 负责（Body 血条 + 自瞄的 Body 分支），这里不重复列，
            // 否则同一个敌人会出现两个方框。守卫/生物 prefab 都没有 Body（GuardScript::Update IL_0001-0006
            // 直接解引用 BuildingEntity、SpiderHandler::Start IL_00d3 自己 GetComponent&lt;BuildingEntity&gt;()）。
            Body body = bld.GetComponent<Body>();
            if (body != null && body.isActiveAndEnabled) return;

            float health = bld.health;
            if (health <= 0f) return;              // 死（守卫 Die 后停在场景里 / 生物已 Destroy 则为 null 引用）

            int id = bld.gameObject.GetInstanceID();
            float top;
            _hostileMax.TryGetValue(id, out top);
            if (health > top) top = health;        // 高水位：首次见到时的血量即分母上限
            next[id] = top;

            Hostiles.Add(new Entity
            {
                Transform = t,
                Label = label,
                Body = null,
                Building = bld,
                Collider = bld.GetComponent<Collider2D>(),
                Health01 = Mathf.Clamp01(health / top)
            });
        }

        /// <summary>生物显示名：BuildingEntity::fullName（Locale::GetBuilding 的结果），空则回查 id，最后才退 prefab 名。
        /// 商人先走游戏自己的物种名（见 TraderLabel）：否则 fullName 只会给出 zh-CN.json:830 的通用「幸存者」。</summary>
        private static string BuildingLabel(BuildingEntity bld)
        {
            TraderScript trader = bld.GetComponent<TraderScript>();
            if (trader != null) return TraderLabel(trader);

            string name = ItemNames.Strip(bld.fullName);
            if (name.Length > 0) return name;

            try
            {
                if (!string.IsNullOrEmpty(bld.id))
                {
                    name = ItemNames.Strip(Locale.GetBuilding(bld.id));
                    if (name.Length > 0) return name;
                }
            }
            catch (Exception e) { RenderLog.Once("EntityCache.BuildingLabel", e); }

            return bld.gameObject == null ? string.Empty : bld.gameObject.name;
        }

        private static string ItemLabel(Item item)
        {
            // 与 ESP 共用同一套名字来源：label（改名）→ ItemInfo.fullName（本地化）→ prefab 名兜底，剥掉富文本。
            return ItemNames.Of(item);
        }

        /// <summary>
        /// 身份细分靠挂载的脚本类型判定（它们都是独立 MonoBehaviour，不是 Body 子类）。
        /// 名字顺序：守卫 / 蜘蛛（模组合成名）→ 商人（游戏自己的物种名）→ BuildingEntity::fullName
        /// →「幸存者 A/B/C」这类稳定标签。**绝不回落 prefab 名**：prefab 名是 "trader1(Clone)" 这种英文
        /// 且带 (Clone)，既不是游戏内显示名，也会在关注列表里露出来。
        /// </summary>
        private static string BodyLabel(Body body)
        {
            if (body.GetComponent<GuardScript>() != null) return L.T("守卫", "Guard");
            if (body.GetComponent<SpiderHandler>() != null) return L.T("蜘蛛", "Spider");

            TraderScript trader = body.GetComponent<TraderScript>();
            if (trader != null) return TraderLabel(trader);

            BuildingEntity bld = body.GetComponent<BuildingEntity>();
            if (bld != null)
            {
                string named = ItemNames.Strip(bld.fullName);
                if (named.Length > 0) return named;
            }

            GameObject go = body.gameObject;
            return L.T("幸存者 ", "Survivor ") + StableLetter(go == null ? null : go.name);
        }

        /// <summary>
        /// 物种表 = 游戏自己的商人命名表。证据链：
        ///   · PlayerCamera::TraderIndexToLocaleName IL_0007-0047 读 TraderScript::character，用 switch
        ///     把 0/1/2/3 分别映射成 "experiment"/"milky"/"dune"/"roza"；
        ///   · PlayerCamera::ToggleTradeMenu IL_018d-01a0 把结果交给 Locale::GetOther 填 traderNameText，
        ///     IL_01d8 再拼 "traderdsc" 取描述 —— 所以游戏内商人名 = Locale.GetOther(这张表的键)；
        ///   · Lang/zh-CN.json:1527-1532 的 other 段就是 experiment="Experiment"、milky="Milky"、
        ///     dune="Dune"（另有 experimenttraderdsc / milkytraderdsc / dunetraderdsc 描述）。
        /// </summary>
        private static readonly string[] SpeciesKeys = { "experiment", "milky", "dune", "roza" };

        /// <summary>character / charType → 本地化物种名；表外的取值返回空串（调用方再退合成标签）。</summary>
        private static string SpeciesName(int index)
        {
            if (index < 0 || index >= SpeciesKeys.Length) return string.Empty;

            string key = SpeciesKeys[index];
            try
            {
                string name = ItemNames.Strip(Locale.GetOther(key));
                // Locale::GetString IL_003c-0041 在词典里查不到时**返回键本身**，所以「等于键」才代表没有本地化名。
                if (name.Length > 0 && !string.Equals(name, key, StringComparison.Ordinal)) return name;
            }
            catch (Exception e) { RenderLog.Once("EntityCache.SpeciesName", e); }

            return key.Substring(0, 1).ToUpperInvariant() + key.Substring(1);
        }

        private static string TraderLabel(TraderScript trader)
        {
            string species = trader == null ? string.Empty : SpeciesName(trader.character);
            return species.Length > 0 ? species : L.T("幸存者", "Trader");
        }

        /// <summary>
        /// 稳定标签的字母：prefab 名尾号优先（trader1→A、trader2→B、trader3→C），没有尾号时用名字哈希取
        /// A..Z。只依赖 prefab 名，因此同一个 prefab 的实例永远是同一个字母，不会每 0.5s 跳变。
        /// </summary>
        private static string StableLetter(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return "?";

            int last = prefabName.Length - 1;
            while (last >= 0 && !char.IsDigit(prefabName[last])) last--;

            int index = -1;
            if (last >= 0)
            {
                int first = last;
                while (first > 0 && char.IsDigit(prefabName[first - 1])) first--;
                int number;
                if (int.TryParse(prefabName.Substring(first, last - first + 1), out number) && number > 0)
                    index = number - 1;
            }
            if (index < 0) index = prefabName.GetHashCode() & 0x7fffffff;   // int.MinValue 会让 Math.Abs 抛溢出

            return ((char)('A' + index % 26)).ToString();
        }

        /// <summary>
        /// 陷阱显示名。BuildingEntity::id 就是预制体名（UnityPy 读 resources.assets 的序列化字段：
        /// spikestabber 的 id 正是 "spikestabber"，skullcrusher 的 id 正是 "skullcrusher"），
        /// 所以旧装置按 id 给固定中文名（游戏给它们的本地化名大多是「老旧机械」，没信息量），
        /// 其余一律用 BuildingEntity::fullName（= Locale::GetBuilding(id)，BuildingEntity::Start IL_002d-0039）。
        /// zh-CN.json 里被本地化成「老旧机械」的 id 一共 5 个：beartrap(650)、piston(670)、jumppad(720)、
        /// spikestabber(787)、fan(792)；这 5 个全部在这里按 id 给出实际名字，否则玩家看到的永远是「老旧机械」。
        /// </summary>
        private static string TrapLabel(BuildingEntity bld)
        {
            switch (bld.id)
            {
                case "landmine": return L.T("地雷", "Mine");
                case "beartrap": return L.T("捕兽夹", "Bear trap");
                case "fan": return L.T("风扇陷阱", "Fan");
                case "spikestabber": return L.T("尖刺", "Spikes");
                case "ceilingturret": return L.T("天花板炮塔", "Ceiling turret");
                case "gunmine": return L.T("枪雷", "Gun mine");
                case "sawblade": return L.T("锯片", "Sawblade");
                case "laserdrone": return L.T("激光无人机", "Laser drone");
                case "turret": return L.T("炮塔", "Turret");
                case "coil": return L.T("线圈", "Coil");
                case "soundcannon": return L.T("音波炮", "Sound cannon");
                case "barbedwirefence": return L.T("铁丝网", "Barbed wire");
                case "glassshards": return L.T("碎玻璃", "Glass shards");
                case "piston": return L.T("活塞", "Piston");                  // id 三件套 piston/pistonleft/pistonright 共用
                case "jumppad": return L.T("弹跳板", "Jump pad");
                case "bananaplant": return L.T("香蕉草", "Banana plant");
                case "lavageyser": return L.T("岩浆间歇泉", "Lava geyser");    // zh-CN 与 geyser 共用「间歇泉」，会看不出危险
                case "spentfuel": return L.T("废弃燃料", "Spent fuel");
                case "bloodsuckerden": return L.T("吸血巢", "Blood nest");     // zh-CN.json 没有这个 id 的条目
                case "mushroomdropperpayload": return L.T("落盖菇的菌盖", "Mushroom cap");   // 菌盖是独立 BuildingEntity，无本地化名
            }

            string name = BuildingLabel(bld);
            if (name.Length > 0) return name;
            return bld.gameObject == null ? "?" : bld.gameObject.name;
        }

        private static string ContainerLabel(Container c)
        {
            int count;
            try { count = c.GetActualItemCount(); }
            catch (Exception e) { RenderLog.Once("EntityCache.ContainerCount", e); count = 0; }

            string name = c.gameObject.name;
            return count > 0 ? name + "  x" + count : name;
        }
    }

    /// <summary>
    /// 危险组件判定：读组件类型的方法体 IL，判断它「能不能直接伤害玩家」。
    ///
    /// 为什么不用类型白名单：这游戏的陷阱没有共同基类/接口（AsmScan types：旧 8 个 + TurretScript +
    /// StalactiteDropper/PistonScript/CoilScript/SoundCannon/BarbedFence/GroundGlass 全是
    /// UnityEngine.MonoBehaviour），所以「算不算陷阱」只能按行为判，不能按类名判。
    ///
    /// 判据（命中任一即危险，扫根节点 + 全部子物体）：
    ///   · stfld/stsfld 写 Limb::muscleHealth / Limb::skinHealth / Body::consciousness；
    ///   · call/callvirt WorldGeneration::CreateExplosion（地雷一类的爆炸伤害）；
    ///   · call/callvirt TurretScript::Shoot（天花板炮塔/枪雷自己没有伤害字段，走这条共用射线）；
    ///   · call/callvirt Body::Ragdoll（位移/控制类机关：活塞、弹跳板、香蕉草，见 IsDamageCall）。
    ///
    /// IL 证据（AsmScan fld：写入点 = 谁在伤害玩家）：
    ///   BearTrap::OnTriggerEnter2D、FanTrap::OnWillRenderObject、SpikeStabberScript::CheckStab、
    ///   SawbladeScript::OnCollisionEnter2D、CoilScript::Shock、SoundCannon::Update、
    ///   BarbedFence::OnTriggerEnter2D、GroundGlass::OnCollisionEnter2D、DamagingCrate::OnCollisionEnter2D、
    ///   TurretScript::Shoot、LaserDroneScript::FireShot → Limb::muscleHealth / Limb::skinHealth /
    ///   Body::consciousness；MineScript IL_004a / IL_0076 → WorldGeneration::CreateExplosion。
    ///
    /// 预制体证据（UnityPy 直接读 resources.assets 的组件表 + 序列化字段）：
    ///   skullcrusher（碎颅者）= BuildingEntity + StalactiteDropper + DamagingCrate + CircleCollider2D，
    ///     Layer 6 (Ground)，BuildingEntity.id = "skullcrusher"，health = 800；
    ///     DamagingCrate::OnCollisionEnter2D IL_014e 写 Body::consciousness、IL_0165 写 Limb::muscleHealth。
    ///   spikestabber（尖刺）= BuildingEntity + SpikeStabberScript + BoxCollider2D ×2，Layer 6 (Ground)，
    ///     id = "spikestabber"，health = 800；SpikeStabberScript::CheckStab 写三个伤害字段。
    ///
    /// 判据覆盖不到的（由 EntityCache 的两条实例判据补齐，不塞进 IL 规则）：
    ///   · 辐射型陷阱（radbarrel/spentfuel）只写 Body::radiationSickness；写成 IL 规则会把「微量辐射」的
    ///     发光蘑菇也判成陷阱 → 改按剂量阈值判（EntityCache.RadiationSource）；
    ///   · 间歇泉的 GeyserScript 只往世界的液体网格写格子，一个伤害字段都没有 → 按组件补
    ///     （EntityCache.LiquidErupter）。
    /// 副作用（已知且接受）：Ragdoll 这条会让「抓缠草 / 抓握蘑菇」（GrabberPlant）也进陷阱层 —— 它们确实会
    /// 抓住并放倒玩家，属于同一类危险，不算误报。
    ///
    /// 成本：每个「组件类型」只扫一次（Dictionary 缓存），扫描只发生在 0.5s 的陷阱刷新里，不是每帧。
    /// </summary>
    internal static class HazardScan
    {
        private static readonly Dictionary<Type, bool> ByType = new Dictionary<Type, bool>();
        private static readonly OpCode[] OneByte = new OpCode[256];
        private static readonly OpCode[] TwoByte = new OpCode[256];

        static HazardScan()
        {
            FieldInfo[] ops = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < ops.Length; i++)
            {
                OpCode op = (OpCode)ops[i].GetValue(null);
                int value = op.Value & 0xFFFF;      // OpCode.Value 是 short：双字节操作码（0xFE01）直接转 int 会是负数
                if (value < 0x100) OneByte[value] = op;
                else if ((value & 0xff00) == 0xfe00) TwoByte[value & 0xff] = op;
            }
        }

        /// <summary>
        /// 物体自己或子物体上是否有组件命中下面的 IL 判据。
        /// 子物体这一条是「老旧机械漏判」的一半原因：香蕉草的 BananaPlantSlip 挂在 slipper 子物体、
        /// 间歇泉的 GeyserScript 挂在 imbouttablow 子物体（UnityPy 读资源包的组件表）；旧实现只
        /// GetComponents&lt;MonoBehaviour&gt;() 扫根节点，这类整类漏掉。另一半是活塞/弹跳板只调 Body::Ragdoll。
        /// 代价：每个 prefab id 只扫一次（HazardOf 按 id 缓存），扫描只发生在 0.5s 的陷阱刷新里。
        /// </summary>
        internal static bool Damages(GameObject go)
        {
            if (go == null) return false;

            MonoBehaviour[] components = go.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < components.Length; i++)
            {
                MonoBehaviour c = components[i];
                if (c == null) continue;
                // 子物体里挂着的「物品」（玩家放的/容器内容）与「受害者本体」（Body/Limb）都不算机关自身：
                // Item::Defibrillate 会写 Limb::skinHealth、Body 自己的 HandleBody 会写 consciousness，
                // 把它们算进来的话，任何摆着物品的建筑都会被当成陷阱（HazardOf 还按 prefab id 缓存，会一直脏）。
                if (c is Body || c is Limb) continue;
                if (c.GetComponent<Item>() != null) continue;
                if (Inspect(c.GetType())) return true;
            }
            return false;
        }

        private static bool Inspect(Type type)
        {
            bool hazard;
            if (ByType.TryGetValue(type, out hazard)) return hazard;

            hazard = false;
            try { hazard = TypeDamages(type); }
            catch (Exception e) { RenderLog.Once("HazardScan." + type.Name, e); }
            ByType[type] = hazard;
            return hazard;
        }

        private static bool TypeDamages(Type type)
        {
            MethodInfo[] methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                                   BindingFlags.Instance | BindingFlags.Static |
                                                   BindingFlags.DeclaredOnly);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo method = methods[i];
                MethodBody body;
                try { body = method.GetMethodBody(); }
                catch (Exception) { continue; }
                if (body == null) continue;

                byte[] il;
                try { il = body.GetILAsByteArray(); }
                catch (Exception) { continue; }
                if (il == null || il.Length == 0) continue;

                if (ScanIl(method.Module, il)) return true;
            }
            return false;
        }

        private static bool ScanIl(Module module, byte[] il)
        {
            int pos = 0;
            while (pos < il.Length)
            {
                OpCode op;
                if (il[pos] == 0xFE)
                {
                    if (pos + 1 >= il.Length) return false;
                    op = TwoByte[il[pos + 1]];
                    pos += 2;
                }
                else
                {
                    op = OneByte[il[pos]];
                    pos++;
                }

                int operandPos = pos;
                int size = OperandSize(op, il, operandPos);
                if (size <= 0) size = op.OperandType == OperandType.InlineSwitch ? 4 : 0;
                if (operandPos + size > il.Length) return false;
                pos = operandPos + size;
                if (size == 0) continue;

                if (op.OperandType == OperandType.InlineField)
                {
                    if (IsDamageField(ResolveField(module, BitConverter.ToInt32(il, operandPos)))) return true;
                }
                else if (op.OperandType == OperandType.InlineMethod)
                {
                    if (IsDamageCall(ResolveMethod(module, BitConverter.ToInt32(il, operandPos)))) return true;
                }
            }
            return false;
        }

        private static int OperandSize(OpCode op, byte[] il, int pos)
        {
            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    return 0;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    return 1;
                case OperandType.InlineVar:
                    return 2;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    return 8;
                case OperandType.InlineSwitch:
                    if (pos + 4 > il.Length) return -1;
                    int count = BitConverter.ToInt32(il, pos);
                    return count < 0 || count > 4096 ? -1 : 4 + 4 * count;
                default:
                    return 4;
            }
        }

        private static FieldInfo ResolveField(Module module, int token)
        {
            try { return module.ResolveField(token); }
            catch (Exception) { return null; }
        }

        private static MethodBase ResolveMethod(Module module, int token)
        {
            try { return module.ResolveMethod(token); }
            catch (Exception) { return null; }
        }

        private static bool IsDamageField(FieldInfo field)
        {
            if (field == null) return false;
            Type owner = field.DeclaringType;
            if (owner == typeof(Limb)) return field.Name == "muscleHealth" || field.Name == "skinHealth";
            if (owner == typeof(Body)) return field.Name == "consciousness";
            return false;
        }

        private static bool IsDamageCall(MethodBase method)
        {
            if (method == null) return false;
            Type owner = method.DeclaringType;
            if (owner == typeof(WorldGeneration)) return method.Name == "CreateExplosion";
            if (owner == typeof(TurretScript)) return method.Name == "Shoot";
            // 位移/控制类机关没有伤害字段：活塞把带 Rigidbody2D 的 pushy 顶出去、弹跳板把肢体弹飞、
            // 香蕉草把人滑倒，三者都只调 Body::Ragdoll（PistonScript::Update / JumpPadScript::OnCollisionEnter2D
            // IL_0058-0063 / BananaPlantSlip::OnTriggerEnter2D IL_002c-002f）；wiki 把这一类算作陷阱
            // （位移与控制型）。Ragdoll 在程序集里有 40 个调用点，所以只在「该物体的组件」范围内认。
            if (owner == typeof(Body)) return method.Name == "Ragdoll";
            return false;
        }
    }

    /// <summary>层重建会清空 Item::allItems 并重建 PlayerCamera.body，缓存必须立刻失效。</summary>
    [HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
    internal static class EntityCacheRegenerateWorldPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            if (!EntityCache.Active) return;
            EntityCache.Invalidate();
            ItemNames.ResetCarried();   // 层重建后旧的「身上物品」id 全部失效
        }
    }
}
