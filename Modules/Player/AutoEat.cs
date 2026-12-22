using System;
using System.Collections.Generic;
using Live.GUI;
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
    /// 名单界面是选择器面板（Live/GUI/PickerWindow.cs，名单型数据源）：设置弹层里四个「打开面板」按钮，
    /// 面板里「添加 / 行尾 ×」增删名单。持久化仍然落在原来的四个 TextSetting
    /// （foodWhite / foodBlack / fluidWhite / fluidBlack）里，键名不变，旧 INI 里的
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
            new Live.Core.SliderSetting("threshold", Live.Core.L.K("autoeat_hunger_threshold"), 30, 1, 100, 0);

        private readonly Live.Core.SliderSetting _thirst =
            new Live.Core.SliderSetting("thirst", Live.Core.L.K("autoeat_thirst_threshold"), 30, 1, 100, 0);

        private readonly Live.Core.SliderSetting _interval =
            new Live.Core.SliderSetting("interval", Live.Core.L.K("autoeat_interval"), 0.5, 0.1, 5, 1, "s");

        private readonly Live.Core.TextSetting _foodWhite =
            new Live.Core.TextSetting("foodWhite", Live.Core.L.K("autoeat_food_whitelist"), "");

        private readonly Live.Core.TextSetting _foodBlack =
            new Live.Core.TextSetting("foodBlack", Live.Core.L.K("autoeat_food_blacklist"), "");

        private readonly Live.Core.TextSetting _fluidWhite =
            new Live.Core.TextSetting("fluidWhite", Live.Core.L.K("autoeat_fluid_whitelist"), "");

        private readonly Live.Core.TextSetting _fluidBlack =
            new Live.Core.TextSetting("fluidBlack", Live.Core.L.K("autoeat_fluid_blacklist"), "");

        // 四个名单改由选择器面板维护（每个名单一个窗口，配置段 picker.AutoEat.*）。
        private readonly PickerWindow _foodWhiteWindow;
        private readonly PickerWindow _foodBlackWindow;
        private readonly PickerWindow _fluidWhiteWindow;
        private readonly PickerWindow _fluidBlackWindow;

        /// <summary>上一次解析用的原文：只有它变了才重解析（Refresh 每拍都会调）。</summary>
        private string _builtFoodWhite;
        private string _builtFoodBlack;
        private string _builtFluidWhite;
        private string _builtFluidBlack;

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

            // 四个 TextSetting 只是隐藏的存储载体（键名与默认值不变），界面由选择器面板承担。
            _foodWhite.Visible = () => false;
            _foodBlack.Visible = () => false;
            _fluidWhite.Visible = () => false;
            _fluidBlack.Visible = () => false;

            _foodWhiteWindow = new PickerWindow("AutoEat.food", new ListSource(_foodWhite, false));
            _foodBlackWindow = new PickerWindow("AutoEat.foodBlack", new ListSource(_foodBlack, false));
            _fluidWhiteWindow = new PickerWindow("AutoEat.fluid", new ListSource(_fluidWhite, true));
            _fluidBlackWindow = new PickerWindow("AutoEat.fluidBlack", new ListSource(_fluidBlack, true));

            Add(new Live.Core.ActionSetting("panelFood", () => PanelText(_foodWhite), () => _foodWhiteWindow.Toggle()));
            Add(new Live.Core.ActionSetting("panelFoodBlack", () => PanelText(_foodBlack), () => _foodBlackWindow.Toggle()));
            Add(new Live.Core.ActionSetting("panelFluid", () => PanelText(_fluidWhite), () => _fluidWhiteWindow.Toggle()));
            Add(new Live.Core.ActionSetting("panelFluidBlack", () => PanelText(_fluidBlack), () => _fluidBlackWindow.Toggle()));

            Refresh();
        }

        public override string Name => "AutoEat";

        public override string DisplayName => Live.Core.L.K("autoeat");

        public override string Description => Live.Core.L.K("tooltip_autoeat");

        public override Live.Core.ModuleCategory Category => Live.Core.ModuleCategory.Player;

        public override void OnEnable()
        {
            Active = true;
            Refresh();
            _timer = Interval;
        }

        public override void OnDisable()
        {
            Active = false;
            _foodWhiteWindow.Close();
            _foodBlackWindow.Close();
            _fluidWhiteWindow.Close();
            _fluidBlackWindow.Close();
        }

        public override void OnUpdate()
        {
            Refresh();
            try
            {
                Body body = PlayerUtil.PlayerBody;
                if (body == null) return;
                if (!body.alive) return;      // L29：尸体不再按阈值喂食消耗背包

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

            RefreshList(_foodWhite, ref FoodWhite, ref _builtFoodWhite);
            RefreshList(_foodBlack, ref FoodBlack, ref _builtFoodBlack);
            RefreshList(_fluidWhite, ref FluidWhite, ref _builtFluidWhite);
            RefreshList(_fluidBlack, ref FluidBlack, ref _builtFluidBlack);
        }

        /// <summary>原文没变就复用上一次的数组（Refresh 每拍都会调，不能每帧拆分/分配）。</summary>
        private static void RefreshList(Live.Core.TextSetting raw, ref string[] target, ref string built)
        {
            string text = raw == null ? string.Empty : raw.Value ?? string.Empty;
            if (string.Equals(text, built, StringComparison.Ordinal)) return;
            built = text;
            target = Parse(text);
        }

        private static readonly char[] Separators = { ',', '\uff0c', ';', '\uff1b' };
        private static readonly string[] NoIds = new string[0];

        /// <summary>逗号串 → 去空白、去重（忽略大小写）的 id 数组，与旧 IdPicker.Tokens 同语义。</summary>
        private static string[] Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return NoIds;

            string[] parts = text.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            List<string> ids = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string id = parts[i].Trim();
                if (id.Length == 0) continue;

                bool duplicate = false;
                for (int j = 0; j < ids.Count; j++)
                {
                    if (!string.Equals(ids[j], id, StringComparison.OrdinalIgnoreCase)) continue;
                    duplicate = true;
                    break;
                }
                if (!duplicate) ids.Add(id);
            }
            return ids.Count == 0 ? NoIds : ids.ToArray();
        }

        /// <summary>设置弹层里的入口文字：名单名（N）。</summary>
        private static string PanelText(Live.Core.TextSetting raw)
        {
            string label = raw == null ? string.Empty : raw.Label;
            return label + "（" + Parse(raw == null ? null : raw.Value).Length + "）";
        }

        // ───────────────────────── 数据源（单一分类：食物 / 液体）─────────────────────────

        /// <summary>
        /// 名单型数据源：候选是单一分类 —— 食物 = ItemDatabase 的 "food"（FindFood 的判据就是
        /// info.category == "food"），液体 = 游戏自己的液体注册表（Liquids::Registry）。
        /// 已添加列表 = 对应的隐藏 TextSetting（foodWhite / foodBlack / fluidWhite / fluidBlack，键名不变）。
        /// 没有耐久 / 数量 / 放置，「确认」显示「完成」并关窗。
        /// </summary>
        private sealed class ListSource : PickerListSource
        {
            private const int MaxEntries = 400;
            private const string FoodGroup = "food";
            private const string FluidGroup = "liquids";

            private readonly Live.Core.TextSetting _raw;
            private readonly bool _fluid;
            private readonly List<PickerEntry> _entries = new List<PickerEntry>();
            private readonly List<PickerCategory> _categories = new List<PickerCategory>();
            private int _builtVersion = int.MinValue;

            internal ListSource(Live.Core.TextSetting raw, bool fluid)
                : base(() => raw == null ? string.Empty : raw.Value,
                       text =>
                       {
                           if (raw != null) raw.Value = text;
                       })
            {
                _raw = raw;
                _fluid = fluid;
            }

            public override string Title => _raw == null ? string.Empty : _raw.Label;

            /// <summary>候选版本：食物看物品库版本，液体看注册表条目数；都叠加界面语言。</summary>
            public override int Revision
            {
                get
                {
                    if (_fluid) return (FluidCount() * 397) ^ (int)Live.Core.L.Language;
                    Live.Modules.Misc.ItemDatabase.Ensure();
                    return (Live.Modules.Misc.ItemDatabase.Version * 397) ^ (int)Live.Core.L.Language;
                }
            }

            public override IReadOnlyList<PickerCategory> Categories
            {
                get
                {
                    Ensure();
                    return _categories;
                }
            }

            public override void Search(string query, string category, List<PickerEntry> results)
            {
                if (results == null) return;
                Ensure();

                string group = _fluid ? FluidGroup : FoodGroup;
                if (!string.IsNullOrEmpty(category) && !string.Equals(category, group, StringComparison.Ordinal)) return;

                string q = query == null ? string.Empty : query.Trim();
                for (int i = 0; i < _entries.Count && results.Count < MaxEntries; i++)
                {
                    PickerEntry entry = _entries[i];
                    if (entry == null) continue;
                    if (q.Length > 0 && !Matches(entry.Id, entry.Display, q)) continue;
                    results.Add(entry);
                }
            }

            public override string[] Details(string id)
            {
                List<string> lines = new List<string>(4);
                lines.Add(DisplayOf(id));
                lines.Add(Live.Core.L.K("picker_detail_id") + "：" + (id ?? string.Empty));
                return lines.ToArray();
            }

            protected override string DisplayOf(string id)
            {
                if (string.IsNullOrEmpty(id)) return string.Empty;
                Ensure();

                for (int i = 0; i < _entries.Count; i++)
                    if (string.Equals(_entries[i].Id, id, StringComparison.Ordinal)) return _entries[i].Display;
                return id;
            }

            /// <summary>候选只在版本变化时重建（物品库建库 / 语言切换 / 换图后液体表变化）。</summary>
            private void Ensure()
            {
                int version = Revision;
                if (version == _builtVersion) return;
                _builtVersion = version;

                _entries.Clear();
                _categories.Clear();

                if (_fluid)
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
                    for (int i = 0; i < keys.Count; i++)
                    {
                        string id = keys[i];
                        _entries.Add(new PickerEntry { Id = id, Display = LiquidName(registry[id], id) });
                    }

                    _categories.Add(new PickerCategory { Id = FluidGroup, Display = Live.Core.L.K("autoeat_liquids") });
                    return;
                }

                List<Live.Modules.Misc.ItemDatabase.Entry> items = Live.Modules.Misc.ItemDatabase.Items(FoodGroup);
                if (items == null || items.Count == 0) return;

                for (int i = 0; i < items.Count; i++)
                    _entries.Add(new PickerEntry { Id = items[i].Id, Display = items[i].Display });

                _categories.Add(new PickerCategory
                {
                    Id = FoodGroup,
                    Display = Live.Modules.Misc.ItemDatabase.CategoryLabel(FoodGroup)
                });
            }

            private static int FluidCount()
            {
                try
                {
                    Dictionary<string, LiquidType> registry = Liquids.Registry;
                    return registry == null ? 0 : registry.Count;
                }
                catch (Exception) { return 0; }
            }

            private static bool Matches(string id, string display, string query)
            {
                if (display != null && display.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                return id != null && id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            }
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
