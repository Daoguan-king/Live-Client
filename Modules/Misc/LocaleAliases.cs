using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 双语名称表：中文环境下要按英文名搜索物品，唯一可靠的数据源是游戏自带的 Lang/EN.json 与 Lang/zh-CN.json。
    ///   · ItemInfo::fullName = Locale::GetItem(Item::GlobalItems 的 Key)
    ///     （Item::SetupItems 的 IL_bd4d/IL_bd52：ldsfld GlobalItems → get_Key → call Locale::GetItem → stfld ItemInfo::fullName），
    ///     而 Locale::GetString(type 0) 查的就是 Language::main（IL：switch → currentLang.main，
    ///     TryGetValue 失败才原样返回），所以 main[id] 就是同一 id 的当前语言显示名，另一语言的 main[id] 正是它的别名。
    ///   · 不能用 Locale::GetAllLanguages：它只保留 MiniLang{name,description,reference}，把 Language 字典丢掉了。
    ///   · 不能用 Locale::ChangeLanguage：它会写 PlayerPrefs["locale"] 并重载当前场景。
    ///   · Live.csproj 没有引用 Newtonsoft.Json（且不允许改 csproj），所以这里用一个只认 "k":"v" 的最小扫描器解析 main 段。
    /// 读取失败只会让别名查询返回 false，不影响原有匹配路径。
    /// </summary>
    internal static class LocaleAliases
    {
        private static readonly Dictionary<string, string> EnglishNames = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> ChineseNames = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// 屏幕标签的双语对照：生物/陷阱没有游戏侧名字字段（types 'Character|Animal' TOTAL=0），
        /// EntityCache 用 L.T 拼出「守卫 / 地雷 …」（取名逻辑见 Modules/Render/Snapshots/EntityNames.cs 的
        /// TrapLabel / BuildingLabel / BodyLabel），这里只保存 EntityNames 用到的语言键，中英两种写法
        /// 运行时从 LangTable 取（L.K 的同一份文本源），不再手抄第二份值；EntityNames 新增标签键时加到这里。
        /// </summary>
        private static readonly string[] LabelKeys =
        {
            "guard", "spider", "survivor", "trader", "mine", "bear_trap", "fan", "spikes",
            "ceiling_turret", "gun_mine", "sawblade", "laser_drone",
            "turret", "coil", "sound_cannon", "barbed_wire", "glass_shards",
            "piston", "jump_pad", "banana_plant", "lava_geyser", "spent_fuel",
            "blood_nest", "mushroom_cap"
        };

        /// <summary>
        /// 同一实体的「同义写法组」：组内任一写法都能互相命中。用途是官译改名后旧名仍然搜得到 ——
        /// 本模组旧版把 LaserdroneScript 标成「激光无人机 / Laser drone」，现在显示官方名
        /// 「冷冻无人机 / Cryo-drone」，但用户输入旧名也必须还能命中同一台机器。
        /// </summary>
        private static readonly string[][] LabelGroups =
        {
            new[] { "冷冻无人机", "Cryo-drone", "激光无人机", "Laser drone" }
        };

        private static bool _loaded;
        private static float _retryAt;
        private static int _attempt;

        internal static bool Ready => EnglishNames.Count > 0 || ChineseNames.Count > 0;

        /// <summary>成功后只读一次；文件缺失/读取失败按 5 秒退避重试，多次失败才记 Warning。</summary>
        internal static void Ensure()
        {
            if (_loaded) return;
            if (Time.unscaledTime < _retryAt) return;

            try
            {
                string root = Path.Combine(Application.dataPath, "Lang");
                bool en = Load(Path.Combine(root, "EN.json"), EnglishNames);
                bool zh = Load(Path.Combine(root, "zh-CN.json"), ChineseNames);
                if (!en || !zh || EnglishNames.Count == 0 || ChineseNames.Count == 0)
                {
                    _attempt++;
                    _retryAt = Time.unscaledTime + 5f;
                    string missing = !en ? "EN.json" : (!zh ? "zh-CN.json" : "main 段为空");
                    if (_attempt == 1)
                        MiscLog.Once("LocaleAliases.Ensure",
                            new FileNotFoundException("语言表缺失或无法读取：" + missing));
                    if (_attempt >= 5 && (_attempt == 5 || _attempt % 10 == 0))
                        LivePlugin.Log?.LogWarning("[Misc] LocaleAliases 读取语言表失败 " + _attempt + " 次（" + missing + "），5 秒后继续重试");
                    return;
                }

                _loaded = true;
                _attempt = 0;
                _retryAt = 0f;
                MiscLog.Info("双语名称表：" + EnglishNames.Count + " 条英文 / " + ChineseNames.Count + " 条中文");
            }
            catch (Exception e)
            {
                _attempt++;
                _retryAt = Time.unscaledTime + 5f;
                if (_attempt == 1) MiscLog.Once("LocaleAliases.Ensure", e);
                if (_attempt >= 5 && (_attempt == 5 || _attempt % 10 == 0))
                    LivePlugin.Log?.LogWarning("[Misc] LocaleAliases 读取语言表连续失败 " + _attempt + " 次，5 秒后继续重试: " + e.Message);
            }
        }

        /// <summary>物品 id 的当前语言显示名之外的另一种写法是否包含关键词（中英文都能命中）。</summary>
        internal static bool Contains(string id, string query, StringComparison cmp)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(query)) return false;
            Ensure();
            return ValueContains(EnglishNames, id, query, cmp) || ValueContains(ChineseNames, id, query, cmp);
        }

        /// <summary>名单等值匹配：名单项可能是另一语言的显示名（旧配置里手写过英文名）。</summary>
        internal static bool NameEquals(string id, string key)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(key)) return false;
            Ensure();
            string name = Lookup(EnglishNames, id);
            if (name != null && string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) return true;
            name = Lookup(ChineseNames, id);
            return name != null && string.Equals(name, key, StringComparison.OrdinalIgnoreCase);
        }

        internal static string English(string id)
        {
            Ensure();
            return Lookup(EnglishNames, id);
        }

        internal static string Chinese(string id)
        {
            Ensure();
            return Lookup(ChineseNames, id);
        }

        /// <summary>合成标签的跨语言命中：label 与词表里某一项相同，就用同一对里的另一种写法去匹配关键词。</summary>
        internal static bool LabelContains(string label, string query, StringComparison cmp)
        {
            if (string.IsNullOrEmpty(label) || string.IsNullOrEmpty(query)) return false;
            for (int i = 0; i < LabelKeys.Length; i++)
            {
                string zh = LangTable.Get(LabelKeys[i], true);
                string en = LangTable.Get(LabelKeys[i], false);
                if (!LabelEquals(label, zh) && !LabelEquals(label, en)) continue;
                if (zh != null && zh.IndexOf(query, cmp) >= 0) return true;
                if (en != null && en.IndexOf(query, cmp) >= 0) return true;
            }

            for (int g = 0; g < LabelGroups.Length; g++)
            {
                string[] group = LabelGroups[g];
                if (!GroupContains(group, label)) continue;

                for (int i = 0; i < group.Length; i++)
                {
                    if (group[i].IndexOf(query, cmp) >= 0) return true;
                }
            }
            return false;
        }

        /// <summary>标签与语言值相等；形如「幸存者 A」的稳定字母标签按「值以空格结尾」的前缀认。</summary>
        private static bool LabelEquals(string label, string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            if (string.Equals(label, value, StringComparison.Ordinal)) return true;
            return value[value.Length - 1] == ' ' && label.StartsWith(value, StringComparison.Ordinal);
        }

        private static bool GroupContains(string[] group, string label)
        {
            for (int i = 0; i < group.Length; i++)
            {
                if (string.Equals(group[i], label, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static string Lookup(Dictionary<string, string> map, string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            return map.TryGetValue(id, out string name) && !string.IsNullOrEmpty(name) ? name : null;
        }

        private static bool ValueContains(Dictionary<string, string> map, string id, string query, StringComparison cmp)
        {
            string name = Lookup(map, id);
            return name != null && name.IndexOf(query, cmp) >= 0;
        }

        private static bool Load(string path, Dictionary<string, string> into)
        {
            if (!File.Exists(path)) return false;
            ParseMain(File.ReadAllText(path, Encoding.UTF8), into);
            return true;
        }

        /// <summary>定位顶层的 "main" 键，再扫描它后面的对象字面量。</summary>
        private static void ParseMain(string text, Dictionary<string, string> into)
        {
            const string Key = "\"main\"";
            int from = 0;
            while (from < text.Length)
            {
                int at = text.IndexOf(Key, from, StringComparison.Ordinal);
                if (at < 0) return;
                int i = SkipWhite(text, at + Key.Length);
                if (i < text.Length && text[i] == ':')
                {
                    i = SkipWhite(text, i + 1);
                    if (i < text.Length && text[i] == '{')
                    {
                        ReadPairs(text, i, into);
                        return;
                    }
                }
                from = at + Key.Length;
            }
        }

        /// <summary>从 '{' 开始只收深度 1 的字符串对，嵌套对象/数组只用来调整深度，遇到配对的 '}' 结束。</summary>
        private static void ReadPairs(string text, int openBrace, Dictionary<string, string> into)
        {
            int depth = 0;
            int i = openBrace;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '"')
                {
                    if (!ReadString(text, i, out string key, out int end)) return;
                    int colon = SkipWhite(text, end);
                    if (depth == 1 && colon < text.Length && text[colon] == ':')
                    {
                        int v = SkipWhite(text, colon + 1);
                        if (v < text.Length && text[v] == '"')
                        {
                            if (!ReadString(text, v, out string value, out int vend)) return;
                            if (!into.ContainsKey(key)) into[key] = value;
                            i = vend;
                            continue;
                        }
                        i = colon + 1;
                        continue;
                    }
                    i = end;
                    continue;
                }

                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth <= 0) return;
                }
                i++;
            }
        }

        /// <summary>读取一个 JSON 字符串字面量（含转义），end 返回右引号之后的位置。</summary>
        private static bool ReadString(string text, int start, out string value, out int end)
        {
            value = null;
            end = start;
            if (start >= text.Length || text[start] != '"') return false;

            StringBuilder sb = new StringBuilder(32);
            int i = start + 1;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '"')
                {
                    value = sb.ToString();
                    end = i + 1;
                    return true;
                }

                if (c != '\\')
                {
                    sb.Append(c);
                    i++;
                    continue;
                }

                if (i + 1 >= text.Length) return false;
                char escape = text[i + 1];
                switch (escape)
                {
                    case '"': sb.Append('"'); i += 2; break;
                    case '\\': sb.Append('\\'); i += 2; break;
                    case '/': sb.Append('/'); i += 2; break;
                    case 'b': sb.Append('\b'); i += 2; break;
                    case 'f': sb.Append('\f'); i += 2; break;
                    case 'n': sb.Append('\n'); i += 2; break;
                    case 'r': sb.Append('\r'); i += 2; break;
                    case 't': sb.Append('\t'); i += 2; break;
                    case 'u':
                    {
                        if (!TryHex4(text, i + 2, out int code)) return false;
                        sb.Append((char)code);
                        i += 6;
                        break;
                    }
                    default:
                        sb.Append(escape);
                        i += 2;
                        break;
                }
            }
            return false;
        }

        private static bool TryHex4(string text, int at, out int value)
        {
            value = 0;
            if (at + 4 > text.Length) return false;
            for (int i = 0; i < 4; i++)
            {
                char c = text[at + i];
                int digit;
                if (c >= '0' && c <= '9') digit = c - '0';
                else if (c >= 'a' && c <= 'f') digit = c - 'a' + 10;
                else if (c >= 'A' && c <= 'F') digit = c - 'A' + 10;
                else return false;
                value = value * 16 + digit;
            }
            return true;
        }

        private static int SkipWhite(string text, int i)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            return i;
        }
    }
}
