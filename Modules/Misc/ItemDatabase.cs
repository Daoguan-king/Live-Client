using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 刷物品用的静态物品数据库。分类按 wiki「未知伤亡物品分类清单」分组（数据见 WikiItemCategories）：
    /// 分类顺序与显示名都来自 wiki，游戏 ItemInfo::category 只在 wiki 表漏掉某个物品时兜底。
    ///
    /// AsmScan 复核（见 docs/MISC.md §1）：
    ///   · Item::GlobalItems（public static Dictionary&lt;string, ItemInfo&gt;）的 Key 就是 Utils::Create 需要的
    ///     Resources 路径（Utils::Create 的 IL：Resources.Load(id) → Instantiate），也等于 wiki 缩略图名去掉 Item_ 前缀；
    ///   · Item::SetupItems 一次塞 302 个 Key（base ItemInfo 245 + LiquidItemInfo 54 + BatteryInfo 3，2026-12-15 版），
    ///     WikiItemCategories 表 302 条全部命中（wiki 页面 300 条 + 新版新增 flare / cookedanimalflesh）；
    ///   · ItemInfo::fullName 是游戏本地化显示名，末尾由 fullName = Locale::GetItem(key) 统一赋值（新版 IL_be9d → IL_bea2），
    ///     可能带 &lt;color&gt;/&lt;sprite&gt; 富文本，下拉框里必须剥掉标签；
    ///   · Item::id / Item::label 是实例字段，建库时没有 Item 实例（只枚举 GlobalItems），所以静态匹配用
    ///     GlobalItems 的 Key 加 fullName；label 是玩家改名，不参与建库。
    /// GlobalItems 由 Item::SetupItems 在生成世界时重建，所以建库必须等表非空；
    /// Key 集合与 prefab 绑定，换图不变，但显示名（ItemInfo::fullName）随游戏语言变化，
    /// 因此建好后按 Locale.currentLangName 失效重枚举（失败按 5 秒退避重试，不永久放弃）。
    /// </summary>
    internal static class ItemDatabase
    {
        internal sealed class Entry
        {
            public string Id;
            public string Display;
        }

        /// <summary>wiki 表漏掉的物品归入「其他」（wiki 的「其他」在游戏里的 category 同为 custom）。</summary>
        private const string FallbackCategory = "custom";

        /// <summary>日志里附带几条未匹配样例，够补表就行。</summary>
        private const int UnmatchedSampleLimit = 5;

        private static readonly Regex RichText = new Regex("<[^>]*>", RegexOptions.Compiled);
        private static readonly Regex VersionPrefix = new Regex("^[0-9.]+-|^REL-", RegexOptions.Compiled);
        private static readonly Regex Whitespace = new Regex("\\s+", RegexOptions.Compiled);

        private static readonly List<string> CategoryKeys = new List<string>();
        private static readonly Dictionary<string, List<Entry>> ByCategory =
            new Dictionary<string, List<Entry>>(StringComparer.Ordinal);

        /// <summary>wiki 物品 id → 分类 key；名字只在 id 不命中时兜底。</summary>
        private static readonly Dictionary<string, string> IdToCategory =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, string> NameToCategory =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private static bool _mapBuilt;
        private static bool _built;
        private static int _version;
        private static float _retryAt;
        private static int _attempt;
        private static string _builtLanguage;

        /// <summary>建库版本号：变化一次即表示下拉选项需要重建。</summary>
        internal static int Version => _version;

        internal static int CategoryCount => CategoryKeys.Count;

        internal static string CategoryAt(int index)
            => index >= 0 && index < CategoryKeys.Count ? CategoryKeys[index] : null;

        internal static List<Entry> Items(string category)
        {
            if (string.IsNullOrEmpty(category)) return null;
            return ByCategory.TryGetValue(category, out List<Entry> list) ? list : null;
        }

        /// <summary>分类显示名：取 wiki 的分类中文名（英文副标题走 L.T），未知 key 原样显示。</summary>
        internal static string CategoryLabel(string category)
        {
            if (string.IsNullOrEmpty(category)) return category;
            WikiItemCategories.Cat[] cats = WikiItemCategories.All;
            for (int i = 0; i < cats.Length; i++)
            {
                WikiItemCategories.Cat cat = cats[i];
                if (cat != null && string.Equals(cat.Key, category, StringComparison.Ordinal))
                    return L.T(cat.Zh, cat.En);
            }
            return category;
        }

        /// <summary>
        /// 世界还没生成（GlobalItems 为空）时直接返回，下一帧再试；
        /// 成功一次后 _built 短路，直到游戏语言变化才重建；失败按 5 秒退避重试，不永久放弃。
        /// </summary>
        internal static void Ensure()
        {
            if (_built)
            {
                // 显示名来自游戏 Locale（ItemInfo::fullName）：游戏语言变了（LanguageSwitch 会重载场景重赋名）
                // 就重建一次；成功后 _version++ 让调用方既有的 Revision / 缓存签名重建。
                if (string.Equals(_builtLanguage, Locale.currentLangName, StringComparison.Ordinal)) return;
                _built = false;
            }
            if (Time.unscaledTime < _retryAt) return;

            try
            {
                Dictionary<string, ItemInfo> all = Item.GlobalItems;
                if (all == null || all.Count == 0) return;

                BuildMap();

                Dictionary<string, List<Entry>> buckets =
                    new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
                List<string> unmatchedSample = new List<string>(UnmatchedSampleLimit);
                int total = 0;
                int matched = 0;
                int unmatched = 0;

                foreach (KeyValuePair<string, ItemInfo> pair in all)
                {
                    string id = pair.Key;
                    if (string.IsNullOrEmpty(id)) continue;

                    ItemInfo info = pair.Value;
                    string display = Strip(info != null ? info.fullName : null);
                    if (display.Length == 0) display = id;
                    string gameCategory = info != null && !string.IsNullOrEmpty(info.category) ? info.category : "?";

                    string category = Classify(id, display, out bool hit);
                    if (hit) matched++;
                    else
                    {
                        unmatched++;
                        if (unmatchedSample.Count < UnmatchedSampleLimit)
                            unmatchedSample.Add(id + " (" + display + ") [game:" + gameCategory + "]");
                    }

                    if (!buckets.TryGetValue(category, out List<Entry> list))
                    {
                        list = new List<Entry>();
                        buckets[category] = list;
                    }
                    list.Add(new Entry { Id = id, Display = display });
                    total++;
                }

                if (total == 0) return;

                CategoryKeys.Clear();
                ByCategory.Clear();

                // 分类顺序 = wiki 页面顺序。
                WikiItemCategories.Cat[] cats = WikiItemCategories.All;
                for (int i = 0; i < cats.Length; i++)
                {
                    string key = cats[i] != null ? cats[i].Key : null;
                    if (string.IsNullOrEmpty(key) || ByCategory.ContainsKey(key)) continue;
                    if (!buckets.TryGetValue(key, out List<Entry> list) || list.Count == 0) continue;
                    AddCategory(key, list);
                }

                // 兜底：wiki 表里没有的 key（将来 wiki 增删分类时可能出现），按名字排在 wiki 分类之后。
                List<string> leftovers = new List<string>();
                foreach (KeyValuePair<string, List<Entry>> pair in buckets)
                {
                    if (pair.Value.Count == 0 || ByCategory.ContainsKey(pair.Key)) continue;
                    leftovers.Add(pair.Key);
                }
                leftovers.Sort(StringComparer.Ordinal);
                for (int i = 0; i < leftovers.Count; i++) AddCategory(leftovers[i], buckets[leftovers[i]]);

                _built = true;
                _builtLanguage = Locale.currentLangName;
                _attempt = 0;
                _retryAt = 0f;
                _version++;
                MiscLog.Info("物品数据库已建立：" + CategoryKeys.Count + " 个分类 / " + total + " 个物品（wiki 匹配 "
                             + matched + "，未匹配 " + unmatched + "）"
                             + " (item database: " + CategoryKeys.Count + " categories, " + total + " items)");
                if (unmatched > 0)
                {
                    MiscLog.Info("物品未进 wiki 表 " + unmatched + " 条，已归入「其他」"
                                 + (unmatched > unmatchedSample.Count ? "（前 " + unmatchedSample.Count + " 条）" : "")
                                 + "：" + string.Join("，", unmatchedSample));
                }
            }
            catch (Exception e)
            {
                _attempt++;
                _retryAt = Time.unscaledTime + 5f;
                if (_attempt == 1) MiscLog.Once("ItemDatabase.Build", e);
                if (_attempt >= 5 && (_attempt == 5 || _attempt % 10 == 0))
                    LivePlugin.Log?.LogWarning("[Misc] ItemDatabase 连续建立失败 " + _attempt + " 次，5 秒后继续重试: " + e.Message);
            }
        }

        /// <summary>wiki 表 → 两张查找表：id 优先，中文名兜底。只建一次。</summary>
        private static void BuildMap()
        {
            if (_mapBuilt) return;

            WikiItemCategories.Cat[] cats = WikiItemCategories.All;
            for (int i = 0; i < cats.Length; i++)
            {
                WikiItemCategories.Cat cat = cats[i];
                if (cat == null || string.IsNullOrEmpty(cat.Key) || cat.Items == null) continue;

                for (int j = 0; j < cat.Items.Length; j++)
                {
                    string raw = cat.Items[j];
                    if (string.IsNullOrEmpty(raw)) continue;

                    int bar = raw.IndexOf('|');
                    string id = bar < 0 ? raw : raw.Substring(0, bar);
                    string name = bar < 0 ? raw : raw.Substring(bar + 1);

                    if (id.Length > 0 && !IdToCategory.ContainsKey(id)) IdToCategory[id] = cat.Key;

                    string norm = NormalizeName(name);
                    if (norm.Length > 0 && !NameToCategory.ContainsKey(norm)) NameToCategory[norm] = cat.Key;
                }
            }

            _mapBuilt = true;
        }

        private static string Classify(string id, string display, out bool matched)
        {
            if (IdToCategory.TryGetValue(id, out string category))
            {
                matched = true;
                return category;
            }

            string norm = NormalizeName(display);
            if (norm.Length > 0 && NameToCategory.TryGetValue(norm, out category))
            {
                matched = true;
                return category;
            }

            matched = false;
            return FallbackCategory;
        }

        private static void AddCategory(string key, List<Entry> list)
        {
            list.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase));
            Disambiguate(list);
            CategoryKeys.Add(key);
            ByCategory[key] = list;
        }

        /// <summary>同一分类里可能有同名物品（例如不同品质/变体），重名时补 id 以便区分。</summary>
        private static void Disambiguate(List<Entry> list)
        {
            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < list.Count; i++)
            {
                counts.TryGetValue(list[i].Display, out int n);
                counts[list[i].Display] = n + 1;
            }
            for (int i = 0; i < list.Count; i++)
            {
                Entry entry = list[i];
                if (counts[entry.Display] > 1) entry.Display = entry.Display + " (" + entry.Id + ")";
            }
        }

        /// <summary>
        /// 名字归一化：剥富文本、去空白、忽略大小写，并去掉 wiki 里个别条目的版本前缀
        /// （如「0.0.7-紧急再生芯片」「REL-超再生增幅芯片」），这样和游戏 fullName 能对上。
        /// </summary>
        private static string NormalizeName(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string value = VersionPrefix.Replace(RichText.Replace(text, ""), "");
            value = Whitespace.Replace(value, "");
            return value.ToLowerInvariant();
        }

        /// <summary>剥掉 &lt;color=...&gt; / &lt;sprite=...&gt; 之类的富文本标签，只留纯文本。</summary>
        private static string Strip(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return RichText.Replace(text, "").Trim();
        }
    }
}
