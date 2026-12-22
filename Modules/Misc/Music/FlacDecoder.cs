using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Live.Modules.Misc.Music
{
    /// <summary>FLAC 解码结果。Samples 为交错 float（-1..1）；校验工具可以只要 MD5 不要 Samples。</summary>
    internal sealed class FlacInfo
    {
        internal int SampleRate;
        internal int Channels;
        internal int BitsPerSample;
        internal long TotalSamples;
        internal long EstimatedPcmBytes;
        internal bool Md5Present;
    }

    internal sealed class FlacAudio
    {
        internal float[] Samples;
        internal int SampleRate;
        internal int Channels;
        internal int BitsPerSample;
        internal long FrameCount;
        internal long FileBytes;
        internal long DecodeMilliseconds;
        internal bool Md5Present;
        internal bool Md5Ok;
        internal bool SampleCountOk;
        internal string Md5Error;
    }

    /// <summary>
    /// 纯 C# FLAC 解码器（16/24-bit；fixed predictor 0-4、LPC 1-32；Rice/Rice2、转义分区；
    /// mono/stereo/多声道；独立/left-side/right-side/mid-side 声道分配）。
    ///
    /// 取证：Unity 2022.3.62f3 的 UnityEngine.AudioType 只有 UNKNOWN/ACC/AIFF/IT/MOD/MPEG/
    /// OGGVORBIS/S3M/WAV/XM/XMA/VAG/AUDIOQUEUE，没有 FLAC；UnityWebRequestMultimedia 对 .flac
    /// 不会成功。因此 FLAC 由本类解码成 PCM，再走 AudioClip.Create + SetData。
    ///
    /// 正确性证明：STREAMINFO 的 16 字节 MD5 是解码后 PCM 的 MD5（交错、样本按
    /// (bits+7)/8 字节小端）。本类边解码边算 MD5 并比对；离线工具对用户曲库全部 .flac 验证。
    /// </summary>
    internal static class FlacDecoder
    {
        private const int MaxLpcOrder = 32;

        /// <summary>只读 STREAMINFO，估算 PCM float[] 峰值（totalSamples * channels * 4），不读音频帧。</summary>
        internal static bool TryProbeFile(string path, out FlacInfo info, out string error)
        {
            info = null;
            error = null;
            try
            {
                using (FileStream stream = File.OpenRead(path))
                {
                    byte[] head = new byte[10];
                    if (ReadFully(stream, head, 10) != 10) { error = "file too small"; return false; }

                    if (head[0] == 'I' && head[1] == 'D' && head[2] == '3')
                    {
                        int tagSize = ((head[6] & 0x7F) << 21) | ((head[7] & 0x7F) << 14)
                                      | ((head[8] & 0x7F) << 7) | (head[9] & 0x7F);
                        stream.Seek(10 + tagSize, SeekOrigin.Begin);
                        if (ReadFully(stream, head, 4) != 4) { error = "missing fLaC marker"; return false; }
                    }
                    else
                    {
                        stream.Seek(0, SeekOrigin.Begin);
                        if (ReadFully(stream, head, 4) != 4) { error = "file too small"; return false; }
                    }

                    if (head[0] != 'f' || head[1] != 'L' || head[2] != 'a' || head[3] != 'C')
                    {
                        error = "missing fLaC marker";
                        return false;
                    }

                    while (true)
                    {
                        byte[] blockHeader = new byte[4];
                        if (ReadFully(stream, blockHeader, 4) != 4) { error = "metadata truncated"; return false; }

                        bool last = (blockHeader[0] & 0x80) != 0;
                        int type = blockHeader[0] & 0x7F;
                        int length = (blockHeader[1] << 16) | (blockHeader[2] << 8) | blockHeader[3];

                        if (type == 0)
                        {
                            if (length < 34) { error = "STREAMINFO too short"; return false; }
                            byte[] block = new byte[34];
                            if (ReadFully(stream, block, 34) != 34) { error = "STREAMINFO truncated"; return false; }

                            int sampleRate, channels, bps;
                            long totalSamples;
                            byte[] md5;
                            ParseStreamInfo(block, 0, 34, out sampleRate, out channels, out bps,
                                out totalSamples, out md5);

                            info = new FlacInfo
                            {
                                SampleRate = sampleRate,
                                Channels = channels,
                                BitsPerSample = bps,
                                TotalSamples = totalSamples,
                                EstimatedPcmBytes = totalSamples > 0
                                    ? totalSamples * channels * 4L : 0L,
                                Md5Present = md5 != null && !AllZero(md5)
                            };
                            return sampleRate > 0 && channels > 0 && bps > 0;
                        }

                        if (stream.Position + length > stream.Length) { error = "metadata overflow"; return false; }
                        stream.Seek(length, SeekOrigin.Current);
                        if (last) break;
                    }

                    error = "STREAMINFO not found";
                    return false;
                }
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }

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

        internal static FlacAudio DecodeFile(string path, bool wantSamples, bool verifyMd5)
        {
            return DecodeFile(path, wantSamples, verifyMd5, null);
        }

        internal static FlacAudio DecodeFile(string path, bool wantSamples, bool verifyMd5,
            Func<bool> cancel)
        {
            return DecodeFile(path, wantSamples, verifyMd5, cancel, 0L);
        }

        /// <summary>startFrame：只保留目标帧之后的 PCM（仍完整解码并校验 MD5），用于 FLAC 跳转。</summary>
        internal static FlacAudio DecodeFile(string path, bool wantSamples, bool verifyMd5,
            Func<bool> cancel, long startFrame)
        {
            long started = Stopwatch.GetTimestamp();
            byte[] data = File.ReadAllBytes(path);
            FlacAudio audio = Decode(data, wantSamples, verifyMd5, cancel, startFrame);
            audio.FileBytes = data.Length;
            audio.DecodeMilliseconds = (long)((Stopwatch.GetTimestamp() - started) * 1000.0
                                               / Stopwatch.Frequency);
            return audio;
        }

        internal static FlacAudio Decode(byte[] data, bool wantSamples, bool verifyMd5)
        {
            return Decode(data, wantSamples, verifyMd5, null, 0L);
        }

        internal static FlacAudio Decode(byte[] data, bool wantSamples, bool verifyMd5,
            Func<bool> cancel)
        {
            return Decode(data, wantSamples, verifyMd5, cancel, 0L);
        }

        internal static FlacAudio Decode(byte[] data, bool wantSamples, bool verifyMd5,
            Func<bool> cancel, long startFrame)
        {
            if (startFrame < 0) startFrame = 0;
            if (data == null || data.Length < 4) throw new FlacException("file too small");

            int start = SkipId3(data);
            if (start + 4 > data.Length || data[start] != 'f' || data[start + 1] != 'L'
                || data[start + 2] != 'a' || data[start + 3] != 'C')
                throw new FlacException("missing fLaC marker");

            int offset = start + 4;
            int sampleRate = 0;
            int channels = 0;
            int bitsPerSample = 0;
            long totalSamples = 0;
            byte[] streamMd5 = null;

            while (offset + 4 <= data.Length)
            {
                byte header = data[offset];
                bool last = (header & 0x80) != 0;
                int type = header & 0x7F;
                int length = BigEndian24(data, offset + 1);
                offset += 4;
                if (length < 0 || offset + length > data.Length)
                    throw new FlacException("metadata block overflow");

                if (type == 0) ParseStreamInfo(data, offset, length,
                    out sampleRate, out channels, out bitsPerSample, out totalSamples, out streamMd5);

                offset += length;
                if (last) break;
            }

            if (sampleRate <= 0 || channels <= 0 || bitsPerSample <= 0)
                throw new FlacException("missing STREAMINFO");
            if (channels <= 0 || channels > 8)
                throw new FlacException("unsupported channels " + channels);
            if (bitsPerSample != 8 && bitsPerSample != 12 && bitsPerSample != 16
                && bitsPerSample != 20 && bitsPerSample != 24 && bitsPerSample != 32)
                throw new FlacException("unsupported bits " + bitsPerSample);

            int bytesPerSample = (bitsPerSample + 7) / 8;
            MD5 md5 = verifyMd5 && streamMd5 != null && !AllZero(streamMd5) ? MD5.Create() : null;
            byte[] md5Buffer = new byte[channels * bytesPerSample * 4096];

            // 有 STREAMINFO 总样本数时直接分配精确 float[]，避免 List.ToArray() 在解码结束时
            // 再复制一整份 PCM（4 分钟 stereo 会多占约 85 MB，24/96 大文件会直接 OOM）。
            float[] samples = null;
            List<float> grow = null;
            int sampleAt = 0;
            if (wantSamples)
            {
                long keepSamples = totalSamples > 0 ? Math.Max(0L, totalSamples - startFrame) : 0L;
                if (totalSamples > 0 && keepSamples <= int.MaxValue / channels)
                    samples = new float[(int)(keepSamples * channels)];
                else
                    grow = new List<float>();
            }

            BitReader reader = new BitReader(data, (long)offset * 8);
            DecodeScratch scratch = new DecodeScratch();
            long decodedFrames = 0;
            int frames = 0;

            while (reader.BitsRemaining > 0 && (totalSamples == 0 || decodedFrames < totalSamples))
            {
                if (cancel != null && cancel()) throw new FlacException("cancelled");

                reader.AlignToByte();
                int frameAt = reader.BytePosition;
                if (!LooksLikeSync(data, frameAt))
                {
                    frameAt = FindSync(data, frameAt);
                    if (frameAt < 0) break;
                    reader.SeekByte(frameAt);
                }

                int blockSize;
                int frameBps;
                int frameChannels;
                int channelAssignment;
                DecodeFrameHeader(reader, sampleRate, bitsPerSample, channels,
                    out blockSize, out frameBps, out frameChannels, out channelAssignment);

                if (frameBps != bitsPerSample)
                    throw new FlacException("frame bps " + frameBps + " != streaminfo " + bitsPerSample);
                if (frameChannels != channels)
                    throw new FlacException("frame channels " + frameChannels + " != streaminfo " + channels);

                scratch.EnsureChannels(channels, blockSize);
                int[][] channelData = scratch.ChannelData;
                for (int ch = 0; ch < channels; ch++)
                {
                    int subBps = frameBps;
                    if (channelAssignment == 8 && ch == 1) subBps++;
                    else if (channelAssignment == 9 && ch == 0) subBps++;
                    else if (channelAssignment == 10 && ch == 1) subBps++;
                    DecodeSubframe(reader, blockSize, subBps, channelData[ch], scratch);
                }

                DecorateChannels(channelData, blockSize, channelAssignment);

                if (md5 != null)
                {
                    int needed = blockSize * channels * bytesPerSample;
                    if (md5Buffer.Length < needed) md5Buffer = new byte[needed];
                    int at = 0;
                    for (int i = 0; i < blockSize; i++)
                        for (int ch = 0; ch < channels; ch++)
                            at = WriteSample(md5Buffer, at, channelData[ch][i], bytesPerSample);
                    md5.TransformBlock(md5Buffer, 0, at, null, 0);
                }

                if (samples != null || grow != null)
                {
                    long skip = startFrame > decodedFrames ? startFrame - decodedFrames : 0L;
                    int copyFrom = skip >= blockSize ? blockSize : (int)skip;
                    float scale = 1f / (float)(1L << (frameBps - 1));
                    for (int i = copyFrom; i < blockSize; i++)
                        for (int ch = 0; ch < channels; ch++)
                        {
                            float value = channelData[ch][i] * scale;
                            if (samples != null) samples[sampleAt++] = value;
                            else grow.Add(value);
                        }
                }

                decodedFrames += blockSize;
                frames++;

                reader.AlignToByte();
                reader.SkipBits(16);   // frame CRC-16（不校验；MD5 已覆盖全部 PCM）
            }

            FlacAudio result = new FlacAudio();
            result.SampleRate = sampleRate;
            result.Channels = channels;
            result.BitsPerSample = bitsPerSample;
            result.FrameCount = decodedFrames;
            result.SampleCountOk = totalSamples == 0 || decodedFrames == totalSamples;
            result.Md5Present = streamMd5 != null && !AllZero(streamMd5);
            result.Md5Ok = true;

            if (samples != null)
            {
                if (sampleAt != samples.Length) Array.Resize(ref samples, sampleAt);
                result.Samples = samples;
            }
            else if (grow != null)
            {
                result.Samples = grow.ToArray();
            }

            if (md5 != null)
            {
                md5.TransformFinalBlock(new byte[0], 0, 0);
                byte[] actual = md5.Hash;
                bool equal = actual != null && streamMd5 != null && actual.Length == 16;
                if (equal)
                {
                    for (int i = 0; i < 16; i++)
                        if (actual[i] != streamMd5[i]) { equal = false; break; }
                }
                result.Md5Ok = equal;
                if (!equal)
                    result.Md5Error = "MD5 mismatch: expected " + ToHex(streamMd5) + " got "
                                      + (actual == null ? "null" : ToHex(actual))
                                      + "; frames=" + frames + " decoded=" + decodedFrames
                                      + "/" + totalSamples;
            }

            return result;
        }

        private static void DecodeFrameHeader(BitReader reader, int streamRate, int streamBps,
            int streamChannels, out int blockSize, out int frameBps, out int frameChannels,
            out int channelAssignment)
        {
            reader.AlignToByte();
            uint sync = reader.ReadBits(14);
            if (sync != 0x3FFE) throw new FlacException("bad frame sync");

            reader.ReadBit();                 // reserved
            reader.ReadBit();                 // blocking strategy
            int blockCode = (int)reader.ReadBits(4);
            int rateCode = (int)reader.ReadBits(4);
            channelAssignment = (int)reader.ReadBits(4);
            int sizeCode = (int)reader.ReadBits(3);
            reader.ReadBit();                 // reserved

            ReadUtf8Number(reader);

            if (blockCode == 1) blockSize = 192;
            else if (blockCode >= 2 && blockCode <= 5) blockSize = 576 << (blockCode - 2);
            else if (blockCode == 6) blockSize = (int)reader.ReadBits(8) + 1;
            else if (blockCode == 7) blockSize = (int)reader.ReadBits(16) + 1;
            else if (blockCode >= 8 && blockCode <= 15) blockSize = 256 << (blockCode - 8);
            else throw new FlacException("reserved block size code");

            if (rateCode == 12) reader.SkipBits(8);
            else if (rateCode == 13) reader.SkipBits(16);
            else if (rateCode == 14) reader.SkipBits(16);
            else if (rateCode == 15) throw new FlacException("invalid sample rate code");

            reader.SkipBits(8);               // CRC-8

            if (channelAssignment <= 7) frameChannels = channelAssignment + 1;
            else if (channelAssignment <= 10) frameChannels = 2;
            else throw new FlacException("reserved channel assignment " + channelAssignment);

            if (frameChannels != streamChannels)
                throw new FlacException("frame channel count mismatch");

            if (sizeCode == 0) frameBps = streamBps;
            else if (sizeCode == 1) frameBps = 8;
            else if (sizeCode == 2) frameBps = 12;
            else if (sizeCode == 4) frameBps = 16;
            else if (sizeCode == 5) frameBps = 20;
            else if (sizeCode == 6) frameBps = 24;
            else if (sizeCode == 7) frameBps = 32;
            else throw new FlacException("reserved sample size code");

            if (blockSize <= 0) throw new FlacException("bad block size");
        }

        private static void DecodeSubframe(BitReader reader, int blockSize, int bps,
            int[] samples, DecodeScratch scratch)
        {
            if (reader.ReadBit() != 0) throw new FlacException("subframe padding bit");

            int type = (int)reader.ReadBits(6);
            bool wastedFlag = reader.ReadBit() != 0;
            int wasted = 0;
            if (wastedFlag)
            {
                wasted = reader.ReadUnary() + 1;
                bps -= wasted;
                if (bps <= 0) throw new FlacException("bad wasted bits");
            }

            if (type == 0)
            {
                int value = reader.ReadSigned(bps);
                for (int i = 0; i < blockSize; i++) samples[i] = value;
            }
            else if (type == 1)
            {
                for (int i = 0; i < blockSize; i++) samples[i] = reader.ReadSigned(bps);
            }
            else if (type >= 8 && type <= 12)
            {
                DecodeFixed(reader, samples, blockSize, bps, type - 8, scratch);
            }
            else if (type >= 32)
            {
                int order = (type & 31) + 1;
                if (order > MaxLpcOrder) throw new FlacException("LPC order " + order);
                DecodeLpc(reader, samples, blockSize, bps, order, scratch);
            }
            else
            {
                throw new FlacException("reserved subframe type " + type);
            }

            if (wasted > 0)
                for (int i = 0; i < blockSize; i++) samples[i] <<= wasted;
        }

        private static void DecodeFixed(BitReader reader, int[] samples, int blockSize, int bps,
            int order, DecodeScratch scratch)
        {
            for (int i = 0; i < order; i++) samples[i] = reader.ReadSigned(bps);
            scratch.EnsureResidual(blockSize - order);
            int[] residual = scratch.Residual;
            DecodeResidual(reader, blockSize, order, residual);

            for (int i = order; i < blockSize; i++)
            {
                long prediction;
                switch (order)
                {
                    case 0: prediction = 0; break;
                    case 1: prediction = samples[i - 1]; break;
                    case 2: prediction = 2L * samples[i - 1] - samples[i - 2]; break;
                    case 3: prediction = 3L * samples[i - 1] - 3L * samples[i - 2] + samples[i - 3]; break;
                    default: prediction = 4L * samples[i - 1] - 6L * samples[i - 2]
                                          + 4L * samples[i - 3] - samples[i - 4]; break;
                }
                samples[i] = (int)(residual[i - order] + prediction);
            }
        }

        private static void DecodeLpc(BitReader reader, int[] samples, int blockSize, int bps,
            int order, DecodeScratch scratch)
        {
            // FLAC LPC 子帧的顺序是：warm-up samples -> precision -> shift -> coefficients -> residual。
            // 先读 precision 会把第一个 warm-up 样本当成 precision/shift，整个子帧从此错位。
            for (int i = 0; i < order; i++) samples[i] = reader.ReadSigned(bps);

            int precision = (int)reader.ReadBits(4) + 1;
            if (precision == 16) throw new FlacException("invalid LPC precision");
            int shift = reader.ReadSigned(5);

            int[] coefficients = scratch.Coefficients;
            for (int i = 0; i < order; i++) coefficients[i] = reader.ReadSigned(precision);

            scratch.EnsureResidual(blockSize - order);
            int[] residual = scratch.Residual;
            DecodeResidual(reader, blockSize, order, residual);
            for (int i = order; i < blockSize; i++)
            {
                long sum = 0;
                for (int j = 0; j < order; j++)
                    sum += (long)coefficients[j] * samples[i - 1 - j];

                long prediction = shift >= 0 ? sum >> shift : sum << (-shift);
                samples[i] = (int)(residual[i - order] + prediction);
            }
        }

        private static void DecodeResidual(BitReader reader, int blockSize, int predictorOrder,
            int[] residual)
        {
            int method = (int)reader.ReadBits(2);
            if (method > 1) throw new FlacException("reserved residual method " + method);

            int parameterBits = method == 0 ? 4 : 5;
            int maxParameter = (1 << parameterBits) - 1;
            int partitionOrder = (int)reader.ReadBits(4);
            int partitions = 1 << partitionOrder;
            int partitionSamples = blockSize >> partitionOrder;
            if (partitionSamples << partitionOrder != blockSize)
                throw new FlacException("partition order does not divide block");
            if (residual == null || residual.Length < blockSize - predictorOrder)
                throw new FlacException("residual scratch too small");

            int at = 0;

            for (int partition = 0; partition < partitions; partition++)
            {
                int count = partition == 0 ? partitionSamples - predictorOrder : partitionSamples;
                if (count < 0) throw new FlacException("bad first partition");

                int parameter = (int)reader.ReadBits(parameterBits);
                if (parameter == maxParameter)
                {
                    int rawBits = (int)reader.ReadBits(5);
                    for (int i = 0; i < count; i++)
                        residual[at++] = rawBits == 0 ? 0 : reader.ReadSigned(rawBits);
                }
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        int quotient = reader.ReadUnary();
                        uint remainder = reader.ReadBits(parameter);
                        uint value = ((uint)quotient << parameter) | remainder;
                        residual[at++] = (int)(value >> 1) ^ -(int)(value & 1);
                    }
                }
            }
        }

        private static void DecorateChannels(int[][] channels, int blockSize, int assignment)
        {
            if (assignment == 8)
            {
                for (int i = 0; i < blockSize; i++)
                    channels[1][i] = channels[0][i] - channels[1][i];   // side -> right
            }
            else if (assignment == 9)
            {
                for (int i = 0; i < blockSize; i++)
                    channels[0][i] = channels[1][i] + channels[0][i];   // side + right -> left
            }
            else if (assignment == 10)
            {
                for (int i = 0; i < blockSize; i++)
                {
                    long mid = channels[0][i];
                    long side = channels[1][i];
                    mid = (mid << 1) | (side & 1);
                    channels[0][i] = (int)((mid + side) >> 1);
                    channels[1][i] = (int)((mid - side) >> 1);
                }
            }
        }

        private static void ParseStreamInfo(byte[] data, int offset, int length,
            out int sampleRate, out int channels, out int bitsPerSample,
            out long totalSamples, out byte[] md5)
        {
            sampleRate = 0; channels = 0; bitsPerSample = 0; totalSamples = 0; md5 = null;
            if (length < 34 || offset + 34 > data.Length) return;

            sampleRate = (data[offset + 10] << 12) | (data[offset + 11] << 4)
                         | (data[offset + 12] >> 4);
            channels = ((data[offset + 12] >> 1) & 7) + 1;
            bitsPerSample = (((data[offset + 12] & 1) << 4) | (data[offset + 13] >> 4)) + 1;
            totalSamples = ((long)(data[offset + 13] & 0x0F) << 32)
                           | ((long)data[offset + 14] << 24)
                           | ((long)data[offset + 15] << 16)
                           | ((long)data[offset + 16] << 8)
                           | data[offset + 17];
            md5 = new byte[16];
            Buffer.BlockCopy(data, offset + 18, md5, 0, 16);
        }

        private static void ReadUtf8Number(BitReader reader)
        {
            int first = (int)reader.ReadBits(8);
            if (first < 0x80) return;

            int extra = 0;
            int mask = 0x80;
            while ((first & mask) != 0)
            {
                extra++;
                mask >>= 1;
            }
            extra--;
            for (int i = 0; i < extra; i++) reader.ReadBits(8);
        }

        private static int WriteSample(byte[] buffer, int offset, int sample, int bytesPerSample)
        {
            buffer[offset] = (byte)sample;
            if (bytesPerSample >= 2) buffer[offset + 1] = (byte)(sample >> 8);
            if (bytesPerSample >= 3) buffer[offset + 2] = (byte)(sample >> 16);
            if (bytesPerSample >= 4) buffer[offset + 3] = (byte)(sample >> 24);
            return offset + bytesPerSample;
        }

        private static int SkipId3(byte[] data)
        {
            if (data.Length < 10 || data[0] != 'I' || data[1] != 'D' || data[2] != '3') return 0;
            int size = ((data[6] & 0x7F) << 21) | ((data[7] & 0x7F) << 14)
                       | ((data[8] & 0x7F) << 7) | (data[9] & 0x7F);
            int total = 10 + size;
            return total > 0 && total < data.Length ? total : 0;
        }

        private static bool LooksLikeSync(byte[] data, int at)
        {
            return at + 1 < data.Length && data[at] == 0xFF && (data[at + 1] & 0xFC) == 0xF8;
        }

        private static int FindSync(byte[] data, int from)
        {
            for (int i = Math.Max(0, from); i + 1 < data.Length; i++)
                if (data[i] == 0xFF && (data[i + 1] & 0xFC) == 0xF8) return i;
            return -1;
        }

        private static bool AllZero(byte[] data)
        {
            for (int i = 0; i < data.Length; i++) if (data[i] != 0) return false;
            return true;
        }

        private static string ToHex(byte[] data)
        {
            if (data == null) return "null";
            char[] chars = new char[data.Length * 2];
            const string hex = "0123456789abcdef";
            for (int i = 0; i < data.Length; i++)
            {
                chars[i * 2] = hex[data[i] >> 4];
                chars[i * 2 + 1] = hex[data[i] & 15];
            }
            return new string(chars);
        }

        private static int BigEndian24(byte[] data, int offset)
        {
            if (offset + 3 > data.Length) return -1;
            return (data[offset] << 16) | (data[offset + 1] << 8) | data[offset + 2];
        }

        /// <summary>一次 Decode 调用内复用的 PCM 暂存区：按最大 blockSize 增长，之后不再每帧分配。</summary>
        private sealed class DecodeScratch
        {
            internal int[][] ChannelData = new int[0][];
            internal int[] Residual = new int[0];
            internal readonly int[] Coefficients = new int[MaxLpcOrder];

            internal void EnsureChannels(int channels, int blockSize)
            {
                if (ChannelData.Length < channels)
                {
                    int[][] grown = new int[channels][];
                    Array.Copy(ChannelData, grown, ChannelData.Length);
                    ChannelData = grown;
                }
                for (int ch = 0; ch < channels; ch++)
                {
                    if (ChannelData[ch] == null || ChannelData[ch].Length < blockSize)
                        ChannelData[ch] = new int[blockSize];
                }
            }

            internal void EnsureResidual(int length)
            {
                if (length < 0) throw new FlacException("bad predictor order");
                if (Residual.Length < length) Residual = new int[length];
            }
        }

        private sealed class BitReader
        {
            private readonly byte[] _data;
            private long _bit;

            internal BitReader(byte[] data, long bitOffset)
            {
                _data = data;
                _bit = bitOffset;
            }

            internal long BitsRemaining { get { return (long)_data.Length * 8 - _bit; } }

            internal int BytePosition { get { return (int)(_bit >> 3); } }

            internal void AlignToByte()
            {
                _bit = (_bit + 7) & ~7L;
            }

            internal void SeekByte(int bytePosition)
            {
                _bit = (long)bytePosition * 8;
            }

            internal void SkipBits(int count)
            {
                if (count < 0 || _bit + count > (long)_data.Length * 8)
                    throw new FlacException("bitstream overrun (skip)");
                _bit += count;
            }

            internal int ReadBit()
            {
                if (_bit >= (long)_data.Length * 8) throw new FlacException("bitstream overrun");
                int value = (_data[(int)(_bit >> 3)] >> (7 - (int)(_bit & 7))) & 1;
                _bit++;
                return value;
            }

            internal uint ReadBits(int count)
            {
                if (count < 0 || count > 32) throw new FlacException("bad bit count " + count);
                if (count == 0) return 0;
                if (_bit + count > (long)_data.Length * 8)
                    throw new FlacException("bitstream overrun");

                // MSB-first：一次读 8 字节到 ulong，再用移位取出 count 位；不分配内存。
                int bytePos = (int)(_bit >> 3);
                int shift = (int)(_bit & 7);
                ulong word = 0;
                int avail = _data.Length - bytePos;
                if (avail >= 8)
                {
                    word = ((ulong)_data[bytePos] << 56)
                         | ((ulong)_data[bytePos + 1] << 48)
                         | ((ulong)_data[bytePos + 2] << 40)
                         | ((ulong)_data[bytePos + 3] << 32)
                         | ((ulong)_data[bytePos + 4] << 24)
                         | ((ulong)_data[bytePos + 5] << 16)
                         | ((ulong)_data[bytePos + 6] << 8)
                         | (ulong)_data[bytePos + 7];
                }
                else
                {
                    for (int i = 0; i < avail; i++)
                        word |= (ulong)_data[bytePos + i] << (56 - i * 8);
                }

                _bit += count;
                return (uint)((word << shift) >> (64 - count));
            }

            internal int ReadSigned(int count)
            {
                if (count <= 0) return 0;
                if (count > 32) throw new FlacException("bad signed bit count " + count);
                uint raw = ReadBits(count);
                if (count == 32) return unchecked((int)raw);
                uint sign = 1u << (count - 1);
                return (raw & sign) != 0 ? (int)(raw | ~((1u << count) - 1)) : (int)raw;
            }

            internal int ReadUnary()
            {
                int count = 0;
                while (true)
                {
                    if (ReadBit() != 0) return count;
                    count++;
                    if (count > (1 << 24)) throw new FlacException("unary too long");
                }
            }
        }
    }

    internal sealed class FlacException : Exception
    {
        internal FlacException(string message) : base(message) { }
    }
}