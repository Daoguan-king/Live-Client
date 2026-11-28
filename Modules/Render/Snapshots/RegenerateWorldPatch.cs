using HarmonyLib;

namespace Live.Modules.Render
{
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
