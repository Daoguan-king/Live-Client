using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using Live.Modules.Misc;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 大扫除：按半径 + 指定 id 清理世界里的物品（默认清「弹壳」）。
    ///
    /// 证据（AsmScan，Assembly-CSharp.dll）：
    ///   · 物品全局清单 = <c>Item::allItems</c>（public static List&lt;Item&gt;，members "Item"）：
    ///     <c>Item::Start</c> IL_0048-004e 把自身 Add 进表，<c>Item::OnDestroy</c> IL_0000-000b 再 Remove
    ///     ⇒ 运行时表里永远是活着的物品，销毁后自动摘掉。
    ///   · 物品 id = <c>Item::id</c>（public String），与 <c>Item::GlobalItems</c> 的 Key、
    ///     <c>Utils::Create(String id, Vector2 pos, Single rot)</c> 的入参是同一套键（见 ItemDatabase 注释）。
    ///   · 位置 = <c>item.transform.position</c>：世界物品都是 <c>Object::Instantiate(prefab, Vector3, Quaternion)</c>
    ///     生成的无父物体（WorldGeneration::DistributeEntities IL_01a9、Utils::Create IL_001c），
    ///     所以 transform.position 就是世界坐标，不需要 WorldToBlockPos 换算。
    ///   · 「弹壳」的 id 是 <c>"casing"</c>：GunScript::Update IL_0251 ldstr "casing" → Resources.Load → Instantiate
    ///     （枪机抛壳时生成），Item::GlobalItems 里 category = "custom"、显示名「弹壳」
    ///     （SaveEditor/work/data/items.json: id "casing" / name "弹壳"）。
    ///
    /// 删除方式：<c>UnityEngine.Object.Destroy(item.gameObject)</c>，理由：
    ///   · 这就是游戏自己的物品销毁路径 —— Item::Update IL_016f-0175（耐久归零）与
    ///     WorldGeneration/&lt;Clear&gt;d__171::MoveNext IL_00c7-00ce 都是 "Destroy(item.gameObject)"，
    ///     销毁后 Item::OnDestroy 负责把它从 allItems 摘掉；
    ///   · 不走 <c>Container::ContainerBroke()</c>（Item::Update IL_00bb-00cc 的容器分支）：那条路径会把
    ///     容器里的东西 Unload 到地上（Container::UnloadItem 会 SetParent 到世界），等于把垃圾换个地方留下；
    ///     容器 GameObject 被销毁时其内部物品随层级一起销毁，不会再留在地上。
    ///   · 不走 <c>Body::PickUpItem</c> 之类的拾取路径：那会把物品塞进玩家身上，与「清理」语义相反。
    ///
    /// 选择界面：原来的两级下拉 + 加入/移出/清空（IdPicker）已换成与刷物品/刷生物同一个
    /// <see cref="PickerWindow"/>（分类行 = 物品库的 10 个分类，条目列表点「添加」进已添加列表，
    /// 行尾 × 或「删除」移出）。落盘仍然是旧键 <c>targets</c>（逗号串，默认 "casing"），
    /// 旧配置一字不改就能读回来；面板自己记住位置/尺寸（picker.BigCleanup.*）。
    ///
    /// 边界：
    ///   · 只在点击「立即清理」时扫一次 <c>Item::allItems</c>，不做每帧扫描（OnUpdate 已无选择器可同步）。
    ///   · 玩家携带物一律跳过：手上/背上/腰上/背包里的物品 parent 链最终都落到
    ///     <c>PlayerCamera.main.body.transform</c>（Body::PickUpItem / Body::WearWearable 用 Transform::SetParent 挂到肢体），
    ///     这里沿 parent 上溯，命中玩家 transform 就跳过；容器里的物品同理（Container::LoadItem set_parent 到容器）。
    ///   · 半径按物品中心点的 2D 距离算（米）；容器内部的物品用的是容器中心点，两者一起被选/被清。
    ///   · 目标 id 为空时不做任何事（空名单 = 不动，避免误清全场）。
    ///   · 危险操作：与跳层一致的两步确认 —— 先勾 ① 解锁，再点 ② 立即清理；每次执行后自动回到锁定状态。
    /// </summary>
    public sealed class BigCleanup : ModuleBase
    {
        /// <summary>targets 里允许的分隔符（与旧 IdPicker 同一批，中文全角也认）。</summary>
        private static readonly char[] Separators = { ',', '\uff0c', ';', '\uff1b' };

        private readonly SliderSetting _radius;
        private readonly TextSetting _targets;
        private readonly BoolSetting _arm;
        private readonly PickerWindow _window;
        private readonly List<PickerPick> _picks = new List<PickerPick>();

        // ── 候选池（物品库的扁平副本 + 分类行），只在物品库版本 / 语言变化时重建 ──
        private readonly List<PickerEntry> _all = new List<PickerEntry>();
        private readonly List<string> _allCategories = new List<string>();
        private readonly List<PickerCategory> _categories = new List<PickerCategory>();
        private int _poolVersion = int.MinValue;

        /// <summary>已解析的 targets 原文：只有它变了才重解析（窗口每帧都会读一次 Picks/Revision）。</summary>
        private string _builtRaw;

        public BigCleanup()
        {
            _radius = Add(new SliderSetting("radius", L.K("bigcleanup_radius"), 20.0, 1.0, 100.0, 1, "m"));

            // 旧键与默认值原样保留：界面挪进选择器窗口，targets 仍是唯一的落盘载体（逗号串）。
            _targets = Add(new TextSetting("targets", L.K("bigcleanup_targets"), "casing"));
            _targets.Visible = () => false;

            _window = new PickerWindow("BigCleanup", new TargetSource(this));
            Add(new ActionSetting("panel", PanelText, OpenPanel));

            _arm = Add(new BoolSetting("arm", L.K("bigcleanup_1_unlock_cleanup"), false));
            Add(new ActionSetting("clean", CleanText, Clean));
        }

        public override string Name => "BigCleanup";

        public override string DisplayName => L.K("bigcleanup");

        public override string Description => L.K("tooltip_bigcleanup");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnDisable()
        {
            _arm.Value = false;
            _window.Close();
        }

        private string PanelText()
        {
            if (!Enabled) return L.K("bigcleanup_disabled");
            if (PlayerBody() == null) return L.K("bigcleanup_not_in_game");
            SyncPicks();
            return L.K("picker_open_panel") + "（" + _picks.Count + "）";
        }

        private void OpenPanel()
        {
            if (!Enabled) return;
            SyncPicks();
            _window.Toggle();
        }

        private string CleanText()
        {
            if (!Enabled) return L.K("bigcleanup_disabled");
            if (PlayerBody() == null) return L.K("bigcleanup_not_in_game");
            if (!_arm.Value) return L.K("bigcleanup_1_tick_to_unlock");
            return L.T("② 立即清理 " + _radius.DisplayValue + " 内的目标", "2) Clean targets within " + _radius.DisplayValue);
        }

        /// <summary>点击时扫一次：Item::allItems 快照 → id 命中 → 半径内 → 非玩家携带 → Destroy。</summary>
        private void Clean()
        {
            if (!Enabled) return;
            SyncPicks();

            Body body = PlayerBody();
            if (body == null)
            {
                Notifications.Show(L.K("bigcleanup_not_in_game"), false);
                return;
            }
            if (!_arm.Value)
            {
                Notifications.Show(L.K("bigcleanup_tick_to_unlock_first"), false);
                return;
            }

            string[] ids = Tokens();
            if (ids.Length == 0)
            {
                Notifications.Show(L.K("bigcleanup_no_targets_add_ids_with_the_picker"), false);
                return;
            }

            // 每次点击都要重新解锁：清一次之后立刻回到锁定状态，手滑连点不会连清两轮。
            _arm.Value = false;

            Vector2 origin = body.transform.position;
            Transform player = body.transform;
            float radius = _radius.ValueF;
            float sqrRadius = radius * radius;

            int removed = 0;
            try
            {
                List<Item> all = Item.allItems;
                if (all != null && all.Count > 0)
                {
                    // 快照：Destroy 会改 allItems（Item::OnDestroy），不能在原表上迭代。
                    Item[] snapshot = all.ToArray();
                    for (int i = 0; i < snapshot.Length; i++)
                    {
                        Item item = snapshot[i];
                        if (item == null) continue;
                        if (!IsTarget(item.id, ids)) continue;
                        if (IsCarried(item.transform, player)) continue;
                        Vector2 pos = item.transform.position;
                        if ((pos - origin).sqrMagnitude > sqrRadius) continue;
                        UnityEngine.Object.Destroy(item.gameObject);
                        removed++;
                    }
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("BigCleanup.Clean", e);
                Notifications.Show(L.K("bigcleanup_cleanup_failed_see_log"), false);
                return;
            }

            LivePlugin.Log?.LogInfo("[World] BigCleanup: destroyed " + removed + " item(s) within " +
                radius.ToString("0.0") + "m (" + ids.Length + " target id(s))");
            Notifications.Show(L.T(
                "已清理 " + removed + " 个物品（" + radius.ToString("0.0") + " 米内）",
                "Removed " + removed + " item(s) within " + radius.ToString("0.0") + " m"), removed > 0);
        }

        /// <summary>唯一「自己」判据：PlayerCamera.main.body（与 SpawnItem / SkipLayer 一致，不按 tag 猜）。</summary>
        private static Body PlayerBody()
        {
            PlayerCamera camera = PlayerCamera.main;
            return camera != null ? camera.body : null;
        }

        private static bool IsTarget(string id, string[] ids)
        {
            if (string.IsNullOrEmpty(id)) return false;
            for (int i = 0; i < ids.Length; i++)
                if (string.Equals(id, ids[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// 玩家携带物：沿 parent 上溯命中玩家 transform 即算（Body::PickUpItem / WearWearable 用
        /// Transform::SetParent 挂到肢体，Container::LoadItem 挂到容器，容器再挂到玩家身上）。
        /// 深度封顶 16 层：正常挂载最多「肢体 → 容器 → 物品」三层，超过就是世界里的物体。
        /// </summary>
        private static bool IsCarried(Transform item, Transform player)
        {
            if (item == null || player == null) return false;
            Transform t = item;
            for (int depth = 0; depth < 16 && t != null; depth++)
            {
                if (t == player) return true;
                t = t.parent;
            }
            return false;
        }

        // ───────────────────────── 目标名单（targets ↔ 已添加列表）─────────────────────────

        /// <summary>已添加列表 → targets 逗号串（旧键原样写回，配置面板/旧存档都能读）。</summary>
        private void Flush()
        {
            string[] ids = Tokens();
            _builtRaw = string.Join(",", ids);
            _targets.Value = _builtRaw;
        }

        private string[] Tokens()
        {
            if (_picks.Count == 0) return new string[0];
            string[] ids = new string[_picks.Count];
            for (int i = 0; i < _picks.Count; i++) ids[i] = _picks[i].Id;
            return ids;
        }

        /// <summary>
        /// targets（逗号串）→ 已添加列表。raw 没变就什么都不做：窗口每帧读 Picks/Revision，
        /// 不能每帧重解析。名单里出现物品库不认识的 id 也照样保留（玩家能看见、能删掉，不会悄悄丢）。
        /// </summary>
        private void SyncPicks()
        {
            string raw = _targets.Value ?? string.Empty;
            if (string.Equals(raw, _builtRaw, StringComparison.Ordinal)) return;

            _builtRaw = raw;
            _picks.Clear();
            EnsurePool();

            string[] tokens = raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string id = tokens[i].Trim();
                if (id.Length == 0) continue;

                bool duplicate = false;
                for (int j = 0; j < _picks.Count; j++)
                {
                    if (!string.Equals(_picks[j].Id, id, StringComparison.OrdinalIgnoreCase)) continue;
                    duplicate = true;
                    break;
                }
                if (duplicate) continue;

                PickerEntry entry = FindEntry(id);
                _picks.Add(new PickerPick { Id = id, Display = entry != null ? entry.Display : id, Count = 1 });
            }
        }

        private PickerEntry FindEntry(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < _all.Count; i++)
                if (string.Equals(_all[i].Id, id, StringComparison.OrdinalIgnoreCase)) return _all[i];
            return null;
        }

        /// <summary>加一个目标；已在名单里就静默忽略（旧的「加入」按钮同语义）。</summary>
        private string AddTarget(string id)
        {
            if (!Enabled) return L.K("bigcleanup_disabled");
            if (string.IsNullOrEmpty(id)) return L.K("picker_no_selection");

            SyncPicks();
            for (int i = 0; i < _picks.Count; i++)
                if (string.Equals(_picks[i].Id, id, StringComparison.OrdinalIgnoreCase)) return string.Empty;

            PickerEntry entry = FindEntry(id);
            _picks.Add(new PickerPick { Id = id, Display = entry != null ? entry.Display : id, Count = 1 });
            Flush();
            return string.Empty;
        }

        private void RemoveTarget(int index)
        {
            if (index < 0 || index >= _picks.Count) return;
            _picks.RemoveAt(index);
            Flush();
        }

        /// <summary>候选池：物品库的每个分类（与刷物品同一份数据源与显示名），签名变了才重建。</summary>
        private void EnsurePool()
        {
            ItemDatabase.Ensure();
            int version = (ItemDatabase.Version * 397) ^ (int)L.Language;
            if (version == _poolVersion) return;

            _poolVersion = version;
            _all.Clear();
            _allCategories.Clear();
            _categories.Clear();

            int count = ItemDatabase.CategoryCount;
            for (int c = 0; c < count; c++)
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

        // ───────────────────────── 数据源 ─────────────────────────

        /// <summary>
        /// 目标名单的数据源：候选 = 物品库（10 个分类），已添加列表 = targets 逗号串。
        /// 名单型数据源没有耐久 / 数量 / 就地生成：窗口对应地不画那些控件，「确认」显示「完成」并关面板。
        /// </summary>
        private sealed class TargetSource : IPickerSource
        {
            private const int MaxEntries = 400;

            private readonly BigCleanup _owner;

            internal TargetSource(BigCleanup owner) => _owner = owner;

            public string Title => L.K("bigcleanup_targets");

            public int Revision
            {
                get
                {
                    _owner.SyncPicks();
                    _owner.EnsurePool();
                    return _owner._poolVersion;
                }
            }

            public bool SupportsDurability => false;

            public bool SupportsCount => false;

            public int DefaultCount => 1;

            public bool SupportsPlacement => false;

            public string ConfirmText => L.K("picker_done");

            public IReadOnlyList<PickerCategory> Categories
            {
                get
                {
                    _owner.EnsurePool();
                    return _owner._categories;
                }
            }

            public void Search(string query, string category, List<PickerEntry> results)
            {
                _owner.EnsurePool();
                if (results == null) return;

                string q = query == null ? string.Empty : query.Trim();
                string kind = string.IsNullOrEmpty(category) ? null : category;

                List<PickerEntry> all = _owner._all;
                List<string> categories = _owner._allCategories;
                for (int i = 0; i < all.Count && results.Count < MaxEntries; i++)
                {
                    PickerEntry entry = all[i];
                    if (entry == null) continue;
                    if (kind != null && (i >= categories.Count ||
                        !string.Equals(categories[i], kind, StringComparison.Ordinal))) continue;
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

            public string[] Details(string id)
            {
                List<string> lines = new List<string>(6);
                PickerEntry entry = _owner.FindEntry(id);
                lines.Add(entry != null ? entry.Display : (id ?? string.Empty));
                lines.Add(L.K("picker_detail_id") + "：" + (id ?? string.Empty));

                ItemInfo info = null;
                try
                {
                    Dictionary<string, ItemInfo> all = Item.GlobalItems;
                    if (all != null) all.TryGetValue(id, out info);
                }
                catch (Exception e) { MiscLog.Once("BigCleanup.Details", e); }

                string category = info != null ? info.category : null;
                if (!string.IsNullOrEmpty(category))
                    lines.Add(L.K("picker_detail_category") + "：" + ItemDatabase.CategoryLabel(category));

                if (info == null) lines.Add(L.K("picker_detail_unavailable"));
                return lines.ToArray();
            }

            public IReadOnlyList<PickerPick> Picks
            {
                get
                {
                    _owner.SyncPicks();
                    return _owner._picks;
                }
            }

            public string Add(string id, int durability, int count) => _owner.AddTarget(id);

            public void Remove(int index) => _owner.RemoveTarget(index);

            /// <summary>名单型：没有生成动作，「完成」由窗口负责关面板（见 PickerWindow.Confirm）。</summary>
            public string Confirm(Vector2? target) => string.Empty;
        }
    }
}
