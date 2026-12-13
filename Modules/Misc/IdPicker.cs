using System;
using System.Collections.Generic;
using System.Text;
using Live.Core;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 「分类 → 条目」两级下拉的唯一实现（设置弹层里的旧入口）。
    ///
    /// 现状：只剩 <see cref="SpawnItem"/> 一个调用点（分类 / 条目两个 EnumSetting 仍是它落盘的旧键）。
    /// 搜索、矿透、大扫除、脆皮生物、自动进食的目标编辑已经全部搬到
    /// <see cref="Live.GUI.PickerWindow"/>（分类行 + 列表 + 已添加列表），本类与 PickerWindow 的
    /// 分工是：设置弹层里的两级下拉 = 本类；带检索/滚动的完整面板 = PickerWindow。
    /// 曾经同文件里的 IdPicker（加入/移出/清空 + 只读回显）随那五处迁移一并删除，已无调用方。
    ///
    /// 差异全部是参数与回调（保留下来的是真实需求）：
    ///   · 分类序号在重建时保留：建库 / 换语言 / 换世界都不该把玩家选的分类踢回第一项。
    ///   · 条目序号重建后回 0：组的长度与内容会变，旧序号会指到别的条目上。
    ///   · SetOptions 期间不触发 Picked：数据源刷新不能顺手触发业务回调（旧 Search 用 _syncingPicker
    ///     手写过这件事，现在由这里统一保证）。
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

        internal static string Placeholder => L.K("not_loaded");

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
}
