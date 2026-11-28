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
        /// <summary>血量比例 0..1，仅在 Building != null 时有意义（分母见 HostileSnapshot.Refresh 的高水位说明）。</summary>
        public float Health01;
    }
}
