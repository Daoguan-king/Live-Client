using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using Live.Modules.Render;
using UnityEngine;
using GameUtils = global::Utils;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 刷物品：分类 → 物品 → 数量 全部搬进「选择器窗口」（Live/GUI/PickerWindow.cs），
    /// 模块只留两条入口与一份数据源。旧的 category / item / count 键原样保留：
    /// 分类与物品仍是落盘的两级下拉（打开面板时当作初始选中），数量仍是每个「添加」条目生成几个。
    ///
    /// AsmScan 复核（证据见 docs/MISC.md §1，本次复核命令见报告）：
    ///   · 生成入口 Utils::Create(String id, Vector2 pos, Single rot)，IL_0001 Resources::Load(id)
    ///     → IL_001c Object::Instantiate；
    ///   · 原版 spawn 命令（ConsoleScript::&lt;RegisterAllCommands&gt;b__51_4）生成后只补两件事：
    ///       Item::SetCondition(condition)（prefab 序列化耐久不是 100）、
    ///       AmmoScript::rounds = RoundToInt(maxRounds * condition)（仅 itemType == 1 的弹药类）；
    ///   · 注册由 Item::Start 自己完成（Item 上没有 Setup 方法），所以补完这两项就够。
    /// 纯主动调用，没有 Harmony 补丁：模块关闭时对游戏零影响。
    /// </summary>
    public sealed class SpawnItem : ModuleBase
    {
        /// <summary>生成点在玩家前方的距离（米）：避开玩家自身碰撞体。</summary>
        private const float SpawnDistance = 1.5f;

        /// <summary>一次生成多个时的环形散开半径，避免 N 个物品叠在同一格。</summary>
        private const float SpreadRadius = 0.35f;

        private readonly CategoryPicker _picker;
        private readonly SliderSetting _count;
        private readonly PickerWindow _window;
        private readonly List<PickerPick> _picks = new List<PickerPick>();

        /// <summary>扁平化的物品池（分类顺序 + 分类内顺序都沿用 ItemDatabase，搜索只做过滤不重排）。</summary>
        private readonly List<PickerEntry> _all = new List<PickerEntry>();

        /// <summary>与 _all 一一对应的分类 key（分类筛选只做一次字符串比较，不为每个条目存对象）。</summary>
        private readonly List<string> _allCategories = new List<string>();

        /// <summary>窗口分类行：wiki 的 10 个分类（与 CategoryPicker 同一份来源 ItemDatabase）。</summary>
        private readonly List<PickerCategory> _categories = new List<PickerCategory>();

        private int _builtVersion = int.MinValue;

        public SpawnItem()
        {
            // 键名 / 显示名不变：category / item；两级下拉走 CategoryPicker（与 Search/Xray/IdPicker 同一份）。
            // 分类、条目、数量三样都已经搬进选择器面板（分类行 / 列表 / 数量行），设置弹层里只隐藏显示：
            // category/item 仍是面板打开时的初始选中，count 仍是面板数量行的默认值，键与默认值一个没动。
            _picker = new CategoryPicker("SpawnItem", "category", L.K("spawnitem_category"),
                "item", L.K("spawnitem_item"), s => Hidden(Add(s)), PickerSignature, BuildItemGroups);
            _count = Add(new SliderSetting("count", L.K("spawnitem_amount"), 1, 1, 10, 0));
            _count.Visible = () => false;
            Add(new ActionSetting("panel", PanelText, OpenPanel));
            _window = new PickerWindow("SpawnItem", new ItemSource(this));
            SyncDatabase();
        }

        public override string Name => "SpawnItem";

        public override string DisplayName => L.K("spawnitem");

        public override string Description => L.K("tooltip_spawnitem");

        public override ModuleCategory Category => ModuleCategory.Misc;

        public override void OnEnable()
        {
            SyncDatabase();
        }

        /// <summary>模块关掉时窗口必须一起收：输入闩（HudLayer.WantsInput）不在关掉的模块背后留着。</summary>
        public override void OnDisable()
        {
            _window.Close();
            _picks.Clear();
        }

        public override void OnUpdate() => SyncDatabase();

        /// <summary>
        /// 建库是世界生成之后才可能的，这里做成版本号同步：数据库没变化时只有一次整数比较，
        /// 变化时重建分类 / 物品下拉（包括菜单里刚生成世界的那一帧）。分类序号保留（旧实现强制回 0，
        /// 是复制时的漂移：语言切换会把玩家选的分类重置），条目序号回 0（组变了，旧序号没有意义）。
        /// </summary>
        private void SyncDatabase() => _picker.Sync();

        /// <summary>设置弹层里不画（不占行高、点不到），值与配置键照旧 —— 面板从这些设置项读默认值。</summary>
        private static Live.Core.Setting Hidden(Live.Core.Setting setting)
        {
            if (setting != null) setting.Visible = () => false;
            return setting;
        }

        private static int PickerSignature()
        {
            ItemDatabase.Ensure();
            return (ItemDatabase.Version * 397) ^ (int)L.Language;
        }

        private static void BuildItemGroups(CategoryPicker picker)
        {
            int count = ItemDatabase.CategoryCount;
            for (int i = 0; i < count; i++) picker.AddItemCategory(ItemDatabase.CategoryAt(i));
        }

        // ───────────────────────── 入口 ─────────────────────────

        private string PanelText()
        {
            SyncDatabase();
            if (!Enabled) return L.K("spawnitem_disabled");
            if (PlayerBody() == null) return L.K("spawnitem_not_in_game");
            return L.K("picker_open_panel");
        }

        /// <summary>打开面板：把旧配置里选中的物品当作初始选中，玩家不用在面板里再找一次。</summary>
        private void OpenPanel()
        {
            if (!Enabled) return;

            SyncDatabase();
            _window.Select(_picker.Current.Id);
            _window.Toggle();
        }

        // ───────────────────────── 物品池 ─────────────────────────

        /// <summary>物品池只在 ItemDatabase 版本或语言变化时重建（未变化时只有一次整数比较）。</summary>
        private void EnsureAll()
        {
            ItemDatabase.Ensure();
            int version = (ItemDatabase.Version * 397) ^ (int)L.Language;
            if (version == _builtVersion) return;

            _builtVersion = version;
            _all.Clear();
            _allCategories.Clear();
            _categories.Clear();

            int categories = ItemDatabase.CategoryCount;
            for (int c = 0; c < categories; c++)
            {
                string key = ItemDatabase.CategoryAt(c);
                List<ItemDatabase.Entry> items = ItemDatabase.Items(key);
                if (items == null || items.Count == 0) continue;

                _categories.Add(new PickerCategory { Id = key, Display = ItemDatabase.CategoryLabel(key) });

                for (int i = 0; i < items.Count; i++)
                {
                    _all.Add(new PickerEntry { Id = items[i].Id, Display = items[i].Display });
                    _allCategories.Add(key);
                }
            }
        }

        private PickerEntry FindEntry(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < _all.Count; i++)
                if (string.Equals(_all[i].Id, id, StringComparison.Ordinal)) return _all[i];
            return null;
        }

        // ───────────────────────── 生成 ─────────────────────────

        private static Body PlayerBody()
        {
            PlayerCamera camera = PlayerCamera.main;
            return camera != null ? camera.body : null;
        }

        /// <summary>
        /// 生成点的「前方」= 角色当前朝向：Body::targetLookPos 是游戏自己的瞄准点（唯一写入点
        /// PlayerCamera::HandleInput，双读点 Body::Attack / HandleVisuals / GrapplingHook::Facing 都拿它当朝向）。
        /// 拿不到时退回鼠标世界坐标，再退回朝上。
        /// </summary>
        private static Vector2 AimDirection(Body body, Vector2 origin)
        {
            Vector2 delta = body.targetLookPos - (Vector3)origin;
            if (delta.sqrMagnitude > 1e-4f) return delta.normalized;

            Camera cam = Camera.main;
            if (cam != null)
            {
                Vector2 mouse = cam.ScreenToWorldPoint(Input.mousePosition);
                delta = mouse - origin;
                if (delta.sqrMagnitude > 1e-4f) return delta.normalized;
            }
            return Vector2.up;
        }

        /// <summary>多件物品均匀散开（第一件仍在正前方）；只有一件时原地生成，与旧实现一致。</summary>
        private static Vector2 Spread(Vector2 dir, int index, int count)
        {
            if (count <= 1) return Vector2.zero;
            float rad = index * (360f / count) * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            return new Vector2(dir.x * cos - dir.y * sin, dir.x * sin + dir.y * cos) * SpreadRadius;
        }

        // ───────────────────────── 数据源 ─────────────────────────

        /// <summary>物品源：ItemDatabase（分类/显示名/顺序）+ ItemInfo（明细）+ 既有 Utils.Create 生成路径。</summary>
        private sealed class ItemSource : IPickerSource
        {
            private const int MaxEntries = 400;

            private readonly SpawnItem _owner;

            internal ItemSource(SpawnItem owner) => _owner = owner;

            public string Title => L.K("spawnitem");

            /// <summary>O(1) 版本号：ItemDatabase 建好 / 换语言都会变（内部的 EnsureAll 未变时是一次整数比较）。</summary>
            public int Revision
            {
                get
                {
                    _owner.EnsureAll();
                    return _owner._builtVersion;
                }
            }

            public bool SupportsDurability => true;

            /// <summary>数量行：默认值就是模块设置里的 count（玩家在窗口里还能改 1-10）。</summary>
            public bool SupportsCount => true;

            public int DefaultCount => Mathf.Clamp(Mathf.RoundToInt(_owner._count.ValueF), 1, 10);

            public bool SupportsPlacement => true;

            public string ConfirmText => L.K("confirm");

            /// <summary>窗口分类行 = wiki 的 10 个分类；顺序与 CategoryPicker 的两级下拉完全一致。</summary>
            public IReadOnlyList<PickerCategory> Categories
            {
                get
                {
                    _owner.EnsureAll();
                    return _owner._categories;
                }
            }

            public void Search(string query, string category, List<PickerEntry> results)
            {
                _owner.EnsureAll();
                if (results == null) return;

                string q = query == null ? string.Empty : query.Trim();
                string kind = string.IsNullOrEmpty(category) ? null : category;

                List<PickerEntry> all = _owner._all;
                List<string> categories = _owner._allCategories;
                for (int i = 0; i < all.Count && results.Count < MaxEntries; i++)
                {
                    PickerEntry entry = all[i];
                    if (entry == null) continue;
                    if (kind != null && (i >= categories.Count || !string.Equals(categories[i], kind, StringComparison.Ordinal))) continue;
                    if (q.Length > 0 && !Matches(entry, q)) continue;
                    results.Add(entry);
                }
            }

            private static bool Matches(PickerEntry entry, string query)
            {
                if (entry.Display != null && entry.Display.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                return entry.Id != null && entry.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            /// <summary>
            /// 明细：全部走既有取数路径 —— 显示名用 ItemDatabase 条目（它已经做过 Locale::GetItem 兜底），
            /// 其余字段读 ItemInfo（Item::Stats 的类型本身），描述用 ItemNames.Strip 剥富文本。
            /// </summary>
            public string[] Details(string id)
            {
                List<string> lines = new List<string>(12);
                PickerEntry entry = _owner.FindEntry(id);
                lines.Add(entry != null ? entry.Display : (id ?? string.Empty));

                ItemInfo info = null;
                try
                {
                    Dictionary<string, ItemInfo> all = Item.GlobalItems;
                    if (all != null) all.TryGetValue(id, out info);
                }
                catch (Exception e) { MiscLog.Once("SpawnItem.Details", e); }

                if (info == null)
                {
                    lines.Add(L.K("picker_detail_unavailable"));
                    return lines.ToArray();
                }

                lines.Add(L.K("picker_detail_category") + "：" + ItemDatabase.CategoryLabel(info.category));

                if (info.value != 0) lines.Add(L.K("picker_detail_value") + "：" + info.value);
                if (info.weight != 0f) lines.Add(L.K("picker_detail_weight") + "：" + info.weight.ToString("0.##"));
                lines.Add(L.K("picker_detail_usable") + "：" + YesNo(info.usable || info.usableOnLimb || info.usableWithLMB));
                if (info.wearable) lines.Add(L.K("picker_detail_wearable") + "：" + YesNo(true));

                string tags = Tags(info);
                if (tags.Length > 0) lines.Add(L.K("picker_detail_tags") + "：" + tags);

                string description = ItemNames.Strip(info.description);
                if (description.Length > 0) lines.Add(L.K("picker_detail_description") + "：" + description);

                return lines.ToArray();
            }

            private static string Tags(ItemInfo info)
            {
                try
                {
                    string[] tags = info.GetTags();
                    if (tags == null || tags.Length == 0) return string.Empty;
                    return string.Join(", ", tags);
                }
                catch (Exception)
                {
                    return string.Empty;
                }
            }

            private static string YesNo(bool value) => value ? L.K("picker_yes") : L.K("picker_no");

            public IReadOnlyList<PickerPick> Picks => _owner._picks;

            /// <summary>
            /// 添加一行：数量取窗口里的数量行（打开时默认 = 模块设置里的 count）。
            /// 面板是数量的唯一入口，所以这里把窗口里的值写回 count 设置项：SliderSetting.Value 的 setter
            /// 自身会在值未变时早退、越界钳到 [1,10]，因此只有真的改了才落盘（并触发自动保存）。
            /// </summary>
            public string Add(string id, int durability, int count)
            {
                if (!_owner.Enabled) return L.K("spawnitem_disabled");
                if (string.IsNullOrEmpty(id)) return L.K("picker_no_selection");

                PickerEntry entry = _owner.FindEntry(id);
                if (entry == null) return L.K("picker_no_selection");

                _owner._count.Value = count;

                _owner._picks.Add(new PickerPick
                {
                    Id = entry.Id,
                    Display = entry.Display,
                    Durability = Mathf.Clamp(durability, 0, 100),
                    Count = Mathf.Clamp(count, 1, 10)
                });
                return string.Empty;
            }

            public void Remove(int index)
            {
                if (index < 0 || index >= _owner._picks.Count) return;
                _owner._picks.RemoveAt(index);
            }

            /// <summary>
            /// 确认：按已添加列表逐个生成。target 为 null = 玩家前方 1.5m（朝向取 targetLookPos），
            /// 非 null = 鼠标世界坐标。每件都补 SetCondition(耐久%) 与弹药 rounds（与原版 spawn 命令同一条路）。
            /// </summary>
            public string Confirm(Vector2? target)
            {
                if (!_owner.Enabled) return L.K("spawnitem_disabled");

                Body body = PlayerBody();
                if (body == null) return L.K("spawnitem_not_in_game");
                if (_owner._picks.Count == 0) return L.K("picker_nothing_added");

                int total = 0;
                for (int i = 0; i < _owner._picks.Count; i++)
                {
                    PickerPick pick = _owner._picks[i];
                    if (pick != null) total += Mathf.Max(1, pick.Count);
                }

                try
                {
                    Vector2 origin = body.transform.position;
                    Vector2 dir = AimDirection(body, origin);
                    Vector2 basePoint = target.HasValue ? target.Value : origin + dir * SpawnDistance;

                    int spawned = 0;
                    int slot = 0;

                    for (int i = 0; i < _owner._picks.Count; i++)
                    {
                        PickerPick pick = _owner._picks[i];
                        if (pick == null || string.IsNullOrEmpty(pick.Id)) continue;

                        int amount = Mathf.Clamp(pick.Count, 1, 10);
                        float condition = Mathf.Clamp01(pick.Durability / 100f);

                        if (!Resolvable(pick.Id))
                        {
                            // 解析不到的 id 直接跳过，而不是让 Utils.Create 在 Instantiate 里抛
                            // ArgumentException（那样整批都失败，日志只有一条 "The Object ... is null"）。
                            MiscLog.Once("SpawnItem.Unresolvable:" + pick.Id, new InvalidOperationException(
                                "Resources.Load returned null for id \"" + pick.Id + "\"，已跳过该条目"));
                            continue;
                        }

                        for (int n = 0; n < amount; n++)
                        {
                            Vector2 pos = basePoint + Spread(dir, slot, total);
                            slot++;

                            GameObject spawnedObject = GameUtils.Create(pick.Id, pos, 0f);
                            if (spawnedObject == null)
                            {
                                MiscLog.Once("SpawnItem.CreateNull:" + pick.Id, new InvalidOperationException(
                                    "Utils.Create returned null for id \"" + pick.Id + "\""));
                                return L.K("spawnitem_spawn_failed_see_log");
                            }

                            ApplyCondition(spawnedObject, condition);
                            spawned++;
                        }
                    }

                    return spawned == 0 ? L.K("picker_nothing_added") : string.Empty;
                }
                catch (Exception e)
                {
                    MiscLog.Once("SpawnItem.Confirm", e);
                    return L.K("spawnitem_spawn_failed_see_log");
                }
            }

            /// <summary>Utils.Create 走 Resources.Load(id) + Instantiate；id 解析不到时会在 Instantiate 抛异常。</summary>
            private static bool Resolvable(string id)
            {
                try
                {
                    return Resources.Load<GameObject>(id) != null;
                }
                catch (Exception e)
                {
                    MiscLog.Once("SpawnItem.Resolvable:" + id, e);
                    return false;
                }
            }

            /// <summary>
            /// 原版 spawn 命令生成后补的两件事（b__51_4 IL_00a5-00d3）：SetCondition(condition)，
            /// 弹药类再补 rounds = RoundToInt(maxRounds * condition)。condition 就是面板上的耐久百分比。
            /// </summary>
            private static void ApplyCondition(GameObject spawned, float condition)
            {
                Item item = spawned.GetComponent<Item>();
                if (item == null) return;

                item.SetCondition(condition);

                AmmoScript ammo = spawned.GetComponent<AmmoScript>();
                if (ammo != null && (int)ammo.itemType == 1)
                    ammo.rounds = Mathf.RoundToInt(ammo.maxRounds * condition);
            }
        }
    }
}
