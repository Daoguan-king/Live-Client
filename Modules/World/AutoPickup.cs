using System;
using Live.Core;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 自动拾取。AsmScan 复核：
    ///   Item.allItems（public static List&lt;Item&gt;）在 Item::Start 末尾 Add、OnDestroy 里移除，
    ///   因此它同时包含"地上""在容器里""被手持"的物品，必须自行过滤：
    ///     · Item.transform.parent == null  —— 游戏 DoPickupCheck 判定"在地上"用的就是这条；
    ///     · Item.ParentContainer() == null；
    ///     · Body.HoldingItem(item) == false。
    ///   拾取判定与拾取动作都走游戏自己的方法：
    ///     · Body::DoPickupCheck(Item, Boolean noAlerts) —— IL 末尾返回 !blocked &amp;&amp; (距离 &lt; 10)，
    ///       其中 blocked 用 Physics2D.Linecast/OverlapPoint 打 "Ground" 层；noAlerts=true 时不弹提示/不画拾取线。
    ///     · Body::AutoPickUpItem(Item) —— 游戏自己的自动拾取入口（"noautopickup" 标签直接跳过；
    ///       优先塞 thighback 背包，其次 FirstEmptySlot -> PickUpItem(force:true)，再次遍历
    ///       GetSurfaceInventoryItems() 找可容纳的容器，穿戴物则穿上）。
    /// 不直接改 transform、不 Instantiate、不碰存档。
    /// </summary>
    public sealed class AutoPickup : ModuleBase
    {
        private const float Interval = 0.2f;

        private static float _nextScan;

        private readonly SliderSetting _radius;

        public AutoPickup()
        {
            _radius = Add(new SliderSetting("radius", L.T("拾取距离", "Pickup radius"), 3.0, 0.5, 10.0, 1, " m"));
        }

        public override string Name => "AutoPickup";

        public override string DisplayName => L.T("自动拾取", "Auto Pickup");

        public override string Description => L.T(
            "每 0.2 秒把范围内地上的物品收进背包（走游戏的 DoPickupCheck + AutoPickUpItem；被地面遮挡或超过 10m 的不捡）。",
            "Collects ground items inside the radius every 0.2s via the game's own DoPickupCheck + AutoPickUpItem.");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnEnable() => _nextScan = 0f;

        public override void OnDisable() => _nextScan = 0f;

        public override void OnUpdate()
        {
            if (Time.time < _nextScan) return;
            _nextScan = Time.time + Interval;
            try
            {
                Scan();
            }
            catch (Exception e)
            {
                WorldLog.Once("AutoPickup.Scan", e);
            }
        }

        private void Scan()
        {
            PlayerCamera camera = PlayerCamera.main;
            if (camera == null) return;
            Body body = camera.body;
            if (body == null) return;
            var all = Item.allItems;
            if (all == null || all.Count == 0) return;

            Vector2 self = body.transform.position;
            float radius = _radius.ValueF;

            for (int i = all.Count - 1; i >= 0; i--)
            {
                Item item = all[i];
                if (item == null) continue;
                if (item.transform.parent != null) continue;
                if (item.ParentContainer() != null) continue;
                if (body.HoldingItem(item)) continue;
                if (Vector2.Distance(item.transform.position, self) > radius) continue;
                if (!body.DoPickupCheck(item, true)) continue;
                body.AutoPickUpItem(item);
            }
        }
    }
}
