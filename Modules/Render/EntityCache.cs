using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 实体扫描缓存（门面）：只转发，不实现。消费者用的就是这一层，接口与拆分前逐字一致。
    ///
    /// 分层（每层一个扫描器，见 Snapshots/）：
    ///   Items      ← Item::allItems（游戏自带全局表，唯一不需要 FindObjectsOfType 的一层）      ItemSnapshot
    ///   Bodies     ← FindObjectsOfType&lt;Body&gt;，剔除 PlayerCamera.main.body                    BodySnapshot
    ///   Traps      ← FindObjectsOfType&lt;BuildingEntity&gt; + TrapRules/HazardScan 两道判据       TrapSnapshot
    ///   Containers ← FindObjectsOfType&lt;Container&gt; + 球舱(TechballScript) 补扫                ContainerSnapshot
    ///   Crystals   ← FindObjectsOfType&lt;CrystalBehaviour&gt;，标签 = 水晶名 + 每个效果一行        CrystalSnapshot
    ///   Hostiles   ← GuardScript + BuildingEntity::animal + SpiderHandler + CrystalEnemy      HostileSnapshot
    /// 名字/血量派生逻辑在 EntityNames，陷阱与危险判定在 TrapRules / HazardScan，结构体 Entity 在 EntityRow。
    ///
    /// 只有 Item::allItems 是游戏自带的全局表；其余类型没有注册表，必须自己扫，因此：
    ///   · 扫描只发生在 Ensure()，最短间隔 RefreshInterval（0.5s），绝不每帧 FindObjectsOfType；
    ///   · 用引用计数（Acquire/Release）共享给 Esp / Radar / Aim / Search：全部关掉后立即清空，零残留开销；
    ///   · WorldGeneration::RegenerateWorld 会重建场景层（清空 Item::allItems、重建 PlayerCamera.body），
    ///     是唯一的缓存失效点，用 HarmonyPostfix 立即 Invalidate（即便漏掉也会在 0.5s 内自愈）。
    /// NoPhysics2D：本程序集未引用 Physics2DModule，禁止触碰 Body::rb，位置一律取 transform.position。
    /// 节拍（逐层「下次刷新时间」与 Clear）集中在 SnapshotScheduler。
    /// </summary>
    internal static class EntityCache
    {
        internal const float RefreshInterval = 0.5f;

        internal static List<Entity> Items => ItemSnapshot.Items;
        internal static List<Entity> Bodies => BodySnapshot.Bodies;
        internal static List<Entity> Traps => TrapSnapshot.Traps;
        internal static List<Entity> Containers => ContainerSnapshot.Containers;

        /// <summary>
        /// 特殊水晶层（Esp 的水晶分类）：场景里每个 CrystalBehaviour，标签 = 水晶名 + 「·」+ 效果名
        /// （效果名照抄游戏 CrystalBehaviour::OnUse 的取名方式，见 EntityNames.CrystalEffects）。
        /// </summary>
        internal static List<Entity> Crystals => CrystalSnapshot.Crystals;

        /// <summary>非 Body 敌对实体：GuardScript 守卫 + BuildingEntity::animal 生物（shadecrawler 等，见 HostileSnapshot.Refresh）。</summary>
        internal static List<Entity> Hostiles => HostileSnapshot.Hostiles;

        internal static bool Active => SnapshotScheduler.Active;

        /// <summary>玩家本体（唯一"自己"判据：与 PlayerCamera.main.body 引用相等）。</summary>
        internal static Body PlayerBody
        {
            get
            {
                PlayerCamera pc = PlayerCamera.main;
                return pc == null ? null : pc.body;
            }
        }

        internal static void Acquire() => SnapshotScheduler.Acquire();

        /// <summary>引用计数归零即 Clear()（见 SnapshotScheduler.Release）。</summary>
        internal static void Release() => SnapshotScheduler.Release();

        internal static void Invalidate() => SnapshotScheduler.Invalidate();

        internal static void Ensure() => SnapshotScheduler.Ensure();

        /// <summary>只保鲜非 Body 敌对层（Aim 用）：节流判定在 SnapshotScheduler，未到期直接返回，不扫描。</summary>
        internal static void EnsureHostiles() => SnapshotScheduler.EnsureHostiles();

        /// <summary>只保鲜陷阱层（Aim 的「瞄准陷阱」用）：节流判定在 SnapshotScheduler，未到期直接返回，不扫描。</summary>
        internal static void EnsureTraps() => SnapshotScheduler.EnsureTraps();

        /// <summary>陷阱层刷新（原 RefreshTraps）：一次性日志与判据都在 TrapSnapshot，门面不加任何节流。</summary>
        internal static void RefreshTraps() => TrapSnapshot.Refresh();

        /// <summary>敌对层刷新（原 RefreshHostiles）：高水位血量分母在 HostileSnapshot。</summary>
        internal static void RefreshHostiles() => HostileSnapshot.Refresh();

        /// <summary>水晶层刷新（原 RefreshCrystals）：effect 反射取名在 EntityNames.CrystalEffects。</summary>
        internal static void RefreshCrystals() => CrystalSnapshot.Refresh();

        internal static string ItemLabel(Item item) => EntityNames.ItemLabel(item);

        internal static void AddHostile(Transform t, string label, BuildingEntity bld, Dictionary<int, float> next)
            => HostileSnapshot.AddHostile(t, label, bld, next);
    }
}
