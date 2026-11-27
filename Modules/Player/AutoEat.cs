using System;
using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 自动进食 / 饮水。AsmScan 复核：Body::hunger 与 Body::thirst 都是 public Single；
    /// Body::UseItem(Item) 只有一条路径 —— item.Stats.usable 为真时调用 Stats.useAction(body, item)，
    /// 食物委托走 Body::Eat，液体委托（Item/&lt;&gt;c::&lt;SetupItems&gt;b__43_43）走
    /// item.GetComponent&lt;WaterContainerItem&gt;().Drink(body, 50f, "drink")。
    /// 口渴字段确认为 Body::thirst（另有 liquidDrinkTime / BaseThirstRate /
    /// thirstBloodPressure 曲线，均非当前值）。食物判定沿用 ItemInfo::category == "food"；
    /// 液体物品的 category 不可靠（水壶是 "custom"/"container"），故用 WaterContainerItem 组件 +
    /// AmountOf("water") &gt; 0 判定，避免拿空瓶空转。
    /// 过滤名单：ItemInfo::fullName 是本地化显示名（可能带富文本，取 ItemNames::Strip），Item::id 是
    /// prefab 标识（如 "dynamite"），Item::label 是玩家改名；液体 key 来自
    /// WaterContainerItem::stack（List&lt;LiquidStack&gt;，LiquidStack::liquidId / amount，
    /// 见 WaterContainerItem::HasLiquid IL_0015 的 ldfld LiquidStack::liquidId）。
    /// 名单为空时行为与旧版逐条一致：吃 category=="food"、喝 AmountOf("water") &gt; 0。
    ///
    /// 名单界面改成矿透（Xray）那套选择器（Live/Modules/Misc/IdPicker.cs）：分类下拉 → 条目下拉 →
    /// 「加入 / 移出」→「清空」，另有一行只读文本回显已选内容。持久化仍然落在原来的四个
    /// TextSetting（foodWhite / foodBlack / fluidWhite / fluidBlack）里，键名不变，旧 INI 里的
    /// 逗号串（含全角逗号、分号）原样能读。候选项来源：
    ///   · 食物：ItemDatabase 的 "food" 分类（FindFood 只吃 category=="food"，见 FindFood）；
    ///   · 液体：Liquids::Registry 的 key 集合（Liquids::.cctor 注册的 water / carbonatedwater / …），
    ///     显示名同 PlayerCamera::ItemHoverDescription。
    /// </summary>
    public sealed class AutoEat : Live.Core.ModuleBase
    {
        internal static bool Active;
        internal static float HungerThreshold = 30f;
        internal static float ThirstThreshold = 30f;
        internal static float Interval = 0.5f;

        /// <summary>逗号分隔的过滤名单，已 Trim；空数组 = 不启用该名单。</summary>
        internal static string[] FoodWhite = new string[0];
        internal static string[] FoodBlack = new string[0];
        internal static string[] FluidWhite = new string[0];
        internal static string[] FluidBlack = new string[0];

        private readonly Live.Core.SliderSetting _threshold =
            new Live.Core.SliderSetting("threshold", Live.Core.L.T("饥饿阈值", "Hunger threshold"), 30, 1, 100, 0);

        private readonly Live.Core.SliderSetting _thirst =
            new Live.Core.SliderSetting("thirst", Live.Core.L.T("口渴阈值", "Thirst threshold"), 30, 1, 100, 0);

        private readonly Live.Core.SliderSetting _interval =
            new Live.Core.SliderSetting("interval", Live.Core.L.T("进食间隔", "Interval"), 0.5, 0.1, 5, 1, "s");

        private readonly Live.Core.TextSetting _foodWhite =
            new Live.Core.TextSetting("foodWhite", Live.Core.L.T("食物白名单", "Food whitelist"), "");

        private readonly Live.Core.TextSetting _foodBlack =
            new Live.Core.TextSetting("foodBlack", Live.Core.L.T("食物黑名单", "Food blacklist"), "");

        private readonly Live.Core.TextSetting _fluidWhite =
            new Live.Core.TextSetting("fluidWhite", Live.Core.L.T("液体白名单", "Fluid whitelist"), "");

        private readonly Live.Core.TextSetting _fluidBlack =
            new Live.Core.TextSetting("fluidBlack", Live.Core.L.T("液体黑名单", "Fluid blacklist"), "");

        private readonly Live.Modules.Misc.IdPicker _foodWhitePick;
        private readonly Live.Modules.Misc.IdPicker _foodBlackPick;
        private readonly Live.Modules.Misc.IdPicker _fluidWhitePick;
        private readonly Live.Modules.Misc.IdPicker _fluidBlackPick;

        private float _timer = 0.5f;

        public AutoEat()
        {
            Add(_threshold);
            Add(_thirst);
            Add(_interval);
            Add(_foodWhite);
            Add(_foodBlack);
            Add(_fluidWhite);
            Add(_fluidBlack);

            // 四个 TextSetting 现在只是隐藏的存储载体（IdPicker 会把 Visible 置 false），界面由选择器承担。
            _foodWhitePick = new Live.Modules.Misc.IdPicker("AutoEat.food", "food", _foodWhite,
                FoodSignature, BuildFoodGroups, s => Add(s));
            _foodBlackPick = new Live.Modules.Misc.IdPicker("AutoEat.foodBlack", "foodBlack", _foodBlack,
                FoodSignature, BuildFoodGroups, s => Add(s));
            _fluidWhitePick = new Live.Modules.Misc.IdPicker("AutoEat.fluid", "fluid", _fluidWhite,
                FluidSignature, BuildFluidGroups, s => Add(s));
            _fluidBlackPick = new Live.Modules.Misc.IdPicker("AutoEat.fluidBlack", "fluidBlack", _fluidBlack,
                FluidSignature, BuildFluidGroups, s => Add(s));

            Refresh();
        }

        public override string Name => "AutoEat";

        public override string DisplayName => Live.Core.L.T("自动吃喝", "Auto Eat & Drink");

        public override string Description => Live.Core.L.T(
            "饥饿或口渴低于阈值时自动使用背包里的食物 / 饮水（液体物品需含 water），不生成物品。" +
            "食物与液体各有白名单和黑名单：先选分类，再选条目，按「加入 / 移出」维护，下面的只读行回显已选内容，" +
            "「清空」一次清掉；食物候选来自物品库的 food 分类，液体候选就是游戏自己的液体表（水 / 苏打水 / 吗啡 …）。" +
            "匹配时比对物品全名、另一语言显示名、物品 id 或液体 key（大小写不敏感）；白名单非空时只吃/喝名单内的，" +
            "黑名单优先生效；两者都空则保持默认行为，旧配置里的逗号分隔名称仍然有效。",
            "Eats food and drinks water already in the inventory when hunger or thirst drop below the thresholds; no items are spawned. " +
            "Food and liquids each have a whitelist and a blacklist: pick a category, pick an entry, then use Add / Remove, " +
            "the read-only row below echoes the current selection and Clear wipes it; food entries come from the item database's " +
            "food category and liquid entries are the game's own liquid table (water, carbonated water, morphine, ...). " +
            "Names are matched against the item full name, the other language's name, the item id or the liquid key " +
            "(case-insensitive); a non-empty whitelist restricts eating/drinking to it, the blacklist wins, both empty keeps the " +
            "default behaviour, and old comma-separated configs still load.");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            Active = true;
            Refresh();
            _timer = Interval;
        }

        public override void OnDisable() => Active = false;

        public override void OnUpdate()
        {
            Refresh();
            try
            {
                Body body = PlayerUtil.PlayerBody;
                if (body == null) return;

                bool hungry = body.hunger < HungerThreshold;
                bool thirsty = body.thirst < ThirstThreshold;
                if (!hungry && !thirsty)
                {
                    _timer = Interval;
                    return;
                }

                _timer += Time.deltaTime;
                if (_timer < Interval) return;

                if (thirsty)
                {
                    Item drink = FindDrink(body);
                    if (drink != null)
                    {
                        _timer = 0f;
                        body.UseItem(drink);
                        return;
                    }
                }

                if (hungry)
                {
                    Item food = FindFood(body);
                    if (food == null) return;
                    _timer = 0f;
                    body.UseItem(food);
                }
            }
            catch (Exception e)
            {
                PlayerLog.Once("AutoEat.Update", e);
            }
        }

        private void Refresh()
        {
            HungerThreshold = _threshold.ValueF;
            ThirstThreshold = _thirst.ValueF;
            Interval = _interval.ValueF;

            Apply(_foodWhitePick, ref FoodWhite);
            Apply(_foodBlackPick, ref FoodBlack);
            Apply(_fluidWhitePick, ref FluidWhite);
            Apply(_fluidBlackPick, ref FluidBlack);
        }

        /// <summary>选择器每拍同步一次：raw 变化才重解析，数据源签名变化才重建选项；Tokens 引用不变就不换静态数组。</summary>
        private static void Apply(Live.Modules.Misc.IdPicker picker, ref string[] target)
        {
            picker.Sync();
            string[] tokens = picker.Tokens;
            if (!ReferenceEquals(tokens, target)) target = tokens;
        }

        // ───────────────────────── 选择器候选项 ─────────────────────────

        /// <summary>分组数据源版本：物品库建好（Version 非 0）或语言切换都要重建下拉项。</summary>
        private static int FoodSignature()
        {
            Live.Modules.Misc.ItemDatabase.Ensure();
            return (Live.Modules.Misc.ItemDatabase.Version * 397) ^ (int)Live.Core.L.Language;
        }

        /// <summary>食物候选项只有 "food" 分类：FindFood 的判据就是 info.category == "food"。</summary>
        private static void BuildFoodGroups(Live.Modules.Misc.IdPicker picker)
            => Live.Modules.Misc.IdPicker.AddCategory(picker, "food");

        /// <summary>液体候选项 = 游戏自己的液体注册表（Liquids::Registry，Liquids::.cctor 里 add 的 water /
        /// carbonatedwater / lrdserum / morphine …），不再靠 liquidId 猜。</summary>
        private static int FluidSignature()
        {
            int count = 0;
            try
            {
                Dictionary<string, LiquidType> registry = Liquids.Registry;
                if (registry != null) count = registry.Count;
            }
            catch (Exception e) { PlayerLog.Once("AutoEat.FluidSignature", e); }
            return (count * 397) ^ (int)Live.Core.L.Language;
        }

        private static void BuildFluidGroups(Live.Modules.Misc.IdPicker picker)
        {
            Dictionary<string, LiquidType> registry;
            try { registry = Liquids.Registry; }
            catch (Exception e)
            {
                PlayerLog.Once("AutoEat.FluidGroups", e);
                return;
            }
            if (registry == null || registry.Count == 0) return;

            List<string> keys = new List<string>(registry.Keys);
            keys.Sort(StringComparer.Ordinal);
            List<Live.Modules.Misc.IdPicker.Entry> entries = new List<Live.Modules.Misc.IdPicker.Entry>(keys.Count);
            for (int i = 0; i < keys.Count; i++)
            {
                string id = keys[i];
                entries.Add(new Live.Modules.Misc.IdPicker.Entry { Id = id, Display = LiquidName(registry[id], id) });
            }
            picker.Group(Live.Core.L.T("液体", "Liquids"), entries);
        }

        /// <summary>显示名照抄 PlayerCamera::ItemHoverDescription（IL_0229-024a）：
        /// localeFromItem 为真取 Locale::GetItem(liquidId)，否则取 Locale::GetOther(LiquidType::localeName)。</summary>
        private static string LiquidName(LiquidType type, string id)
        {
            string name = null;
            try
            {
                if (type != null) name = type.localeFromItem ? Locale.GetItem(id) : Locale.GetOther(type.localeName);
            }
            catch (Exception e) { PlayerLog.Once("AutoEat.LiquidName", e); }

            name = Live.Modules.Render.ItemNames.Strip(name);
            return name.Length == 0 ? id : name;
        }

        private static bool Eq(string a, string b) =>
            !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>名字命中：Item::label（改名）→ ItemInfo::fullName（本地化）→ Item::id（prefab 标识）→
        /// 另一语言的显示名（LocaleAliases，读游戏 Lang/*.json），全部大小写不敏感。</summary>
        private static bool NameHit(Item item, ItemInfo info, string[] list)
        {
            if (list.Length == 0) return false;
            string id = item == null ? null : item.id;
            string label = item == null ? null : Live.Modules.Render.ItemNames.Strip(item.label);
            string full = info == null ? null : Live.Modules.Render.ItemNames.Strip(info.fullName);
            for (int i = 0; i < list.Length; i++)
            {
                string key = list[i];
                if (Eq(id, key) || Eq(label, key) || Eq(full, key)) return true;
                if (Live.Modules.Misc.LocaleAliases.NameEquals(id, key)) return true;
            }
            return false;
        }

        /// <summary>液体 key 命中：逐条比对 WaterContainerItem::stack 里的 LiquidStack::liquidId。</summary>
        private static bool LiquidHit(List<LiquidStack> stack, string[] list)
        {
            if (list.Length == 0 || stack == null) return false;
            for (int i = 0; i < stack.Count; i++)
            {
                LiquidStack s = stack[i];
                if (s == null) continue;
                for (int j = 0; j < list.Length; j++)
                    if (Eq(s.liquidId, list[j])) return true;
            }
            return false;
        }

        private static Item FindFood(Body body)
        {
            InventorySlot[] slots = body.slots;
            if (slots == null) return null;
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] == null) continue;
                Item item;
                try { item = body.GetItem(i); }
                catch (Exception e) { PlayerLog.Once("AutoEat.GetItem", e); continue; }
                if (item == null) continue;
                ItemInfo info = item.Stats;
                if (info == null || !info.usable) continue;
                if (info.category != "food") continue;
                if (NameHit(item, info, FoodBlack)) continue;
                if (FoodWhite.Length > 0 && !NameHit(item, info, FoodWhite)) continue;
                return item;
            }
            return null;
        }

        private static Item FindDrink(Body body)
        {
            InventorySlot[] slots = body.slots;
            if (slots == null) return null;
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] == null) continue;
                Item item;
                try { item = body.GetItem(i); }
                catch (Exception e) { PlayerLog.Once("AutoEat.GetItem", e); continue; }
                if (item == null) continue;
                ItemInfo info = item.Stats;
                if (info == null || !info.usable) continue;
                WaterContainerItem container;
                try { container = item.GetComponent<WaterContainerItem>(); }
                catch (Exception e) { PlayerLog.Once("AutoEat.GetContainer", e); continue; }
                if (container == null) continue;
                bool allowed;
                try { allowed = DrinkAllowed(item, info, container); }
                catch (Exception e) { PlayerLog.Once("AutoEat.DrinkAllowed", e); continue; }
                if (allowed) return item;
            }
            return null;
        }

        /// <summary>黑名单优先；白名单非空时只喝名单命中且瓶里真有液体的；两者皆空时沿用 AmountOf("water") &gt; 0。</summary>
        private static bool DrinkAllowed(Item item, ItemInfo info, WaterContainerItem container)
        {
            List<LiquidStack> stack = container.stack;
            if (NameHit(item, info, FluidBlack) || LiquidHit(stack, FluidBlack)) return false;
            if (FluidWhite.Length == 0) return container.AmountOf("water") > 0f;
            if (!NameHit(item, info, FluidWhite) && !LiquidHit(stack, FluidWhite)) return false;
            return container.CurrentTotal > 0f;
        }
    }
}
