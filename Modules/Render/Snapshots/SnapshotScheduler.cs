using System;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 快照层的引用计数与节拍：决定「什么时候扫哪一层」，不拥有任何数据。
    ///
    /// 节拍（逐层的「下次刷新时间」全在这里，因为 Ensure() 一次要同时推进三层）：
    ///   · _nextRefresh  —— 整份 Refresh（物品/生物/陷阱/容器/水晶/敌对，0.5s）；
    ///   · _nextHostiles —— 只敌对层（Aim 用，0.5s）；
    ///   · _nextTraps    —— 只陷阱层（Aim 的「瞄准陷阱」用，0.5s）。
    /// Ensure() 跑完整份时把后两个也一起推到下一个周期，避免 EnsureHostiles/EnsureTraps 紧接着再扫一遍。
    /// 引用计数归零（Release）立即 Clear()：所有消费者关掉后零残留开销。
    /// </summary>
    internal static class SnapshotScheduler
    {
        private static int _users;
        private static float _nextRefresh = float.NegativeInfinity;

        /// <summary>非 Body 敌对层单独一个节拍：Aim 只关心这一层，不该为它跑整份 Refresh（物品/陷阱/容器）。</summary>
        private static float _nextHostiles = float.NegativeInfinity;

        /// <summary>陷阱层单独一个节拍：Aim 的「瞄准陷阱」只读这一层，不该为它跑整份 Refresh。</summary>
        private static float _nextTraps = float.NegativeInfinity;

        internal static bool Active => _users > 0;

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
            _nextRefresh = now + EntityCache.RefreshInterval;
            _nextHostiles = now + EntityCache.RefreshInterval;   // 这次 Refresh 已经把敌对层带上，别让 EnsureHostiles 再扫一遍
            _nextTraps = now + EntityCache.RefreshInterval;      // 陷阱层同理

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
            _nextHostiles = now + EntityCache.RefreshInterval;

            try { HostileSnapshot.Refresh(); }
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
            _nextTraps = now + EntityCache.RefreshInterval;

            try { TrapSnapshot.Refresh(); }
            catch (Exception e) { RenderLog.Once("EntityCache.RefreshTraps", e); }
        }

        private static void Clear()
        {
            ItemSnapshot.Clear();
            BodySnapshot.Clear();
            TrapSnapshot.Clear();
            ContainerSnapshot.Clear();
            CrystalSnapshot.Clear();
            HostileSnapshot.Clear();
            _nextHostiles = float.NegativeInfinity;
            _nextTraps = float.NegativeInfinity;
        }

        private static void Refresh()
        {
            Step("Items", ItemSnapshot.Refresh);
            Step("Bodies", BodySnapshot.Refresh);

            // M30：陷阱层与敌对层原来各自 FindObjectsOfType<BuildingEntity>() 一遍（每拍 2 次全场景扫描）。
            // 这里只扫一次，把同一份数组传给两层。
            BuildingEntity[] buildings = null;
            try { buildings = UnityEngine.Object.FindObjectsOfType<BuildingEntity>(); }
            catch (Exception e) { RenderLog.Once("EntityCache.Buildings", e); }

            Step("Traps", () => TrapSnapshot.Refresh(buildings));
            Step("Containers", ContainerSnapshot.Refresh);
            Step("Crystals", CrystalSnapshot.Refresh);
            Step("Hostiles", () => HostileSnapshot.Refresh(buildings));
        }

        /// <summary>
        /// 每一层各跑各的兜底：旧实现整份 Refresh 只有一个 catch，物品层（Item::allItems 里任何一个
        /// 实例的 Stats 取不到就会抛）一出异常，后面的陷阱 / 容器 / 水晶 / 敌对层整轮都不刷新。
        /// 自瞄的 EnsureTraps 只跑陷阱层、不受连坐，于是出现「自瞄锁得到、ESP 看不见」这种
        /// 同一张表两个消费者的差异 —— 差异来源是刷新顺序，不是判据。日志 key 保持 "EntityCache.Refresh" + 层名。
        /// </summary>
        private static void Step(string key, Action refresh)
        {
            try { refresh(); }
            catch (Exception e) { RenderLog.Once("EntityCache.Refresh" + key, e); }
        }
    }
}
