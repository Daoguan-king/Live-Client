using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx;

namespace Live.Core
{
    /// <summary>
    /// 外部语言表：把 L.T(中文, English) 的文案搬到 BepInEx/config/Live/lang/{zh-CN,en}.json，调用点一行都不用改。
    ///   · 键 = 调用点的中文原文，值 = 该语言的文本；查找顺序见 L.T：进程内 Override → 本表 → 调用点内联参数。
    ///   · 缺文件/空文件：先把 LangSeed 里的模板写盘（首次运行）；写不出来就只走回退路径。
    ///   · JSON 损坏：保留已解析出的条目，同一文件只记一条日志，其余条目继续回退到内联文案 —— 不崩、不空白。
    ///   · 改中文原文会让旧键失配；失配即回退，界面仍显示正确文案，只是丢掉这一条自定义译文。
    /// 运行期只读；切换语言时由 L.Language 调 Refresh() 重读，用户手改的文件无需重启游戏。
    /// </summary>
    internal static class LangTable
    {
        private const string Folder = "lang";
        private const string ChineseFile = "zh-CN.json";
        private const string EnglishFile = "en.json";

        private static readonly Dictionary<string, string> Zh = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> En = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly ModuleLog Log = new ModuleLog("[Lang]");

        private static bool _loaded;

        /// <summary>语言表目录：BepInEx/config/Live/lang。</summary>
        internal static string FolderPath => Path.Combine(Paths.ConfigPath, "Live", Folder);

        internal static int ChineseCount => Zh.Count;

        internal static int EnglishCount => En.Count;

        /// <summary>幂等加载：首次调用发生在 Plugin.Awake 构造模块时，早于任何绘制。</summary>
        internal static void Initialize()
        {
            if (_loaded) return;
            _loaded = true;
            Reload();
        }

        /// <summary>切换语言时重读一次：文件是用户手改的，改完切语言就要生效。</summary>
        internal static void Refresh()
        {
            if (!_loaded) { Initialize(); return; }
            Reload();
        }

        /// <summary>命中返回译文，未命中/空值返回 null，由 L.T 回退到内联参数。</summary>
        internal static string Get(string key, bool chinese)
        {
            if (!_loaded) Initialize();
            if (key == null || key.Length == 0) return null;

            Dictionary<string, string> map = chinese ? Zh : En;
            if (map.Count == 0) return null;

            string value;
            if (!map.TryGetValue(key, out value)) return null;
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static void Reload()
        {
            Zh.Clear();
            En.Clear();

            string folder = null;
            int zh = 0;
            int en = 0;
            try
            {
                folder = FolderPath;
                Directory.CreateDirectory(folder);
                zh = Load(Path.Combine(folder, ChineseFile), LangSeed.Chinese, Zh);
                en = Load(Path.Combine(folder, EnglishFile), LangSeed.English, En);
            }
            catch (Exception e)
            {
                Log.Once("Reload", e);
            }

            Log.Info("语言表 " + zh + " 条中文 / " + en + " 条英文" + (folder == null ? "" : "（" + folder + "）"));
        }

        /// <summary>读一个文件；缺文件或空文件先补写模板。返回该表最终条目数。</summary>
        private static int Load(string path, string template, Dictionary<string, string> into)
        {
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length == 0)
                {
                    try
                    {
                        File.WriteAllText(path, template, new UTF8Encoding(true));
                        Log.Info("已生成语言表模板：" + path);
                    }
                    catch (Exception e)
                    {
                        // 写不出来（目录被占、只读盘……）：整个文件走内联回退，这类失败每个文件只记一条。
                        Log.Once("Missing:" + path, new FileNotFoundException(
                            "语言表不可用，全部回退到代码内联文案（模板写入失败：" + e.GetType().Name + ": " + e.Message + "）", path));
                        return 0;
                    }
                }

                Parse(File.ReadAllText(path, Encoding.UTF8), path, into);
            }
            catch (Exception e)
            {
                Log.Once("Read:" + path, e);
            }

            return into.Count;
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
