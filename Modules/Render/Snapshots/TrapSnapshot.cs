using System;
using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 陷阱/危险装置层（0.5s 一次）。旧实现逐个 FindObjectsOfType&lt;具体脚本&gt;，只覆盖 8 个类型，
    /// 「碎颅者」这类 BuildingEntity + 另一个危险脚本的预制体永远进不来。现在只扫一次
    /// FindObjectsOfType&lt;BuildingEntity&gt;，「是不是陷阱」交给两道判据（见 TrapRules.IsTrap / HazardScan）。
    /// </summary>
    internal static class TrapSnapshot
    {
        internal static readonly List<Entity> Traps = new List<Entity>();

        private static bool _trapsLogged;

        internal static void Refresh() => Refresh(null);

        /// <summary>M30：可由 SnapshotScheduler 传入本轮已扫好的 BuildingEntity[]（与敌对层共用一次扫描）；null 时自己扫。</summary>
        internal static void Refresh(BuildingEntity[] found)
        {
            Traps.Clear();

            if (found == null) found = UnityEngine.Object.FindObjectsOfType<BuildingEntity>();
            for (int i = 0; i < found.Length; i++)
            {
                BuildingEntity bld = found[i];
                if (bld == null) continue;
                if (!TrapRules.IsTrap(bld)) continue;

                // 瞄点/命中用：根上的 collider 优先，陷阱的碰撞体常挂在子物体（风扇/天花板炮塔）。
                Collider2D col = bld.GetComponent<Collider2D>();
                if (col == null) col = bld.GetComponentInChildren<Collider2D>();

                Traps.Add(new Entity
                {
                    Transform = bld.transform,
                    Label = EntityNames.TrapLabel(bld),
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

        internal static void Clear()
        {
            Traps.Clear();
        }
    }
}
