using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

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
    /// PlainText 只在「找到了歌词文本但一行时间轴都没有」时非空（纯文本歌词/只有制作名单），
    /// 窗口据此显示「无时间轴，无法逐句」，而不是谎报「无歌词」。
    /// </summary>
    internal sealed class LyricSheet
    {
        internal readonly List<LyricLine> Lines = new List<LyricLine>();
        internal string SourcePath;
        internal string UsedLanguage;   // "zh" / "en" / ""（通用 .lrc / 内嵌）
        internal bool UsedFallback;
        internal bool FromEmbedded;
        internal string PlainText;

        internal bool HasText { get { return Lines.Count > 0; } }

        internal bool HasPlainText { get { return !string.IsNullOrEmpty(PlainText); } }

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
    /// LRC / 内嵌歌词 / 双字段 JSON 歌词解析。纯 C#（不引用 UnityEngine），可脱离游戏编译测试。
    ///
    /// 支持的时间标签：
    ///   [mm:ss]、[mm:ss.f]、[mm:ss.ff]、[mm:ss.fff]、[mm:ss:xx]、[mm:ss.xx-1]（NetEase 的负偏移后缀）
    ///   一行多个时间标签（[00:12.00][00:15.30]同一句）——每个标签生成一条 LyricLine。
    /// 支持的元数据标签：ti / ar / al / by / offset / length / re / ve / encoding / tool（另有 language 等忽略）。
    /// 增强型 LRC 的逐字标签 &lt;mm:ss.xx&gt; 会被剥掉，只保留整行文本。
    ///
    /// 真实曲库里的三种「不是标准 LRC」格式（都在 C:\Users\Administrator\Music 命中）：
    ///   · NetEase JSON 行：{"t":630,"c":[{"tx":"作曲: "},{"tx":"..."}]}
    ///   · QRC/karaoke 行：[16770,2700](16770,330,0)Take (17100,330,0)me ...
    ///   · QQ 音乐 QRC XML：&lt;Lyric_1 LyricContent="[ti:...]\n[0,4110]Just(0,260)..." /&gt;
    ///
    /// 双语文件约定（与音频同目录、去掉音频扩展名后的 stem）：
    ///   stem.zh.lrc / stem.en.lrc            —— 各自一份
    ///   stem.lrc                             —— 通用（语言未知，不回退标记）
    ///   stem.json                            —— {"zh": "[00:12.00]...", "en": [...]}
    ///                                           值可以是 LRC 整串，也可以是「每行一个字符串」的数组。
    /// 选择顺序：当前语言专用 → JSON 当前语言 → 通用 .lrc → 音频内嵌标签 → 另一语言专用 → JSON 另一语言。
    /// 只有「另一语言」这一档会置 UsedFallback；内嵌歌词按脚本在同时刻双语行里挑当前语言（见 ChooseTexts）。
    /// </summary>
    internal static class Lyrics
    {
        internal const string Chinese = "zh";
        internal const string English = "en";

        private static readonly char[] LineBreaks = { '\r', '\n' };

        private static readonly Regex CreditRegex = new Regex(
            @"^\s*(作词|作曲|编曲|制作人|监制|出品|混音|母带|录音|和声|吉他|贝斯|鼓|弦乐|人声|翻译|校对|上传|贡献|词|曲|OP|SP|LRC|Lyrics?|Composed|Arranged|Produced|Producer|Written|Music|Mixed|Mastered|Recorded|Vocals?|Guitar|Bass|Drums|Strings)(?:\s+by)?\s*[:：]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex KaraokeRegex = new Regex(
            @"^\s*\[(\d{1,9})\s*,\s*(\d{1,9})\]\s*(.*)$",
            RegexOptions.Compiled);

        private static readonly Regex KaraokeWordRegex = new Regex(
            @"\(\s*\d+\s*,\s*\d+\s*(?:,\s*-?\d+\s*)?\)",
            RegexOptions.Compiled);

        private static readonly Regex XmlLineBreakRegex = new Regex(@"&#(?:10|13);", RegexOptions.Compiled);

        internal static string LanguageCode(bool chinese)
        {
            return chinese ? Chinese : English;
        }

        internal static LyricSheet Load(string audioPath, bool preferChinese)
        {
            LyricSheet empty = new LyricSheet();
            if (string.IsNullOrEmpty(audioPath)) return empty;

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
                return empty;
            }

            LyricSheet plain = null;
            LyricSheet sheet;

            // 1) 当前语言专用 sidecar
            sheet = TrySidecar(stem + "." + target + ".lrc", target, false, preferChinese);
            if (Use(sheet, ref plain)) return sheet;

            // 2) JSON 的当前语言字段
            sheet = TryJson(stem + ".json", target, false, preferChinese);
            if (Use(sheet, ref plain)) return sheet;

            // 3) 通用 sidecar（语言未知，不回退标记）
            sheet = TrySidecar(stem + ".lrc", string.Empty, false, preferChinese);
            if (Use(sheet, ref plain)) return sheet;

            // 4) 音频内嵌标签（真实曲库的主力；同时刻双语行按脚本挑当前语言）
            sheet = TryEmbedded(audioPath, preferChinese);
            if (Use(sheet, ref plain)) return sheet;

            // 5) 另一语言 sidecar（回退，必须标注）
            sheet = TrySidecar(stem + "." + other + ".lrc", other, true, preferChinese);
            if (Use(sheet, ref plain)) return sheet;

            // 6) JSON 的另一语言字段（回退）
            sheet = TryJson(stem + ".json", other, true, preferChinese);
            if (Use(sheet, ref plain)) return sheet;

            // 7) 只有纯文本（无时间轴）：返回它，让 UI 说清楚「无法逐句」
            return plain ?? empty;
        }

        private static bool Use(LyricSheet candidate, ref LyricSheet plain)
        {
            if (candidate == null) return false;
            if (candidate.HasText) return true;
            if (plain == null && candidate.HasPlainText) plain = candidate;
            return false;
        }

        private static LyricSheet TrySidecar(string path, string language, bool fallback, bool preferChinese)
        {
            try
            {
                if (!File.Exists(path)) return null;
                LyricSheet parsed = Parse(ReadText(path), preferChinese);
                parsed.SourcePath = path;
                parsed.UsedLanguage = language;
                parsed.UsedFallback = fallback;
                return parsed.HasText || parsed.HasPlainText ? parsed : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static LyricSheet TryJson(string path, string language, bool fallback, bool preferChinese)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string json = ReadText(path);
                string value;
                if (!TryReadJsonField(json, language, out value) || string.IsNullOrEmpty(value)) return null;

                LyricSheet parsed = Parse(value, preferChinese);
                parsed.SourcePath = path;
                parsed.UsedLanguage = language;
                parsed.UsedFallback = fallback;
                return parsed.HasText || parsed.HasPlainText ? parsed : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static LyricSheet TryEmbedded(string audioPath, bool preferChinese)
        {
            string text;
            if (!EmbeddedLyrics.TryRead(audioPath, out text)) return null;

            LyricSheet parsed = Parse(text, preferChinese);
            parsed.SourcePath = audioPath;
            parsed.FromEmbedded = true;
            parsed.UsedLanguage = string.Empty;

            // 内嵌歌词没有文件名语言标记；如果整份歌词的脚本与界面语言相反，标回退，
            // 免得英文界面显示一整份中文歌词却什么都不说。
            if (parsed.HasText)
            {
                bool hasCjk = false;
                bool hasLatin = false;
                for (int i = 0; i < parsed.Lines.Count; i++)
                {
                    string line = parsed.Lines[i].Text;
                    if (HasCjk(line)) hasCjk = true;
                    if (HasLatin(line)) hasLatin = true;
                }
                if (preferChinese && hasLatin && !hasCjk) parsed.UsedFallback = true;
                else if (!preferChinese && hasCjk && !hasLatin) parsed.UsedFallback = true;
            }

            return parsed.HasText || parsed.HasPlainText ? parsed : null;
        }

        // ───────────────────────────── 编码 ─────────────────────────────

        /// <summary>
        /// 歌词文件编码：BOM 优先（UTF-8/UTF-16），其次严格 UTF-8（坏字节会抛），
        /// 再退 GBK(936) —— 中文 .lrc 常见 GBK；最后退系统默认编码。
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
            return Parse(text, null);
        }

        internal static LyricSheet Parse(string text, bool? preferChinese)
        {
            LyricSheet sheet = new LyricSheet();
            if (string.IsNullOrEmpty(text)) return sheet;

            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            text = ExtractQrcContent(text);

            List<LyricLine> raw = new List<LyricLine>();
            List<string> plain = new List<string>();
            float offsetMilliseconds = 0f;

            string[] lines = text.Split(LineBreaks, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;

                // NetEase JSON 行：{"t":630,"c":[{"tx":"..."}]}
                if (line[0] == '{')
                {
                    float jsonTime;
                    string jsonText;
                    bool jsonHasTime;
                    if (TryParseJsonLine(line, out jsonTime, out jsonText, out jsonHasTime))
                    {
                        if (jsonHasTime && !string.IsNullOrEmpty(jsonText) && !IsCreditOrNotice(jsonText)
                            && !LooksLikeTitle(jsonText, jsonTime))
                            raw.Add(new LyricLine { Time = jsonTime, Text = jsonText });
                        continue;
                    }
                }

                // QRC / karaoke 行：[16770,2700](16770,330,0)Take ...
                float karaokeTime;
                string karaokeText;
                if (TryParseKaraokeLine(line, out karaokeTime, out karaokeText))
                {
                    if (!string.IsNullOrEmpty(karaokeText) && !IsCreditOrNotice(karaokeText)
                        && !LooksLikeTitle(karaokeText, karaokeTime))
                        raw.Add(new LyricLine { Time = karaokeTime, Text = karaokeText });
                    continue;
                }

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

                string content = StripWordTags(line.Substring(pos)).Trim();

                if (times == null)
                {
                    if (metadataOnly) continue;
                    if (content.Length > 0 && !IsCreditOrNotice(content)) plain.Add(content);
                    continue;
                }

                if (content.Length == 0 || IsCreditOrNotice(content)) continue;
                if (times.Count > 0 && LooksLikeTitle(content, times[0])) continue;

                for (int t = 0; t < times.Count; t++)
                    raw.Add(new LyricLine { Time = times[t], Text = content });
            }

            float offsetSeconds = offsetMilliseconds / 1000f;
            if (Math.Abs(offsetSeconds) > 0.0001f)
            {
                for (int i = 0; i < raw.Count; i++) raw[i].Time += offsetSeconds;
            }

            raw.Sort((a, b) => a.Time.CompareTo(b.Time));
            MergeLines(raw, preferChinese, sheet);

            if (sheet.Lines.Count == 0 && plain.Count > 0)
                sheet.PlainText = JoinLimited(plain, 4000);

            return sheet;
        }

        /// <summary>
        /// 同时间戳合并。真实曲库里 447 个文件是「原文 + 译文」同时间戳：
        /// 当前语言是中文且同一时刻既有 CJK 又有 Latin 时只取 CJK；英文反之。
        /// 两边脚本相同（中文+日文、英文+西语）则保留两行，用 " / " 连接，避免误删。
        /// </summary>
        private static void MergeLines(List<LyricLine> raw, bool? preferChinese, LyricSheet sheet)
        {
            int i = 0;
            while (i < raw.Count)
            {
                float time = raw[i].Time;
                List<string> texts = new List<string>(4);
                int j = i;
                while (j < raw.Count && Math.Abs(raw[j].Time - time) <= 0.02f)
                {
                    string text = raw[j].Text;
                    if (!string.IsNullOrEmpty(text) && !texts.Contains(text)) texts.Add(text);
                    j++;
                }

                List<string> chosen = ChooseTexts(texts, preferChinese);
                if (chosen.Count > 0)
                {
                    if (time < 0f) time = 0f;
                    sheet.Lines.Add(new LyricLine
                    {
                        Time = time,
                        Text = string.Join(" / ", chosen.ToArray())
                    });
                }
                i = j;
            }
        }

        private static List<string> ChooseTexts(List<string> texts, bool? preferChinese)
        {
            if (preferChinese == null || texts.Count < 2) return texts;

            List<string> cjk = new List<string>();
            List<string> latin = new List<string>();
            List<string> other = new List<string>();
            for (int i = 0; i < texts.Count; i++)
            {
                string text = texts[i];
                if (HasCjk(text)) cjk.Add(text);
                else if (HasLatin(text)) latin.Add(text);
                else other.Add(text);
            }

            List<string> chosen;
            if (preferChinese.Value && cjk.Count > 0 && latin.Count > 0) chosen = cjk;
            else if (!preferChinese.Value && latin.Count > 0 && cjk.Count > 0) chosen = latin;
            else return texts;

            chosen.AddRange(other);
            return chosen;
        }

        private static bool HasCjk(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if ((c >= '\u3040' && c <= '\u30FF')       // 日文假名
                    || (c >= '\u3400' && c <= '\u4DBF')    // CJK 扩展 A
                    || (c >= '\u4E00' && c <= '\u9FFF')    // 汉字
                    || (c >= '\uAC00' && c <= '\uD7AF')    // 韩文
                    || (c >= '\uF900' && c <= '\uFAFF'))   // CJK 兼容
                    return true;
            }
            return false;
        }

        private static bool HasLatin(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) return true;
                if (c >= '\u00C0' && c <= '\u024F') return true;
            }
            return false;
        }

        /// <summary>
        /// 制作名单/纯音乐提示不是歌词。真实曲库 1201 行 [00:xx]作词/作曲/编曲...，
        /// 不滤掉的话每个文件的第一句字幕都是「作词 : ...」。
        /// </summary>
        private static bool IsCreditOrNotice(string text)
        {
            if (string.IsNullOrEmpty(text)) return true;
            if (CreditRegex.IsMatch(text)) return true;

            if (text.Length <= 120)
            {
                if (text.IndexOf("纯音乐", StringComparison.Ordinal) >= 0) return true;
                if (text.IndexOf("没有填词", StringComparison.Ordinal) >= 0) return true;
                if (text.IndexOf("instrumental", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        /// <summary>QRC 会在 0s 处放「歌名 - 歌手」标题行，不是歌词；只对开头 1 秒内、含 " - " 的长行生效。</summary>
        private static bool LooksLikeTitle(string text, float time)
        {
            return time <= 1.0f && text.Length > 20
                && text.IndexOf(" - ", StringComparison.Ordinal) > 0;
        }

        private static string JoinLimited(List<string> lines, int limit)
        {
            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i];
                if (string.IsNullOrEmpty(line)) continue;
                if (builder.Length + line.Length + 1 > limit) break;
                builder.AppendLine(line);
            }
            return builder.ToString().Trim();
        }

        // ───────────────────────────── QRC / JSON / karaoke ─────────────────────────────

        /// <summary>QQ 音乐 QRC XML：取出 LyricContent="..."（属性里允许真实换行），做 XML 反转义。</summary>
        private static string ExtractQrcContent(string text)
        {
            const string marker = "LyricContent=\"";
            int at = text.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return text;

            int start = at + marker.Length;
            int end = text.IndexOf('"', start);
            if (end < 0) return text;

            string content = text.Substring(start, end - start);
            content = XmlUnescape(content);
            if (content.IndexOf('\n') < 0 && content.IndexOf("\\n", StringComparison.Ordinal) >= 0)
                content = content.Replace("\\n", "\n");
            return content;
        }

        private static string XmlUnescape(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string value = text;
            value = XmlLineBreakRegex.Replace(value, "\n");
            value = value.Replace("&quot;", "\"");
            value = value.Replace("&apos;", "'");
            value = value.Replace("&lt;", "<");
            value = value.Replace("&gt;", ">");
            value = value.Replace("&amp;", "&");
            return value;
        }

        /// <summary>NetEase JSON 行。没有 "t" 的 JSON 行也消费掉（否则会被当成纯文本歌词）。</summary>
        private static bool TryParseJsonLine(string line, out float seconds, out string text, out bool hasTime)
        {
            seconds = 0f;
            text = null;
            hasTime = false;
            if (string.IsNullOrEmpty(line) || line[0] != '{') return false;
            if (line.IndexOf("\"c\"", StringComparison.Ordinal) < 0
                && line.IndexOf("\"t\"", StringComparison.Ordinal) < 0) return false;

            int timeAt = line.IndexOf("\"t\"", StringComparison.Ordinal);
            int timeValue;
            if (timeAt >= 0)
            {
                int colon = line.IndexOf(':', timeAt + 3);
                if (colon > 0)
                {
                    int valueStart = SkipWhitespace(line, colon + 1);
                    int valueEnd = valueStart;
                    if (valueEnd < line.Length && (line[valueEnd] == '-' || line[valueEnd] == '+')) valueEnd++;
                    while (valueEnd < line.Length && char.IsDigit(line[valueEnd])) valueEnd++;

                    if (valueEnd > valueStart
                        && int.TryParse(line.Substring(valueStart, valueEnd - valueStart),
                            NumberStyles.Integer, CultureInfo.InvariantCulture, out timeValue))
                    {
                        hasTime = true;
                        seconds = timeValue / 1000f;
                    }
                }
            }

            StringBuilder builder = new StringBuilder();
            int from = 0;
            while (true)
            {
                int tx = line.IndexOf("\"tx\"", from, StringComparison.Ordinal);
                if (tx < 0) break;
                from = tx + 4;

                int colon = line.IndexOf(':', from);
                if (colon < 0) break;
                int quote = SkipWhitespace(line, colon + 1);
                if (quote >= line.Length || line[quote] != '"') break;

                int end;
                string part = ReadJsonString(line, quote, out end);
                if (part == null) break;
                builder.Append(part);
                from = end;
            }

            text = builder.Length == 0 ? null : builder.ToString().Trim();
            return true;
        }

        private static bool TryParseKaraokeLine(string line, out float seconds, out string text)
        {
            seconds = 0f;
            text = null;

            Match match = KaraokeRegex.Match(line);
            if (!match.Success) return false;

            int start;
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out start))
                return false;

            seconds = start / 1000f;
            string body = KaraokeWordRegex.Replace(match.Groups[3].Value, string.Empty).Trim();
            text = body.Length == 0 ? null : body;
            return true;
        }

        // ───────────────────────────── 标签 ─────────────────────────────

        /// <summary>解析 [mm:ss]、[mm:ss.f]、[mm:ss.ff]、[mm:ss.fff]、[mm:ss:xx]、[mm:ss.xx-1]。</summary>
        internal static bool TryParseTimeTag(string tag, out float seconds)
        {
            seconds = 0f;
            if (string.IsNullOrEmpty(tag)) return false;

            // NetEase 的 [00:00.00-1]：末尾 -N 是内部偏移标记，不是时间的一部分。
            int dash = tag.LastIndexOf('-');
            if (dash > 0 && dash < tag.Length - 1)
            {
                bool digits = true;
                for (int i = dash + 1; i < tag.Length; i++)
                    if (tag[i] < '0' || tag[i] > '9') { digits = false; break; }
                if (digits) tag = tag.Substring(0, dash);
            }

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
                case "language":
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
