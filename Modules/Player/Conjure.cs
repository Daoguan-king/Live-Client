using System;
using System.Collections.Generic;
using HarmonyLib;
using Live.Core;

namespace Live.Modules.Player
{
    /// <summary>
    /// 无中生有（Conjure）：合成不再检查材料，已有的材料照常扣除。默认关闭。
    /// AsmScan 复核（Assembly-CSharp.dll）的合成链路：
    ///   · 入口 PlayerCamera::TryCraft —— IL_0000-0015 取 Recipes::recipes[selectedRecipe] 直接调 Recipe::TryMake()。
    ///   · Recipe::TryMake —— IL_0000-0006 先调 GetItemsForRecipe()；返回 null 就走 IL_00cf 的失败音效并结束，
    ///     非 null 才在 IL_000f-0034 逐项 RecipeItem::UseItem(list[i])，再 IL_0036-0042 SpawnResult。
    ///   · 材料检查就在 Recipe::GetItemsForRecipe —— IL_009d-00e2 对每个 RecipeItem 调 GetMatchingItem，
    ///     任意一项返回 null 就 IL_00df-00e2 立刻返回 null（整条配方作废）。
    ///   · 同一个类里还有 Recipe::GetItemsForRecipeThorough —— IL_009d-00e0 是同一套匹配逻辑（同样的 exclusions、
    ///     同样的 destroyItem 处理），区别只在缺料时往列表里补一个 null 而不是放弃。
    ///     所以本模块直接复用游戏自己的这份实现，不复制匹配规则：材料齐全时两者结果逐项相同。
    ///   · RecipeItem::UseItem IL_0000-0008 对 null 直接 return —— 补进去的空槽位天然「不消耗」。
    /// 不刷物品：TryMake 对每个配方项最多调用一次 UseItem，且 GetItemsForRecipeThorough 的 exclusions 与游戏一致，
    /// 同一个物品不会被两个槽位重复扣除；产物只由 SpawnResult 生成一次（每按一次合成一次），没有循环。
    /// 不为负：specific 分支的扣除额就是被匹配时要求的 minimumCondition（UseItem IL_011b-012e），而匹配前提是
    /// condition &gt;= minimumCondition（GetMatchingItem IL_0126-0132），所以扣完 &gt;= 0；
    /// 质量分支扣的是「需求/实得」比例（UseItem IL_0130-0167），算术与正常合成完全一致，本模块不改它；
    /// 容器、电池的处理全走游戏原路径。
    /// </summary>
    public sealed class Conjure : ModuleBase
    {
        internal static bool Active;

        public override string Name => "Conjure";

        public override string DisplayName => L.K("conjure");

        public override string Description => L.K("tooltip_conjure");

        public override ModuleCategory Category => ModuleCategory.Player;

        public override void OnEnable()
        {
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
        }
    }

    /// <summary>
    /// 把严格版材料列表换成「宽松版」：缺的槽位是 null（不扣、不拦），不缺的槽位原样带上（照常扣）。
    /// </summary>
    [HarmonyPatch(typeof(Recipe), "GetItemsForRecipe")]
    internal static class ConjureRecipePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Recipe __instance, ref List<Item> __result)
        {
            if (!Conjure.Active) return true;
            if (__instance == null) return true;
            try
            {
                __result = __instance.GetItemsForRecipeThorough();
                return false;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Conjure.GetItemsForRecipe", e);
                return true;
            }
        }
    }
}
