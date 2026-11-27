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
    ///     「分类 → 物品」两个下拉框：选中物品即把它的名字回填进关键词，完全不依赖键盘。
    ///   · 关注列表（与 Xray 同形态的 IdPicker）：分类 → 条目 → 加入 / 移出 / 清空，
    ///     分类 = 物品库各分类 + 「生物 / 实体」「陷阱」「容器」「水晶」四组 prefab（生物组里直接是
    ///     暗影爬行者 / 守卫 / 显现体 这类当前场景里出现过的实体）；id 落在隐藏的 followIds 里，
    ///     命中的实体始终高亮，与关键词结果取并集。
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

        internal static bool Active;

        private static string Placeholder => L.T("（未加载）", "(not loaded)");

        private readonly TextSetting _query;
        private readonly BoolSetting _caseSensitive;
        private readonly BoolSetting _itemsOnly;
        private readonly ColorSetting _color;
        private readonly SliderSetting _arrowLimit;
        private readonly EnumSetting _pickCategory;
        private readonly EnumSetting _pickItem;
        private readonly TextSetting _followRaw;
        private readonly IdPicker _follow;

        private readonly List<Entity> _matches = new List<Entity>();
        private readonly HashSet<int> _carriedIds = new HashSet<int>();
        private readonly List<HudArrow.Hit> _arrows = new List<HudArrow.Hit>();
        private readonly HashSet<string> _followSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly string[] NoIds = new string[0];

        private string[] _followTokens = NoIds;
        private string[] _builtFollowTokens = NoIds;

        private string _builtQuery = string.Empty;
        private bool _builtCaseSensitive;
        private bool _builtItemsOnly;
        private float _nextRebuild = float.NegativeInfinity;

        private int _pickerVersion = -1;
        private int _pickerLang = -1;
        private bool _syncingPicker;

        private GUIStyle _labelStyle;
        private float _boxSize;
        private float _boxHalf;
        private float _lineWidth;
        private float _labelWidth;
        private float _labelHeight;

        public Search()
        {
            _query = Add(new TextSetting("query", L.T("关键词", "Keyword"), ""));
            _caseSensitive = Add(new BoolSetting("caseSensitive", L.T("区分大小写", "Case sensitive"), false));
            _itemsOnly = Add(new BoolSetting("itemsOnly", L.T("只显示物品", "Items only"), false));
            _color = Add(new ColorSetting("color", L.T("高亮颜色", "Highlight color"), Theme.Hex("#FFE45C")));
            _arrowLimit = Add(new SliderSetting("arrowLimit", L.T("屏幕外箭头上限", "Offscreen arrows"), 8.0, 1.0, 32.0, 0));
            _pickCategory = Add(new EnumSetting("pickCategory", L.T("物品分类（选完回填关键词）", "Item category (fills keyword)"),
                new[] { Placeholder }));
            _pickItem = Add(new EnumSetting("pickItem", L.T("物品", "Item"), new[] { Placeholder }));

            // 关注列表：隐藏 TextSetting 做持久化（逗号串，向后兼容），界面由 IdPicker 维护。
            _followRaw = Add(new TextSetting("followIds", L.T("关注列表 id", "Watch list ids"), ""));
            _follow = new IdPicker("Search.Follow", "follow", _followRaw, FollowSignature, BuildFollowGroups, s => Add(s),
                new IdPicker.Labels
                {
                    Category = L.T("关注分类", "Watch category"),
                    Item = L.T("关注条目", "Watch entry"),
                    List = L.T("关注列表", "Watch list"),
                    Add = L.T("加入关注：", "Watch: "),
                    Remove = L.T("移出关注：", "Unwatch: "),
                    Clear = L.T("清空关注", "Clear watch list")
                });

            _pickCategory.Changed += SyncItemOptions;
            _pickItem.Changed += OnPickItem;
        }

        public override string Name => "Search";

        public override string DisplayName => L.T("查找", "Search");

        public override string Description => L.T(
            "输入关键词，高亮名字匹配的物品 / 生物 / 陷阱 / 容器 / 带效果的水晶；屏幕外的目标在屏幕边缘显示方向箭头与距离。" +
            "物品按游戏内名、英文名（读游戏自带的 Lang/EN.json 与 Lang/zh-CN.json）、物品 id 和 prefab 名匹配，" +
            "中文界面也能用 Dressing / bandage 搜到绷带；IMGUI 输入框收不到中文输入法，可以直接用下面两个下拉框选物品回填关键词。" +
            "关注列表（分类 → 条目 → 加入 / 移出 / 清空）里的目标始终高亮，与关键词结果取并集；" +
            "分类除了物品还有「生物 / 实体」（暗影爬行者 / 守卫 / 显现体 …）、「陷阱」、「容器」、「水晶」四组。" +
            "陷阱与守卫用模组合成标签（地雷 / 尖刺 / 守卫 …），商人显示游戏自己的物种名（Experiment / Milky / Dune），剧情人名搜不到。",
            "Type a keyword to box matching items, creatures, traps and containers; off-screen matches " +
            "get an edge arrow with distance. Items match by localized name, the other language's name (read from " +
            "the game's own Lang/EN.json and Lang/zh-CN.json), item id and prefab name, so Dressing / bandage both " +
            "find a bandage on a Chinese install; IMGUI cannot take IME input, so the two dropdowns below fill the " +
            "keyword for you. The watch list (category -> entry -> add / remove / clear) always highlights its ids " +
            "and is OR-ed with the keyword; besides item categories it has Creatures / entities, Traps, Containers " +
            "and Crystals groups. Traps and guards use synthesized labels; traders show the game's own species name.");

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
                SyncPicker();
                Rebuild();
            }
            catch (Exception e) { MiscLog.Once("Search.OnUpdate", e); }
        }

        public bool Visible => Active && _matches.Count > 0;

        // ───────────────────────── 下拉框：分类 → 物品（回填关键词）─────────────────────────

        /// <summary>物品库由 Item::SetupItems 在生成世界时重建，建好后 Version 才非 0；语言切换也要重建显示名。</summary>
        private void SyncPicker()
        {
            ItemDatabase.Ensure();

            int version = ItemDatabase.Version;
            int lang = (int)L.Language;
            if (version == _pickerVersion && lang == _pickerLang) return;
            _pickerVersion = version;
            _pickerLang = lang;

            int count = ItemDatabase.CategoryCount;
            string[] labels = new string[Math.Max(1, count)];
            for (int i = 0; i < count; i++) labels[i] = ItemDatabase.CategoryLabel(ItemDatabase.CategoryAt(i));
            if (count == 0) labels[0] = Placeholder;

            // SetOptions 会触发 Changed，这里统一在 _syncingPicker 里跑，避免把第一个物品写进关键词。
            _syncingPicker = true;
            try { _pickCategory.SetOptions(labels, count == 0 ? 0 : _pickCategory.Index); }
            finally { _syncingPicker = false; }
            SyncItemOptions();
        }

        private void SyncItemOptions()
        {
            List<ItemDatabase.Entry> list = ItemDatabase.Items(ItemDatabase.CategoryAt(_pickCategory.Index));
            string[] labels;
            if (list == null || list.Count == 0) labels = new[] { Placeholder };
            else
            {
                labels = new string[list.Count];
                for (int i = 0; i < list.Count; i++) labels[i] = list[i].Display;
            }

            _syncingPicker = true;
            try { _pickItem.SetOptions(labels, 0); }
            finally { _syncingPicker = false; }
        }

        /// <summary>选中物品即回填关键词；重名物品的 " (id)" 后缀只用于区分下拉项，回填时剥掉。</summary>
        private void OnPickItem()
        {
            if (_syncingPicker) return;
            List<ItemDatabase.Entry> list = ItemDatabase.Items(ItemDatabase.CategoryAt(_pickCategory.Index));
            if (list == null || list.Count == 0) return;
            int index = _pickItem.Index;
            if (index < 0 || index >= list.Count) return;

            ItemDatabase.Entry entry = list[index];
            string display = entry.Display ?? string.Empty;
            string suffix = " (" + entry.Id + ")";
            if (entry.Id != null && display.EndsWith(suffix, StringComparison.Ordinal))
                display = display.Substring(0, display.Length - suffix.Length);
            if (display.Length > 0) _query.Value = display;
        }

        // ───────────────────────── 匹配 ─────────────────────────

        private void Rebuild()
        {
            string query = _query.Value;
            query = query == null ? string.Empty : query.Trim();
            bool caseSensitive = _caseSensitive.Value;
            bool itemsOnly = _itemsOnly.Value;

            SyncFollow();
            ItemNames.RefreshCarried();

            bool changed = query != _builtQuery || caseSensitive != _builtCaseSensitive || itemsOnly != _builtItemsOnly
                           || !ReferenceEquals(_followTokens, _builtFollowTokens);
            float now = Time.unscaledTime;
            if (!changed && now < _nextRebuild) return;

            _nextRebuild = now + EntityCache.RefreshInterval;
            _builtQuery = query;
            _builtCaseSensitive = caseSensitive;
            _builtItemsOnly = itemsOnly;
            _builtFollowTokens = _followTokens;

            _matches.Clear();
            _carriedIds.Clear();
            if (query.Length == 0 && _followSet.Count == 0) return;

            StringComparison cmp = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            Collect(EntityCache.Items, query, cmp, true);
            Collect(EntityCache.Bodies, query, cmp, false);
            if (itemsOnly) return;
            Collect(EntityCache.Traps, query, cmp, false);
            Collect(EntityCache.Containers, query, cmp, false);
            Collect(EntityCache.Crystals, query, cmp, false);   // 「水晶 · 传送」这类合成标签也能搜
            // 生物/守卫这类「有血量但不是 Body」的敌对实体（暗影爬行者等）在 Hostiles 层里。
            Collect(EntityCache.Hostiles, query, cmp, false);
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

        // ───────────────────────── 关注列表（IdPicker）─────────────────────────

        /// <summary>关注列表与 Xray 同一形态；Tokens 数组引用变化即代表名单变了。</summary>
        private void SyncFollow()
        {
            _follow.Sync();
            string[] tokens = _follow.Tokens;
            if (ReferenceEquals(tokens, _followTokens)) return;
            _followTokens = tokens;
            _followSet.Clear();
            for (int i = 0; i < tokens.Length; i++) _followSet.Add(tokens[i]);
        }

        /// <summary>分组数据源版本：物品库 / 语言 / 场景里出现过的 prefab 名集合任一变化都要重建下拉项。</summary>
        private static int FollowSignature()
        {
            ItemDatabase.Ensure();
            int sig = (ItemDatabase.Version * 397) ^ (int)L.Language;
            sig = Mix(sig, EntityCache.Bodies);
            sig = Mix(sig, EntityCache.Traps);
            sig = Mix(sig, EntityCache.Containers);
            sig = Mix(sig, EntityCache.Crystals);
            sig = Mix(sig, EntityCache.Hostiles);
            return sig;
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

        /// <summary>
        /// 关注列表候选：物品库全部分类 + 「生物 / 实体」「陷阱」「容器」「水晶」四组 prefab。
        /// 分组的用处是不必知道 prefab 名：生物 / 实体组里直接列当前场景里真出现过的实体，显示名用
        /// EntityCache 的合成标签（暗影爬行者 / 守卫 / 显现体 …）并附 prefab 名，选中即恒高亮
        /// （FollowHit 用 go.name 命中，标签同时参与匹配）。
        /// </summary>
        private static void BuildFollowGroups(IdPicker picker)
        {
            int count = ItemDatabase.CategoryCount;
            for (int i = 0; i < count; i++) IdPicker.AddCategory(picker, ItemDatabase.CategoryAt(i));

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 生物 / 实体：Body 层（人形生物）+ Hostiles 层（没有 Body 的守卫 / 暗影爬行者 / 显现体）。
            List<IdPicker.Entry> bodies = new List<IdPicker.Entry>();
            CollectPrefabs(EntityCache.Bodies, seen, bodies);
            CollectPrefabs(EntityCache.Hostiles, seen, bodies);
            AddGroup(picker, L.T("生物 / 实体", "Creatures / entities"), bodies);

            List<IdPicker.Entry> traps = new List<IdPicker.Entry>();
            CollectPrefabs(EntityCache.Traps, seen, traps);
            AddGroup(picker, L.T("陷阱", "Traps"), traps);

            List<IdPicker.Entry> containers = new List<IdPicker.Entry>();
            CollectPrefabs(EntityCache.Containers, seen, containers);
            AddGroup(picker, L.T("容器", "Containers"), containers);

            List<IdPicker.Entry> crystals = new List<IdPicker.Entry>();
            CollectPrefabs(EntityCache.Crystals, seen, crystals);
            AddGroup(picker, L.T("水晶", "Crystals"), crystals);
        }

        private static void AddGroup(IdPicker picker, string label, List<IdPicker.Entry> entries)
        {
            if (entries.Count == 0) return;
            entries.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase));
            picker.Group(label, entries);
        }

        private static void CollectPrefabs(List<Entity> source, HashSet<string> seen, List<IdPicker.Entry> into)
        {
            for (int i = 0; i < source.Count; i++)
            {
                Transform t = source[i].Transform;
                GameObject go = t == null ? null : t.gameObject;
                string name = PrefabName(go == null ? null : go.name);
                if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;

                string label = ItemNames.OneLine(source[i].Label);
                into.Add(new IdPicker.Entry
                {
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

            Body player = EntityCache.PlayerBody;
            Vector3 origin = player != null ? player.transform.position : cam.transform.position;

            _arrows.Clear();

            for (int i = 0; i < _matches.Count; i++)
            {
                Entity e = _matches[i];
                Transform t = e.Transform;
                if (t == null) continue;

                Vector3 world = t.position;
                Vector3 screen = cam.WorldToScreenPoint(world);
                bool behind = screen.z <= 0f;

                float sx = screen.x;
                float sy = screenHeight - screen.y;

                if (!behind && sx >= 0f && sx <= screenWidth && sy >= 0f && sy <= screenHeight)
                {
                    Rect box = new Rect(sx - _boxHalf, sy - _boxHalf, _boxSize, _boxSize);
                    global::Live.GUI.Draw.Border(box, color, _lineWidth);
                    global::Live.GUI.Draw.Text(
                        new Rect(sx - _labelWidth * 0.5f, box.yMax + 1f, _labelWidth, _labelHeight),
                        ItemNames.OneLine(e.Label),
                        _labelStyle,
                        color);
                    continue;
                }

                if (_carriedIds.Contains(t.gameObject.GetInstanceID())) continue;
                _arrows.Add(new HudArrow.Hit
                {
                    Dir = HudArrow.Direction(cam, world),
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
                HudArrow.Draw(_arrows[i], center, color, screenWidth, screenHeight, _labelStyle, _labelWidth, _labelHeight);
        }
    }

    /// <summary>
    /// 屏幕边缘方向箭头 + 距离文字的唯一实现（查找 / 矿透共用，禁止复制第二份）。
    /// 渲染约定：Dir 是「要往哪边转」的屏幕方向（y 已翻转到 GUI 坐标），箭头沿 Dir 贴到屏幕边缘，
    /// 文字沿 Dir 反向挪进屏幕内；所有尺寸由调用方传进来的 Theme 缩放派生值决定。
    /// </summary>
    internal static class HudArrow
    {
        private const float LengthBase = 14f;
        private const float WidthBase = 10f;
        private const float MarginBase = 26f;

        internal struct Hit
        {
            public Vector2 Dir;
            public float Distance;
            public string Label;
        }

        internal static readonly Comparison<Hit> ByDistance = (a, b) => a.Distance.CompareTo(b.Distance);

        /// <summary>
        /// 屏幕方向：摄像机局部空间的 XY（y 轴向上）就是"要往哪边转"的方向，换到 GUI 空间要把 y 取反。
        /// 目标正后方时 XY 退化到 0，箭头固定指下缘。前提：W&gt;0 时投影方向与局部 XY 同号，W&lt;0 时
        /// Unity 的投影坐标本身被镜像过，所以这里只用局部 XY，不碰 WorldToScreenPoint 的数值。
        /// </summary>
        internal static Vector2 Direction(Camera cam, Vector3 world)
        {
            Vector3 local = cam.transform.InverseTransformPoint(world);
            Vector2 dir = new Vector2(local.x, -local.y);
            if (dir.sqrMagnitude < 1e-4f) dir = new Vector2(0f, 1f);
            return dir.normalized;
        }

        internal static string Text(string name, float distance)
        {
            string meters = distance.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "m";
            return string.IsNullOrEmpty(name) ? meters : name + "  " + meters;
        }

        /// <summary>箭头贴边 + 距离文字：箭头中心线指向目标，文字往屏幕中心方向挪，超界时夹回屏幕内。</summary>
        internal static void Draw(Hit hit, Vector2 center, Color color, int screenWidth, int screenHeight,
            GUIStyle style, float labelWidth, float labelHeight)
        {
            float scale = Theme.Scale;
            Vector2 dir = hit.Dir;
            float margin = MarginBase * scale;
            float halfWidth = Mathf.Max(1f, center.x - margin);
            float halfHeight = Mathf.Max(1f, center.y - margin);

            float kx = Mathf.Abs(dir.x) > 1e-4f ? halfWidth / Mathf.Abs(dir.x) : float.MaxValue;
            float ky = Mathf.Abs(dir.y) > 1e-4f ? halfHeight / Mathf.Abs(dir.y) : float.MaxValue;
            Vector2 tip = center + dir * Mathf.Min(kx, ky);

            float length = LengthBase * scale;
            Triangle(tip, dir, length, WidthBase * scale * 0.5f, color);

            float offset = length + labelHeight + 2f;
            Rect label = new Rect(
                tip.x - dir.x * offset - labelWidth * 0.5f,
                tip.y - dir.y * offset - labelHeight * 0.5f,
                labelWidth,
                labelHeight);
            label.x = Mathf.Clamp(label.x, 0f, Mathf.Max(0f, screenWidth - label.width));
            label.y = Mathf.Clamp(label.y, 0f, Mathf.Max(0f, screenHeight - label.height));

            global::Live.GUI.Draw.Text(label, Text(hit.Label, hit.Distance), style, color);
        }

        /// <summary>实心三角箭头（tip 朝外）：按屏幕行切片段落画，每行一次 DrawTexture，避免逐像素调用。</summary>
        private static void Triangle(Vector2 tip, Vector2 dir, float length, float halfWidth, Color color)
        {
            Vector2 back = tip - dir * length;
            Vector2 perp = new Vector2(-dir.y, dir.x);
            Vector2 a = back + perp * halfWidth;
            Vector2 b = back - perp * halfWidth;

            float minY = Mathf.Floor(Mathf.Min(tip.y, Mathf.Min(a.y, b.y)));
            float maxY = Mathf.Ceil(Mathf.Max(tip.y, Mathf.Max(a.y, b.y)));
            for (float y = minY; y <= maxY; y += 1f)
            {
                float row = y + 0.5f;
                float lo = float.MaxValue;
                float hi = float.MinValue;
                Span(row, tip, a, ref lo, ref hi);
                Span(row, a, b, ref lo, ref hi);
                Span(row, b, tip, ref lo, ref hi);
                if (hi > lo) global::Live.GUI.Draw.Fill(new Rect(lo, y, hi - lo, 1f), color);
            }
        }

        private static void Span(float y, Vector2 from, Vector2 to, ref float lo, ref float hi)
        {
            float dy = to.y - from.y;
            if (Mathf.Abs(dy) < 1e-5f) return;
            float t = (y - from.y) / dy;
            if (t < 0f || t > 1f) return;
            float x = from.x + (to.x - from.x) * t;
            if (x < lo) lo = x;
            if (x > hi) hi = x;
        }
    }
}
