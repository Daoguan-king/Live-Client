using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Live.Modules.Misc.Music
{
    /// <summary>
    /// 从音频文件里读内嵌歌词（只读，不依赖 TagLib/Unity）。
    ///
    /// 真实曲库取证：C:\Users\Administrator\Music\{MusicFree,CloudMusic} 共 849 个音频，
    /// 0 个同名 .lrc；其中 645 个 MP3 的 ID3v2 USLT、191 个 FLAC 的 VORBIS LYRICS、
    /// 15 个 UNSYNCEDLYRICS 带歌词（合计 843/849）。所以「歌词几乎不能加载」的根因不是
    /// 解析格式，而是模块只找 sidecar 文件、从不读内嵌标签。
    ///
    /// 支持：
    ///   · ID3v2.2/2.3/2.4：USLT(ULT)、SYLT(SLT，毫秒时间戳)、TXXX/TXX(描述含 lyric/词)、COMM(描述含 lyric)；
    ///   · FLAC：VORBIS_COMMENT 里的 LYRICS / UNSYNCEDLYRICS / LYRIC / LRC 等键；
    ///   · ID3 的 UTF-8 / UTF-16(BOM/BE) / ISO-8859-1（中文标签常误写成 GBK，按严格 UTF-8→GBK→Latin1 解码）；
    ///   · 多个歌词标签时选「带时间轴的行最多」的那一份，纯文本标签只作兜底。
    /// OGG/OPUS 的 Vorbis comment 暂未实现（真实库中没有）；WAV 的 id3 chunk 也未实现（2 个文件均无歌词）。
    /// </summary>
    internal static class EmbeddedLyrics
    {
        private static readonly string[] LyricKeys =
        {
            "LYRICS", "UNSYNCEDLYRICS", "LYRIC", "LRC", "SYNCEDLYRICS", "SYNCHRONIZEDLYRICS"
        };

        internal static bool TryRead(string audioPath, out string text)
        {
            text = null;
            if (string.IsNullOrEmpty(audioPath)) return false;

            try
            {
                if (!File.Exists(audioPath)) return false;

                List<string> found = new List<string>();
                if (StartsWith(audioPath, "fLaC"))
                {
                    ReadFlac(audioPath, found);
                }
                else if (StartsWith(audioPath, "ID3"))
                {
                    ReadId3(audioPath, found);
                }
                else
                {
                    // MP3 可以没有 ID3v2；FLAC 必须带 fLaC 头。其它容器这里不猜。
                    return false;
                }

                text = PickBest(found);
                return !string.IsNullOrWhiteSpace(text);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool StartsWith(string path, string magic)
        {
            try
            {
                using (FileStream stream = File.OpenRead(path))
                {
                    byte[] head = new byte[magic.Length];
                    int read = stream.Read(head, 0, head.Length);
                    if (read != head.Length) return false;
                    for (int i = 0; i < head.Length; i++)
                        if (head[i] != (byte)magic[i]) return false;
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ───────────────────────────── ID3v2 ─────────────────────────────

        private static void ReadId3(string path, List<string> found)
        {
            using (FileStream stream = File.OpenRead(path))
            {
                byte[] header = new byte[10];
                if (ReadFully(stream, header, 10) != 10) return;
                if (header[0] != 'I' || header[1] != 'D' || header[2] != '3') return;

                int major = header[3];
                int flags = header[5];
                int size = SynchSafe(header, 6);
                if (size <= 0 || size > 16 * 1024 * 1024) return;

                byte[] body = new byte[size];
                if (ReadFully(stream, body, size) != size) return;
                if ((flags & 0x80) != 0) body = Deunsynchronise(body);

                int offset = 0;
                if ((flags & 0x40) != 0)
                {
                    if (major == 2) return;
                    if (body.Length < 4) return;
                    int extended = major >= 4 ? SynchSafe(body, 0) : BigEndian32(body, 0);
                    if (major >= 4) offset = extended;                 // v2.4 的 size 含自身
                    else offset = 4 + extended;                        // v2.3 的 size 不含自身
                    if (offset < 0 || offset >= body.Length) return;
                }

                int frameHeader = major == 2 ? 6 : 10;
                while (offset + frameHeader <= body.Length)
                {
                    string id;
                    int frameSize;
                    int frameFlags = 0;

                    if (major == 2)
                    {
                        id = Ascii(body, offset, 3);
                        frameSize = BigEndian24(body, offset + 3);
                        offset += 6;
                    }
                    else
                    {
                        id = Ascii(body, offset, 4);
                        frameSize = major >= 4 ? SynchSafe(body, offset + 4) : BigEndian32(body, offset + 4);
                        frameFlags = BigEndian16(body, offset + 8);
                        offset += 10;
                    }

                    if (string.IsNullOrEmpty(id) || id[0] == '\0') break;
                    if (frameSize <= 0 || offset + frameSize > body.Length) break;

                    byte[] payload = new byte[frameSize];
                    Buffer.BlockCopy(body, offset, payload, 0, frameSize);
                    offset += frameSize;

                    if (major == 3 && (frameFlags & 0x00C0) != 0) continue;   // compression / encryption
                    if (major >= 4)
                    {
                        if ((frameFlags & 0x000C) != 0) continue;             // compression / encryption
                        if ((frameFlags & 0x0002) != 0) payload = Deunsynchronise(payload);
                        if ((frameFlags & 0x0001) != 0)
                        {
                            if (payload.Length <= 4) continue;                // data length indicator
                            byte[] trimmed = new byte[payload.Length - 4];
                            Buffer.BlockCopy(payload, 4, trimmed, 0, trimmed.Length);
                            payload = trimmed;
                        }
                    }

                    HandleFrame(id, payload, found);
                }
            }
        }

        private static void HandleFrame(string id, byte[] payload, List<string> found)
        {
            if (payload == null || payload.Length < 4) return;

            if (id == "USLT" || id == "ULT")
            {
                string text = ParseUnsyncedLyric(payload);
                if (!string.IsNullOrWhiteSpace(text)) found.Add(text);
                return;
            }

            if (id == "SYLT" || id == "SLT")
            {
                string text = ParseSyncedLyric(payload);
                if (!string.IsNullOrWhiteSpace(text)) found.Add(text);
                return;
            }

            if (id == "TXXX" || id == "TXX")
            {
                int encoding = payload[0];
                int offset;
                string description;
                offset = ReadTerminated(payload, 1, encoding, out description);
                if (!LooksLikeLyricKey(description)) return;

                string value = Decode(payload, offset, payload.Length - offset, encoding);
                if (!string.IsNullOrWhiteSpace(value)) found.Add(value);
                return;
            }

            if (id == "COMM" || id == "COM")
            {
                int encoding = payload[0];
                int offset;
                string description;
                offset = ReadTerminated(payload, 4, encoding, out description);
                if (!LooksLikeLyricKey(description)) return;

                string value = Decode(payload, offset, payload.Length - offset, encoding);
                if (!string.IsNullOrWhiteSpace(value)) found.Add(value);
            }
        }

        private static string ParseUnsyncedLyric(byte[] payload)
        {
            if (payload.Length < 5) return null;
            int encoding = payload[0];
            int offset;
            string ignored;
            offset = ReadTerminated(payload, 4, encoding, out ignored);   // 4 = enc + lang(3)
            return Decode(payload, offset, payload.Length - offset, encoding);
        }

        /// <summary>SYLT：enc(1) lang(3) timestampFormat(1) contentType(1) descriptor(0) + (text(0) + ms(4))*。</summary>
        private static string ParseSyncedLyric(byte[] payload)
        {
            if (payload.Length < 7) return null;
            int encoding = payload[0];
            int timestampFormat = payload[4];
            if (timestampFormat != 2) return null;   // 1 = MPEG 帧号，这里不做近似换算

            int offset;
            string ignored;
            offset = ReadTerminated(payload, 6, encoding, out ignored);

            StringBuilder builder = new StringBuilder();
            while (offset + 4 <= payload.Length)
            {
                string line;
                offset = ReadTerminated(payload, offset, encoding, out line);
                if (offset + 4 > payload.Length) break;

                int milliseconds = BigEndian32(payload, offset);
                offset += 4;
                if (string.IsNullOrEmpty(line)) continue;

                builder.Append('[').Append(FormatTimestamp(milliseconds)).Append(']').AppendLine(line);
            }
            return builder.Length == 0 ? null : builder.ToString();
        }

        private static string FormatTimestamp(int milliseconds)
        {
            if (milliseconds < 0) milliseconds = 0;
            int minutes = milliseconds / 60000;
            int seconds = (milliseconds / 1000) % 60;
            int hundredths = (milliseconds / 10) % 100;
            return minutes.ToString("00") + ":" + seconds.ToString("00") + "." + hundredths.ToString("00");
        }

        // ───────────────────────────── FLAC ─────────────────────────────

        private static void ReadFlac(string path, List<string> found)
        {
            using (FileStream stream = File.OpenRead(path))
            {
                stream.Seek(4, SeekOrigin.Begin);   // "fLaC"

                while (true)
                {
                    byte[] blockHeader = new byte[4];
                    if (ReadFully(stream, blockHeader, 4) != 4) break;

                    bool last = (blockHeader[0] & 0x80) != 0;
                    int type = blockHeader[0] & 0x7F;
                    int length = BigEndian24(blockHeader, 1);
                    if (length < 0) break;

                    if (type == 4)
                    {
                        if (length > 8 * 1024 * 1024) break;
                        byte[] block = new byte[length];
                        if (ReadFully(stream, block, length) != length) break;
                        ReadVorbisComments(block, found);
                    }
                    else
                    {
                        long position = stream.Position;
                        if (position + length > stream.Length) break;
                        stream.Seek(length, SeekOrigin.Current);
                    }

                    if (last) break;
                }
            }
        }

        private static void ReadVorbisComments(byte[] block, List<string> found)
        {
            int offset = 0;
            if (offset + 4 > block.Length) return;
            int vendorLength = LittleEndian32(block, offset);
            offset += 4;
            if (vendorLength < 0 || offset + vendorLength + 4 > block.Length) return;
            offset += vendorLength;

            int count = LittleEndian32(block, offset);
            offset += 4;
            if (count < 0 || count > 100000) return;

            for (int i = 0; i < count && offset + 4 <= block.Length; i++)
            {
                int itemLength = LittleEndian32(block, offset);
                offset += 4;
                if (itemLength < 0 || offset + itemLength > block.Length) break;

                string item = Encoding.UTF8.GetString(block, offset, itemLength);
                offset += itemLength;

                int equals = item.IndexOf('=');
                if (equals <= 0) continue;

                string key = item.Substring(0, equals).Trim().ToUpperInvariant();
                if (!IsLyricKey(key)) continue;

                string value = item.Substring(equals + 1);
                if (!string.IsNullOrWhiteSpace(value)) found.Add(value);
            }
        }

        private static bool IsLyricKey(string key)
        {
            for (int i = 0; i < LyricKeys.Length; i++)
                if (string.Equals(key, LyricKeys[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool LooksLikeLyricKey(string description)
        {
            if (string.IsNullOrEmpty(description)) return false;
            string value = description.ToLowerInvariant();
            return value.IndexOf("lyric", StringComparison.Ordinal) >= 0
                || value.IndexOf("歌词", StringComparison.Ordinal) >= 0
                || value.IndexOf('词') >= 0;
        }

        // ───────────────────────────── 选一份 ─────────────────────────────

        private static string PickBest(List<string> values)
        {
            string best = null;
            int bestScore = int.MinValue;
            for (int i = 0; i < values.Count; i++)
            {
                string value = values[i];
                if (string.IsNullOrWhiteSpace(value)) continue;

                int score = ScoreTimed(value) * 10000 + Math.Min(value.Length, 20000);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = value;
                }
            }
            return best;
        }

        /// <summary>粗算「有多少行像带时间轴的歌词」；JSON/QRC/行内 karaoke 也算。</summary>
        private static int ScoreTimed(string text)
        {
            int score = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '[') continue;
                int close = text.IndexOf(']', i + 1);
                if (close < 0) break;

                int colon = text.IndexOf(':', i + 1, close - i - 1);
                if (colon > 0) score++;                                  // [mm:ss...]
                else
                {
                    int comma = text.IndexOf(',', i + 1, close - i - 1);
                    if (comma > 0) score++;                              // [start,duration]（QRC/karaoke）
                }
                i = close;
            }

            int json = text.IndexOf("\"t\"", StringComparison.Ordinal);
            while (json >= 0)
            {
                score++;
                json = text.IndexOf("\"t\"", json + 3, StringComparison.Ordinal);
            }
            return score;
        }

        // ───────────────────────────── 解码 ─────────────────────────────

        private static string Decode(byte[] data, int start, int length, int encoding)
        {
            if (data == null || start < 0 || length <= 0 || start >= data.Length) return string.Empty;
            if (start + length > data.Length) length = data.Length - start;

            try
            {
                string text;
                switch (encoding)
                {
                    case 1:
                        text = DecodeUtf16(data, start, length, true);
                        break;
                    case 2:
                        text = DecodeUtf16(data, start, length, false);
                        break;
                    case 3:
                        text = DecodeUtf8OrLegacy(data, start, length);
                        break;
                    default:
                        text = DecodeUtf8OrLegacy(data, start, length);
                        break;
                }
                return Clean(text);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string DecodeUtf16(byte[] data, int start, int length, bool allowBom)
        {
            if (length >= 2 && data[start] == 0xFF && data[start + 1] == 0xFE)
                return Encoding.Unicode.GetString(data, start + 2, length - 2);
            if (length >= 2 && data[start] == 0xFE && data[start + 1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(data, start + 2, length - 2);
            if (allowBom)
            {
                string little = Encoding.Unicode.GetString(data, start, length);
                if (little.IndexOf('\uFFFD') >= 0)
                    return Encoding.BigEndianUnicode.GetString(data, start, length);
                return little;
            }
            return Encoding.BigEndianUnicode.GetString(data, start, length);
        }

        /// <summary>
        /// ID3 的 encoding=0 按规范是 ISO-8859-1，但中文标签大量误写成 GBK。
        /// 先严格 UTF-8（ASCII 也命中），失败再 GBK(936)，最后 Latin-1；net48 一定支持 936。
        /// </summary>
        private static string DecodeUtf8OrLegacy(byte[] data, int start, int length)
        {
            try
            {
                return new UTF8Encoding(false, true).GetString(data, start, length);
            }
            catch (DecoderFallbackException)
            {
                // 不是合法 UTF-8
            }

            try
            {
                return Encoding.GetEncoding(936).GetString(data, start, length);
            }
            catch (Exception)
            {
                return Encoding.GetEncoding(28591).GetString(data, start, length);
            }
        }

        /// <summary>读以 0x00（UTF-16 为 00 00）结尾的字符串，返回正文起点。</summary>
        private static int ReadTerminated(byte[] data, int start, int encoding, out string value)
        {
            value = string.Empty;
            if (data == null || start < 0 || start >= data.Length) return data == null ? 0 : data.Length;

            bool wide = encoding == 1 || encoding == 2;
            int i = start;
            if (wide)
            {
                while (i + 1 < data.Length)
                {
                    if (data[i] == 0 && data[i + 1] == 0) break;
                    i += 2;
                }
                value = Decode(data, start, Math.Max(0, i - start), encoding);
                return Math.Min(data.Length, i + 2);
            }

            while (i < data.Length && data[i] != 0) i++;
            value = Decode(data, start, Math.Max(0, i - start), encoding);
            return Math.Min(data.Length, i + 1);
        }

        private static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            int start = 0;
            while (start < text.Length && (text[start] == '\uFEFF' || text[start] == '\0')) start++;
            int end = text.Length - 1;
            while (end >= start && (text[end] == '\0' || char.IsWhiteSpace(text[end]))) end--;
            if (end < start) return string.Empty;
            return text.Substring(start, end - start + 1);
        }

        // ───────────────────────────── 字节 ─────────────────────────────

        private static int ReadFully(Stream stream, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = stream.Read(buffer, total, count - total);
                if (read <= 0) break;
                total += read;
            }
            return total;
        }

        private static byte[] Deunsynchronise(byte[] data)
        {
            List<byte> output = new List<byte>(data.Length);
            for (int i = 0; i < data.Length; i++)
            {
                output.Add(data[i]);
                if (data[i] == 0xFF && i + 1 < data.Length && data[i + 1] == 0x00) i++;
            }
            return output.ToArray();
        }

        private static int SynchSafe(byte[] data, int offset)
        {
            if (offset + 4 > data.Length) return -1;
            return (data[offset] << 21) | (data[offset + 1] << 14) | (data[offset + 2] << 7) | data[offset + 3];
        }

        private static int BigEndian32(byte[] data, int offset)
        {
            if (offset + 4 > data.Length) return -1;
            return (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];
        }

        private static int BigEndian24(byte[] data, int offset)
        {
            if (offset + 3 > data.Length) return -1;
            return (data[offset] << 16) | (data[offset + 1] << 8) | data[offset + 2];
        }

        private static int BigEndian16(byte[] data, int offset)
        {
            if (offset + 2 > data.Length) return 0;
            return (data[offset] << 8) | data[offset + 1];
        }

        private static int LittleEndian32(byte[] data, int offset)
        {
            if (offset + 4 > data.Length) return -1;
            return data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24);
        }

        private static string Ascii(byte[] data, int offset, int length)
        {
            if (offset < 0 || length <= 0 || offset + length > data.Length) return string.Empty;
            char[] chars = new char[length];
            for (int i = 0; i < length; i++) chars[i] = (char)data[offset + i];
            return new string(chars);
        }
    }
}
