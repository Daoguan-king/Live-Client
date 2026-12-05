using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;

namespace Live.Core
{
    /// <summary>
    /// 语言表 v2。文案的唯一文本源是编进 DLL 的嵌入资源（Live/Lang/zh-CN.json、en.json），
    /// 键是代码里的语义键（L.K("noclip")、L.K("tooltip_noclip")、L.K("keybind")…），值是该语言的整句文本。
    /// 覆盖层：BepInEx/config/Live/lang/{zh-CN,en}.json 若存在，同名键覆盖嵌入表（翻译者不改 DLL 就能试词）；
    ///   该目录不再自动生成模板 —— 嵌入表就是模板，导出/比对走工程里的 Live/Lang。
    /// 回退链（L.K）：当前语言嵌入表 → 当前语言外部覆盖 → 另一语言的同键 → 键名本身（每键只记一条日志）。
    /// 坏 JSON：只丢掉解析失败之后的条目，已解析的继续生效，每个文件只记一条日志 —— 不崩、不空白。
    /// 旧版（v1）以「中文原文」为键的外部文件照样能读：那些键会盖住同名条目，并继续为 L.T 的老调用点服务。
    /// </summary>
    internal static class LangTable
    {
        private const string Folder = "lang";
        private const string ChineseFile = "zh-CN.json";
        private const string EnglishFile = "en.json";
        private const string ChineseResource = "Live.Lang.zh-CN.json";
        private const string EnglishResource = "Live.Lang.en.json";

        private static readonly Dictionary<string, string> ZhBase = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> EnBase = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> Zh = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> En = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly ModuleLog Log = new ModuleLog("[Lang]");

        /// <summary>已经报过缺键的键（zh/en 各算一条），同一键只记一次日志。</summary>
        private static readonly HashSet<string> Missed = new HashSet<string>(StringComparer.Ordinal);

        private static bool _loaded;
        private static bool _embedded;

        /// <summary>语言表目录：BepInEx/config/Live/lang（可选覆盖层）。</summary>
        internal static string FolderPath => Path.Combine(Paths.ConfigPath, "Live", Folder);

        internal static int ChineseCount => Zh.Count;

        internal static int EnglishCount => En.Count;

        /// <summary>幂等加载：首次调用发生在 Plugin.Awake 构造模块时，早于任何绘制。</summary>
        internal static void Initialize()
        {
            if (_loaded) return;
            _loaded = true;
            LoadEmbedded();
            Reload();
        }

        /// <summary>切换语言时重读一次：覆盖层是用户手改的，改完切语言就要生效。</summary>
        internal static void Refresh()
        {
            if (!_loaded) { Initialize(); return; }
            Reload();
        }

        /// <summary>
        /// L.K 的落地：命中返回原文（空字符串也算命中 —— 有些片段本来就只有中文侧有内容）。
        /// 当前语言没有就试另一语言；两门都没有才返回键名本身，并只记一条日志。
        /// </summary>
        internal static string Resolve(string key, bool chinese)
        {
            if (key == null) return string.Empty;
            if (key.Length == 0) return key;

            string value;
            if (TryGet(key, chinese, out value)) return value;
            if (TryGet(key, !chinese, out value)) { Miss(key, chinese); return value; }

            Miss(key, chinese);
            return key;
        }

        /// <summary>命中返回译文，未命中/空值返回 null，由 L.T 回退到内联参数（保持 v1 语义）。</summary>
        internal static string Get(string key, bool chinese)
        {
            string value;
            return TryGet(key, chinese, out value) && !string.IsNullOrWhiteSpace(value) ? value : null;
        }

        /// <summary>键存在即 true（值可以是空串）；不存在才 false。</summary>
        internal static bool TryGet(string key, bool chinese, out string value)
        {
            if (!_loaded) Initialize();
            value = null;
            if (key == null || key.Length == 0) return false;

            Dictionary<string, string> map = chinese ? Zh : En;
            return map.TryGetValue(key, out value);
        }

        /// <summary>Kf 的占位符写坏时记一条（每个键一次），调用点继续显示未格式化的模板。</summary>
        internal static void ReportFormatError(string key, Exception e)
        {
            Log.Once("Format:" + key, e);
        }

        private static void Miss(string key, bool chinese)
        {
            if (Missed.Add((chinese ? "zh:" : "en:") + key))
                Log.Info("缺键 " + (chinese ? "zh-CN" : "en") + "：" + key + "（回退到" + (chinese ? "英文" : "中文") + "，两门都缺则显示键名）");
        }

        /// <summary>嵌入表只读一次：它在 DLL 里，不会变。</summary>
        private static void LoadEmbedded()
        {
            if (_embedded) return;
            _embedded = true;
            int zh = ReadResource(ChineseResource, ChineseFile, ZhBase);
            int en = ReadResource(EnglishResource, EnglishFile, EnBase);
            if (zh == 0 && en == 0)
                Log.Once("Embedded", new InvalidOperationException(
                    "DLL 里找不到嵌入语言表（" + ChineseResource + " / " + EnglishResource +
                    "）：全部文案回退到键名或内联参数，请检查 Live.csproj 的 EmbeddedResource"));
        }

        private static int ReadResource(string resourceName, string fileName, Dictionary<string, string> into)
        {
            try
            {
                Stream stream = OpenResource(resourceName, fileName);
                if (stream == null)
                {
                    Log.Once("Resource:" + resourceName, new FileNotFoundException(
                        "嵌入资源缺失：" + resourceName, fileName));
                    return 0;
                }

                using (stream)
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    Parse(reader.ReadToEnd(), resourceName, into);
                }
            }
            catch (Exception e)
            {
                Log.Once("EmbeddedRead:" + resourceName, e);
            }

            return into.Count;
        }

        /// <summary>优先按 LogicalName 取；工程改名/前缀变化时再按文件名后缀兜底匹配一次。</summary>
        private static Stream OpenResource(string resourceName, string fileName)
        {
            Assembly assembly = typeof(LangTable).Assembly;
            Stream stream = assembly.GetManifestResourceStream(resourceName);
            if (stream != null) return stream;

            string[] names = assembly.GetManifestResourceNames();
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i] == fileName || names[i].EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase))
                    return assembly.GetManifestResourceStream(names[i]);
            }

            return null;
        }

        private static void Reload()
        {
            LoadEmbedded();
            Zh.Clear();
            En.Clear();
            Copy(ZhBase, Zh);
            Copy(EnBase, En);

            string folder = null;
            int zhOverride = 0;
            int enOverride = 0;
            try
            {
                folder = FolderPath;
                zhOverride = Overlay(Path.Combine(folder, ChineseFile), Zh);
                enOverride = Overlay(Path.Combine(folder, EnglishFile), En);
            }
            catch (Exception e)
            {
                Log.Once("Reload", e);
            }

            Log.Info("语言表 嵌入 " + ZhBase.Count + "/" + EnBase.Count + " 条，外部覆盖 " +
                     zhOverride + "/" + enOverride + " 条" + (folder == null ? "" : "（" + folder + "）"));
        }

        /// <summary>覆盖层：文件不存在或为空 = 没有覆盖（不算错误）。返回该文件成功覆盖的条目数。</summary>
        private static int Overlay(string path, Dictionary<string, string> into)
        {
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length == 0) return 0;

                string text = File.ReadAllText(path, Encoding.UTF8);
                // 只有 BOM/空白的文件与「文件不存在」等价：没有覆盖，也不算坏 JSON。
                if (SkipWhite(text, 0, text.Length) >= text.Length) return 0;

                Dictionary<string, string> parsed = new Dictionary<string, string>(StringComparer.Ordinal);
                Parse(text, path, parsed);
                Copy(parsed, into);
                return parsed.Count;
            }
            catch (Exception e)
            {
                Log.Once("Overlay:" + path, e);
            }

            return 0;
        }

        private static void Copy(Dictionary<string, string> from, Dictionary<string, string> to)
        {
            foreach (KeyValuePair<string, string> pair in from) to[pair.Key] = pair.Value;
        }

        /// <summary>扁平对象 {"键":"值"}；字符串以外的值整段跳过，坏一处不拖垮整表。</summary>
        private static void Parse(string text, string path, Dictionary<string, string> into)
        {
            int n = text.Length;
            int i = SkipWhite(text, 0, n);
            if (i >= n || text[i] != '{')
            {
                Fail(path, "根节点不是对象", i);
                return;
            }

            i = SkipWhite(text, i + 1, n);
            if (i < n && text[i] == '}') return;

            while (i < n)
            {
                if (text[i] != '"')
                {
                    Fail(path, "键不是字符串", i);
                    return;
                }

                string key;
                if (!ReadString(text, i, n, out key, out i))
                {
                    Fail(path, "键字符串未闭合", i);
                    return;
                }

                i = SkipWhite(text, i, n);
                if (i >= n || text[i] != ':')
                {
                    Fail(path, "键后缺少冒号", i);
                    return;
                }

                i = SkipWhite(text, i + 1, n);
                if (i < n && text[i] == '"')
                {
                    string value;
                    if (!ReadString(text, i, n, out value, out i))
                    {
                        Fail(path, "值字符串未闭合", i);
                        return;
                    }

                    // 键以 '_' 开头的是文件内说明，不参与查找。
                    if (key.Length > 0 && key[0] != '_') into[key] = value;
                }
                else if (!SkipValue(text, ref i, n))
                {
                    Fail(path, "值格式无法识别", i);
                    return;
                }

                i = SkipWhite(text, i, n);
                if (i < n && text[i] == ',')
                {
                    i = SkipWhite(text, i + 1, n);
                    continue;
                }

                if (i < n && text[i] == '}') return;

                Fail(path, "缺少逗号或结束花括号", i);
                return;
            }
        }

        /// <summary>数字/布尔/null/嵌套对象/数组：整段跳过（本表只认字符串值）。</summary>
        private static bool SkipValue(string text, ref int i, int n)
        {
            if (i >= n) return false;

            char open = text[i];
            if (open != '{' && open != '[')
            {
                while (i < n && text[i] != ',' && text[i] != '}') i++;
                return true;
            }

            char close = open == '{' ? '}' : ']';
            int depth = 0;
            while (i < n)
            {
                char c = text[i];
                if (c == '"')
                {
                    string ignored;
                    if (!ReadString(text, i, n, out ignored, out i)) return false;
                    continue;
                }

                if (c == open) depth++;
                else if (c == close)
                {
                    depth--;
                    i++;
                    if (depth == 0) return true;
                    continue;
                }

                i++;
            }

            return false;
        }

        /// <summary>读一个 JSON 字符串字面量（含转义），end 返回右引号之后的位置。</summary>
        private static bool ReadString(string text, int start, int n, out string value, out int end)
        {
            value = null;
            end = start;
            if (start >= n || text[start] != '"') return false;

            StringBuilder sb = new StringBuilder(32);
            int i = start + 1;
            while (i < n)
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

                if (i + 1 >= n) return false;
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
                        int code;
                        if (!TryHex4(text, i + 2, n, out code)) return false;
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

        private static bool TryHex4(string text, int at, int n, out int value)
        {
            value = 0;
            if (at + 4 > n) return false;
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

        private static int SkipWhite(string text, int i, int n)
        {
            while (i < n && (char.IsWhiteSpace(text[i]) || text[i] == '\uFEFF')) i++;
            return i;
        }

        /// <summary>同一条解析错误只记一次：后续条目继续回退，不刷屏。</summary>
        private static void Fail(string path, string reason, int offset)
        {
            Log.Once("Parse:" + path,
                new FormatException("JSON 解析失败（偏移 " + offset + "）：" + reason + "；已解析的条目继续生效，其余回退到内联文案"));
        }
    }
}
