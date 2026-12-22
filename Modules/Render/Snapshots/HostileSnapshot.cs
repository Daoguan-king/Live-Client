using System.Collections.Generic;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 非 Body 敌对实体（与其余表同节拍，0.5s 一次）：守卫 + 生物。
    ///
    /// AsmScan 证据链：
    ///   · 它们没有 Body。生物 prefab 由 WorldGeneration::WorldPlaceEntities 直接
    ///     Resources.Load("shadecrawler") 交给 DistributeEntities（IL_102b / IL_1c40 / IL_265e / IL_2efc）；
    ///     「暗影爬行者」= Locale 里 id 为 shadecrawler 的条目（zh-CN.json:683 "暗影爬行者" / EN.json:683 "Shade crawler"），
    ///     FindObjectsOfType&lt;Body&gt;（BodySnapshot.Refresh）因此永远扫不到它们 —— 与守卫同一个漏点：有血量但不是 Body。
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
    internal static class HostileSnapshot
    {
        internal static readonly List<Entity> Hostiles = new List<Entity>();

        /// <summary>非 Body 生物的血量分母高水位（实例 id → 见过的最大 health），每轮重建，销毁的实例自动出列。</summary>
        private static Dictionary<int, float> _hostileMax = new Dictionary<int, float>();

        internal static void Refresh() => Refresh(null);

        /// <summary>M30：可由 SnapshotScheduler 传入本轮已扫好的 BuildingEntity[]（与陷阱层共用一次扫描）；null 时自己扫。</summary>
        internal static void Refresh(BuildingEntity[] builds)
        {
            Hostiles.Clear();
            Dictionary<int, float> next = new Dictionary<int, float>();

            GuardScript[] guards = UnityEngine.Object.FindObjectsOfType<GuardScript>();
            for (int i = 0; i < guards.Length; i++)
            {
                GuardScript guard = guards[i];
                if (guard == null) continue;
                AddHostile(guard.transform, L.K("guard"), guard.GetComponent<BuildingEntity>(), next);
            }

            if (builds == null) builds = UnityEngine.Object.FindObjectsOfType<BuildingEntity>();
            for (int i = 0; i < builds.Length; i++)
            {
                BuildingEntity bld = builds[i];
                if (bld == null || !bld.animal) continue;
                AddHostile(bld.transform, EntityNames.BuildingLabel(bld), bld, next);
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
                AddHostile(spider.transform, EntityNames.BuildingLabel(bld), bld, next);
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
                AddHostile(crystal.transform, EntityNames.BuildingLabel(bld), bld, next);
            }

            _hostileMax = next;
        }

        internal static void AddHostile(Transform t, string label, BuildingEntity bld, Dictionary<int, float> next)
        {
            if (t == null || bld == null) return;
            // 已经挂 Body 的实体由 BodySnapshot.Refresh 负责（Body 血条 + 自瞄的 Body 分支），这里不重复列，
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

        internal static void Clear()
        {
            Hostiles.Clear();
            _hostileMax.Clear();
        }
    }
}
