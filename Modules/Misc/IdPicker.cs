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
    /// Xray 形态的 id 选择器（用户认可的那套）：分类下拉 → 条目下拉 →「加入 / 移出」按钮 →「清空」按钮，
    /// 选中的 id 落在模块自己的隐藏 TextSetting 里（逗号串，旧配置原样可读），另有一行只读文本回显已选内容。
    /// Xray.cs 里的原生实现保持不动，新功能统一走这里，形态一致。
    ///
    /// 数据源由调用方注入，picker 本身不认识 Item / Liquid：
    ///   · signature：数据源版本号，变一次重建一次分组（ItemDatabase.Version、Liquids.Registry、语言切换…）；
    ///   · build：在回调里用 Group(label, entries) 填分组，可以填多组（例如「食物」+「液体」）。
    /// 生命周期：模块每拍调一次 Sync()；raw 变了就重解析，signature 变了就重建选项。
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

        private sealed class PickerGroup
        {
            internal string Label;
            internal readonly List<Entry> Entries = new List<Entry>();
        }

        private static readonly char[] Separators = { ',', '\uff0c', ';', '\uff1b' };
        private static readonly string[] Empty = new string[0];

        private readonly string _log;
        private readonly TextSetting _raw;
        private readonly EnumSetting _category;
        private readonly EnumSetting _item;
        private readonly Labels _labels;
        private readonly Func<int> _signature;
        private readonly Action<IdPicker> _build;

        private readonly List<PickerGroup> _groups = new List<PickerGroup>();
        private readonly List<string> _ids = new List<string>();
        private readonly HashSet<string> _set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string[] _tokens = Empty;
        private string _builtRaw;
        private int _builtSignature = int.MinValue;
        private bool _syncing;

        internal IdPicker(string log, string prefix, TextSetting raw, Func<int> signature, Action<IdPicker> build,
            Func<Live.Core.Setting, Live.Core.Setting> add, Labels labels = null)
        {
            _log = log;
            _raw = raw;
            _signature = signature;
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

            _category = add(new EnumSetting(prefix + "Category", _labels.Category, new[] { L.T("（未加载）", "(not loaded)") })) as EnumSetting;
            _item = add(new EnumSetting(prefix + "Item", _labels.Item, new[] { L.T("（未加载）", "(not loaded)") })) as EnumSetting;
            add(new ActionSetting(prefix + "Toggle", ToggleText, ToggleSelected));
            add(new ActionSetting(prefix + "Clear", ClearText, ClearAll));
            add(new ReadOnlySetting(prefix + "List", _labels.List, ListText));

            _category.Changed += OnCategoryChanged;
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

            int signature = Signature();
            if (signature != _builtSignature || _groups.Count == 0) BuildGroups(signature);
        }

        /// <summary>在 build 回调里追加一组候选项；同 id 的重复项只保留第一次出现的。</summary>
        internal void Group(string label, List<Entry> entries)
        {
            if (entries == null || entries.Count == 0) return;
            PickerGroup group = new PickerGroup { Label = label };
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Count; i++)
            {
                Entry entry = entries[i];
                if (string.IsNullOrEmpty(entry.Id) || !seen.Add(entry.Id)) continue;
                if (string.IsNullOrEmpty(entry.Display)) entry.Display = entry.Id;
                group.Entries.Add(entry);
            }
            if (group.Entries.Count > 0) _groups.Add(group);
        }

        /// <summary>把物品库里某个分类整组塞进来（Search 用全部分类，AutoEat 只用 "food"）。</summary>
        internal static void AddCategory(IdPicker picker, string category)
        {
            if (picker == null || string.IsNullOrEmpty(category)) return;
            ItemDatabase.Ensure();
            List<ItemDatabase.Entry> items = ItemDatabase.Items(category);
            if (items == null || items.Count == 0) return;
            List<Entry> entries = new List<Entry>(items.Count);
            for (int i = 0; i < items.Count; i++)
                entries.Add(new Entry { Id = items[i].Id, Display = items[i].Display });
            picker.Group(ItemDatabase.CategoryLabel(category), entries);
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

        private void BuildGroups(int signature)
        {
            _builtSignature = signature;
            _groups.Clear();
            try { _build?.Invoke(this); }
            catch (Exception e) { MiscLog.Once(_log + ".Build", e); }

            string[] options = new string[_groups.Count];
            for (int i = 0; i < _groups.Count; i++) options[i] = _groups[i].Label;
            if (options.Length == 0) options = new[] { L.T("（未加载）", "(not loaded)") };

            // SetOptions 会 NotifyChanged，屏蔽掉重建期间的回调，避免把第一个条目写进名单。
            _syncing = true;
            try { _category.SetOptions(options, _category.Index); }
            finally { _syncing = false; }
            SyncItemOptions();
        }

        private void OnCategoryChanged()
        {
            if (_syncing) return;
            SyncItemOptions();
        }

        private void SyncItemOptions()
        {
            PickerGroup group = CurrentGroup();
            string[] options;
            if (group == null || group.Entries.Count == 0) options = new[] { L.T("（未加载）", "(not loaded)") };
            else
            {
                options = new string[group.Entries.Count];
                for (int i = 0; i < group.Entries.Count; i++) options[i] = group.Entries[i].Display;
            }

            _syncing = true;
            try { _item.SetOptions(options, 0); }
            finally { _syncing = false; }
        }

        private PickerGroup CurrentGroup()
        {
            int index = _category.Index;
            return index >= 0 && index < _groups.Count ? _groups[index] : null;
        }

        private string SelectedId()
        {
            PickerGroup group = CurrentGroup();
            if (group == null) return null;
            int index = _item.Index;
            return index >= 0 && index < group.Entries.Count ? group.Entries[index].Id : null;
        }

        private string DisplayOf(string id)
        {
            for (int i = 0; i < _groups.Count; i++)
            {
                List<Entry> entries = _groups[i].Entries;
                for (int j = 0; j < entries.Count; j++)
                    if (string.Equals(entries[j].Id, id, StringComparison.OrdinalIgnoreCase)) return entries[j].Display;
            }
            return id;
        }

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
