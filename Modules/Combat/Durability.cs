using System;
using System.Collections.Generic;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 不掉耐久。AsmScan 复核出的、玩家自己使用 / 受击导致的耐久写入点只有两个是直接改字段的：
    /// GunScript::Fire IL_00c0–0xd9（it.condition -= conditionLossPerShot * 0.01）与
    /// Limb::DamageWearables（item.condition -= conditionLoss * wearableHitDurabilityLossMultiplier）。
    /// 这两条在 prepatch 里存下旧值、在 finalizer 里写回，等于把损失归零；
    /// 时间老化（Item::HandleDecay 的 condition -= rotSpeed * rate * deltaTime * 0.01）单独由
    /// 「也保护背包内物品」控制，默认开。
    /// 明确不动：Damageable::Damage（建筑/结构物）、BatteryItem::DrainCharge 与 WaterContainerItem::UpdateCondition
    /// （后两者的 condition 语义是电量/水量，压住会破坏玩法）。
    ///
    /// 自恢复例外（本模块曾经锁死冰敷袋的原因）：HandleDecay 只写一次 condition，
    /// 公式在 IL_0130-0151（condition -= Stats.rotSpeed * rate * deltaTime * 0.01，末尾 IL_0156-0162 Clamp01）。
    /// rotSpeed 是 ItemInfo 的公开字段，负数就代表「条件随时间上涨」：冰敷袋 icepack 在
    /// Item::SetupItems IL_2540 定义、IL_2579 写 rotSpeed = -0.9；同类还有 chestdrain IL_24e7（-0.4）、
    /// spacedrain IL_260c（-0.52）。冰敷袋每用一次掉 0.5（Item/<>c::<SetupItems>b__43_73 IL_000f-001a），
    /// 而它没有别的 condition 写入点、destroyAtZeroCondition = false（IL_2568-2569）——用空之后唯一的回血
    /// 途径就是这条负 rotSpeed，被压住就永久停在 0。
    /// 所以「保护背包」只压 rotSpeed &gt; 0 的腐坏，不压 rotSpeed &lt; 0 的自恢复——
    /// 拦的是耐久下降，不是游戏侧的回补。
    /// </summary>
    public sealed class Durability : ModuleBase
    {
        internal static bool Active;

        /// <summary>「也保护背包内物品」：背包 / 穿戴 / 容器里的玩家物品不再随时间老化腐坏。</summary>
        internal static bool ProtectContainer = true;

        private readonly BoolSetting _container;

        public Durability()
        {
            _container = Add(new BoolSetting("container", L.K("durability_also_protect_inventory_items_aging_rot"), true));
        }

        public override string Name => "Durability";

        public override string DisplayName => L.K("durability");

        public override string Description => L.K("tooltip_durability");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable()
        {
            Active = true;
            ProtectContainer = _container.Value;
            DurabilityItems.Reset();
        }

        public override void OnDisable()
        {
            Active = false;
            DurabilityItems.Reset();
        }

        public override void OnUpdate()
        {
            ProtectContainer = _container.Value;
            if (Active && ProtectContainer) DurabilityItems.Refresh();
        }
    }

    /// <summary>
    /// 玩家身上物品集合（背包槽、槽内容器子物、穿戴物及其容器），0.5 秒重建一次。
    /// Item::HandleDecay 每帧对世界上所有物品各调一次，所以这里只做 HashSet 查表。
    /// </summary>
    internal static class DurabilityItems
    {
        private const float RefreshInterval = 0.5f;

        private static readonly HashSet<Item> Owned = new HashSet<Item>();
        private static float _next;

        internal static void Reset()
        {
            Owned.Clear();
            _next = 0f;
        }

        internal static void Refresh()
        {
            if (Time.time < _next) return;
            _next = Time.time + RefreshInterval;
            Owned.Clear();

            PlayerCamera cam = PlayerCamera.main;
            Body body = cam != null ? cam.body : null;
            if (body == null) return;

            List<Item> items = body.GetAllItemsThorough();
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item != null) Owned.Add(item);
            }
        }

        internal static bool Owns(Item item) => item != null && Owned.Contains(item);
    }

    /// <summary>开枪磨损：GunScript::Fire 里唯一的 condition 写入点是 conditionLossPerShot，打前存、打后写回。</summary>
    [HarmonyPatch(typeof(GunScript), "Fire")]
    internal static class DurabilityGunPatch
    {
        private struct Saved
        {
            public Item Gun;
            public float Condition;
        }

        [HarmonyPrefix]
        private static void Prefix(GunScript __instance, out Saved __state)
        {
            __state = new Saved();
            if (!Durability.Active || __instance == null) return;
            try
            {
                Item gun = __instance.GetComponent<Item>();
                if (gun == null) return;

                PlayerCamera cam = PlayerCamera.main;
                Body body = cam != null ? cam.body : null;
                if (body == null) return;
                if (body.GetItem(body.handSlot) != gun) return;

                __state.Gun = gun;
                __state.Condition = gun.condition;
            }
            catch (Exception e)
            {
                __state = new Saved();
                CombatLog.Once("Durability.FirePrefix", e);
            }
        }

        [HarmonyFinalizer]
        private static void Finalizer(Saved __state)
        {
            if (__state.Gun == null) return;
            try
            {
                // 只回填被扣掉的部分：万一 Fire 期间游戏侧把耐久加回去了（自恢复/修复），
                // 无条件覆盖会把这份回补也一起抹掉。
                if (__state.Gun.condition < __state.Condition) __state.Gun.condition = __state.Condition;
            }
            catch (Exception e)
            {
                CombatLog.Once("Durability.FireFinalizer", e);
            }
        }
    }

    /// <summary>受击磨损：Limb::DamageWearables 只服务本肢体的装备，玩家自己的肢体直接跳过。</summary>
    [HarmonyPatch(typeof(Limb), "DamageWearables")]
    internal static class DurabilityWearablesPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Limb __instance)
        {
            if (!Durability.Active || __instance == null) return true;
            try
            {
                PlayerCamera cam = PlayerCamera.main;
                Body player = cam != null ? cam.body : null;
                Body limbBody = __instance.body;
                if (player == null || limbBody == null) return true;
                return limbBody != player;
            }
            catch (Exception e)
            {
                CombatLog.Once("Durability.WearablesPrefix", e);
                return true;
            }
        }
    }

    /// <summary>
    /// 时间老化：Item::HandleDecay 的 condition -= rotSpeed * rate * deltaTime * 0.01。
    /// Stats.decayInfo 位 16 的那一支走 BatteryItem::DrainCharge（电量语义），保留不动。
    /// </summary>
    [HarmonyPatch(typeof(Item), "HandleDecay")]
    internal static class DurabilityDecayPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Item __instance)
        {
            if (!Durability.Active || !Durability.ProtectContainer || __instance == null) return true;
            try
            {
                ItemInfo stats = __instance.Stats;
                if (stats == null) return !DurabilityItems.Owns(__instance);
                // 电量语义走 BatteryItem::DrainCharge，与耐久无关，原样放行。
                if ((stats.decayInfo & 16) != 0) return true;
                // 负 rotSpeed = 游戏侧自恢复（冰敷袋 -0.9 / 胸引流 -0.4 / 太空引流 -0.52），
                // 压住它这些物品就永远回不到满耐久。
                if (stats.rotSpeed < 0f) return true;
                return !DurabilityItems.Owns(__instance);
            }
            catch (Exception e)
            {
                CombatLog.Once("Durability.DecayPrefix", e);
                return true;
            }
        }
    }
}
