using System;
using HarmonyLib;
using Live.Core;
using Live.Modules.Player;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 无视距离放置。AsmScan 复核（Assembly-CSharp.dll）：
    ///   · 废料 / 脚手架 / 攀爬绳都是 item tag "placeable"，useAction 在 Item::SetupItems 里注册：
    ///       scrapmetal      -> Item/<>c::<SetupItems>b__43_92：SetBlock(..., 3)，condition -0.25
    ///       climbingrope    -> Item/<>c::<SetupItems>b__43_94：Utils.Create("climbingropeextended", ...)
    ///       scaffoldingpack -> Item/<>c::<SetupItems>b__43_95：SetBlock(..., 21)，condition -0.01
    ///   · 三条 useAction 都用
    ///       body.transform.position + (body.targetLookPos - body.transform.position).normalized * 5f
    ///     求落点（b__43_92 IL_003f、b__43_94 IL_0033、b__43_95 IL_0032 的 ldc.r4 5）——这就是硬编码的
    ///     5 单位放置距离；PlayerCamera::HandleBlockPlaceGhost IL_0095 用同一个 5f 画预览方块。
    ///   · UsableObject::rangeMultiplier 只被 PlayerCamera::TryPickupFromWorld / HandleBuildingHover 读取
    ///     （拾取 / 使用建筑），placeable 路径完全不读它 ⇒ Reach 的倍率对放置无效，必须单独放行。
    /// 做法：启用时接管 Body::UseItemInHand（只对玩家 + 手中 placeable 物品），落点改用 targetLookPos，
    /// 预览方块用 Postfix 跟到同一落点；关闭时 Prefix 直接 return true，完全走游戏原逻辑。
    /// 不改 WorldGeneration::SetBlock，也不放行地形合法性（GetBlock > 0 仍然拒绝）。
    /// </summary>
    public sealed class NoPlaceLimit : ModuleBase
    {
        internal static bool Active;
        internal static bool IncludeRope = true;

        // 方块 id 与耐久消耗与 Item::SetupItems 里的 useAction 一致。
        private const ushort ScrapBlock = 3;
        private const ushort ScaffoldingBlock = 21;
        private const float ScrapCost = 0.25f;
        private const float ScaffoldingCost = 0.01f;
        private const float RopeCost = 0.501f;

        private readonly BoolSetting _rope;

        public NoPlaceLimit()
        {
            _rope = Add(new BoolSetting("rope", L.T("同时放行攀爬绳", "Also ignore rope range"), true));
        }

        public override string Name => "NoPlaceLimit";

        public override string DisplayName => L.T("无视距离放置", "Ignore Placement Range");

        public override string Description => L.T(
            "用废料 / 脚手架 / 攀爬绳放置时不再受 5 单位距离限制：落点改为光标所指位置，预览方块同步跟随。" +
            "只对玩家生效；关闭后恢复游戏原版的 5 单位放置。",
            "Removes the 5-unit placement range for scrap, scaffolding and climbing ropes: blocks land where the cursor points " +
            "and the preview follows. Player only; disabling restores the game's original 5-unit placement.");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnEnable()
        {
            Active = true;
            IncludeRope = _rope.Value;
        }

        public override void OnDisable()
        {
            Active = false;
        }

        public override void OnUpdate()
        {
            IncludeRope = _rope.Value;
        }

        /// <summary>与游戏 useAction 相同的 Ground 线检测，但终点是 targetLookPos 而不是 5 单位。</summary>
        internal static Vector2 PointAtCursor(Body body)
        {
            Vector2 start = body.transform.position;
            Vector2 target = body.targetLookPos;
            RaycastHit2D hit = Physics2D.Linecast(start, target, LayerMask.GetMask("Ground"));
            if (hit) target = hit.point + hit.normal * 0.2f;
            return target;
        }

        /// <summary>返回 true 表示这次使用已被本模块处理，Prefix 应跳过游戏原方法。</summary>
        internal static bool TryPlace(Body body)
        {
            if (body == null || !body.conscious || !PlayerUtil.IsPlayer(body)) return false;
            int slot = body.handSlot;
            if (!body.HoldingItem(slot)) return false;
            Item item = body.GetItem(slot);
            if (item == null || item.Stats == null) return false;
            if (!item.Stats.usable || !item.Stats.usableWithLMB) return false;
            if (!item.Stats.HasTag("placeable")) return false;
            if (!body.canPlaceBlock) return false;

            WorldGeneration world = WorldGeneration.world;
            if (world == null || !world.worldExists) return false;

            string id = item.id;
            if (id == "scrapmetal")
            {
                if (item.condition < 0.24f) return false;
                Vector2 point = PointAtCursor(body);
                if (!PlaceBlock(world, point, ScrapBlock)) return true;
                item.condition -= ScrapCost;
                Finish(body, item, point, "scrapmetal");
                return true;
            }
            if (id == "scaffoldingpack")
            {
                Vector2 point = PointAtCursor(body);
                if (!PlaceBlock(world, point, ScaffoldingBlock)) return true;
                item.condition -= ScaffoldingCost;
                Finish(body, item, point, "scrapmetal");
                return true;
            }
            if (id == "climbingrope" && IncludeRope)
            {
                PlaceRope(body, item);
                return true;
            }
            return false;
        }

        private static bool PlaceBlock(WorldGeneration world, Vector2 point, ushort block)
        {
            Vector2Int pos = world.WorldToBlockPos(point);
            if (world.GetBlock(pos) > 0) return false;
            world.SetBlock(pos, block);
            return true;
        }

        /// <summary>攀爬绳：镜像 b__43_94，只把落点从 5 单位换成光标位置。</summary>
        private static void PlaceRope(Body body, Item item)
        {
            Vector2 point = PointAtCursor(body);
            RaycastHit2D down = Physics2D.Linecast(point, point + Vector2.down * 25f, LayerMask.GetMask("Ground"));
            Vector2 floor = down ? down.point : point + Vector2.down * 25f;

            GameObject rope = global::Utils.Create("climbingropeextended", point, 0f);
            if (rope == null) return;

            Climbable climb = rope.GetComponent<Climbable>();
            if (climb != null)
            {
                climb.points.Add(floor);
                climb.points.Add(point);
            }
            if (rope.transform.childCount > 0)
            {
                Transform child = rope.transform.GetChild(0);
                child.localScale = (Vector3)new Vector2(1f, Vector2.Distance(point, floor) / 25f);
            }

            item.condition -= RopeCost;
            if (item.condition <= 0f) body.attackCooldown = 0.5f;
            Sound.Play("ropeplace", point, false, true, null, 1f, 1f, false, false);
        }

        private static void Finish(Body body, Item item, Vector2 point, string sound)
        {
            if (item.condition <= 0f) body.attackCooldown = 0.5f;
            Sound.Play(sound, point, false, true, null, 1f, 1f, false, false);
        }
    }

    /// <summary>放置入口：只接管玩家手里的 placeable 物品，其它使用（吃喝、医疗、攻击）原样放行。</summary>
    [HarmonyPatch(typeof(Body), "UseItemInHand")]
    internal static class NoPlaceLimitUsePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Body __instance)
        {
            if (!NoPlaceLimit.Active) return true;
            try
            {
                return !NoPlaceLimit.TryPlace(__instance);
            }
            catch (Exception e)
            {
                WorldLog.Once("NoPlaceLimit.Use", e);
                return true;
            }
        }
    }

    /// <summary>预览方块跟随光标；原方法先把方块放到 5 单位处，这里在 Postfix 里改到同一落点。</summary>
    [HarmonyPatch(typeof(PlayerCamera), "HandleBlockPlaceGhost")]
    internal static class NoPlaceLimitGhostPatch
    {
        [HarmonyPostfix]
        private static void Postfix(PlayerCamera __instance)
        {
            if (!NoPlaceLimit.Active) return;
            try
            {
                if (__instance == null || __instance.placeSquare == null || !__instance.placeSquare.enabled) return;
                Body body = __instance.body;
                if (body == null || !PlayerUtil.IsPlayer(body)) return;
                WorldGeneration world = WorldGeneration.world;
                if (world == null || !world.worldExists) return;
                Vector2 point = NoPlaceLimit.PointAtCursor(body);
                __instance.placeSquare.transform.position = world.BlockToWorldPos(world.WorldToBlockPos(point));
            }
            catch (Exception e)
            {
                WorldLog.Once("NoPlaceLimit.Ghost", e);
            }
        }
    }
}