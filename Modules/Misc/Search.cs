using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 查找：按关键词搜索附近的物品 / 生物 / 陷阱 / 容器并在屏幕上画框；屏幕外的命中改画
    /// 屏幕边缘的方向箭头 + 实时距离（米，1 位小数），数量上限可配（默认 8，取最近的一批）。
    ///
    /// 数据全部来自 EntityCache（0.5s 缓存 + RegenerateWorld postfix 失效），本类只在它的快照上做过滤：
    ///   · 过滤结果按 EntityCache.RefreshInterval 重建一次，关键词或选项变化时立即重建；
    ///     绝不每帧扫场景，也绝不对每个实体每帧 GetComponent。
    ///   · 生物 / 陷阱 / 容器没有游戏侧名字字段（types 'Character|Animal' TOTAL=0），搜索键是
    ///     EntityCache 的合成 Label + gameObject.name（prefab）+ LocaleAliases 的双语对照；
    ///     物品的搜索键（members '^Item$'：F public String id、P public String fullName、M public ItemInfo Stats）：
    ///       ItemInfo::fullName（= Locale::GetItem(id)，当前语言的显示名，剥富文本）、
    ///       Item::id（= Item::GlobalItems 的 Key，纯 ASCII 如 "bandage"）、
    ///       Item::label（玩家改名）、gameObject.name（prefab 名）、
    ///       LocaleAliases（Lang/EN.json + Lang/zh-CN.json 的 main 段 → 另一语言显示名，
    ///       因此中文环境输入 "Dressing" 也能命中 bandage）。显示名统一用 ItemNames::Of。
    ///   · IMGUI 的文本输入框收不到中文输入法（GUI 侧由 Ctrl+V 粘贴兜底），因此额外提供
    ///     「分类 → 物品」面板（PickerWindow 单选型：选中即把它的名字回填进关键词并关窗），完全不依赖键盘。
    ///   · 关注列表（同样是 PickerWindow，名单型）：分类 = 物品库各分类 + 「生物 / 实体」「陷阱」「容器」
    ///     「水晶」四组 prefab（生物组里直接是暗影爬行者 / 守卫 / 显现体 这类当前场景里出现过的实体）；
    ///     id 落在隐藏的 followIds 里，命中的实体始终高亮，与关键词结果取并集。
    ///   · 绘制交给 HudLayer（IHudElement）：屏幕内的命中画方框（行为不变），屏幕外/摄像机背后的命中
    ///     在边缘画箭头；被某个 Body 携带的物品不生成箭头（否则会指向自己的背包）。
    ///     箭头实现抽到了 HudArrow，矿透（Xray）共用同一套，不允许再复制一份。
    ///   · 纯绘制，不注册任何输入，不拦截鼠标键盘。
    /// </summary>
    public sealed class Search : ModuleBase, IHudElement
    {
        private const float BoxSizeBase = 12f;
        private const float LabelWidthBase = 190f;
        private const int LabelFontBase = 10;
        /// <summary>单次重建最多保留的命中数（按到玩家的距离截断，照 Xray MaxHits 的做法）。</summary>
        private const int MaxMatches = 300;

        internal static bool Active;

        private readonly TextSetting _query;
        private readonly BoolSetting _caseSensitive;
        private readonly BoolSetting _itemsOnly;
        private readonly ColorSetting _color;
        private readonly SliderSetting _arrowLimit;
        private readonly TextSetting _followRaw;
        private readonly PickerWindow _browseWindow;
        private readonly PickerWindow _followWindow;
        private readonly FollowSource _followSource;

        /// <summary>「分类 → 物品」的候选池（物品库 10 类），只在库版本 / 语言变化时重建。</summary>
        private readonly List<PickerEntry> _itemPool = new List<PickerEntry>();
        private readonly List<string> _itemPoolCats = new List<string>();
        private readonly List<PickerCategory> _itemCategories = new List<PickerCategory>();
        private int _itemPoolVersion = int.MinValue;

        /// <summary>关注候选里的场景部分（prefab 名集合）：按 0.5s 采样，变化时 bump 版本让窗口重拉。</summary>
        private readonly List<FollowEntry> _followPool = new List<FollowEntry>();
        private int _followPoolSignature = int.MinValue;
        private int _followRevision;
        private int _followPoolRevision = int.MinValue;
        private L.Lang _followPoolLanguage;
        private float _nextSceneScan;

        private readonly List<Entity> _matches = new List<Entity>();
        private int _totalMatches;
        private readonly HashSet<int> _carriedIds = new HashSet<int>();
        private readonly List<HudArrow.Hit> _arrows = new List<HudArrow.Hit>();
        private readonly HashSet<string> _followSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly string[] NoIds = new string[0];

        private string[] _followTokens = NoIds;
        private string[] _builtFollowTokens = NoIds;

        private string _builtQuery = string.Empty;
        private string _builtFollowRaw = string.Empty;
        private bool _builtCaseSensitive;
        private bool _builtItemsOnly;
        private float _nextRebuild = float.NegativeInfinity;

        private GUIStyle _labelStyle;
        private float _boxSize;
        private float _boxHalf;
        private float _lineWidth;
        private float _labelWidth;
        private float _labelHeight;

        public Search()
        {
            _query = Add(new TextSetting("query", L.K("search_keyword"), ""));
            _caseSensitive = Add(new BoolSetting("caseSensitive", L.K("search_case_sensitive"), false));
            _itemsOnly = Add(new BoolSetting("itemsOnly", L.K("search_items_only"), false));
            _color = Add(new ColorSetting("color", L.K("search_highlight_color"), Theme.Hex("#FFE45C")));
            _arrowLimit = Add(new SliderSetting("arrowLimit", L.K("search_offscreen_arrows"), 8.0, 1.0, 32.0, 0));
            // 「分类 → 物品」改成选择器面板：点「选中」就把物品名填进关键词（旧的 pickCategory/pickItem
            // 两级下拉不再写入，配置里已有的值原样保留）。
            _browseWindow = new PickerWindow("SearchBrowse", new BrowseSource(this));
            Add(new ActionSetting("panel", BrowsePanelText, OpenBrowse));

            // 关注列表：隐藏 TextSetting 做持久化（逗号串，向后兼容），界面由选择器面板维护。
            _followRaw = Add(new TextSetting("followIds", L.K("search_watch_list_ids"), ""));
            _followRaw.Visible = () => false;
            _followSource = new FollowSource(this);
            _followWindow = new PickerWindow("SearchFollow", _followSource);
            Add(new ActionSetting("panelFollow", FollowPanelText, OpenFollow));
        }

        public override string Name => "Search";

        public override string DisplayName => L.K("search");

        public override string Description => L.K("tooltip_search");

        public override ModuleCategory Category => ModuleCategory.Misc;

        public override void OnEnable()
        {
            Active = true;
            EntityCache.Acquire();
            HudLayer.Register(this);
        }

        public override void OnDisable()
        {
            Active = false;
            HudLayer.Unregister(this);
            _browseWindow.Close();
            _followWindow.Close();
            EntityCache.Release();
            ItemNames.ResetCarried();
            _matches.Clear();
            _arrows.Clear();
        }

        public override void OnUpdate()
        {
            if (!Active) return;
            try
            {
                EntityCache.Ensure();
                RefreshScene();

                // 节流判定必须在最前面：关注候选的「场景签名」由 RefreshScene 自己按 0.5s 采样
                // （全场景取哈希很贵，绝不能每帧做）；输入没变且时间没到就直接返回。
                string query = TrimmedQuery();
                if (!InputChanged(query) && Time.unscaledTime < _nextRebuild) return;

                SyncFollow();
                Rebuild(query);
            }
            catch (Exception e) { MiscLog.Once("Search.OnUpdate", e); }
        }

        private string TrimmedQuery()
        {
            string query = _query.Value;
            return query == null ? string.Empty : query.Trim();
        }

        /// <summary>
        /// 输入侧是否变了：只比较设置值（关键词/两个选项/关注名单原文），都是常量开销，
        /// 不碰 EntityCache，也不做任何场景遍历。变了就立刻重建，所以节流不会拖慢输入反馈。
        /// </summary>
        private bool InputChanged(string query)
        {
            return query != _builtQuery
                   || _caseSensitive.Value != _builtCaseSensitive
                   || _itemsOnly.Value != _builtItemsOnly
                   || !string.Equals(_followRaw.Value ?? string.Empty, _builtFollowRaw, StringComparison.Ordinal);
        }

        public bool Visible => Active && _matches.Count > 0;

        // ───────────────────────── 面板入口（分类 → 物品 / 关注列表）─────────────────────────

        private string BrowsePanelText()
            => L.K("search_item_category_fills_keyword") + "（" + L.K("picker_open_panel") + "）";

        private void OpenBrowse()
        {
            if (!Enabled) return;
            _browseWindow.Toggle();
        }

        private string FollowPanelText()
        {
            SyncFollow();
            return L.K("search_watch_list") + "（" + _followTokens.Length + "）";
        }

        private void OpenFollow()
        {
            if (!Enabled) return;
            SyncFollow();
            _followWindow.Toggle();
        }

        /// <summary>
        /// 选中物品即回填关键词；重名物品的 " (id)" 后缀只用于区分列表项，回填时剥掉。
        /// 面板的「选中」按钮走这里（BrowseSource.Add），填完自动关窗。
        /// </summary>
        private void FillKeyword(string id, string display)
        {
            string text = display ?? string.Empty;
            string suffix = " (" + (id ?? string.Empty) + ")";
            if (text.EndsWith(suffix, StringComparison.Ordinal))
                text = text.Substring(0, text.Length - suffix.Length);
            if (text.Length > 0) _query.Value = text;
        }

        // ───────────────────────── 候选池：物品库（10 类）─────────────────────────

        /// <summary>物品池只在 ItemDatabase 版本 / 语言变化时重建（O(1) 签名，窗口每帧会问）。</summary>
        private void EnsureItemPool()
        {
            ItemDatabase.Ensure();
            int version = (ItemDatabase.Version * 397) ^ (int)L.Language;
            if (version == _itemPoolVersion) return;

            _itemPoolVersion = version;
            _itemPool.Clear();
            _itemPoolCats.Clear();
            _itemCategories.Clear();

            int count = ItemDatabase.CategoryCount;
            for (int c = 0; c < count; c++)
            {
                string key = ItemDatabase.CategoryAt(c);
                List<ItemDatabase.Entry> items = ItemDatabase.Items(key);
                if (items == null || items.Count == 0) continue;

                _itemCategories.Add(new PickerCategory { Id = key, Display = ItemDatabase.CategoryLabel(key) });
                for (int i = 0; i < items.Count; i++)
                {
                    _itemPool.Add(new PickerEntry { Id = items[i].Id, Display = items[i].Display });
                    _itemPoolCats.Add(key);
                }
            }
        }

        // ───────────────────────── 匹配 ─────────────────────────

        /// <summary>重建过滤结果。query 由调用方给（节流判定已经算过一遍，避免每帧重复 Trim）。</summary>
        private void Rebuild(string query)
        {
            bool caseSensitive = _caseSensitive.Value;
            bool itemsOnly = _itemsOnly.Value;

            ItemNames.RefreshCarried();

            // 走到这里时 OnUpdate 已经放行（输入变化或时间到），这里的判定只作为内部不变式保留，
            // 真正的每帧成本已经被上面那道门挡在 SyncFollow 之前。
            bool changed = query != _builtQuery || caseSensitive != _builtCaseSensitive || itemsOnly != _builtItemsOnly
                           || !ReferenceEquals(_followTokens, _builtFollowTokens);
            float now = Time.unscaledTime;
            if (!changed && now < _nextRebuild) return;

            _nextRebuild = now + EntityCache.RefreshInterval;
            _builtQuery = query;
            _builtFollowRaw = _followRaw.Value ?? string.Empty;
            _builtCaseSensitive = caseSensitive;
            _builtItemsOnly = itemsOnly;
            _builtFollowTokens = _followTokens;

            _matches.Clear();
            _carriedIds.Clear();
            _totalMatches = 0;
            if (query.Length == 0 && _followSet.Count == 0) return;

            StringComparison cmp = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            Collect(EntityCache.Items, query, cmp, true);
            Collect(EntityCache.Bodies, query, cmp, false);
            if (!itemsOnly)
            {
                Collect(EntityCache.Traps, query, cmp, false);
                Collect(EntityCache.Containers, query, cmp, false);
                Collect(EntityCache.Crystals, query, cmp, false);   // 「水晶 · 传送」这类合成标签也能搜
                // 生物/守卫这类「有血量但不是 Body」的敌对实体（暗影爬行者等）在 Hostiles 层里。
                Collect(EntityCache.Hostiles, query, cmp, false);
            }

            _totalMatches = _matches.Count;
            if (_matches.Count > MaxMatches)
            {
                Vector3 origin = SearchOrigin();
                _matches.Sort((a, b) => SqrDistance(a, origin).CompareTo(SqrDistance(b, origin)));
                _matches.RemoveRange(MaxMatches, _matches.Count - MaxMatches);
            }
        }

        private static Vector3 SearchOrigin()
        {
            Body player = EntityCache.PlayerBody;
            if (player != null) return player.transform.position;
            Camera cam = Camera.main;
            return cam != null ? cam.transform.position : Vector3.zero;
        }

        private static float SqrDistance(Entity e, Vector3 origin)
        {
            Transform t = e.Transform;
            return t == null ? float.MaxValue : (t.position - origin).sqrMagnitude;
        }

        private void Collect(List<Entity> source, string query, StringComparison cmp, bool item)
        {
            for (int i = 0; i < source.Count; i++)
            {
                Entity e = source[i];
                if (e.Transform == null) continue;
                if (!TryMatch(e, query, cmp, item, out Entity hit)) continue;
                _matches.Add(hit);
                if (item && ItemNames.Carried(e.Transform)) _carriedIds.Add(e.Transform.gameObject.GetInstanceID());
            }
        }

        /// <summary>
        /// 命中 = 关注列表（精确 id / prefab 名 / 显示名）∪ 关键词（子串）。
        /// 关键词比对项：EntityCache 合成 Label、prefab 名（所有实体）、合成标签的另一语言写法；
        /// 物品再加 ItemInfo::fullName（当前语言）、Item::id、Item::label、prefab 与 LocaleAliases 的另一语言显示名。
        /// 命中后显示名换成游戏内本地化名（ItemNames::Of）。
        /// </summary>
        private bool TryMatch(Entity e, string query, StringComparison cmp, bool item, out Entity match)
        {
            match = e;

            Transform transform = e.Transform;
            GameObject go = transform == null ? null : transform.gameObject;

            Item it = null;
            if (item && transform != null)
            {
                try { it = transform.GetComponent<Item>(); }
                catch (Exception ex) { MiscLog.Once("Search.TryMatch", ex); }
            }

            bool hit = _followSet.Count > 0 && FollowHit(e, it, go);
            if (!hit && query.Length > 0)
            {
                hit = Contains(e.Label, query, cmp)
                      || Contains(go == null ? null : go.name, query, cmp)
                      || LocaleAliases.LabelContains(e.Label, query, cmp);
                if (!hit && it != null) hit = ItemHit(it, query, cmp);
            }

            if (!hit) return false;

            string display = it == null ? null : ItemNames.Of(it);
            if (!string.IsNullOrEmpty(display)) match.Label = display;
            return true;
        }

        /// <summary>物品的关键词匹配：当前语言显示名 / id / 玩家改名 / prefab 名 / 另一语言显示名。</summary>
        private static bool ItemHit(Item it, string query, StringComparison cmp)
        {
            try
            {
                ItemInfo stats = it.Stats;
                if (stats != null && Contains(ItemNames.Strip(stats.fullName), query, cmp)) return true;
                if (Contains(it.id, query, cmp)) return true;
                if (Contains(ItemNames.Strip(it.label), query, cmp)) return true;
                GameObject go = it.gameObject;
                if (go != null && Contains(go.name, query, cmp)) return true;
                return LocaleAliases.Contains(it.id, query, cmp);
            }
            catch (Exception ex)
            {
                MiscLog.Once("Search.ItemHit", ex);
                return false;
            }
        }

        /// <summary>关注列表是精确匹配：存 item id 或 prefab 名，也接受当前显示名（兼容手输的旧配置）。</summary>
        private bool FollowHit(Entity e, Item it, GameObject go)
        {
            if (go != null && (_followSet.Contains(go.name) || _followSet.Contains(PrefabName(go.name)))) return true;
            if (Token(e.Label)) return true;
            if (it == null) return false;
            if (Token(it.id)) return true;
            if (Token(ItemNames.Strip(it.label))) return true;
            try
            {
                ItemInfo stats = it.Stats;
                if (stats != null && Token(ItemNames.Strip(stats.fullName))) return true;
            }
            catch (Exception ex) { MiscLog.Once("Search.FollowHit", ex); }
            return false;
        }

        private bool Token(string text) => !string.IsNullOrEmpty(text) && _followSet.Contains(text);

        /// <summary>空关键词一律不算命中（string.IndexOf("") == 0 会把全部实体都算成命中）。</summary>
        private static bool Contains(string text, string query, StringComparison cmp)
            => !string.IsNullOrEmpty(query) && !string.IsNullOrEmpty(text) && text.IndexOf(query, cmp) >= 0;

        // ───────────────────────── 关注列表（选择器面板）─────────────────────────

        /// <summary>
        /// 关注名单来自 followIds（逗号串，键名与默认值不变）。内容没变时保持 _followTokens 的数组身份，
        /// Rebuild 里的 ReferenceEquals 节流判据才成立；变了才重建 _followSet。
        /// </summary>
        private void SyncFollow()
        {
            string[] tokens = _followSource.Tokens;
            if (SameTokens(tokens, _followTokens)) return;
            _followTokens = tokens;
            _followSet.Clear();
            for (int i = 0; i < tokens.Length; i++) _followSet.Add(tokens[i]);
        }

        private static bool SameTokens(string[] a, string[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
            return true;
        }

        /// <summary>
        /// 关注候选里的「场景那半边」：每 0.5s（= EntityCache.RefreshInterval）采一次 prefab 名集合，
        /// 变了才 bump 版本 —— 窗口取 Revision 是每帧行为，绝不能在那里做全场景遍历（旧实现在这里踩过）。
        /// </summary>
        private void RefreshScene()
        {
            float now = Time.unscaledTime;
            if (now < _nextSceneScan) return;
            _nextSceneScan = now + EntityCache.RefreshInterval;

            int sig = 17;
            sig = Mix(sig, EntityCache.Bodies);
            sig = Mix(sig, EntityCache.Hostiles);
            sig = Mix(sig, EntityCache.Traps);
            sig = Mix(sig, EntityCache.Containers);
            sig = Mix(sig, EntityCache.Crystals);
            if (sig == _followPoolSignature) return;

            _followPoolSignature = sig;
            _followRevision++;
        }

        /// <summary>与遍历顺序无关的 hash 累积：FindObjectsOfType 的返回顺序不保证稳定。</summary>
        private static int Mix(int sig, List<Entity> source)
        {
            int sum = 0;
            for (int i = 0; i < source.Count; i++)
            {
                Transform t = source[i].Transform;
                GameObject go = t == null ? null : t.gameObject;
                string name = go == null ? null : go.name;
                if (name != null) sum += name.GetHashCode();
            }
            return sig * 31 + sum;
        }

        // ───────────────────────── 关注候选池（物品库 + 场景 prefab 四组）─────────────────────────

        private const string FollowCreatures = "creatures";
        private const string FollowTraps = "traps";
        private const string FollowContainers = "containers";
        private const string FollowCrystals = "crystals";

        private sealed class FollowEntry
        {
            internal string Group;
            internal string Id;
            internal string Display;
        }

        /// <summary>
        /// 关注候选的场景那半边：生物 / 实体（Body 层 + Hostiles 层）、陷阱、容器、水晶四组 prefab。
        /// 分组的意义是不必知道 prefab 名：组里直接列当前场景里真出现过的实体，显示名用 EntityCache 的
        /// 合成标签（暗影爬行者 / 守卫 / 显现体 …）并附 prefab 名；关注后 FollowHit 用 go.name 命中，
        /// 标签同时参与匹配。重建只在场景 prefab 集合 / 语言变化时发生（不每帧扫场景）。
        /// </summary>
        private void EnsureFollowPool()
        {
            if (_followPoolRevision == _followRevision && _followPoolLanguage == L.Language) return;

            _followPoolRevision = _followRevision;
            _followPoolLanguage = L.Language;
            _followPool.Clear();

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectPrefabs(EntityCache.Bodies, seen, FollowCreatures);
            CollectPrefabs(EntityCache.Hostiles, seen, FollowCreatures);
            CollectPrefabs(EntityCache.Traps, seen, FollowTraps);
            CollectPrefabs(EntityCache.Containers, seen, FollowContainers);
            CollectPrefabs(EntityCache.Crystals, seen, FollowCrystals);

            _followPool.Sort(CompareFollowEntry);
        }

        private static int CompareFollowEntry(FollowEntry a, FollowEntry b)
        {
            int group = GroupRank(a.Group).CompareTo(GroupRank(b.Group));
            return group != 0 ? group : string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase);
        }

        private static int GroupRank(string group)
        {
            if (group == FollowCreatures) return 0;
            if (group == FollowTraps) return 1;
            if (group == FollowContainers) return 2;
            return 3;
        }

        private void CollectPrefabs(List<Entity> source, HashSet<string> seen, string group)
        {
            for (int i = 0; i < source.Count; i++)
            {
                Transform t = source[i].Transform;
                GameObject go = t == null ? null : t.gameObject;
                string name = PrefabName(go == null ? null : go.name);
                if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;

                string label = ItemNames.OneLine(source[i].Label);
                _followPool.Add(new FollowEntry
                {
                    Group = group,
                    Id = name,
                    Display = string.IsNullOrEmpty(label) || label == name ? name : label + " (" + name + ")"
                });
            }
        }

        /// <summary>
        /// prefab 名去掉 Unity 的实例后缀 " (Clone)"。运行期实例都带这个后缀（用户实测里的
        /// "幸存者 (trader1(Clone))" 就是「标签 + 括号里的 prefab 名」），而关注列表按 prefab 名精确匹配，
        /// 所以 Id 用去后缀的名字、匹配时两种写法都认（见 FollowHit）。
        /// </summary>
        private static string PrefabName(string goName)
        {
            if (string.IsNullOrEmpty(goName)) return goName;

            const string spaced = " (Clone)";
            if (goName.EndsWith(spaced, StringComparison.Ordinal))
                return goName.Substring(0, goName.Length - spaced.Length);

            const string bare = "(Clone)";
            return goName.EndsWith(bare, StringComparison.Ordinal)
                ? goName.Substring(0, goName.Length - bare.Length).TrimEnd()
                : goName;
        }

        // ───────────────────────── 绘制 ─────────────────────────

        public void Draw()
        {
            if (!Active || _matches.Count == 0) return;

            Camera cam = Camera.main;
            if (cam == null) return;

            float scale = Theme.Scale;
            _boxSize = BoxSizeBase * scale;
            _boxHalf = _boxSize * 0.5f;
            _lineWidth = Mathf.Max(1f, scale);
            _labelWidth = LabelWidthBase * scale;
            int font = Mathf.Max(6, Mathf.RoundToInt(LabelFontBase * scale));
            _labelStyle = GuiStyles.Get(TextAnchor.MiddleCenter, font);
            _labelHeight = GuiStyles.LineHeightFor(font);

            Color color = _color.Value;
            int screenWidth = Screen.width;
            int screenHeight = Screen.height;
            Vector2 center = new Vector2(screenWidth * 0.5f, screenHeight * 0.5f);
            int limit = (int)Math.Round(_arrowLimit.Value);

            // 命中被 MaxMatches 截断时，在 HUD 顶部注明显示了多少 / 共命中多少。
            if (_totalMatches > _matches.Count)
            {
                string note = L.T("已显示最近 " + _matches.Count + " / 共 " + _totalMatches,
                                  "showing nearest " + _matches.Count + " / " + _totalMatches + " total");
                float noteWidth = 420f * scale;
                global::Live.GUI.Draw.Text(
                    new Rect((screenWidth - noteWidth) * 0.5f, 8f * scale, noteWidth, _labelHeight),
                    note, _labelStyle, color);
            }

            Body player = EntityCache.PlayerBody;
            Vector3 origin = player != null ? player.transform.position : cam.transform.position;

            _arrows.Clear();

            for (int i = 0; i < _matches.Count; i++)
            {
                Entity e = _matches[i];
                Transform t = e.Transform;
                if (t == null) continue;

                Vector3 world = t.position;

                // 改前：WorldToScreenPoint → z<=0 判定 → y 翻转 → 四个越界比较，四步现在都在 WorldProject 里。
                if (WorldProject.TryProject(cam, world, out Vector2 screen) && WorldProject.IsOnScreen(screen))
                {
                    Rect box = new Rect(screen.x - _boxHalf, screen.y - _boxHalf, _boxSize, _boxSize);
                    global::Live.GUI.Draw.Border(box, color, _lineWidth);
                    global::Live.GUI.Draw.Text(
                        new Rect(screen.x - _labelWidth * 0.5f, box.yMax + 1f, _labelWidth, _labelHeight),
                        ItemNames.OneLine(e.Label),
                        _labelStyle,
                        color);
                    continue;
                }

                if (_carriedIds.Contains(t.gameObject.GetInstanceID())) continue;
                _arrows.Add(new HudArrow.Hit
                {
                    Dir = WorldProject.ArrowDirection(cam, world),
                    Distance = Vector3.Distance(origin, world),
                    Label = ItemNames.OneLine(e.Label)
                });
            }

            if (_arrows.Count > limit)
            {
                _arrows.Sort(HudArrow.ByDistance);
                _arrows.RemoveRange(limit, _arrows.Count - limit);
            }

            for (int i = 0; i < _arrows.Count; i++)
                HudArrow.Draw(_arrows[i], center, color, _labelStyle, _labelWidth, _labelHeight);
        }

        // ───────────────────────── 数据源：单选（分类 → 物品，回填关键词）─────────────────────────

        /// <summary>
        /// 「分类 → 物品」的单选数据源：候选 = 物品库 10 类；「选中」把物品名填进关键词并关窗。
        /// 单选型（IPickerOptions.EditsList = false）：不画已添加列表与「删除」，也没有耐久 / 数量 / 放置。
        /// </summary>
        private sealed class BrowseSource : IPickerSource, IPickerOptions
        {
            private const int MaxEntries = 400;

            private static readonly List<PickerPick> NoPicks = new List<PickerPick>();

            private readonly Search _owner;

            internal BrowseSource(Search owner) => _owner = owner;

            public string Title => L.K("search_item");

            public int Revision
            {
                get
                {
                    _owner.EnsureItemPool();
                    return _owner._itemPoolVersion;
                }
            }

            public bool SupportsDurability => false;
            public bool SupportsCount => false;
            public int DefaultCount => 1;
            public bool SupportsPlacement => false;
            public string ConfirmText => L.K("picker_done");
            public bool EditsList => false;
            public bool ClosesOnAdd => true;
            public string AddText => L.K("picker_select");

            public IReadOnlyList<PickerCategory> Categories
            {
                get
                {
                    _owner.EnsureItemPool();
                    return _owner._itemCategories;
                }
            }

            public void Search(string query, string category, List<PickerEntry> results)
            {
                _owner.EnsureItemPool();
                if (results == null) return;

                string q = query == null ? string.Empty : query.Trim();
                string kind = string.IsNullOrEmpty(category) ? null : category;

                for (int i = 0; i < _owner._itemPool.Count && results.Count < MaxEntries; i++)
                {
                    PickerEntry entry = _owner._itemPool[i];
                    if (entry == null) continue;
                    if (kind != null && !string.Equals(_owner._itemPoolCats[i], kind, StringComparison.Ordinal)) continue;
                    if (q.Length > 0 && !Matches(entry.Id, entry.Display, q)) continue;
                    results.Add(entry);
                }
            }

            public string[] Details(string id)
            {
                List<string> lines = new List<string>(4);
                lines.Add(DisplayOf(id));
                lines.Add(L.K("picker_detail_id") + "：" + (id ?? string.Empty));

                ItemInfo info = null;
                try
                {
                    Dictionary<string, ItemInfo> all = Item.GlobalItems;
                    if (all != null) all.TryGetValue(id ?? string.Empty, out info);
                }
                catch (Exception e) { MiscLog.Once("Search.BrowseDetails", e); }

                if (info != null && !string.IsNullOrEmpty(info.category))
                    lines.Add(L.K("picker_detail_category") + "：" + ItemDatabase.CategoryLabel(info.category));

                return lines.ToArray();
            }

            public IReadOnlyList<PickerPick> Picks => NoPicks;

            public string Add(string id, int durability, int count)
            {
                if (string.IsNullOrEmpty(id)) return L.K("picker_no_selection");
                _owner.FillKeyword(id, DisplayOf(id));
                return string.Empty;
            }

            public void Remove(int index) { }

            public string Confirm(Vector2? target) => string.Empty;

            private string DisplayOf(string id)
            {
                if (string.IsNullOrEmpty(id)) return string.Empty;
                for (int i = 0; i < _owner._itemPool.Count; i++)
                    if (string.Equals(_owner._itemPool[i].Id, id, StringComparison.Ordinal))
                        return _owner._itemPool[i].Display;
                return id;
            }
        }

        // ───────────────────────── 数据源：关注列表（物品库 + 场景 prefab 四组）─────────────────────────

        /// <summary>
        /// 关注列表的数据源：候选 = 物品库 10 类 + 生物/实体、陷阱、容器、水晶四组 prefab；
        /// 已添加列表 = followIds（逗号串，键名与默认值不变）。名单型：添加/× 增删，没有耐久 / 数量 / 放置。
        /// </summary>
        private sealed class FollowSource : PickerListSource
        {
            private const int MaxEntries = 400;

            private readonly Search _owner;
            private readonly List<PickerCategory> _categories = new List<PickerCategory>();
            private int _catVersion = int.MinValue;
            private int _catScene = int.MinValue;
            private L.Lang _catLanguage;

            internal FollowSource(Search owner)
                : base(() => owner._followRaw.Value, raw => owner._followRaw.Value = raw)
            {
                _owner = owner;
            }

            public override string Title => L.K("search_watch_list");

            /// <summary>物品库版本 / 语言 / 场景 prefab 集合（0.5s 采样一次）任一变化都要重拉候选。</summary>
            public override int Revision
            {
                get
                {
                    ItemDatabase.Ensure();
                    return ((ItemDatabase.Version * 397) ^ (int)L.Language) * 31 + _owner._followRevision;
                }
            }

            public override IReadOnlyList<PickerCategory> Categories
            {
                get
                {
                    _owner.EnsureItemPool();
                    _owner.EnsureFollowPool();

                    if (_catVersion == _owner._itemPoolVersion && _catLanguage == L.Language
                        && _catScene == _owner._followRevision) return _categories;

                    _catVersion = _owner._itemPoolVersion;
                    _catLanguage = L.Language;
                    _catScene = _owner._followRevision;

                    _categories.Clear();
                    for (int i = 0; i < _owner._itemCategories.Count; i++) _categories.Add(_owner._itemCategories[i]);

                    AddGroupCategory(FollowCreatures, L.K("search_creatures_entities"));
                    AddGroupCategory(FollowTraps, L.K("search_traps"));
                    AddGroupCategory(FollowContainers, L.K("search_containers"));
                    AddGroupCategory(FollowCrystals, L.K("search_crystals"));
                    return _categories;
                }
            }

            public override void Search(string query, string category, List<PickerEntry> results)
            {
                if (results == null) return;
                _owner.EnsureItemPool();
                _owner.EnsureFollowPool();

                string q = query == null ? string.Empty : query.Trim();
                string kind = string.IsNullOrEmpty(category) ? null : category;

                for (int i = 0; i < _owner._itemPool.Count && results.Count < MaxEntries; i++)
                {
                    PickerEntry entry = _owner._itemPool[i];
                    if (entry == null) continue;
                    if (kind != null && !string.Equals(_owner._itemPoolCats[i], kind, StringComparison.Ordinal)) continue;
                    if (q.Length > 0 && !Matches(entry.Id, entry.Display, q)) continue;
                    results.Add(entry);
                }

                for (int i = 0; i < _owner._followPool.Count && results.Count < MaxEntries; i++)
                {
                    FollowEntry entry = _owner._followPool[i];
                    if (entry == null) continue;
                    if (kind != null && !string.Equals(entry.Group, kind, StringComparison.Ordinal)) continue;
                    if (q.Length > 0 && !Matches(entry.Id, entry.Display, q)) continue;
                    results.Add(new PickerEntry { Id = entry.Id, Display = entry.Display });
                }
            }

            public override string[] Details(string id)
            {
                List<string> lines = new List<string>(4);
                lines.Add(DisplayOf(id));
                lines.Add(L.K("picker_detail_id") + "：" + (id ?? string.Empty));
                return lines.ToArray();
            }

            protected override string DisplayOf(string id)
            {
                if (string.IsNullOrEmpty(id)) return string.Empty;

                _owner.EnsureItemPool();
                for (int i = 0; i < _owner._itemPool.Count; i++)
                    if (string.Equals(_owner._itemPool[i].Id, id, StringComparison.Ordinal))
                        return _owner._itemPool[i].Display;

                _owner.EnsureFollowPool();
                for (int i = 0; i < _owner._followPool.Count; i++)
                    if (string.Equals(_owner._followPool[i].Id, id, StringComparison.Ordinal))
                        return _owner._followPool[i].Display;

                return id;
            }

            private void AddGroupCategory(string group, string label)
            {
                for (int i = 0; i < _owner._followPool.Count; i++)
                {
                    if (!string.Equals(_owner._followPool[i].Group, group, StringComparison.Ordinal)) continue;
                    _categories.Add(new PickerCategory { Id = group, Display = label });
                    return;
                }
            }
        }

        private static bool Matches(string id, string display, string query)
        {
            if (display != null && display.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return id != null && id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
