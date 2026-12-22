using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Live.Core;
using Live.GUI.Hud;
using UnityEngine;
// Live.Modules.World 下有个子命名空间 Path（寻路），裸写 Path 会解析到它，所以 System.IO.Path 走别名。
using IOPath = System.IO.Path;

namespace Live.Modules.World
{
    /// <summary>
    /// 存档文件的取证结论（全部来自游戏本体，不是猜的）：
    ///   · 路径：Application.persistentDataPath 目录下的 *.sv 槽文件（新版多存档槽）：
    ///     SaveSystem::SaveGame 写到 persistentDataPath + "\" + Guid.NewGuid() + ".sv"（IL_07be-07ed）；
    ///     HasSave() = File.Exists(runToLoad)（IL_0000-000a）；主菜单 PreRunScript::RefreshSaves 用
    ///     Directory.GetFiles(persistentDataPath, "*.sv") 枚举并按 LastWriteTime 倒序显示；
    ///     点一份槽 → PreRunScript::LoadRun 把 SaveSystem.runToLoad 设成该文件路径、loadedRun = true（IL_0034-003b）。
    ///   · 格式：gzip(JSON)。SaveSystem::Zip 用 GZipStream(CompressionLevel.Optimal) + StreamWriter(Encoding.ASCII)，
    ///     SaveSystem::Unzip 用 GZipStream(Decompress) + StreamReader(Encoding.ASCII)；正文由 JsonConvert.SerializeObject 产出。
    ///     所以：读写都用游戏自己的 Zip/Unzip，既不引新程序集，也保证与游戏字节级的同一套编码。
    ///   · 生命周期：TryLoadGame 成功读完后 File.Delete(runToLoad)（IL_0b98-0b9d）并清空 runToLoad（IL_0ba2-0ba7）；
    ///     游戏内保存时 SaveGame 会写出新的 Guid 槽，游戏内没有「当前槽」可原地改。
    ///   · 写回风险点：ASCII 编码会把非 ASCII 字符写成 '?'，因此序列化时一律把 >0x7E 的字符转成 \uXXXX。
    /// </summary>
    internal enum SaveKind
    {
        Object = 0,
        Array = 1,
        Number = 2,
        String = 3,
        Bool = 4,
        Null = 5
    }

    internal sealed class SaveFormatException : Exception
    {
        internal SaveFormatException(string message) : base(message) { }
    }

    /// <summary>
    /// 极简 JSON DOM：标量保留原文（Raw）——未编辑的值按原文写回，数值精度与写法一个字符都不变。
    /// 字符串节点存解码后的 Text，写出时统一按 ASCII 安全规则转义。
    /// </summary>
    internal sealed class SaveNode
    {
        internal SaveKind Kind;
        internal string Raw;
        internal string Text;
        internal List<string> Keys;
        internal List<SaveNode> Values;
        internal List<SaveNode> Items;

        internal SaveNode Member(string name)
        {
            if (Kind != SaveKind.Object || Keys == null || name == null) return null;
            for (int i = 0; i < Keys.Count; i++)
                if (string.Equals(Keys[i], name, StringComparison.Ordinal)) return Values[i];
            return null;
        }

        internal string AsDisplay()
        {
            if (Kind == SaveKind.String) return Text ?? "";
            return Raw ?? "";
        }

        internal void SetInt(long value)
        {
            Kind = SaveKind.Number;
            Raw = value.ToString(CultureInfo.InvariantCulture);
            Text = null;
        }

        internal void SetNumber(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new SaveFormatException("non-finite number");
            // 存档里这些字段都是 Single：按 float 往返，避免写出一串没意义的 double 尾数。
            float single = (float)value;
            Kind = SaveKind.Number;
            Raw = single == value
                ? single.ToString("R", CultureInfo.InvariantCulture)
                : value.ToString("R", CultureInfo.InvariantCulture);
            Text = null;
        }

        internal void SetBool(bool value)
        {
            Kind = SaveKind.Bool;
            Raw = value ? "true" : "false";
            Text = null;
        }

        internal void SetString(string value)
        {
            Kind = SaveKind.String;
            Text = value ?? "";
            Raw = null;
        }

        internal void SetMember(string name, SaveNode value)
        {
            if (Kind != SaveKind.Object) throw new SaveFormatException("not an object");
            for (int i = 0; i < Keys.Count; i++)
            {
                if (!string.Equals(Keys[i], name, StringComparison.Ordinal)) continue;
                Values[i] = value;
                return;
            }
            Keys.Add(name);
            Values.Add(value);
        }

        /// <summary>深拷贝：缓存里的「未编辑模板」交给编辑器时克隆一份，编辑器怎么改都不污染模板。</summary>
        internal SaveNode Clone()
        {
            SaveNode copy = new SaveNode { Kind = Kind, Raw = Raw, Text = Text };
            if (Keys != null) copy.Keys = new List<string>(Keys);
            if (Values != null)
            {
                copy.Values = new List<SaveNode>(Values.Count);
                for (int i = 0; i < Values.Count; i++)
                    copy.Values.Add(Values[i] == null ? null : Values[i].Clone());
            }
            if (Items != null)
            {
                copy.Items = new List<SaveNode>(Items.Count);
                for (int i = 0; i < Items.Count; i++)
                    copy.Items.Add(Items[i] == null ? null : Items[i].Clone());
            }
            return copy;
        }

        internal static SaveNode NewObject() => new SaveNode { Kind = SaveKind.Object, Keys = new List<string>(), Values = new List<SaveNode>() };

        internal static SaveNode NewString(string value) => new SaveNode { Kind = SaveKind.String, Text = value ?? "" };

        internal static SaveNode NewNull() => new SaveNode { Kind = SaveKind.Null, Raw = "null" };

        internal static SaveNode NewBool(bool value) => new SaveNode { Kind = SaveKind.Bool, Raw = value ? "true" : "false" };

        internal static SaveNode NewInt(long value) => new SaveNode { Kind = SaveKind.Number, Raw = value.ToString(CultureInfo.InvariantCulture) };

        internal static SaveNode NewNumber(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new SaveFormatException("non-finite number");
            float single = (float)value;
            return new SaveNode
            {
                Kind = SaveKind.Number,
                Raw = single == value
                    ? single.ToString("R", CultureInfo.InvariantCulture)
                    : value.ToString("R", CultureInfo.InvariantCulture)
            };
        }

        internal bool TryGetBool(out bool value)
        {
            value = string.Equals(Raw, "true", StringComparison.Ordinal);
            return Kind == SaveKind.Bool && (value || string.Equals(Raw, "false", StringComparison.Ordinal));
        }

        internal bool TryGetDouble(out double value)
        {
            value = 0d;
            if (Kind != SaveKind.Number || Raw == null) return false;
            return double.TryParse(Raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }

    /// <summary>JSON 读写：严格解析（拒绝尾随内容、控制字符、NaN/Infinity），写出时 ASCII 安全转义。</summary>
    internal static class SaveJson
    {
        internal static SaveNode Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) throw new SaveFormatException("empty json");
            int index = 0;
            SkipWhite(text, ref index);
            SaveNode node = ParseValue(text, ref index);
            SkipWhite(text, ref index);
            if (index != text.Length) throw new SaveFormatException("trailing data at " + index.ToString(CultureInfo.InvariantCulture));
            return node;
        }

        internal static string Serialize(SaveNode node)
        {
            StringBuilder sb = new StringBuilder(1 << 19);
            Write(sb, node);
            return sb.ToString();
        }

        private static SaveNode ParseValue(string s, ref int i)
        {
            SkipWhite(s, ref i);
            if (i >= s.Length) throw new SaveFormatException("unexpected end of json");
            switch (s[i])
            {
                case '{': return ParseObject(s, ref i);
                case '[': return ParseArray(s, ref i);
                case '"':
                {
                    SaveNode node = new SaveNode { Kind = SaveKind.String };
                    node.Text = ParseString(s, ref i);
                    return node;
                }
                case 't': Literal(s, ref i, "true"); return new SaveNode { Kind = SaveKind.Bool, Raw = "true" };
                case 'f': Literal(s, ref i, "false"); return new SaveNode { Kind = SaveKind.Bool, Raw = "false" };
                case 'n': Literal(s, ref i, "null"); return new SaveNode { Kind = SaveKind.Null, Raw = "null" };
                default: return ParseNumber(s, ref i);
            }
        }

        private static SaveNode ParseObject(string s, ref int i)
        {
            SaveNode node = new SaveNode
            {
                Kind = SaveKind.Object,
                Keys = new List<string>(),
                Values = new List<SaveNode>()
            };
            i++;
            SkipWhite(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return node; }

            while (true)
            {
                SkipWhite(s, ref i);
                if (i >= s.Length || s[i] != '"') throw new SaveFormatException("expected key at " + i.ToString(CultureInfo.InvariantCulture));
                string key = ParseString(s, ref i);
                SkipWhite(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new SaveFormatException("expected ':' at " + i.ToString(CultureInfo.InvariantCulture));
                i++;
                SaveNode value = ParseValue(s, ref i);
                node.Keys.Add(key);
                node.Values.Add(value);
                SkipWhite(s, ref i);
                if (i >= s.Length) throw new SaveFormatException("unterminated object");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return node; }
                throw new SaveFormatException("expected ',' or '}' at " + i.ToString(CultureInfo.InvariantCulture));
            }
        }

        private static SaveNode ParseArray(string s, ref int i)
        {
            SaveNode node = new SaveNode { Kind = SaveKind.Array, Items = new List<SaveNode>() };
            i++;
            SkipWhite(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return node; }

            while (true)
            {
                node.Items.Add(ParseValue(s, ref i));
                SkipWhite(s, ref i);
                if (i >= s.Length) throw new SaveFormatException("unterminated array");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; return node; }
                throw new SaveFormatException("expected ',' or ']' at " + i.ToString(CultureInfo.InvariantCulture));
            }
        }

        private static string ParseString(string s, ref int i)
        {
            i++;   // 开引号
            StringBuilder sb = new StringBuilder(32);
            while (true)
            {
                if (i >= s.Length) throw new SaveFormatException("unterminated string");
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\')
                {
                    if (c < ' ') throw new SaveFormatException("control character in string");
                    sb.Append(c);
                    continue;
                }

                if (i >= s.Length) throw new SaveFormatException("unterminated escape");
                char e = s[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                    {
                        if (i + 4 > s.Length) throw new SaveFormatException("bad unicode escape");
                        int code = 0;
                        for (int k = 0; k < 4; k++)
                        {
                            int d = HexDigit(s[i + k]);
                            if (d < 0) throw new SaveFormatException("bad unicode escape");
                            code = (code << 4) | d;
                        }
                        i += 4;
                        sb.Append((char)code);
                        break;
                    }
                    default: throw new SaveFormatException("bad escape '\\" + e + "'");
                }
            }
        }

        private static int HexDigit(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static SaveNode ParseNumber(string s, ref int i)
        {
            int start = i;
            if (i < s.Length && s[i] == '-') i++;
            int digits = 0;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; digits++; }
            if (digits == 0) throw new SaveFormatException("bad number at " + start.ToString(CultureInfo.InvariantCulture));

            if (i < s.Length && s[i] == '.')
            {
                i++;
                int frac = 0;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; frac++; }
                if (frac == 0) throw new SaveFormatException("bad fraction at " + start.ToString(CultureInfo.InvariantCulture));
            }

            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                i++;
                if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                int exp = 0;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; exp++; }
                if (exp == 0) throw new SaveFormatException("bad exponent at " + start.ToString(CultureInfo.InvariantCulture));
            }

            string raw = s.Substring(start, i - start);
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                || double.IsNaN(parsed) || double.IsInfinity(parsed))
                throw new SaveFormatException("number out of range at " + start.ToString(CultureInfo.InvariantCulture));

            return new SaveNode { Kind = SaveKind.Number, Raw = raw };
        }

        private static void Literal(string s, ref int i, string literal)
        {
            if (i + literal.Length > s.Length || string.CompareOrdinal(s, i, literal, 0, literal.Length) != 0)
                throw new SaveFormatException("bad literal at " + i.ToString(CultureInfo.InvariantCulture));
            i += literal.Length;
        }

        private static void SkipWhite(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') { i++; continue; }
                break;
            }
        }

        private static void Write(StringBuilder sb, SaveNode node)
        {
            if (node == null) { sb.Append("null"); return; }

            switch (node.Kind)
            {
                case SaveKind.Object:
                {
                    sb.Append('{');
                    for (int i = 0; i < node.Keys.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        AppendString(sb, node.Keys[i]);
                        sb.Append(':');
                        Write(sb, node.Values[i]);
                    }
                    sb.Append('}');
                    return;
                }
                case SaveKind.Array:
                {
                    sb.Append('[');
                    for (int i = 0; i < node.Items.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        Write(sb, node.Items[i]);
                    }
                    sb.Append(']');
                    return;
                }
                case SaveKind.String:
                    AppendString(sb, node.Text);
                    return;
                default:
                    sb.Append(node.Raw ?? "null");
                    return;
            }
        }

        /// <summary>
        /// ASCII 安全写出：SaveSystem::Zip 的 StreamWriter 用 Encoding.ASCII，非 ASCII 会被写成 '?'。
        /// 所以这里把 0x7F 以上与所有控制字符都转成 \uXXXX —— 中文自定义名才不会被吃掉。
        /// </summary>
        private static void AppendString(StringBuilder sb, string text)
        {
            sb.Append('"');
            if (text != null)
            {
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < ' ' || c > '\u007e')
                                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            else
                                sb.Append(c);
                            break;
                    }
                }
            }
            sb.Append('"');
        }
    }

    /// <summary>
    /// 一个存档槽。新版（2026-12-15）把单存档改成了多槽：
    ///   · SaveSystem::SaveGame 写到 Application.persistentDataPath + "\" + Guid.NewGuid() + ".sv"
    ///     （IL_07be-07ed：get_persistentDataPath / ldstr "\" / Guid.NewGuid / ToString / ldstr ".sv" / Concat / WriteAllBytes）；
    ///   · 主菜单 PreRunScript::RefreshSaves 用 Directory.GetFiles(persistentDataPath, "*.sv") 枚举、
    ///     按 LastWriteTime 倒序（IL_0015-0048），逐份读 biome/character/cId/runTime/totalTraveled/cheatedSave 渲染列表；
    ///   · 点一份存档 → PreRunScript::LoadRun(filePath, character)：SaveSystem.runToLoad = filePath; loadedRun = true（IL_0034-003b）。
    /// 所以「槽」= 存档目录下一个 *.sv 文件，没有别的索引文件。
    /// </summary>
    internal sealed class SaveSlotInfo
    {
        internal string Path;
        internal string FileName;
        internal string Key;
        internal DateTime Modified;
        internal long Size;
        internal bool Readable;
        internal string Error;

        // 摘要（RefreshSaves 同款字段）
        internal int Biome;
        internal int Character;
        internal int CId;
        internal float RunTime;
        internal int TotalTraveled;
        internal bool Cheated;
    }

    /// <summary>存档文件：加载、结构校验、备份、写回、回读校验与回滚（全部按槽走）。</summary>
    internal sealed class SaveFile
    {
        internal const string Extension = ".sv";
        internal const string BackupSuffix = ".bak";

        /// <summary>存档目录：Application.persistentDataPath（RefreshSaves 的 GetFiles 基目录）。</summary>
        internal static string Folder => Application.persistentDataPath;

        internal string SlotPath { get; private set; }
        internal string SlotKey { get; private set; }
        internal string BackupPath => SlotPath + BackupSuffix;

        internal static string BackupPathOf(string slotPath) => slotPath == null ? null : slotPath + BackupSuffix;

        internal static bool HasBackup(string slotPath) => !string.IsNullOrEmpty(slotPath) && File.Exists(BackupPathOf(slotPath));

        /// <summary>
        /// 枚举全部存档槽：与游戏同一条规则 —— Directory.GetFiles(persistentDataPath, "*.sv")，
        /// 按 LastWriteTime 倒序（PreRunScript::RefreshSaves IL_0015-0048）。有多少列多少。
        /// </summary>
        /// <summary>
        /// 槽解析缓存：键 = 完整路径，命中条件 = mtime(UTC ticks) + 文件长度都没变。
        /// 目的：开面板 / 重读槽列表时不再对每个 *.sv 解压 + 解析一遍；选中槽的 TryLoad 直接克隆模板。
        /// </summary>
        private sealed class SlotCacheEntry
        {
            internal long Ticks;
            internal long Length;
            internal SaveFile Template;       // 未被编辑的解析结果（交出去前先 Clone）
            internal SaveSlotInfo Summary;    // Describe 的只读摘要
        }

        private static readonly Dictionary<string, SlotCacheEntry> SlotCache =
            new Dictionary<string, SlotCacheEntry>(StringComparer.OrdinalIgnoreCase);

        private static void InvalidateSlotCache(string path)
        {
            if (!string.IsNullOrEmpty(path)) SlotCache.Remove(path);
        }

        private static bool TryStat(string path, out long ticks, out long length)
        {
            ticks = 0;
            length = 0;
            try
            {
                FileInfo fi = new FileInfo(path);
                ticks = fi.LastWriteTimeUtc.Ticks;
                length = fi.Length;
                return true;
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveFile.Stat:" + e.GetType().Name, e);
                return false;
            }
        }

        internal static List<SaveSlotInfo> EnumerateSlots()
        {
            List<SaveSlotInfo> result = new List<SaveSlotInfo>();
            try
            {
                string folder = Folder;
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return result;

                string[] files = Directory.GetFiles(folder, "*" + Extension);
                Array.Sort(files, (a, b) => File.GetLastWriteTime(b).CompareTo(File.GetLastWriteTime(a)));
                for (int i = 0; i < files.Length; i++) result.Add(Describe(files[i]));

                // 已不在目录里的槽从缓存里摘掉，别一直持有解析结果。
                if (SlotCache.Count > 0)
                {
                    List<string> stale = null;
                    foreach (string key in SlotCache.Keys)
                    {
                        bool present = false;
                        for (int i = 0; i < files.Length; i++)
                            if (string.Equals(files[i], key, StringComparison.OrdinalIgnoreCase)) { present = true; break; }
                        if (present) continue;
                        if (stale == null) stale = new List<string>();
                        stale.Add(key);
                    }
                    if (stale != null) for (int i = 0; i < stale.Count; i++) SlotCache.Remove(stale[i]);
                }
            }
            catch (Exception e)
            {
                // 目录读不了就当作没有槽（面板显示「没有找到存档」）—— 但不再静默：原因记下来
                WorldLog.Once("SaveFile.Enumerate:" + e.GetType().Name, e);
            }
            return result;
        }

        private static SaveSlotInfo Describe(string path)
        {
            SaveSlotInfo info = new SaveSlotInfo();
            long ticks = 0;
            long length = 0;
            try
            {
                info.Path = path;
                info.FileName = IOPath.GetFileName(path);
                info.Key = IOPath.GetFileNameWithoutExtension(path);
                FileInfo fi = new FileInfo(path);
                info.Modified = fi.LastWriteTime;
                info.Size = fi.Length;
                ticks = fi.LastWriteTimeUtc.Ticks;
                length = fi.Length;
            }
            catch (Exception e)
            {
                WorldLog.Once("SaveFile.Describe.Stat:" + e.GetType().Name, e);
                info.Path = path;
                info.FileName = IOPath.GetFileName(path);
                info.Key = IOPath.GetFileNameWithoutExtension(path);
            }

            SlotCacheEntry cached;
            if (length > 0 && SlotCache.TryGetValue(path, out cached)
                && cached.Ticks == ticks && cached.Length == length && cached.Summary != null)
                return cached.Summary;

            SaveFile file;
            string error;
            if (!TryLoad(path, out file, out error))
            {
                info.Readable = false;
                info.Error = error;
                return info;
            }

            info.Readable = true;
            try
            {
                info.Biome = (int)Number(file.Root, "biome");
                info.Character = (int)Number(file.Root, "character");
                info.CId = (int)Number(file.Root, "cId");
                info.RunTime = (float)Number(file.Root, "runTime");
                info.TotalTraveled = (int)Number(file.Root, "totalTraveled");
                SaveNode cheated = file.Root.Member("cheatedSave");
                info.Cheated = cheated != null && string.Equals(cheated.Raw, "true", StringComparison.Ordinal);
            }
            catch (Exception e)
            {
                // 摘要读不出不影响它是可读的槽（记一条，不静默）
                WorldLog.Once("SaveFile.Describe.Summary:" + e.GetType().Name, e);
            }

            // file 是刚解析、没交给任何编辑器的实例：留作模板，下次 TryLoad 克隆它，免再解压+解析。
            if (length > 0)
                SlotCache[path] = new SlotCacheEntry { Ticks = ticks, Length = length, Template = file, Summary = info };
            return info;
        }

        private static double Number(SaveNode root, string name)
        {
            SaveNode node = root == null ? null : root.Member(name);
            double value;
            return node != null && node.TryGetDouble(out value) ? value : 0d;
        }

        /// <summary>
        /// 「是否在主菜单/非游戏界面」的唯一判据：
        ///   1) 不在可游玩状态 —— HudLayer.InGame 已经是全仓唯一口径（世界存在且未生成、未暂停、有玩家身体，HudLayer.cs:45-66）；
        ///   2) 并且没有世界、也没有玩家身体 —— 这一条把「暂停菜单」排除在外（暂停时世界仍在，InGame 为假但绝不是菜单）；
        ///   3) 读档进行中（SaveSystem.runToLoad 非空）或场景里已有 WorldGeneration（恢复/生成中）一律不算主菜单。
        /// ForceSave 用的是同一形态的判据（PlayerCamera.main == null || cam.body == null）。
        /// </summary>
        internal static bool InMainMenu
        {
            get
            {
                try
                {
                    if (HudLayer.InGame) return false;

                    // 读档进行中（AsmScan）：PreRunScript::LoadRun 先设 SaveSystem.runToLoad = 槽路径、loadedRun = true
                    // （IL_0034-003b），新场景 WorldGeneration::Start 调 SaveSystem::TryLoadGame 读完即
                    // File.Delete(runToLoad) 并清空 runToLoad（IL_0b98-0ba7）。这期间槽即将/已经被游戏消费，
                    // 写回或还原会造出孤儿槽 —— 一律不算主菜单。
                    // 注意不用 loadedRun 当判据：它是 Boolean，且 TryLoadGame 成功后不复位（只给 Body/PlayerCamera
                    // 的 Start 判「这局是读档来的」），读过一次档再回主菜单它仍为 true，会把主菜单改档全禁掉。
                    if (!string.IsNullOrEmpty(SaveSystem.runToLoad)) return false;

                    // 场景里已有 WorldGeneration（读档恢复 / 正在生成）就不是主菜单：
                    // 原先只认 worldExists，TryLoadGame 删槽后新世界尚未 worldExists 的过渡帧会被误判成主菜单。
                    WorldGeneration world = WorldGeneration.world;
                    if (world != null) return false;

                    PlayerCamera camera = PlayerCamera.main;
                    return camera == null || camera.body == null;
                }
                catch (Exception)
                {
                    return false;   // 判定不了就不给改：写盘这条路宁可不走
                }
            }
        }

        internal SaveNode Root { get; private set; }
        internal int Bytes { get; private set; }
        internal bool Dirty { get; set; }

        private readonly Dictionary<string, SaveKind> _shape = new Dictionary<string, SaveKind>(StringComparer.Ordinal);

        /// <summary>
        /// runSettings 的「键名 → Item2 的原始 JSON 类型」。读档用 ToObject&lt;List&lt;(string,string)&gt;&gt; 后逐项
        /// bool.Parse / float.Parse / int.Parse（SaveSystem.cs:482-504）——布尔项写成数字会让 bool.Parse 抛，
        /// 把整段世界状态应用打断。所以「已知键的类型不许变」是写回前的硬校验。
        ///
        /// 用键名而不是下标：新版给 runSettings 加了一项（Layer 5 major threat count），条数会随版本变
        /// （51 → 52 …）。按名字查类型，条数增减就不会误报「条数变了」。
        /// </summary>
        private readonly Dictionary<string, SaveKind> _runSettingKinds = new Dictionary<string, SaveKind>(StringComparer.Ordinal);
        private int _recipeCount;

        /// <summary>最近一次 Write 被钳制（而不是报错）的字段名。UI 用它告诉用户「改了个越界值，已按游戏范围收紧」。</summary>
        internal List<string> LastClamped { get; private set; } = new List<string>();

        /// <summary>数量一律按当前 DOM 现算：增删物品会改变数组长度，缓存的旧值会让两条数组对不上。</summary>
        internal int LimbCount => ArrayLength("limbs");
        internal int ItemCount => ArrayLength("items");
        internal int RunSettingCount => ArrayLength("runSettings");

        /// <summary>savedRecipeData.saved 的长度（= Recipes.recipes.Count，读档按下标一一对应）。</summary>
        internal int RecipeCount
        {
            get
            {
                SaveNode saved = Root == null ? null : Root.Member("savedRecipeData");
                if (saved != null) saved = saved.Member("saved");
                return saved != null && saved.Kind == SaveKind.Array ? saved.Items.Count : 0;
            }
        }

        /// <summary>runSettings[i] 的键名（如 "unchipped"）；越界返回 null。</summary>
        internal string RunSettingName(int index)
        {
            SaveNode run = Root == null ? null : Root.Member("runSettings");
            if (run == null || index < 0 || index >= run.Items.Count) return null;
            SaveNode name = run.Items[index].Member("Item1");
            return name == null ? null : name.AsDisplay();
        }

        /// <summary>runSettings[i].Item2 的当前 JSON 类型（Bool / Number）。</summary>
        internal SaveKind RunSettingValueKind(int index)
        {
            SaveNode run = Root == null ? null : Root.Member("runSettings");
            if (run == null || index < 0 || index >= run.Items.Count) return SaveKind.Null;
            SaveNode value = run.Items[index].Member("Item2");
            return value == null ? SaveKind.Null : value.Kind;
        }

        private int ArrayLength(string name)
        {
            SaveNode node = Root == null ? null : Root.Member(name);
            return node != null && node.Kind == SaveKind.Array ? node.Items.Count : 0;
        }

        internal static SaveFile Load(string slotPath)
        {
            if (string.IsNullOrEmpty(slotPath) || !File.Exists(slotPath))
                throw new SaveFormatException("save slot not found: " + slotPath);
            return FromBytes(File.ReadAllBytes(slotPath), slotPath);
        }

        /// <summary>
        /// 不抛的加载：主菜单没有存档（游戏进档后 File.Delete，只有游戏内保存才重新写出）是常态，
        /// 不应该变成一条异常 + 一条日志。file 为 null 时 error 是一句可直接给玩家看的原因（仍是英文短句）。
        /// </summary>
        internal static bool TryLoad(string slotPath, out SaveFile file, out string error)
        {
            file = null;
            error = null;
            if (string.IsNullOrEmpty(slotPath) || !File.Exists(slotPath))
            {
                error = "missing";
                return false;
            }

            try
            {
                file = LoadWithCache(slotPath);
                return true;
            }
            catch (Exception e)
            {
                error = e is SaveFormatException ? e.Message : e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        /// <summary>
        /// 同一文件（mtime/size 未变）复用 Describe 留下的未编辑模板：交出去的是深拷贝，
        /// 编辑器怎么改都不污染模板；模板只在文件真的变了（或 Write/RestoreBackup 主动失效）后才重解析。
        /// </summary>
        private static SaveFile LoadWithCache(string slotPath)
        {
            long ticks;
            long length;
            if (!TryStat(slotPath, out ticks, out length))
                return FromBytes(File.ReadAllBytes(slotPath), slotPath);

            SlotCacheEntry cached;
            if (SlotCache.TryGetValue(slotPath, out cached)
                && cached.Ticks == ticks && cached.Length == length && cached.Template != null)
                return CloneOf(cached.Template);

            return FromBytes(File.ReadAllBytes(slotPath), slotPath);
        }

        private static SaveFile CloneOf(SaveFile source)
        {
            SaveFile copy = new SaveFile { Bytes = source.Bytes, SlotPath = source.SlotPath, SlotKey = source.SlotKey };
            copy.Root = source.Root.Clone();
            copy.CaptureShape();
            return copy;
        }

        /// <summary>解压 + 解析 + 结构校验。RestoreBackup 也走这里：先证明能读，再覆盖存档。</summary>
        private static SaveFile FromBytes(byte[] bytes, string source)
        {
            string text;
            try
            {
                // 用游戏自己的解压：GZipStream(Decompress) + StreamReader(Encoding.ASCII)。
                text = SaveSystem.Unzip(bytes);
            }
            catch (Exception e)
            {
                throw new SaveFormatException("gzip(" + source + "): " + e.Message);
            }

            SaveFile file = new SaveFile { Bytes = bytes.Length, SlotPath = source, SlotKey = IOPath.GetFileNameWithoutExtension(source) };
            file.Root = SaveJson.Parse(text);
            file.CaptureShape();
            file.Validate();
            return file;
        }

        internal string ItemId(int index)
        {
            SaveNode items = Root == null ? null : Root.Member("items");
            if (items == null || index < 0 || index >= items.Items.Count) return "?";
            SaveNode id = items.Items[index].Member("id");
            return id == null ? "?" : id.AsDisplay();
        }

        internal int ItemSlot(int index)
        {
            SaveNode items = Root == null ? null : Root.Member("items");
            if (items == null || index < 0 || index >= items.Items.Count) return -1;
            SaveNode slot = items.Items[index].Member("slot");
            return slot != null && slot.TryGetDouble(out double v) ? (int)v : -1;
        }

        /// <summary>某个占位槽（0..slots-1）当前是否已有物品 —— 读档时第一件占位、其余塞进它的容器（SaveSystem.cs:318-342）。</summary>
        internal bool IsSlotOccupied(int slot)
        {
            SaveNode items = Root == null ? null : Root.Member("items");
            if (items == null || items.Kind != SaveKind.Array) return false;
            for (int i = 0; i < items.Items.Count; i++)
                if (SlotOf(items.Items[i]) == slot) return true;
            return false;
        }

        /// <summary>该槽位第一件物品的 id（没有则 null）。</summary>
        internal string SlotOccupantId(int slot)
        {
            SaveNode items = Root == null ? null : Root.Member("items");
            if (items == null || items.Kind != SaveKind.Array) return null;
            for (int i = 0; i < items.Items.Count; i++)
            {
                SaveNode item = items.Items[i];
                if (SlotOf(item) != slot) continue;
                SaveNode id = item.Member("id");
                return id == null ? null : id.AsDisplay();
            }
            return null;
        }

        private static int SlotOf(SaveNode item)
        {
            SaveNode slot = item.Member("slot");
            return slot != null && slot.TryGetDouble(out double v) ? (int)v : -1;
        }

        /// <summary>
        /// 追加一件物品：items 与 itemComponents 同步各加一条（两条数组必须等长，SaveSystem.cs:343 按序索引）。
        /// itemComponents 给空对象 = 「这件物品没有 Saveable 组件」，与游戏存档里的正常形态一致。
        /// slot &gt;= 0 且该槽位为空时走 PickUpItem，否则由调用方保证占位者是容器（Container.LoadItem）。
        /// </summary>
        internal int AddItem(string id, double condition, int slot)
        {
            SaveNode items = Root == null ? null : Root.Member("items");
            SaveNode components = Root == null ? null : Root.Member("itemComponents");
            if (items == null || items.Kind != SaveKind.Array || components == null || components.Kind != SaveKind.Array)
                throw new SaveFormatException("items/itemComponents arrays missing");
            if (string.IsNullOrEmpty(id)) throw new SaveFormatException("empty item id");

            double clamped = condition;
            if (double.IsNaN(clamped) || clamped < 0d) clamped = 0d;
            if (clamped > 1d) clamped = 1d;

            // 键顺序与游戏 serializer 的 SavedItem 字段顺序一致，读档/Diff 都好看。
            SaveNode entry = SaveNode.NewObject();
            entry.SetMember("id", SaveNode.NewString(id));
            entry.SetMember("condition", SaveNode.NewNumber(clamped));
            entry.SetMember("slot", SaveNode.NewInt(slot));
            entry.SetMember("wearSlot", SaveNode.NewNull());
            entry.SetMember("favourited", SaveNode.NewBool(false));
            entry.SetMember("label", SaveNode.NewString(""));
            entry.SetMember("swatch", SaveNode.NewInt(0));

            items.Items.Add(entry);
            components.Items.Add(SaveNode.NewObject());
            Dirty = true;
            return items.Items.Count - 1;
        }

        /// <summary>删除一件物品（items 与 itemComponents 同一序号一起删）。槽位不重排：slot 是每件物品自己的字段。</summary>
        internal bool RemoveItem(int index)
        {
            SaveNode items = Root == null ? null : Root.Member("items");
            SaveNode components = Root == null ? null : Root.Member("itemComponents");
            if (items == null || items.Kind != SaveKind.Array || components == null || components.Kind != SaveKind.Array)
                return false;
            if (index < 0 || index >= items.Items.Count || index >= components.Items.Count) return false;

            items.Items.RemoveAt(index);
            components.Items.RemoveAt(index);
            Dirty = true;
            return true;
        }

        private void CaptureShape()
        {
            _shape.Clear();
            if (Root == null || Root.Kind != SaveKind.Object)
                throw new SaveFormatException("root is not an object");

            for (int i = 0; i < Root.Keys.Count; i++)
                _shape[Root.Keys[i]] = Root.Values[i].Kind;

            _runSettingKinds.Clear();
            SaveNode run = Root.Member("runSettings");
            if (run != null && run.Kind == SaveKind.Array)
                for (int i = 0; i < run.Items.Count; i++)
                {
                    SaveNode entry = run.Items[i];
                    if (entry == null || entry.Kind != SaveKind.Object) continue;
                    SaveNode name = entry.Member("Item1");
                    SaveNode value = entry.Member("Item2");
                    if (name == null || value == null) continue;
                    string key = name.AsDisplay();
                    if (!string.IsNullOrEmpty(key) && !_runSettingKinds.ContainsKey(key))
                        _runSettingKinds[key] = value.Kind;
                }

            _recipeCount = RecipeCount;
        }

        /// <summary>
        /// 结构校验：复现 TryLoadGame 的硬失败条件（缺 body/limbs/items/bodyComponents/limbComponents/savedRecipeData
        /// 会抛异常并中断读档；itemComponents 与 items 必须等长，否则后面的按序索引会错位）。
        /// 另外要求「顶层键集合与类型与加载时完全一致」—— 本工具只改值，绝不增删键或改类型。
        /// </summary>
        internal void Validate()
        {
            if (Root == null || Root.Kind != SaveKind.Object)
                throw new SaveFormatException("root is not an object");

            if (Root.Keys.Count != _shape.Count)
                throw new SaveFormatException("top-level key count changed");
            for (int i = 0; i < Root.Keys.Count; i++)
            {
                if (!_shape.TryGetValue(Root.Keys[i], out SaveKind kind) || kind != Root.Values[i].Kind)
                    throw new SaveFormatException("top-level shape changed: " + Root.Keys[i]);
            }

            Require("body", SaveKind.Object);
            Require("limbs", SaveKind.Array);
            Require("items", SaveKind.Array);
            Require("itemComponents", SaveKind.Array);
            Require("limbComponents", SaveKind.Array);
            Require("bodyComponents", SaveKind.Object);
            Require("savedRecipeData", SaveKind.Object);
            Require("lastHappiness", SaveKind.Array);
            Require("runSettings", SaveKind.Array);

            // 两条数组必须始终等长：TryLoadGame 用 itemComponents[num] 按 items 的顺序索引（SaveSystem.cs:343），
            // 差一条就会让后面所有物品的组件错位、甚至越界。
            if (Root.Member("itemComponents").Items.Count != ItemCount)
                throw new SaveFormatException("itemComponents/items length mismatch");
            if (Root.Member("limbComponents").Items.Count != LimbCount)
                throw new SaveFormatException("limbComponents/limbs length mismatch");

            SaveNode recipes = Root.Member("savedRecipeData").Member("saved");
            if (recipes == null || recipes.Kind != SaveKind.Array)
                throw new SaveFormatException("savedRecipeData.saved missing");

            // 运行设置：每项 Item2 必须是布尔或数字；加载时已存在的键，其类型必须保持 —— 读档按类型逐项 Parse，
            // 布尔项变数字会让 bool.Parse 抛异常并打断整段世界状态（含 savedRecipeData / cheatedSave）。
            // 条数不设限：新版加了一项（Layer 5 major threat count），数组长度本来就随版本变。
            SaveNode run = Root.Member("runSettings");
            if (run.Items.Count == 0) throw new SaveFormatException("runSettings is empty");
            for (int i = 0; i < run.Items.Count; i++)
            {
                SaveNode entry = run.Items[i];
                if (entry.Kind != SaveKind.Object) throw new SaveFormatException("runSettings[" + i + "] is not an object");
                RequireMember(entry, "runSettings[" + i + "]", "Item1", SaveKind.String);
                SaveNode value = entry.Member("Item2");
                if (value == null || (value.Kind != SaveKind.Bool && value.Kind != SaveKind.Number))
                    throw new SaveFormatException("runSettings[" + i + "].Item2 must be a bool or a number");

                SaveKind expected;
                if (_runSettingKinds.TryGetValue(entry.Member("Item1").AsDisplay(), out expected) && value.Kind != expected)
                    throw new SaveFormatException("runSettings[" + i + "].Item2 changed type (bool setting must stay bool)");
            }

            // 配方：savedRecipeData.saved 与 Recipes.recipes 按下标一一对应（SaveSystem.cs:424-428），
            // 长度一变就会 IndexOutOfRange，所以只允许改 Item1（已制作）/ Item2（INT）。
            SaveNode saved = Root.Member("savedRecipeData").Member("saved");
            if (saved.Items.Count != _recipeCount)
                throw new SaveFormatException("savedRecipeData.saved length changed");
            for (int i = 0; i < saved.Items.Count; i++)
            {
                SaveNode entry = saved.Items[i];
                if (entry.Kind != SaveKind.Object) throw new SaveFormatException("saved[" + i + "] is not an object");
                RequireMember(entry, "saved[" + i + "]", "Item1", SaveKind.Bool);
                RequireMember(entry, "saved[" + i + "]", "Item2", SaveKind.Number);
            }

            // 每条物品的字段类型：新增物品走本文件的 AddItem，损坏的档案在这里被拦住而不是让读档半途报错。
            SaveNode items = Root.Member("items");
            for (int i = 0; i < items.Items.Count; i++)
            {
                SaveNode item = items.Items[i];
                if (item.Kind != SaveKind.Object) throw new SaveFormatException("items[" + i + "] is not an object");
                string where = "items[" + i + "]";
                RequireMember(item, where, "id", SaveKind.String);
                RequireMember(item, where, "condition", SaveKind.Number);
                RequireMember(item, where, "slot", SaveKind.Number);
                RequireMember(item, where, "favourited", SaveKind.Bool);
                RequireMember(item, where, "label", SaveKind.String);
                RequireMember(item, where, "swatch", SaveKind.Number);
            }
        }

        private void Require(string key, SaveKind kind)
        {
            SaveNode node = Root.Member(key);
            if (node == null || node.Kind != kind)
                throw new SaveFormatException("missing or mistyped: " + key);
        }

        private static void RequireMember(SaveNode node, string where, string name, SaveKind kind)
        {
            SaveNode value = node.Member(name);
            if (value == null || value.Kind != kind)
                throw new SaveFormatException(where + "." + name + " missing or mistyped");
        }

        /// <summary>
        /// 写回：校验 → 写 .tmp 并回读逐字节比对 → File.Replace(tmp, 槽, .bak) 原子替换（首写 File.Move）。
        /// 失败只清 .tmp，原槽与 .bak 保持上一次成功状态（不再先 File.Copy 备份再截断重写）。
        /// 返回备份文件路径。
        /// </summary>
        internal string Write()
        {
            if (!InMainMenu)
                throw new SaveFormatException("not in main menu");

            Validate();

            // 越界值钳到游戏自己的范围，而不是让整次写回失败：
            // 玩家反馈实际存档里就有 biome 越界（游戏内 console 的 layer 命令经 ParseInt 直接写 biomeDepth，
            // 见 ConsoleScript::<RegisterAllCommands>b__51_7 的 IL：ldsfld biomeDepth / ParseInt / sub 1 / stfld）。
            LastClamped = SaveSchema.Clamp(Root);
            Validate();

            string text = SaveJson.Serialize(Root);
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] > '\u007e')
                    throw new SaveFormatException("non-ascii character in serialized save");
            }

            byte[] bytes;
            try
            {
                bytes = SaveSystem.Zip(text);
            }
            catch (Exception e)
            {
                throw new SaveFormatException("gzip: " + e.Message);
            }

            string path = SlotPath;
            if (string.IsNullOrEmpty(path)) throw new SaveFormatException("no slot selected");
            string backup = BackupPath;
            string tmp = path + ".tmp";   // 不匹配 *.sv：游戏与本模组的槽枚举都不会看到它

            try
            {
                // 先写临时文件并对 tmp 回读校验：此刻原槽与 .bak 都还没被碰过。
                File.WriteAllBytes(tmp, bytes);

                string again = SaveSystem.Unzip(File.ReadAllBytes(tmp));
                if (!string.Equals(again, text, StringComparison.Ordinal))
                    throw new SaveFormatException("readback text mismatch");
                if (!string.Equals(SaveJson.Serialize(SaveJson.Parse(again)), text, StringComparison.Ordinal))
                    throw new SaveFormatException("readback parse mismatch");

                // 原子替换：File.Replace 在同一步里把旧槽存成 .bak（NTFS ReplaceFile）；首写没有原槽时 File.Move。
                // 任何一步失败都不会留下半截 .sv —— 原槽要么原样，要么整份是新内容。
                if (File.Exists(path))
                    File.Replace(tmp, path, backup, true);
                else
                    File.Move(tmp, path);
            }
            catch
            {
                // 替换前失败：原槽与 .bak 都没动过，只需清掉 .tmp。清理失败也要留下记录（原先这里是空 catch）。
                try
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch (Exception cleanup)
                {
                    WorldLog.Once("SaveFile.Write.Cleanup:" + cleanup.GetType().Name,
                        new IOException("清理临时文件失败（原槽未受影响）: " + tmp + " → " + cleanup.Message, cleanup));
                }
                throw;
            }

            InvalidateSlotCache(path);
            Bytes = bytes.Length;
            Dirty = false;
            return backup;
        }

        internal static void RestoreBackup(string slotPath)
        {
            if (!InMainMenu)
                throw new SaveFormatException("not in main menu");

            if (string.IsNullOrEmpty(slotPath))
                throw new SaveFormatException("no slot selected");

            string backup = BackupPathOf(slotPath);
            if (!File.Exists(backup))
                throw new SaveFormatException("no .bak backup");

            // 顺序是有意的：先证明 .bak 自己能解压 + 解析 + 过结构校验，再覆盖存档。
            // 反过来的话，一个坏备份会把唯一的好存档盖掉。
            byte[] bytes = File.ReadAllBytes(backup);
            FromBytes(bytes, slotPath);

            // 同样走 tmp + 原子替换：覆盖到一半失败不会留下半截槽；.bak 保留（Replace 的备份参数传 null）。
            string tmp = slotPath + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(slotPath)) File.Replace(tmp, slotPath, null, true);
                else File.Move(tmp, slotPath);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch (Exception cleanup)
                {
                    WorldLog.Once("SaveFile.Restore.Cleanup:" + cleanup.GetType().Name,
                        new IOException("清理临时文件失败（原槽未受影响）: " + tmp + " → " + cleanup.Message, cleanup));
                }
                throw;
            }
            InvalidateSlotCache(slotPath);
        }
    }

    internal enum SaveFieldType
    {
        Int = 0,
        Float = 1,
        Bool = 2,
        Text = 3
    }

    internal enum SaveEditError
    {
        None = 0,
        NotANumber = 1,
        OutOfRange = 2,
        TypeMismatch = 3,
        /// <summary>输入合法但超出范围：已按范围钳制并写入。</summary>
        Clamped = 4
    }

    /// <summary>
    /// 一个可编辑字段的描述：定位（section/index/name）+ 类型 + 有代码证据的范围 + 文案键。
    /// 范围只写有钳制证据的；没有证据的一律 Min/Max = NaN（不编造上限）。
    /// </summary>
    internal sealed class SaveField
    {
        internal readonly string Section;
        internal readonly int Index;
        internal readonly string Name;
        internal readonly SaveFieldType Type;
        internal readonly double Min;
        internal readonly double Max;
        internal readonly string LabelKey;

        /// <summary>
        /// 直接显示名（非 null 时不再查语言表）：运行设置与配方名来自游戏自己的表（Locale / Recipes），
        /// 不是我们的键，塞进 L.K 只会刷一堆缺键日志。
        /// </summary>
        internal readonly string Literal;

        /// <summary>下拉型运行设置的可选值（显示用；写回仍存索引，与游戏一致）。</summary>
        internal readonly string[] Options;

        internal SaveField(string section, int index, string name, SaveFieldType type, double min, double max,
            string labelKey, string literal = null, string[] options = null)
        {
            Section = section;
            Index = index;
            Name = name;
            Type = type;
            Min = min;
            Max = max;
            LabelKey = labelKey;
            Literal = literal;
            Options = options;
        }

        internal string LabelText => Literal ?? L.K(LabelKey);

        internal SaveField At(int index) => new SaveField(Section, index, Name, Type, Min, Max, LabelKey, Literal, Options);

        internal SaveNode Resolve(SaveNode root)
        {
            if (root == null) return null;

            SaveNode node;
            switch (Section)
            {
                case "body":
                    node = root.Member("body");
                    break;
                case "skills":
                    node = root.Member("body");
                    if (node != null) node = node.Member("skills");
                    break;
                case "limbs":
                case "items":
                    node = root.Member(Section);
                    if (node != null && node.Kind == SaveKind.Array && Index >= 0 && Index < node.Items.Count)
                        node = node.Items[Index];
                    else
                        node = null;
                    break;
                case "runsetting":
                    // runSettings 是 List<(string,string)>：每项 {"Item1":键名,"Item2":值}（SaveSystem.cs:211/417/479）。
                    node = root.Member("runSettings");
                    if (node != null && node.Kind == SaveKind.Array && Index >= 0 && Index < node.Items.Count)
                        node = node.Items[Index];
                    else
                        node = null;
                    break;
                case "recipe":
                    // savedRecipeData.saved[i] = (hasMadeBefore, INT)（SaveSystem.cs:179-185/424-428）。
                    node = root.Member("savedRecipeData");
                    if (node != null) node = node.Member("saved");
                    if (node != null && node.Kind == SaveKind.Array && Index >= 0 && Index < node.Items.Count)
                        node = node.Items[Index];
                    else
                        node = null;
                    break;
                default:
                    node = root;   // world：顶层字段（biome / runTime / cheatedSave …）
                    break;
            }

            return node == null ? null : node.Member(Name);
        }

        internal bool InRange(double value)
        {
            if (!double.IsNaN(Min) && value < Min) return false;
            if (!double.IsNaN(Max) && value > Max) return false;
            return true;
        }

        /// <summary>按本字段的游戏内范围收紧（没有上下界的字段原样返回）。</summary>
        internal double Clamp(double value)
        {
            if (!double.IsNaN(Min) && value < Min) return Min;
            if (!double.IsNaN(Max) && value > Max) return Max;
            return value;
        }

        internal SaveEditError Apply(SaveNode node, string text)
        {
            if (node == null) return SaveEditError.TypeMismatch;
            string raw = (text ?? "").Trim();

            switch (Type)
            {
                case SaveFieldType.Bool:
                    if (node.Kind != SaveKind.Bool) return SaveEditError.TypeMismatch;
                    if (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1") node.SetBool(true);
                    else if (raw.Equals("false", StringComparison.OrdinalIgnoreCase) || raw == "0") node.SetBool(false);
                    else return SaveEditError.NotANumber;
                    return SaveEditError.None;

                case SaveFieldType.Int:
                    if (node.Kind != SaveKind.Number) return SaveEditError.TypeMismatch;
                    if (Options != null && Options.Length > 0 && !long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    {
                        // 下拉型：允许直接输入选项文字（大小写不敏感），存回索引。
                        int match = -1;
                        for (int i = 0; i < Options.Length; i++)
                            if (string.Equals(Options[i], raw, StringComparison.OrdinalIgnoreCase)) { match = i; break; }
                        if (match < 0) return SaveEditError.NotANumber;
                        node.SetInt(match);
                        return SaveEditError.None;
                    }
                    if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                        return SaveEditError.NotANumber;
                    long clampedInt = (long)Clamp(l);
                    if (clampedInt >= int.MinValue && clampedInt <= int.MaxValue) node.SetInt(clampedInt);
                    else return SaveEditError.OutOfRange;
                    return clampedInt == l ? SaveEditError.None : SaveEditError.Clamped;

                case SaveFieldType.Float:
                    if (node.Kind != SaveKind.Number) return SaveEditError.TypeMismatch;
                    if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                        return SaveEditError.NotANumber;
                    if (double.IsNaN(d) || double.IsInfinity(d)) return SaveEditError.NotANumber;
                    double clampedFloat = Clamp(d);
                    node.SetNumber(clampedFloat);
                    return Math.Abs(clampedFloat - d) < 1e-9 ? SaveEditError.None : SaveEditError.Clamped;

                case SaveFieldType.Text:
                    if (node.Kind != SaveKind.String) return SaveEditError.TypeMismatch;
                    node.SetString(text ?? "");
                    return SaveEditError.None;

                default:
                    return SaveEditError.TypeMismatch;
            }
        }

        internal string Display(SaveNode node)
        {
            if (node == null) return "?";
            if (Type == SaveFieldType.Bool)
                return string.Equals(node.Raw, "true", StringComparison.Ordinal) ? "true" : "false";

            if (Options != null && Options.Length > 0 && node.TryGetDouble(out double v))
            {
                int index = (int)v;
                return index >= 0 && index < Options.Length ? index + " " + Options[index] : node.AsDisplay();
            }

            return node.AsDisplay();
        }

        internal string RangeText()
        {
            if (Type == SaveFieldType.Bool) return "";
            if (Options != null && Options.Length > 0)
                return "[0, " + (Options.Length - 1) + "]";
            bool hasMin = !double.IsNaN(Min);
            bool hasMax = !double.IsNaN(Max);
            if (!hasMin && !hasMax) return "";
            string min = hasMin ? Min.ToString("0.###", CultureInfo.InvariantCulture) : "-inf";
            string max = hasMax ? Max.ToString("0.###", CultureInfo.InvariantCulture) : "+inf";
            return "[" + min + ", " + max + "]";
        }
    }

    /// <summary>
    /// 字段表。每条范围都带出处（Body.cs / Limb.cs / Item.cs 的行号），没证据的不设上下界。
    /// </summary>
    internal static class SaveSchema
    {
        internal static readonly SaveField[] Body =
        {
            F("body", "bloodVolume", SaveFieldType.Float, 0, double.NaN, "saveeditor_f_bloodvolume"),
            F("body", "bloodOxygen", SaveFieldType.Float, 0, 100, "saveeditor_f_bloodoxygen"),
            F("body", "heartRate", SaveFieldType.Float, 0, 215, "saveeditor_f_heartrate"),
            F("body", "bloodPressure", SaveFieldType.Float, 0, 250, "saveeditor_f_bloodpressure"),
            F("body", "bloodVesselSize", SaveFieldType.Float, 0.85, 1.15, "saveeditor_f_bloodvesselsize"),
            F("body", "bloodViscosity", SaveFieldType.Float, -100, 100, "saveeditor_f_bloodviscosity"),
            F("body", "heartRatePressureOffset", SaveFieldType.Float, -30, 80, "saveeditor_f_heartratepressureoffset"),
            F("body", "fibrillationProgress", SaveFieldType.Float, 0, 100, "saveeditor_f_fibrillationprogress"),
            F("body", "fibrillationForced", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_fibrillationforced"),
            F("body", "hasPulmonaryEmbolism", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_haspulmonaryembolism"),
            F("body", "internalBleeding", SaveFieldType.Float, 0, 100, "saveeditor_f_internalbleeding"),
            F("body", "hemothorax", SaveFieldType.Float, 0, double.NaN, "saveeditor_f_hemothorax"),
            F("body", "strokeAmount", SaveFieldType.Float, 0, 100, "saveeditor_f_strokeamount"),
            F("body", "brainHealth", SaveFieldType.Float, 0, 100, "saveeditor_f_brainhealth"),
            F("body", "consciousness", SaveFieldType.Float, 0, 100, "saveeditor_f_consciousness"),
            F("body", "shock", SaveFieldType.Float, 0, 100, "saveeditor_f_shock"),
            F("body", "painShock", SaveFieldType.Float, 0, 1, "saveeditor_f_painshock"),
            F("body", "traumaAmount", SaveFieldType.Float, 0, 100, "saveeditor_f_traumaamount"),
            F("body", "hearingLoss", SaveFieldType.Float, 0, 100, "saveeditor_f_hearingloss"),
            F("body", "hunger", SaveFieldType.Float, -50, 125, "saveeditor_f_hunger"),
            F("body", "thirst", SaveFieldType.Float, -50, 250, "saveeditor_f_thirst"),
            F("body", "stamina", SaveFieldType.Float, 0, 100, "saveeditor_f_stamina"),
            F("body", "energy", SaveFieldType.Float, double.NaN, double.NaN, "saveeditor_f_energy"),
            F("body", "temperature", SaveFieldType.Float, double.NaN, double.NaN, "saveeditor_f_temperature"),
            F("body", "wetness", SaveFieldType.Float, 0, 100, "saveeditor_f_wetness"),
            F("body", "dirtyness", SaveFieldType.Float, 0, 100, "saveeditor_f_dirtyness"),
            F("body", "sicknessAmount", SaveFieldType.Float, 0, 100, "saveeditor_f_sicknessamount"),
            F("body", "immunity", SaveFieldType.Float, 0, 200, "saveeditor_f_immunity"),
            F("body", "radiationSickness", SaveFieldType.Float, 0, 100, "saveeditor_f_radiationsickness"),
            F("body", "weightOffset", SaveFieldType.Float, -80, 100, "saveeditor_f_weightoffset"),
            F("body", "happiness", SaveFieldType.Float, -100, 100, "saveeditor_f_happiness"),
            F("body", "clawHealth", SaveFieldType.Float, 0, 100, "saveeditor_f_clawhealth"),
            F("body", "adrenaline", SaveFieldType.Float, 0, 100, "saveeditor_f_adrenaline"),
            F("body", "disfigured", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_disfigured"),
            F("body", "eyeGone", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_eyegone"),
            F("body", "bothEyesGone", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_botheyesgone")
        };

        internal static readonly SaveField[] Skills =
        {
            F("skills", "STR", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_str"),
            F("skills", "RES", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_res"),
            F("skills", "INT", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_int"),
            F("skills", "expSTR", SaveFieldType.Float, 0, double.NaN, "saveeditor_f_expstr"),
            F("skills", "expRES", SaveFieldType.Float, 0, double.NaN, "saveeditor_f_expres"),
            F("skills", "expINT", SaveFieldType.Float, 0, double.NaN, "saveeditor_f_expint"),
            F("skills", "minSTR", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_minstr"),
            F("skills", "maxSTR", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_maxstr"),
            F("skills", "minRES", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_minres"),
            F("skills", "maxRES", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_maxres"),
            F("skills", "minINT", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_minint"),
            F("skills", "maxINT", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_maxint"),
            F("skills", "STRGainMult", SaveFieldType.Float, double.NaN, double.NaN, "saveeditor_f_strgainmult"),
            F("skills", "RESGainMult", SaveFieldType.Float, double.NaN, double.NaN, "saveeditor_f_resgainmult"),
            F("skills", "INTGainMult", SaveFieldType.Float, double.NaN, double.NaN, "saveeditor_f_intgainmult")
        };

        internal static readonly SaveField[] Limb =
        {
            F("limbs", "skinHealth", SaveFieldType.Float, 0, 100, "saveeditor_f_skinhealth"),
            F("limbs", "muscleHealth", SaveFieldType.Float, 0, 100, "saveeditor_f_musclehealth"),
            F("limbs", "pain", SaveFieldType.Float, 0, 100, "saveeditor_f_pain"),
            F("limbs", "bleedAmount", SaveFieldType.Float, 0, 100, "saveeditor_f_bleedamount"),
            F("limbs", "infectionAmount", SaveFieldType.Float, 0, 100, "saveeditor_f_infectionamount"),
            F("limbs", "shrapnel", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_shrapnel"),
            F("limbs", "broken", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_broken"),
            F("limbs", "dislocated", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_dislocated"),
            F("limbs", "splinted", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_splinted"),
            F("limbs", "infected", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_infected"),
            F("limbs", "dismembered", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_dismembered"),
            F("limbs", "blockedBleeding", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_blockedbleeding")
        };

        internal static readonly SaveField[] Item =
        {
            F("items", "condition", SaveFieldType.Float, 0, 1, "saveeditor_f_condition"),
            F("items", "label", SaveFieldType.Text, double.NaN, double.NaN, "saveeditor_f_label"),
            F("items", "favourited", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_favourited"),
            F("items", "swatch", SaveFieldType.Int, 0, 7, "saveeditor_f_swatch")
        };

        /// <summary>世界本身的进度（SaveInfo 里的 world 级字段只剩这两条；其余都是本局运行状态）。</summary>
        internal static readonly SaveField[] World =
        {
            // biome 的真实值域是任意 int：TryLoadGame 直接 biomeDepth = (int)jObject["biome"]（无钳制），
            // 游戏内 console 的 layer 命令是 biomeDepth = ParseInt(arg) - 1（ConsoleScript b__51_7 IL），
            // layer 0 / 负数都会原样存进存档。原先限制 >=1 是我按 SaveGame 的 +1 推的，已被实机存档推翻。
            F("world", "biome", SaveFieldType.Int, double.NaN, double.NaN, "saveeditor_f_biome"),
            F("world", "totalTraveled", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_totaltraveled")
        };

        /// <summary>
        /// 存档级的「本局运行状态」：SaveInfo 里除 body/limbs/items/*Components/savedRecipeData/lastHappiness
        /// 与 biome/totalTraveled 之外的字段（AsmScan members SaveInfo 的 23 项逐个判断）。
        /// 真正的难度/规则开关在 runSettings 里（51 项，含 unchipped），这里放的是局级标量。
        /// </summary>
        internal static readonly SaveField[] Run =
        {
            F("world", "endlessLoops", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_endlessloops"),
            F("world", "runTime", SaveFieldType.Float, 0, double.NaN, "saveeditor_f_runtime"),
            F("world", "lootRarity", SaveFieldType.Float, 0, double.NaN, "saveeditor_f_lootrarity"),
            F("world", "trapRarity", SaveFieldType.Float, 0, double.NaN, "saveeditor_f_traprarity"),
            F("world", "caloriesConsumed", SaveFieldType.Int, 0, double.NaN, "saveeditor_f_caloriesconsumed"),
            F("world", "character", SaveFieldType.Int, 0, 2, "saveeditor_f_character"),
            F("world", "cHeight", SaveFieldType.Int, double.NaN, double.NaN, "saveeditor_f_cheight"),
            F("world", "cAge", SaveFieldType.Int, double.NaN, double.NaN, "saveeditor_f_cage"),
            F("world", "cId", SaveFieldType.Int, double.NaN, double.NaN, "saveeditor_f_cid"),
            F("world", "cVer", SaveFieldType.Int, double.NaN, double.NaN, "saveeditor_f_cver"),
            F("world", "cheatedSave", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_cheatedsave"),
            F("world", "isMercRun", SaveFieldType.Bool, double.NaN, double.NaN, "saveeditor_f_ismercrunsave")
        };

        private static SaveField F(string section, string name, SaveFieldType type, double min, double max, string labelKey)
            => new SaveField(section, -1, name, type, min, max, labelKey);

        /// <summary>
        /// 写回前的最后一道类型/范围处理：类型不符仍然拒绝（改类型会破坏读档），
        /// 但数值越界一律钳到游戏自己的范围并记入返回值 —— 一个越界字段不该让整次写回失败。
        /// 缺失字段不报错（旧版本存档少字段是合法的，TryLoadGame 也会跳过）。
        /// </summary>
        internal static List<string> Clamp(SaveNode root)
        {
            if (root == null) throw new SaveFormatException("no root");

            List<string> changed = new List<string>();
            ClampAll(root, Body, -1, changed);
            ClampAll(root, Skills, -1, changed);

            int limbs = Length(root, "limbs");
            for (int i = 0; i < limbs; i++) ClampAll(root, Limb, i, changed);

            int items = Length(root, "items");
            for (int i = 0; i < items; i++) ClampAll(root, Item, i, changed);

            ClampAll(root, World, -1, changed);
            ClampAll(root, Run, -1, changed);
            return changed;
        }

        private static int Length(SaveNode root, string name)
        {
            SaveNode node = root.Member(name);
            return node != null && node.Kind == SaveKind.Array ? node.Items.Count : 0;
        }

        private static void ClampAll(SaveNode root, SaveField[] fields, int index, List<string> changed)
        {
            for (int i = 0; i < fields.Length; i++)
            {
                SaveField field = index < 0 ? fields[i] : fields[i].At(index);
                SaveNode node = field.Resolve(root);
                if (node == null) continue;

                switch (field.Type)
                {
                    case SaveFieldType.Bool:
                        if (node.Kind != SaveKind.Bool)
                            throw new SaveFormatException("type mismatch: " + field.Section + "/" + field.Name);
                        break;

                    case SaveFieldType.Text:
                        if (node.Kind != SaveKind.String)
                            throw new SaveFormatException("type mismatch: " + field.Section + "/" + field.Name);
                        break;

                    default:
                        if (node.Kind != SaveKind.Number || !node.TryGetDouble(out double value))
                            throw new SaveFormatException("not a number: " + field.Section + "/" + field.Name);
                        if (field.InRange(value)) break;

                        double clamped = field.Clamp(value);
                        if (field.Type == SaveFieldType.Int) node.SetInt((long)clamped);
                        else node.SetNumber(clamped);
                        changed.Add(field.Section + "/" + (field.Index >= 0 ? field.Index + "/" : "") + field.Name);
                        break;
                }
            }
        }
    }
}
