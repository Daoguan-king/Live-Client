using System;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 「该物品是否由该玩家携带」的唯一判据（BigCleanup / SkipLayer 清理 / Detonate 三处共用，M11）。
    ///
    /// 判定顺序：
    ///   1) 沿 transform.parent 上溯（不设 16 层上限，只留防环保护）：命中 body.transform 即算携带；
    ///      碰到别的 Body（敌人/尸体）立即判否；
    ///   2) 兜底：公开插槽 API（Body.HoldingItem / Body.slots + GetItem）—— 万一插槽/肢体层级不在 Body 之下。
    /// 地上的物品 parent 为 null；世界箱子里物品的父链只到箱子（Container::LoadItem），不命中玩家。
    /// </summary>
    internal static class PlayerCarry
    {
        /// <summary>父链上溯的最大层数（防环保护；正常挂载最多「肢体 → 容器 → 物品」几层）。</summary>
        private const int MaxDepth = 256;

        internal static bool IsCarriedBy(Item item, Body body)
        {
            if (item == null || body == null) return false;

            Transform root = body.transform;
            if (root != null)
            {
                Transform t = item.transform;
                for (int depth = 0; t != null && depth < MaxDepth; depth++)
                {
                    if (ReferenceEquals(t, root)) return true;
                    Body owner = t.GetComponent<Body>();
                    if (owner != null && !ReferenceEquals(owner, body)) return false;
                    t = t.parent;
                }
            }

            return InSlots(item, body);
        }

        private static bool InSlots(Item item, Body body)
        {
            try
            {
                if (body.HoldingItem(item)) return true;
                InventorySlot[] slots = body.slots;
                if (slots == null) return false;
                for (int i = 0; i < slots.Length; i++)
                {
                    if (ReferenceEquals(body.GetItem(i), item)) return true;
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("PlayerCarry.Slots", e);
            }
            return false;
        }
    }
}
