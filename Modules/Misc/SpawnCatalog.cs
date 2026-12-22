using System;
using System.Collections.Generic;
using System.Diagnostics;
using Live.Core;
using Live.GUI;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 刷生物窗口的名单与分类的唯一出处（生物 / 陷阱 / 其它），一次 Resources.LoadAll 建好，之后只做过滤。
    ///
    /// 名单来源就是游戏自己的 spawn 补全表（ConsoleScript::RegisterSpawnEntities，decompile 第 130-141 行）：
    ///   Resources.LoadAll&lt;GameObject&gt;("") → 只留带 Item 或 BuildingEntity 的 → 用 GameObject.name 当 id。
    /// 刷生物窗口要的是「可生成的建造物/生物」，所以这里取同一张表的 BuildingEntity 那一半
    /// （Item 那一半由 ItemDatabase 负责），判类时再看根节点有没有 Body。
    ///
    /// 分类判据（全部复用既有实现，不新造白名单）：
    ///   · 生物 = 根节点有 Body（与 ESP 生物层同判据），或 BuildingEntity.animal（游戏自己给动物打的标）；
    ///   · 陷阱 = TrapRules.IsTrap（ESP 陷阱层同一份判据：HazardScan 的 IL 判据 + 辐射剂量 + 间歇泉）；
    ///   · 其它 = 剩下的可生成建造物（容器、灯、门、梯子、家具……）。
    /// 同名变体（编辑器副本，GameObject 名相同）：只留一条，分类取「最具体」的那一类（生物 &gt; 陷阱 &gt; 其它），
    /// 名字带 " (1)" 这类副本后缀的、且存在同名基名时跳过（LoadAll 会把它们也列出来，但它们不是可用的资源路径）。
    ///
    /// 成本：成功前每次重试做一次 LoadAll（失败按 5 秒退避）；成功后 Ensure 只是一次 bool 读 + 语言比较；
    /// 耗时打进日志（[Misc] 生成名单：N 个预制体（生物 a / 陷阱 b / 其它 c））。
    /// </summary>
    internal static class SpawnCatalog
    {
        internal const string Creature = "creature";
        internal const string Trap = "trap";
        internal const string Other = "other";

        /// <summary>单个分类的条目上限（窗口自己也会再兜一次）。</summary>
        private const int MaxEntries = 400;

        /// <summary>空结果先按 5 秒退避重试；到这一次数才记 Warning（之后继续按 5 秒重试，不永久放弃）。</summary>
        private const int MaxEmptyBuilds = 3;

        private static readonly List<PickerEntry> Every = new List<PickerEntry>();
        private static readonly List<PickerCategory> Cats = new List<PickerCategory>();
        private static readonly Dictionary<string, List<PickerEntry>> Buckets =
            new Dictionary<string, List<PickerEntry>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, GameObject> Prefabs =
            new Dictionary<string, GameObject>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> Kinds =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> Names =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private static bool _built;
        private static int _emptyBuilds;
        private static int _version;
        private static float _retryAt;
        private static int _attempt;

        /// <summary>建名单时的界面语言：换语言只重算显示名（Locale 是运行期的），不重新 LoadAll。</summary>
        private static L.Lang _namesLanguage;

        /// <summary>建名单时的游戏语言：显示名来自 Locale.GetBuilding，游戏语言变了也要重算。</summary>
        private static string _gameLanguage;

        /// <summary>O(1) 版本号：建好一次 / 换语言各变一次（窗口只在它变化时重新拉列表）。</summary>
        internal static int Version
        {
            get
            {
                Ensure();
                return _version;
            }
        }

        /// <summary>分类顺序 = 生物 / 陷阱 / 其它（「全部」由窗口自己加在最前面）。</summary>
        internal static IReadOnlyList<PickerCategory> Categories
        {
            get
            {
                Ensure();
                return Cats;
            }
        }

        /// <summary>按分类过滤（category 为 null/空 = 全部）；搜索与分类可叠加。</summary>
        internal static void Search(string query, string category, List<PickerEntry> results)
        {
            Ensure();
            if (results == null) return;

            string q = query == null ? string.Empty : query.Trim();
            string kind = string.IsNullOrEmpty(category) ? null : category;

            for (int i = 0; i < Every.Count && results.Count < MaxEntries; i++)
            {
                PickerEntry entry = Every[i];
                if (entry == null) continue;
                if (kind != null && !KindIs(entry.Id, kind)) continue;
                if (q.Length > 0 && !Matches(entry, q)) continue;
                results.Add(entry);
            }
        }

        internal static GameObject Prefab(string id)
        {
            Ensure();
            if (string.IsNullOrEmpty(id)) return null;
            GameObject prefab;
            return Prefabs.TryGetValue(id, out prefab) ? prefab : null;
        }

        /// <summary>条目所属分类 id（生物 / 陷阱 / 其它）；未知 id 返回 null。</summary>
        internal static string Kind(string id)
        {
            Ensure();
            if (string.IsNullOrEmpty(id)) return null;
            string kind;
            return Kinds.TryGetValue(id, out kind) ? kind : null;
        }

        /// <summary>分类显示名（窗口的分类行与明细里的「分类」都用它）。</summary>
        internal static string KindLabel(string kind)
        {
            if (string.Equals(kind, Creature, StringComparison.Ordinal)) return L.K("picker_category_creature");
            if (string.Equals(kind, Trap, StringComparison.Ordinal)) return L.K("picker_category_trap");
            if (string.Equals(kind, Other, StringComparison.Ordinal)) return L.K("picker_category_other");
            return string.Empty;
        }

        internal static string Name(string id) => NameOf(id);

        internal static int Count(string kind)
        {
            Ensure();
            List<PickerEntry> list;
            return kind != null && Buckets.TryGetValue(kind, out list) ? list.Count : 0;
        }

        private static bool KindIs(string id, string kind)
        {
            if (string.IsNullOrEmpty(id)) return false;
            string actual;
            return Kinds.TryGetValue(id, out actual) && string.Equals(actual, kind, StringComparison.Ordinal);
        }

        private static bool Matches(PickerEntry entry, string query)
        {
            if (entry.Display != null && entry.Display.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return entry.Id != null && entry.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string NameOf(string id)
        {
            if (string.IsNullOrEmpty(id)) return string.Empty;

            string name;
            if (Names.TryGetValue(id, out name) && name.Length > 0) return name;

            // 与 EntityNames.BuildingLabel 同一套兜底：Locale::GetBuilding 返回键本身 = 没有本地化名。
            try
            {
                string localized = ItemNames.Strip(Locale.GetBuilding(id));
                if (localized.Length > 0 && !string.Equals(localized, id, StringComparison.Ordinal)) return localized;
            }
            catch (Exception e)
            {
                MiscLog.Once("SpawnCatalog.Name", e);
            }

            return id;
        }

        // ───────────────────── 名单构建 ─────────────────────

        private static void Ensure()
        {
            if (_built)
            {
                // 换语言后显示名是旧的（缓存里存的是当时 Locale 的结果）：只重算名字，代价可忽略。
                if (_namesLanguage != L.Language
                    || !string.Equals(_gameLanguage, Locale.currentLangName, StringComparison.Ordinal)) RefreshNames();
                return;
            }

            if (Time.unscaledTime < _retryAt) return;

            Stopwatch watch = Stopwatch.StartNew();

            try
            {
                // 游戏自己那张表就是这么来的（ConsoleScript::RegisterSpawnEntities）。
                GameObject[] prefabs = Resources.LoadAll<GameObject>(string.Empty);
                if (prefabs == null || prefabs.Length == 0)
                {
                    _emptyBuilds++;
                    _retryAt = Time.unscaledTime + 5f;
                    if (_emptyBuilds == MaxEmptyBuilds || (_emptyBuilds > MaxEmptyBuilds && _emptyBuilds % 10 == 0))
                        LivePlugin.Log?.LogWarning("[Misc] 生成名单为空：资源里没有可读的预制体（第 " + _emptyBuilds
                                                   + " 次，5 秒后继续重试）(spawn catalog empty: Resources.LoadAll returned nothing)");
                    return;
                }

                int candidates = CountAllCandidates(prefabs);
                Collect(prefabs);
                watch.Stop();

                _built = true;
                _namesLanguage = L.Language;
                _gameLanguage = Locale.currentLangName;
                _attempt = 0;
                _emptyBuilds = 0;
                _retryAt = 0f;
                _version++;
                MiscLog.Info("生成名单：" + Every.Count + " 个预制体（生物 " + Count(Creature)
                             + " / 陷阱 " + Count(Trap) + " / 其它 " + Count(Other) + "）"
                             + "，一次 Resources.LoadAll 共 " + prefabs.Length + " 个 GameObject、用时 "
                             + watch.ElapsedMilliseconds + " ms（原始候选 " + candidates + " 条，同名变体合并 "
                             + (candidates - Every.Count) + " 条）"
                             + " (spawn catalog: " + Every.Count + " prefabs = " + Count(Creature) + " creatures + "
                             + Count(Trap) + " traps + " + Count(Other) + " other from " + prefabs.Length
                             + " GameObjects in " + watch.ElapsedMilliseconds + " ms)");
            }
            catch (Exception e)
            {
                _attempt++;
                _retryAt = Time.unscaledTime + 5f;
                if (_attempt == 1) MiscLog.Once("SpawnCatalog.Build", e);
                if (_attempt >= 5 && (_attempt == 5 || _attempt % 10 == 0))
                    LivePlugin.Log?.LogWarning("[Misc] SpawnCatalog 连续建立失败 " + _attempt + " 次，5 秒后继续重试: " + e.Message);
                return;
            }
        }

        /// <summary>一次遍历：判类、去重、按显示名排序。</summary>
        private static void Collect(GameObject[] prefabs)
        {
            Every.Clear();
            Buckets.Clear();
            Prefabs.Clear();
            Kinds.Clear();
            Names.Clear();
            Cats.Clear();

            // 第一遍：名字 → 选中的预制体与分类（同名时留「最具体」的那一类）。
            List<string> order = new List<string>(512);
            Dictionary<string, string> kindOf = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, GameObject> prefabOf = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            HashSet<string> allNames = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < prefabs.Length; i++)
            {
                GameObject prefab = prefabs[i];
                if (prefab == null || string.IsNullOrEmpty(prefab.name)) continue;
                if (prefab.GetComponent<BuildingEntity>() == null) continue;

                allNames.Add(prefab.name);
            }

            for (int i = 0; i < prefabs.Length; i++)
            {
                GameObject prefab = prefabs[i];
                if (prefab == null || string.IsNullOrEmpty(prefab.name)) continue;

                BuildingEntity building = prefab.GetComponent<BuildingEntity>();
                if (building == null) continue;

                string id = prefab.name;
                if (IsCopyName(id) && allNames.Contains(BaseName(id))) continue;

                string kind = Classify(building, prefab.GetComponent<Body>());

                string existingKind;
                if (kindOf.TryGetValue(id, out existingKind))
                {
                    if (Rank(kind) <= Rank(existingKind)) continue;
                }
                else
                {
                    order.Add(id);
                }

                kindOf[id] = kind;
                prefabOf[id] = prefab;
            }

            // 第二遍：按类别装桶、取名、排序。
            for (int i = 0; i < order.Count; i++)
            {
                string id = order[i];
                GameObject prefab = prefabOf[id];
                string kind = kindOf[id];
                string display = NameOf(id);

                Prefabs[id] = prefab;
                Kinds[id] = kind;
                Names[id] = display;

                List<PickerEntry> list;
                if (!Buckets.TryGetValue(kind, out list))
                {
                    list = new List<PickerEntry>();
                    Buckets[kind] = list;
                }
                list.Add(new PickerEntry { Id = id, Display = display });
            }

            AddCategory(Creature, "picker_category_creature");
            AddCategory(Trap, "picker_category_trap");
            AddCategory(Other, "picker_category_other");

            // 全部：按分类顺序拼一份扁平表（搜索遍历它，分类过滤靠 Kinds）。
            for (int i = 0; i < Cats.Count; i++)
            {
                List<PickerEntry> list;
                if (!Buckets.TryGetValue(Cats[i].Id, out list)) continue;
                Every.AddRange(list);
            }

        }

        private static int CountAllCandidates(GameObject[] prefabs)
        {
            int count = 0;
            for (int i = 0; i < prefabs.Length; i++)
            {
                GameObject prefab = prefabs[i];
                if (prefab == null || string.IsNullOrEmpty(prefab.name)) continue;
                if (prefab.GetComponent<BuildingEntity>() == null) continue;
                count++;
            }
            return count;
        }

        private static void AddCategory(string kind, string labelKey)
        {
            List<PickerEntry> list;
            if (!Buckets.TryGetValue(kind, out list) || list.Count == 0) return;

            list.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase));
            Disambiguate(list);
            Cats.Add(new PickerCategory { Id = kind, Display = L.K(labelKey) });
        }

        /// <summary>同一分类里可能有同名（不同 id 撞名）：重名时补 id 以便区分。</summary>
        private static void Disambiguate(List<PickerEntry> list)
        {
            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < list.Count; i++)
            {
                int n;
                counts.TryGetValue(list[i].Display, out n);
                counts[list[i].Display] = n + 1;
            }
            for (int i = 0; i < list.Count; i++)
            {
                PickerEntry entry = list[i];
                if (counts[entry.Display] > 1) entry.Display = entry.Display + " (" + entry.Id + ")";
            }
        }

        /// <summary>分类优先级：同名变体里取最具体的一类（生物 &gt; 陷阱 &gt; 其它）。</summary>
        private static int Rank(string kind)
        {
            if (string.Equals(kind, Creature, StringComparison.Ordinal)) return 2;
            if (string.Equals(kind, Trap, StringComparison.Ordinal)) return 1;
            return 0;
        }

        private static string Classify(BuildingEntity building, Body body)
        {
            if (body != null || (building != null && building.animal)) return Creature;
            if (building != null && TrapRules.IsTrap(building)) return Trap;
            return Other;
        }

        private const string CopySuffix = " (";
        private static bool IsCopyName(string name)
        {
            int at = name.LastIndexOf(CopySuffix, StringComparison.Ordinal);
            if (at <= 0 || name[name.Length - 1] != ')') return false;
            for (int i = at + CopySuffix.Length; i < name.Length - 1; i++)
                if (name[i] < '0' || name[i] > '9') return false;
            return true;
        }

        private static string BaseName(string name)
        {
            int at = name.LastIndexOf(CopySuffix, StringComparison.Ordinal);
            return at > 0 ? name.Substring(0, at) : name;
        }

        /// <summary>按当前语言重算显示名（分类名与条目名一起），并让窗口重新拉列表。</summary>
        private static void RefreshNames()
        {
            _namesLanguage = L.Language;
            _gameLanguage = Locale.currentLangName;
            Names.Clear();

            for (int i = 0; i < Cats.Count; i++)
            {
                PickerCategory cat = Cats[i];
                if (cat == null) continue;
                cat.Display = KindLabel(cat.Id);
            }

            for (int i = 0; i < Every.Count; i++)
            {
                PickerEntry entry = Every[i];
                if (entry == null) continue;
                entry.Display = NameOf(entry.Id);
                Names[entry.Id] = entry.Display;
            }

            for (int i = 0; i < Cats.Count; i++)
            {
                List<PickerEntry> list;
                if (!Buckets.TryGetValue(Cats[i].Id, out list)) continue;
                list.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase));
                Disambiguate(list);
            }

            _version++;
        }
    }
}
