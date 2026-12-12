using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Live.Modules.Misc.Music
{
    /// <summary>一条歌词：时间轴（秒，已叠加 [offset]）+ 单行文本。</summary>
    internal sealed class LyricLine
    {
        internal float Time;
        internal string Text;
    }

    /// <summary>
    /// 一首歌的歌词表。SourcePath 只用于 UI 回显；UsedFallback 表示「当前语言没有歌词，
    /// 用了另一份」，窗口必须把这件事标出来，绝不能悄悄换语言。
    /// </summary>
    internal sealed class LyricSheet
    {
        internal readonly List<LyricLine> Lines = new List<LyricLine>();
        internal string SourcePath;
        internal string UsedLanguage;   // "zh" / "en" / ""（通用 .lrc）
        internal bool UsedFallback;

        internal bool HasText { get { return Lines.Count > 0; } }

        /// <summary>最后一个 Time &lt;= seconds 的行号；都还没到时返回 -1。二分，逐帧调用。</summary>
        internal int IndexAt(float seconds)
        {
            int lo = 0;
            int hi = Lines.Count - 1;
            int answer = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (Lines[mid].Time <= seconds + 0.05f)
                {
                    answer = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return answer;
        }

        internal string TextAt(int index)
        {
            if (index < 0 || index >= Lines.Count) return null;
            return Lines[index].Text;
        }
    }

    /// <summary>
    /// LRC / 双字段 JSON 歌词解析。纯 C#（不引用 UnityEngine），因此可以脱离游戏编译测试。
    ///
    /// 支持的时间标签：
    ///   [mm:ss]、[mm:ss.f]、[mm:ss.ff]、[mm:ss.fff]
    ///   一行多个时间标签（[00:12.00][00:15.30]同一句）——每个标签生成一条 LyricLine。
    /// 支持的元数据标签：ti / ar / al / by / offset / length / re / ve / encoding / tool，
    ///   其中 [offset:±毫秒] 在全部行解析完后统一叠加到时间轴上（正值=歌词整体后移）。
    /// 增强型 LRC 的逐字标签 &lt;mm:ss.xx&gt; 会被剥掉，只保留整行文本。
    ///
    /// 双语文件约定（与音频同目录、去掉音频扩展名后的 stem）：
    ///   stem.zh.lrc / stem.en.lrc            —— 各自一份
    ///   stem.lrc                             —— 通用（语言未知，不回退标记）
    ///   stem.json                            —— {"zh": "[00:12.00]...", "en": [...]}
    ///                                           值可以是 LRC 整串，也可以是「每行一个字符串」的数组。
    /// 选择顺序：当前语言专用 → JSON 当前语言 → 通用 .lrc → 另一语言专用 → JSON 另一语言。
    /// 只有「另一语言」这一档会置 UsedFallback，窗口据此标注。
    /// </summary>
    internal static class Lyrics
    {
        internal const string Chinese = "zh";
        internal const string English = "en";

        private static readonly char[] LineBreaks = { '\r', '\n' };

        internal static string LanguageCode(bool chinese)
        {
            return chinese ? Chinese : English;
        }

        internal static LyricSheet Load(string audioPath, bool preferChinese)
        {
            LyricSheet sheet = new LyricSheet();
            if (string.IsNullOrEmpty(audioPath)) return sheet;

            string target = LanguageCode(preferChinese);
            string other = preferChinese ? English : Chinese;
            string stem;
            try
            {
                string dir = Path.GetDirectoryName(audioPath);
                string name = Path.GetFileNameWithoutExtension(audioPath);
                stem = string.IsNullOrEmpty(dir) ? name : Path.Combine(dir, name);
            }
            catch (Exception)
            {
                return sheet;
            }

            // 1) 当前语言专用 .lrc
            if (TryFile(stem + "." + target + ".lrc", target, false, sheet)) return sheet;

            // 2) JSON 的当前语言字段
            if (TryJson(stem + ".json", target, false, sheet)) return sheet;

            // 3) 通用 .lrc（语言未知：不回退标记）
            if (TryFile(stem + ".lrc", string.Empty, false, sheet)) return sheet;

            // 4) 另一语言专用 .lrc（回退，必须标注）
            if (TryFile(stem + "." + other + ".lrc", other, true, sheet)) return sheet;

            // 5) JSON 的另一语言字段（回退）
            if (TryJson(stem + ".json", other, true, sheet)) return sheet;

            return sheet;
        }

        private static bool TryFile(string path, string language, bool fallback, LyricSheet into)
        {
            try
            {
                if (!File.Exists(path)) return false;
                string text = ReadText(path);
                LyricSheet parsed = Parse(text);
                if (!parsed.HasText) return false;
                parsed.SourcePath = path;
                parsed.UsedLanguage = language;
                parsed.UsedFallback = fallback;
                Copy(parsed, into);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryJson(string path, string language, bool fallback, LyricSheet into)
        {
            try
            {
                if (!File.Exists(path)) return false;
                string json = ReadText(path);
                string value;
                if (!TryReadJsonField(json, language, out value) || string.IsNullOrEmpty(value)) return false;

                LyricSheet parsed = Parse(value);
                if (!parsed.HasText) return false;
                parsed.SourcePath = path;
                parsed.UsedLanguage = language;
                parsed.UsedFallback = fallback;
                Copy(parsed, into);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void Copy(LyricSheet from, LyricSheet to)
        {
            to.Lines.Clear();
            to.Lines.AddRange(from.Lines);
            to.SourcePath = from.SourcePath;
            to.UsedLanguage = from.UsedLanguage;
            to.UsedFallback = from.UsedFallback;
        }

        /// <summary>
        /// 歌词文件编码：BOM 优先（UTF-8/UTF-16），其次严格 UTF-8（坏字节会抛），
        /// 再退 GBK(936) —— 中文 .lrc 常见 GBK；最后退系统默认编码。
        /// 严格 UTF-8 是关键：宽松解码会把 GBK 的每个坏字节换成 U+FFFD，字符串看起来「有内容」却全是乱码。
        /// </summary>
        private static string ReadText(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                // 不是合法 UTF-8：继续试 GBK。
            }

            try
            {
                return Encoding.GetEncoding(936).GetString(bytes);
            }
            catch (Exception)
            {
                return Encoding.Default.GetString(bytes);
            }
        }

        // ───────────────────────────── 解析 ─────────────────────────────

        internal static LyricSheet Parse(string text)
        {
            LyricSheet sheet = new LyricSheet();
            if (string.IsNullOrEmpty(text)) return sheet;

            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);

            List<LyricLine> raw = new List<LyricLine>();
            float offsetMilliseconds = 0f;

            string[] lines = text.Split(LineBreaks, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;

                List<float> times = null;
                int pos = 0;
                bool metadataOnly = false;

                while (pos < line.Length && line[pos] == '[')
                {
                    int close = line.IndexOf(']', pos + 1);
                    if (close < 0) break;

                    string tag = line.Substring(pos + 1, close - pos - 1);
                    float seconds;
                    if (TryParseTimeTag(tag, out seconds))
                    {
                        if (times == null) times = new List<float>(1);
                        times.Add(seconds);
                        metadataOnly = false;
                        pos = close + 1;
                        continue;
                    }

                    string key, value;
                    if (TrySplitMetadata(tag, out key, out value))
                    {
                        if (key == "offset" && !string.IsNullOrEmpty(value))
                        {
                            float parsedOffset;
                            if (float.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                                    out parsedOffset))
                                offsetMilliseconds = parsedOffset;
                        }
                        metadataOnly = times == null;
                        pos = close + 1;
                        continue;
                    }

                    break;   // 未知标签：不再当作时间/元数据处理
                }

                if (times == null) continue;
                if (metadataOnly) continue;

                string content = StripWordTags(line.Substring(pos)).Trim();
                if (content.Length == 0) continue;

                for (int t = 0; t < times.Count; t++)
                    raw.Add(new LyricLine { Time = times[t], Text = content });
            }

            float offsetSeconds = offsetMilliseconds / 1000f;
            if (Math.Abs(offsetSeconds) > 0.0001f)
            {
                for (int i = 0; i < raw.Count; i++) raw[i].Time += offsetSeconds;
            }

            raw.Sort((a, b) => a.Time.CompareTo(b.Time));

            // 同一时间戳的多行（常见于「原文 + 译文」写在同一份 LRC 里）合并成一句，避免互相抢字幕。
            for (int i = 0; i < raw.Count; i++)
            {
                LyricLine line = raw[i];
                if (line.Time < 0f) line.Time = 0f;

                if (sheet.Lines.Count > 0)
                {
                    LyricLine last = sheet.Lines[sheet.Lines.Count - 1];
                    if (Math.Abs(last.Time - line.Time) <= 0.02f)
                    {
                        if (!string.Equals(last.Text, line.Text, StringComparison.Ordinal))
                            last.Text = last.Text + " / " + line.Text;
                        continue;
                    }
                }
                sheet.Lines.Add(line);
            }

            return sheet;
        }

        /// <summary>解析 [mm:ss]、[mm:ss.f]、[mm:ss.ff]、[mm:ss.fff]；不是时间标签返回 false。</summary>
        internal static bool TryParseTimeTag(string tag, out float seconds)
        {
            seconds = 0f;
            if (string.IsNullOrEmpty(tag)) return false;

            int colon = tag.IndexOf(':');
            if (colon <= 0 || colon >= tag.Length - 1) return false;

            int minutes;
            if (!int.TryParse(tag.Substring(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out minutes))
                return false;

            string rest = tag.Substring(colon + 1);
            int dot = rest.IndexOf('.');
            string secondPart = dot < 0 ? rest : rest.Substring(0, dot);
            string fractionPart = dot < 0 ? string.Empty : rest.Substring(dot + 1);

            // 少数 LRC 用 [mm:ss:xx] 表示百分秒；第二个冒号按小数处理。
            int secondColon = secondPart.IndexOf(':');
            if (secondColon > 0)
            {
                fractionPart = secondPart.Substring(secondColon + 1);
                secondPart = secondPart.Substring(0, secondColon);
            }

            int sec;
            if (!int.TryParse(secondPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out sec))
                return false;
            if (sec < 0 || minutes < 0) return false;

            int fraction = 0;
            if (fractionPart.Length > 0)
            {
                for (int i = 0; i < fractionPart.Length; i++)
                    if (fractionPart[i] < '0' || fractionPart[i] > '9') return false;

                if (fractionPart.Length > 3) fractionPart = fractionPart.Substring(0, 3);
                fraction = int.Parse(fractionPart, CultureInfo.InvariantCulture);
                if (fractionPart.Length == 1) fraction *= 100;
                else if (fractionPart.Length == 2) fraction *= 10;
            }

            seconds = minutes * 60f + sec + fraction / 1000f;
            return true;
        }

        private static bool TrySplitMetadata(string tag, out string key, out string value)
        {
            key = null;
            value = null;
            int colon = tag.IndexOf(':');
            if (colon <= 0) return false;

            key = tag.Substring(0, colon).Trim().ToLowerInvariant();
            value = tag.Substring(colon + 1);
            switch (key)
            {
                case "ti":
                case "ar":
                case "al":
                case "by":
                case "offset":
                case "length":
                case "re":
                case "ve":
                case "encoding":
                case "tool":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>剥掉增强型 LRC 的 &lt;mm:ss.xx&gt; 逐字标签。</summary>
        private static string StripWordTags(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('<') < 0) return text;

            StringBuilder builder = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                if (text[i] == '<')
                {
                    int close = text.IndexOf('>', i + 1);
                    if (close > i)
                    {
                        float ignored;
                        if (TryParseTimeTag(text.Substring(i + 1, close - i - 1), out ignored))
                        {
                            i = close + 1;
                            continue;
                        }
                    }
                }
                builder.Append(text[i]);
                i++;
            }
            return builder.ToString();
        }

        // ───────────────────────────── JSON 双字段 ─────────────────────────────

        /// <summary>
        /// 只认我们约定的两种形状：{"zh": "LRC 文本", "en": "LRC 文本"} 或
        /// {"zh": ["[00:12.00]...", "..."], "en": [...]}。不引入 JSON 库（Live.csproj 不引用 JSON 模块）。
        /// </summary>
        internal static bool TryReadJsonField(string json, string key, out string value)
        {
            value = null;
            if (string.IsNullOrEmpty(json)) return false;

            string needle = "\"" + key + "\"";
            int from = 0;
            while (true)
            {
                int at = json.IndexOf(needle, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0) return false;
                from = at + needle.Length;

                int i = SkipWhitespace(json, from);
                if (i >= json.Length || json[i] != ':') continue;
                i = SkipWhitespace(json, i + 1);
                if (i >= json.Length) return false;

                if (json[i] == '"')
                {
                    int end;
                    value = ReadJsonString(json, i, out end);
                    return value != null;
                }

                if (json[i] == '[')
                {
                    StringBuilder builder = new StringBuilder();
                    i = SkipWhitespace(json, i + 1);
                    while (i < json.Length && json[i] != ']')
                    {
                        if (json[i] == '"')
                        {
                            int end;
                            string part = ReadJsonString(json, i, out end);
                            if (part == null) return false;
                            if (builder.Length > 0) builder.Append('\n');
                            builder.Append(part);
                            i = SkipWhitespace(json, end);
                        }
                        else
                        {
                            i++;
                        }
                    }
                    value = builder.ToString();
                    return true;
                }

                return false;
            }
        }

        private static int SkipWhitespace(string text, int index)
        {
            while (index < text.Length && (text[index] == ' ' || text[index] == '\t'
                                           || text[index] == '\r' || text[index] == '\n'))
                index++;
            return index;
        }

        /// <summary>从开引号位置读一个 JSON 字符串（处理 \" \\ \/ \n \r \t \b \f \uXXXX）。</summary>
        private static string ReadJsonString(string json, int quote, out int end)
        {
            end = quote;
            if (quote >= json.Length || json[quote] != '"') return null;

            StringBuilder builder = new StringBuilder();
            int i = quote + 1;
            while (i < json.Length)
            {
                char c = json[i];
                if (c == '"')
                {
                    end = i + 1;
                    return builder.ToString();
                }

                if (c != '\\')
                {
                    builder.Append(c);
                    i++;
                    continue;
                }

                if (i + 1 >= json.Length) return null;
                char escape = json[i + 1];
                i += 2;
                switch (escape)
                {
                    case '"': builder.Append('"'); break;
                    case '\\': builder.Append('\\'); break;
                    case '/': builder.Append('/'); break;
                    case 'b': builder.Append('\b'); break;
                    case 'f': builder.Append('\f'); break;
                    case 'n': builder.Append('\n'); break;
                    case 'r': builder.Append('\r'); break;
                    case 't': builder.Append('\t'); break;
                    case 'u':
                        if (i + 4 > json.Length) return null;
                        int code;
                        if (!int.TryParse(json.Substring(i, 4), NumberStyles.HexNumber,
                                CultureInfo.InvariantCulture, out code))
                            return null;
                        builder.Append((char)code);
                        i += 4;
                        break;
                    default:
                        return null;
                }
            }

            return null;
        }
    }
}
