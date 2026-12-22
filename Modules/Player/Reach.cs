using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 隔空取物。AsmScan 复核：UsableObject::rangeMultiplier（Single，构造器默认 1）只被两处读取 ——
    /// PlayerCamera::TryPickupFromWorld 与 PlayerCamera::HandleBuildingHover，判定式都是
    /// Vector2.Distance(body.pos, usable.pos) &lt; 10f * rangeMultiplier，之后 GameObject.SendMessage("OnUse")。
    /// 但「把物品拖进背包」这条路径走的是 Body::DoPickupCheck(Item, Boolean)：
    ///   blocked = Physics2D.Linecast(body.pos, itemCenter, LayerMask("Ground"));   // 视线/墙体
    ///   close   = Vector2.Distance(item.pos, body.pos) &lt; 10f;                      // 硬编码，不受倍率影响
    ///   return !blocked &amp;&amp; close;
    /// （另有 if(blocked &amp;&amp; Physics2D.OverlapPoint(itemCenter,"Ground")) 才判定为真阻挡；
    ///  noAlerts == false 时还会弹 "alertitemblocked" / "alertitemfar"。）
    /// 所以「穿墙取物」的开关必须作用在 DoPickupCheck 上：开启后用 10f * 倍率 代替墙线判定，
    /// 隔墙也能把物品收进背包；关闭时完全走游戏原逻辑。
    /// </summary>
    public sealed class Reach : Live.Core.ModuleBase
    {
        internal static bool Active;
        internal static bool ThroughWalls;
        internal static float Multiplier = 3f;

        private static float _applied = 1f;

        private struct Original
        {
            public UsableObject Usable;
            public float Value;
        }

        /// <summary>L27：每个被本模块写过的 UsableObject 的原始 rangeMultiplier（实例 id → 原值），还原时只还仍是我们写入的值。</summary>
        private static readonly Dictionary<int, Original> Originals = new Dictionary<int, Original>();

        /// <summary>写一个实例并记下它的原值（已记过则不覆盖原值）。</summary>
        internal static void ApplyTo(UsableObject usable)
        {
            if (usable == null) return;
            int id = usable.GetInstanceID();
            Original existing;
            if (!Originals.TryGetValue(id, out existing) || existing.Usable != usable)
                Originals[id] = new Original { Usable = usable, Value = usable.rangeMultiplier };
            usable.rangeMultiplier = Multiplier;
        }

        private readonly Live.Core.SliderSetting _range =
            new Live.Core.SliderSetting("range", Live.Core.L.K("reach_range_multiplier"), 3, 1, 20, 1, "x");

        private readonly Live.Core.BoolSetting _throughWalls =
            new Live.Core.BoolSetting("throughwall", Live.Core.L.K("reach_reach_through_walls"), false);

        public Reach()
        {
            Add(_range);
            Add(_throughWalls);
        }

        public override string Name => "Reach";

        public override string DisplayName => Live.Core.L.K("reach");

        public override string Description => Live.Core.L.K("tooltip_reach");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            Active = true;
            ThroughWalls = _throughWalls.Value;
            Multiplier = (float)_range.Value;
            _applied = Multiplier;
            ApplyAll();
        }

        public override void OnDisable()
        {
            Active = false;
            ThroughWalls = false;
            RestoreAll();
        }

        public override void OnUpdate()
        {
            ThroughWalls = _throughWalls.Value;
            float want = (float)_range.Value;
            if (Math.Abs(want - _applied) < 0.001f) return;
            _applied = want;
            Multiplier = want;
            ApplyAll();
        }

        private static void ApplyAll()
        {
            try
            {
                UsableObject[] all = PlayerUtil.All<UsableObject>();
                for (int i = 0; i < all.Length; i++) ApplyTo(all[i]);
            }
            catch (Exception e)
            {
                PlayerLog.Once("Reach.ApplyAll", e);
            }
        }

        private static void RestoreAll()
        {
            try
            {
                foreach (KeyValuePair<int, Original> kv in Originals)
                {
                    UsableObject usable = kv.Value.Usable;
                    if (usable == null) continue;
                    // 只还原「当前值仍是我们写进去的那个倍率」的实例；被游戏/别人改过的不覆盖。
                    if (Math.Abs(usable.rangeMultiplier - _applied) > 0.001f) continue;
                    usable.rangeMultiplier = kv.Value.Value;
                }
                Originals.Clear();
            }
            catch (Exception e)
            {
                PlayerLog.Once("Reach.RestoreAll", e);
            }
        }
    }

    [HarmonyPatch(typeof(UsableObject), "Start")]
    internal static class ReachPatch
    {
        [HarmonyPostfix]
        private static void Postfix(UsableObject __instance)
        {
            if (!Reach.Active) return;
            try
            {
                Reach.ApplyTo(__instance);
            }
            catch (Exception e)
            {
                PlayerLog.Once("Reach.Postfix", e);
            }
        }
    }

    /// <summary>
    /// 穿墙取物：接管 Body::DoPickupCheck 的墙体/距离判定。仅在模块启用且开关打开时生效，
    /// 否则返回 true 继续执行游戏原方法（保留 alertitemblocked / alertitemfar 提示）。
    /// </summary>
    [HarmonyPatch(typeof(Body), "DoPickupCheck")]
    internal static class ReachPickupPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Body __instance, Item item, ref bool __result)
        {
            if (!Reach.Active || !Reach.ThroughWalls) return true;
            try
            {
                if (!PlayerUtil.IsPlayer(__instance) || item == null) return true;
                float range = 10f * Mathf.Max(1f, Reach.Multiplier);
                __result = Vector2.Distance(item.transform.position, __instance.transform.position) < range;
                return false;
            }
            catch (Exception e)
            {
                PlayerLog.Once("Reach.Pickup", e);
                return true;
            }
        }
    }
}
