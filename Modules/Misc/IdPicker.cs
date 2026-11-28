using System;
using System.Collections.Generic;
using System.Text;
using Live.Core;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 只读展示行：SettingsPopup 对未知 Setting 子类走兜底分支（Live/GUI/SettingsPopup.cs:129-130，
    /// 左标签 + 右侧灰色文本），这里用它回显「已选列表」，不写配置。
    /// </summary>
    internal sealed class ReadOnlySetting : Live.Core.Setting
    {
        private readonly Func<string> _text;

        internal ReadOnlySetting(string key, string label, Func<string> text) : base(key, label)
        {
            _text = text;
        }

        public override bool Persistent => false;

        public override string Serialize()
        {
            try { return _text == null ? string.Empty : _text() ?? string.Empty; }
            catch (Exception) { return string.Empty; }
        }

        public override void Deserialize(string raw) { }
    }

    /// <summary>
    /// 「分类 → 条目」两级下拉的唯一实现。原来有四处各写一份（Search.cs:177 / SpawnItem.cs:83 /
    /// Xray.cs:233 / IdPicker.cs:181 一带），语义已经分叉；现在四处都走这里，差异全部是参数与回调：
    ///   | 调用点    | 数据源                | 条目选中后                    | 重建时分类序号 | 重建时条目序号 | 按钮 |
    ///   | Search    | ItemDatabase 各分类   | 回填关键词（Picked 回调）     | 保留           | 回 0           | 无（用生成/加入按钮的没有） |
    ///   | SpawnItem | ItemDatabase 各分类   | 无，点「生成」时读 Current    | 保留           | 回 0           | 生成 |
    ///   | Xray      | BlockTable 11 组      | 无，点加入/移出时读 Current   | 保留           | 回 0           | 加入/移出/清空 |
    ///   | IdPicker  | 调用方注入（Group）   | 无，点加入/移出时读 Current   | 保留           | 回 0           | 加入/移出/清空 + 只读回显 |
    /// 哪些差异是真实需求、哪些是复制时漂移（审计点名处）：
    ///   · 分类序号在重建时保留 = 真实需求：建库/换语言/换世界都不该把玩家选的分类踢回第一项。
    ///   · 条目序号重建后回 0 = 真实需求：组的长度与内容会变，旧序号指到别的条目上。
    ///   · SetOptions 期间不触发 Picked = 真实需求：Search 的刷新不能把名字写进关键词（旧代码用
    ///     _syncingPicker 手写，这四处里只有它想到了）。
    ///   · SpawnItem 旧实现连分类序号也强制回 0（RebuildCategoryOptions 里 SetOptions(labels, 0)）= 漂移：
    ///     语言切换或建库完成会把玩家选的分类重置；现在统一保留。
    ///   · Xray 的「已加载/未加载」占位 = 数据源就绪状态的真实差异，用 Placeholder 参数表达，其余三处不显示。
    ///   · Search 的条目名带 " (id)" 后缀（ItemDatabase 为重名物品消歧）= 数据源差异，剥后缀的逻辑留在
    ///     Search 自己的 Picked 回调里，picker 不掺和。
    /// </summary>
    internal sealed class CategoryPicker
    {
        internal sealed class Entry
        {
            internal string Id;
            internal string Display;
        }

        private sealed class PickerGroup
        {
            internal string Label;
            internal readonly List<Entry> Entries = new List<Entry>();
        }

        private readonly string _log;
        private readonly Func<int> _signature;
        private readonly Action<CategoryPicker> _build;
        private readonly EnumSetting _category;
        private readonly EnumSetting _item;
        private readonly List<PickerGroup> _groups = new List<PickerGroup>();
        private int _builtSignature = int.MinValue;
        private bool _syncing;

        /// <summary>用户换条目时触发（SetOptions 重建期间不触发）。</summary>
        internal event Action<CategoryPicker> Picked;

        internal CategoryPicker(string log, string categoryKey, string categoryLabel,
            string itemKey, string itemLabel, Func<Live.Core.Setting, Live.Core.Setting> add,
            Func<int> signature, Action<CategoryPicker> build)
        {
            _log = log;
            _signature = signature;
            _build = build;
            _category = add(new EnumSetting(categoryKey, categoryLabel, new[] { Placeholder })) as EnumSetting;
            _item = add(new EnumSetting(itemKey, itemLabel, new[] { Placeholder })) as EnumSetting;
            if (_item != null) _item.Changed += OnItemChanged;
            if (_category != null) _category.Changed += OnCategoryChanged;
        }

        internal static string Placeholder => L.T("（未加载）", "(not loaded)");

        internal int CategoryIndex => _category == null ? 0 : _category.Index;

        internal int ItemIndex => _item == null ? 0 : _item.Index;

        /// <summary>当前选中的条目；没有可用条目时 Id 为 null。</summary>
        internal Entry Current
        {
            get
            {
                PickerGroup group = CurrentGroup();
                if (group == null || _item == null) return new Entry();
                int index = _item.Index;
                return index >= 0 && index < group.Entries.Count ? group.Entries[index] : new Entry();
            }
        }

        internal int GroupCount => _groups.Count;

        internal string GroupLabelAt(int index)
            => index >= 0 && index < _groups.Count ? _groups[index].Label : null;

        internal IList<Entry> EntriesAt(int index)
            => index >= 0 && index < _groups.Count ? _groups[index].Entries : null;

        /// <summary>每拍调用一次：数据源签名变了才重建分组（签名必须是 O(1)，会被每帧调用）。</summary>
        internal void Sync()
        {
            int signature = Signature();
            if (signature != _builtSignature || _groups.Count == 0) Build(signature);
        }

        /// <summary>强制重建（数据源无法给出签名时用）。</summary>
        internal void Rebuild() => Build(Signature());

        /// <summary>在 build 回调里追加一组；同 id 的重复项只保留第一次出现的。</summary>
        internal void Group(string label, List<Entry> entries)
        {
            if (entries == null || entries.Count == 0) return;
            PickerGroup group = new PickerGroup { Label = label };
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Count; i++)
            {
                Entry entry = entries[i];
                if (entry == null || string.IsNullOrEmpty(entry.Id) || !seen.Add(entry.Id)) continue;
                if (string.IsNullOrEmpty(entry.Display)) entry.Display = entry.Id;
                group.Entries.Add(entry);
            }
            if (group.Entries.Count > 0) _groups.Add(group);
        }

        /// <summary>把物品库里某个分类整组塞进来（Search/SpawnItem/IdPicker 共用）。</summary>
        internal void AddItemCategory(string category)
        {
            if (string.IsNullOrEmpty(category)) return;
            ItemDatabase.Ensure();
            List<ItemDatabase.Entry> items = ItemDatabase.Items(category);
            if (items == null || items.Count == 0) return;
            List<Entry> entries = new List<Entry>(items.Count);
            for (int i = 0; i < items.Count; i++)
                entries.Add(new Entry { Id = items[i].Id, Display = items[i].Display });
            Group(ItemDatabase.CategoryLabel(category), entries);
        }

        private int Signature()
        {
            try { return _signature == null ? 0 : _signature(); }
            catch (Exception e)
            {
                MiscLog.Once(_log + ".Signature", e);
                return 0;
            }
        }

        private void Build(int signature)
        {
            _builtSignature = signature;
            _groups.Clear();
            try { _build?.Invoke(this); }
            catch (Exception e) { MiscLog.Once(_log + ".Build", e); }

            _syncing = true;
            try
            {
                if (_category != null)
                {
                    string[] labels = new string[_groups.Count];
                    for (int i = 0; i < _groups.Count; i++) labels[i] = _groups[i].Label;
                    _category.SetOptions(labels.Length == 0 ? new[] { Placeholder } : labels, _category.Index);
                }
                SyncItemOptionsCore();
            }
            finally { _syncing = false; }
        }

        private void SyncItemOptionsCore()
        {
            if (_item == null) return;
            PickerGroup group = CurrentGroup();
            string[] options;
            if (group == null || group.Entries.Count == 0) options = new[] { Placeholder };
            else
            {
                options = new string[group.Entries.Count];
                for (int i = 0; i < group.Entries.Count; i++) options[i] = group.Entries[i].Display;
            }
            _item.SetOptions(options, 0);
        }

        private void SyncItemOptions()
        {
            _syncing = true;
            try { SyncItemOptionsCore(); }
            finally { _syncing = false; }
        }

        private void OnCategoryChanged()
        {
            if (_syncing) return;
            SyncItemOptions();
        }

        private void OnItemChanged()
        {
            if (_syncing) return;
            Action<CategoryPicker> handler = Picked;
            if (handler != null) handler(this);
        }

        private PickerGroup CurrentGroup()
        {
            int index = _category == null ? -1 : _category.Index;
            return index >= 0 && index < _groups.Count ? _groups[index] : null;
        }
    }

    /// <summary>
    /// 名单型选择器（矿透那套，用户认可的形态）：分类下拉 → 条目下拉 →「加入 / 移出」→「清空」，
    /// 另有一行只读文本回显已选内容；选中的 id 落在调用方给的隐藏 TextSetting 里（逗号串，旧配置原样可读）。
    /// 两级下拉本身走 <see cref="CategoryPicker"/>（与 Search / SpawnItem / Xray 同一份实现）。
    ///
    /// 数据源由调用方注入：build 回调里用 Group(label, entries) 填分组，可以填多组；
    /// AddCategory(picker, "food") 把物品库的某个分类整组塞进来。
    /// 生命周期：模块每拍调一次 Sync()；raw 变了就重解析，数据源签名变了就重建选项。
    /// </summary>
    internal sealed class IdPicker
    {
        internal struct Entry
        {
            public string Id;
            public string Display;
        }

        /// <summary>可覆盖的界面文案；没给的按隐藏存储项的 Label 生成默认文案。</summary>
        internal sealed class Labels
        {
            internal string Category;
            internal string Item;
            internal string List;
            internal string Add;
            internal string Remove;
            internal string Clear;
            internal string Empty;
        }

        private static readonly char[] Separators = { ',', '\uff0c', ';', '\uff1b' };
        private static readonly string[] Empty = new string[0];

        private readonly string _log;
        private readonly TextSetting _raw;
        private readonly Labels _labels;
        private readonly Action<IdPicker> _build;
        private readonly CategoryPicker _core;
        private CategoryPicker _building;

        private readonly List<string> _ids = new List<string>();
        private readonly HashSet<string> _set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string[] _tokens = Empty;
        private string _builtRaw;

        internal IdPicker(string log, string prefix, TextSetting raw, Func<int> signature, Action<IdPicker> build,
            Func<Live.Core.Setting, Live.Core.Setting> add, Labels labels = null)
        {
            _log = log;
            _raw = raw;
            _build = build;
            _labels = labels ?? new Labels();

            if (_labels.List == null) _labels.List = (raw != null ? raw.Label : null) ?? L.T("已选", "Selected");
            if (_labels.Category == null) _labels.Category = L.T("分类", "Category");
            if (_labels.Item == null) _labels.Item = L.T("条目", "Item");
            if (_labels.Add == null) _labels.Add = L.T("加入：", "Add: ");
            if (_labels.Remove == null) _labels.Remove = L.T("移出：", "Remove: ");
            if (_labels.Clear == null) _labels.Clear = L.T("清空", "Clear");
            if (_labels.Empty == null) _labels.Empty = L.T("（空）", "(empty)");

            // 隐藏存储项：id 以逗号分隔落盘（键名沿用旧配置的 key），界面只由下面几个控件维护。
            if (_raw != null) _raw.Visible = () => false;

            _core = new CategoryPicker(log, prefix + "Category", _labels.Category, prefix + "Item", _labels.Item,
                add, signature, BuildGroups);
            add(new ActionSetting(prefix + "Toggle", ToggleText, ToggleSelected));
            add(new ActionSetting(prefix + "Clear", ClearText, ClearAll));
            add(new ReadOnlySetting(prefix + "List", _labels.List, ListText));
        }

        internal string[] Tokens => _tokens;

        internal int Count => _ids.Count;

        /// <summary>每拍调用一次：先按 raw 重解析，再按数据源签名重建分组。</summary>
        internal void Sync()
        {
            string raw = _raw == null ? null : _raw.Value;
            if (raw == null) raw = string.Empty;
            if (!string.Equals(raw, _builtRaw, StringComparison.Ordinal))
            {
                _builtRaw = raw;
                Parse(raw);
            }

            _core.Sync();
        }

        /// <summary>在 build 回调里追加一组候选项；同 id 的重复项只保留第一次出现的。</summary>
        internal void Group(string label, List<Entry> entries)
        {
            CategoryPicker core = _building ?? _core;
            if (core == null || entries == null || entries.Count == 0) return;

            List<CategoryPicker.Entry> converted = new List<CategoryPicker.Entry>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
                converted.Add(new CategoryPicker.Entry { Id = entries[i].Id, Display = entries[i].Display });
            core.Group(label, converted);
        }

        /// <summary>把物品库里某个分类整组塞进来（Search 用全部分类，AutoEat 只用 "food"）。</summary>
        internal static void AddCategory(IdPicker picker, string category)
        {
            if (picker == null || string.IsNullOrEmpty(category)) return;
            CategoryPicker core = picker._building ?? picker._core;
            if (core != null) core.AddItemCategory(category);
        }

        private void BuildGroups(CategoryPicker core)
        {
            _building = core;
            try { _build?.Invoke(this); }
            catch (Exception e) { MiscLog.Once(_log + ".Build", e); }
            finally { _building = null; }
        }

        private string DisplayOf(string id)
        {
            if (_core == null) return id;
            for (int g = 0; g < _core.GroupCount; g++)
            {
                IList<CategoryPicker.Entry> entries = _core.EntriesAt(g);
                if (entries == null) continue;
                for (int i = 0; i < entries.Count; i++)
                    if (string.Equals(entries[i].Id, id, StringComparison.OrdinalIgnoreCase)) return entries[i].Display;
            }
            return id;
        }

        private string SelectedId() => _core == null ? null : _core.Current.Id;

        private string ToggleText()
        {
            string id = SelectedId();
            if (string.IsNullOrEmpty(id)) return _labels.Add + "?";
            string display = DisplayOf(id);
            return _set.Contains(id) ? _labels.Remove + display : _labels.Add + display;
        }

        private string ClearText()
        {
            string text = _labels.Clear;
            return _ids.Count == 0 ? text : text + " (" + _ids.Count + ")";
        }

        private string ListText()
        {
            if (_ids.Count == 0) return _labels.Empty;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < _ids.Count; i++)
            {
                if (i > 0) sb.Append(L.T("、", ", "));
                sb.Append(DisplayOf(_ids[i]));
                if (sb.Length > 96)
                {
                    sb.Append(" …");
                    break;
                }
            }
            return sb.ToString();
        }

        private void ToggleSelected()
        {
            string id = SelectedId();
            if (string.IsNullOrEmpty(id)) return;
            if (_set.Remove(id)) _ids.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            else
            {
                _set.Add(id);
                _ids.Add(id);
            }
            Save();
        }

        private void ClearAll()
        {
            if (_ids.Count == 0) return;
            _ids.Clear();
            _set.Clear();
            Save();
        }

        /// <summary>写回隐藏存储项：TextSetting 的 setter 在值变化时 NotifyChanged → ConfigStore 自动落盘。</summary>
        private void Save()
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < _ids.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(_ids[i]);
            }
            string raw = sb.ToString();
            if (_raw != null) _raw.Value = raw;
            _builtRaw = _raw != null ? _raw.Value : raw;
            _tokens = _ids.Count == 0 ? Empty : _ids.ToArray();
        }

        private void Parse(string raw)
        {
            _ids.Clear();
            _set.Clear();
            if (!string.IsNullOrEmpty(raw))
            {
                string[] parts = raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    string id = parts[i].Trim();
                    if (id.Length == 0 || !_set.Add(id)) continue;
                    _ids.Add(id);
                }
            }
            _tokens = _ids.Count == 0 ? Empty : _ids.ToArray();
        }
    }
}
