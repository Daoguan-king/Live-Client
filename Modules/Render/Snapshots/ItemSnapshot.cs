using System.Collections.Generic;

namespace Live.Modules.Render
{
    /// <summary>
    /// 物品层：唯一有游戏自带全局表（Item::allItems）的一层，因此不做 FindObjectsOfType。
    /// 与其余层同一个节拍（EntityCache.RefreshInterval = 0.5s），由 SnapshotScheduler 驱动。
    /// </summary>
    internal static class ItemSnapshot
    {
        internal static readonly List<Entity> Items = new List<Entity>();

        internal static void Refresh()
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
                    Label = EntityNames.ItemLabel(item),
                    Body = null
                });
            }
        }

        internal static void Clear()
        {
            Items.Clear();
        }
    }
}
