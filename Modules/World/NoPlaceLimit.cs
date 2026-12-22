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

        /// <summary>
        /// 可放置物品表（L14）：物品 id / 目标方块 id / 耐久消耗 / 放置音效集中一处。
        /// 方块 id 与耐久消耗与 Item::SetupItems 里的 useAction 一致；耐久门槛 = 消耗（不再出现 0.24 放行 0.25 扣成负数）。
        /// </summary>
        private struct PlaceableSpec
        {
            internal string ItemId;
            internal ushort BlockId;   // 0 = 不走 SetBlock（攀爬绳另走 Climbable）
            internal float Cost;
            internal string Sound;
            internal bool Rope;
        }

        private static readonly PlaceableSpec[] Specs =
        {
            new PlaceableSpec { ItemId = "scrapmetal", BlockId = 3, Cost = 0.25f, Sound = "scrapmetal" },
            new PlaceableSpec { ItemId = "scaffoldingpack", BlockId = 21, Cost = 0.01f, Sound = "scrapmetal" },
            new PlaceableSpec { ItemId = "climbingrope", Cost = 0.501f, Rope = true },
        };

        private static WorldGeneration _validatedWorld;

        private readonly BoolSetting _rope;

        public NoPlaceLimit()
        {
            _rope = Add(new BoolSetting("rope", L.K("noplacelimit_also_ignore_rope_range"), true));
        }

        public override string Name => "NoPlaceLimit";

        public override string DisplayName => L.K("noplacelimit");

        public override string Description => L.K("tooltip_noplacelimit");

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

            ValidateSpecs(world);
            PlaceableSpec spec = FindSpec(item.id);
            if (spec.ItemId == null) return false;

            if (spec.Rope)
            {
                if (!IncludeRope) return false;
                PlaceRope(body, item, spec.Cost);
                return true;
            }

            if (item.condition < spec.Cost) return false;   // 门槛 = 消耗：放置后不会扣成负数
            Vector2 point = PointAtCursor(body);
            if (!PlaceBlock(world, point, spec.BlockId)) return true;
            item.condition -= spec.Cost;
            Finish(body, item, point, spec.Sound);
            return true;
        }

        private static PlaceableSpec FindSpec(string id)
        {
            for (int i = 0; i < Specs.Length; i++)
                if (string.Equals(Specs[i].ItemId, id, StringComparison.Ordinal)) return Specs[i];
            return default(PlaceableSpec);
        }

        /// <summary>每个世界校验一次：方块表里查不到目标 id 就记一条日志（GetBlockInfo 启动校验，L14）。</summary>
        private static void ValidateSpecs(WorldGeneration world)
        {
            if (ReferenceEquals(world, _validatedWorld)) return;
            _validatedWorld = world;
            try
            {
                for (int i = 0; i < Specs.Length; i++)
                {
                    PlaceableSpec spec = Specs[i];
                    if (spec.BlockId == 0) continue;
                    if (world.GetBlockInfo(spec.BlockId) != null) continue;
                    WorldLog.Once("NoPlaceLimit.Spec." + spec.ItemId,
                        new MissingFieldException("BlockInfo for placeable block id " + spec.BlockId + " (" + spec.ItemId + ") not found"));
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("NoPlaceLimit.Validate", e);
            }
        }

        private static bool PlaceBlock(WorldGeneration world, Vector2 point, ushort block)
        {
            Vector2Int pos = world.WorldToBlockPos(point);
            if (world.GetBlock(pos) > 0) return false;
            world.SetBlock(pos, block);
            return true;
        }

        /// <summary>攀爬绳：镜像 b__43_94，只把落点从 5 单位换成光标位置。</summary>
        private static void PlaceRope(Body body, Item item, float cost)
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

            item.condition -= cost;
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