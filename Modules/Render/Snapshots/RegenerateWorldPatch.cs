using HarmonyLib;

namespace Live.Modules.Render
{
    /// <summary>
    /// 层重建会清空 Item::allItems 并重建 PlayerCamera.body，缓存必须立刻失效。
    /// M30：原来 Render 边界里有 3 个 RegenerateWorld Postfix（本文件、ExplosiveTimer、LockHighlight），
    /// 合并成这一个统一失效入口；其它模块（Xray / Baritone / Terraform 等）自己的 Postfix 不动，照常运行。
    /// </summary>
    [HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
    internal static class RenderRegenerateWorldPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            if (EntityCache.Active)
            {
                EntityCache.Invalidate();
                ItemNames.ResetCarried();   // 层重建后旧的「身上物品」id 全部失效
            }

            // 下面三项与 EntityCache 的引用计数无关：各自模块开着就必须立刻失效（关着时只是把节拍归零，无副作用）。
            ExplosiveTimer.Invalidate();
            LockHighlight.Invalidate();
            Fov.InvalidateOverlays();
        }
    }
}
