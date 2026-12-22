using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using UnityEngine;

namespace Live.Modules.Misc.Music
{
    /// <summary>
    /// 一次「文件 → AudioClip」请求。两种实现：
    ///   · .flac：后台线程纯 C# 解码成 PCM float[]，主线程分块 AudioClip.Create + SetData；
    ///   · 其它：沿用游戏同款 UnityWebRequestMultimedia + DownloadHandlerAudioClip（主线程 GetContent）。
    ///
    /// 切歌卡顿的关键：旧实现切歌时才 Begin，随后在某一帧调用 GetContent（阻塞解码）。
    /// 现在 SoundPlayer 会在当前曲目播放时提前 Begin 下一首，切歌只做 clip 切换；
    /// FLAC 的 decode 完全在后台线程，AudioClip.Create/SetData 按 4ms 预算分帧。
    /// </summary>
    internal sealed class MusicClipRequest
    {
        private const int UploadChunkFrames = 65536;
        private const int UploadBudgetMilliseconds = 4;

        internal string Path;
        internal bool Done;
        internal AudioClip Clip;
        internal string Error;
        internal string Source;

        internal long DownloadMs;
        internal long DecodeMs;
        internal long CreateMs;
        internal long UploadMs;
        internal long TotalMs;
        internal long PollFrameMs;
        internal long FileBytes;
        internal string StreamInfo;
        internal AudioLoadRequest NativeOwner;
        internal long EstimatedPcmBytes;
        internal long MemoryLimitBytes;
        internal bool MemoryLimited;
        internal long StartFrame;

        private readonly Stopwatch _wall = Stopwatch.StartNew();
        private readonly bool _debug;

        private AudioLoadRequest _native;
        private Thread _thread;
        private volatile bool _flacDone;
        private volatile bool _cancel;
        private FlacAudio _flac;
        private string _flacError;

        private AudioClip _uploadClip;
        private float[] _uploadSamples;
        private float[] _chunkBuffer;
        private int _uploadOffsetFrames;
        private int _uploadTotalFrames;
        private int _uploadChannels;

        private MusicClipRequest(string path, bool debug)
        {
            Path = path;
            _debug = debug;
        }

        internal static MusicClipRequest Begin(string filePath, bool debug,
            long memoryLimitBytes, long residentPcmBytes)
        {
            return Begin(filePath, debug, memoryLimitBytes, residentPcmBytes, 0L);
        }

        /// <summary>startFrame 只对 FLAC 生效：从该帧开始保留 PCM（用于 FLAC 跳转）。</summary>
        internal static MusicClipRequest Begin(string filePath, bool debug,
            long memoryLimitBytes, long residentPcmBytes, long startFrame)
        {
            MusicClipRequest request = new MusicClipRequest(filePath, debug);
            if (IsFlac(filePath))
            {
                request.Source = "flac";
                request.MemoryLimitBytes = memoryLimitBytes;
                request.StartFrame = startFrame > 0 ? startFrame : 0;

                FlacInfo info;
                string probeError;
                if (FlacDecoder.TryProbeFile(filePath, out info, out probeError))
                {
                    if (info.TotalSamples > 0 && request.StartFrame >= info.TotalSamples)
                    {
                        request.Done = true;
                        request.Error = "FLAC seek frame past end: " + request.StartFrame;
                        return request;
                    }

                    long keepSamples = info.TotalSamples > 0
                        ? Math.Max(0L, info.TotalSamples - request.StartFrame)
                        : 0L;
                    request.EstimatedPcmBytes = info.TotalSamples > 0
                        ? keepSamples * info.Channels * 4L
                        : info.EstimatedPcmBytes;
                    if (memoryLimitBytes > 0 && request.EstimatedPcmBytes > 0
                        && request.EstimatedPcmBytes + residentPcmBytes > memoryLimitBytes)
                    {
                        request.Done = true;
                        request.MemoryLimited = true;
                        request.Error = "FLAC PCM estimate " + ToMb(request.EstimatedPcmBytes)
                                         + " MB + resident " + ToMb(residentPcmBytes)
                                         + " MB > limit " + ToMb(memoryLimitBytes) + " MB";
                        return request;
                    }
                }
                else if (debug)
                {
                    MiscLog.Info("SoundPlayer FLAC probe failed: " + (probeError ?? "?") + " · " + filePath);
                }

                request.BeginFlac();
            }
            else
            {
                request.Source = "unity";
                request._native = AudioLoadRequest.Begin(filePath);
            }
            return request;
        }

        private static long ToMb(long bytes)
        {
            return bytes <= 0 ? 0 : bytes / (1024L * 1024L);
        }

        internal static bool IsFlac(string path)
        {
            return !string.IsNullOrEmpty(path)
                && string.Equals(System.IO.Path.GetExtension(path), ".flac", StringComparison.OrdinalIgnoreCase);
        }

        internal void Poll()
        {
            if (Done || _cancel) return;

            Stopwatch frame = Stopwatch.StartNew();
            if (_native != null) PollNative();
            else PollFlac();
            PollFrameMs = frame.ElapsedMilliseconds;

            if (Done)
            {
                TotalMs = _wall.ElapsedMilliseconds;
                if (_debug)
                {
                    MiscLog.Info("SoundPlayer timing: " + TimingText());
                }
            }
        }

        private void PollNative()
        {
            AudioLoadRequest native = _native;
            native.Poll();

            if (!native.Done) return;

            Done = true;
            DecodeMs = native.ContentMs;
            DownloadMs = Math.Max(0, _wall.ElapsedMilliseconds - DecodeMs);
            Clip = native.Clip;
            Error = native.Error;
            StreamInfo = native.StreamStatus;
            if (Clip == null && string.IsNullOrEmpty(Error)) Error = "GetContent returned null";

            _native = null;
            if (native.Streaming && Clip != null)
            {
                NativeOwner = native;
            }
            else
            {
                native.DisposeNow();
            }
        }

        private void PollFlac()
        {
            if (!_flacDone) return;

            if (_flac == null)
            {
                Done = true;
                Error = string.IsNullOrEmpty(_flacError) ? "FLAC decode failed" : _flacError;
                return;
            }

            if (_uploadClip == null)
            {
                if (_flac.Samples == null || _flac.Samples.Length == 0)
                {
                    Done = true;
                    Error = "FLAC decoded to empty PCM";
                    return;
                }
                if (_flac.SampleCountOk == false)
                {
                    Done = true;
                    Error = "FLAC sample count mismatch: decoded " + _flac.FrameCount;
                    return;
                }
                if (_flac.Md5Present && !_flac.Md5Ok)
                {
                    Done = true;
                    Error = "FLAC MD5 mismatch";
                    return;
                }

                _uploadChannels = _flac.Channels;
                _uploadTotalFrames = _flac.Samples.Length / _uploadChannels;
                _uploadSamples = _flac.Samples;
                _uploadOffsetFrames = 0;
                FileBytes = _flac.FileBytes;
                DecodeMs = _flac.DecodeMilliseconds;

                Stopwatch create = Stopwatch.StartNew();
                try
                {
                    _uploadClip = AudioClip.Create("LiveMusic", _uploadTotalFrames,
                        _uploadChannels, _flac.SampleRate, false);
                }
                catch (Exception exception)
                {
                    Done = true;
                    Error = "AudioClip.Create: " + exception.Message;
                    return;
                }
                CreateMs = create.ElapsedMilliseconds;

                if (_uploadClip == null)
                {
                    Done = true;
                    Error = "AudioClip.Create returned null";
                    return;
                }
            }

            Stopwatch upload = Stopwatch.StartNew();
            while (_uploadOffsetFrames < _uploadTotalFrames
                   && upload.ElapsedMilliseconds < UploadBudgetMilliseconds)
            {
                int frames = Math.Min(UploadChunkFrames, _uploadTotalFrames - _uploadOffsetFrames);
                int need = frames * _uploadChannels;
                // 满块复用同一个缓冲；只有最后一块长度不同才重新分配一次。
                if (_chunkBuffer == null || _chunkBuffer.Length != need)
                    _chunkBuffer = new float[need];
                Array.Copy(_uploadSamples, _uploadOffsetFrames * _uploadChannels, _chunkBuffer, 0, need);
                try
                {
                    if (!_uploadClip.SetData(_chunkBuffer, _uploadOffsetFrames))
                    {
                        Done = true;
                        Error = "AudioClip.SetData returned false at frame " + _uploadOffsetFrames;
                        Destroy(_uploadClip);
                        _uploadClip = null;
                        return;
                    }
                }
                catch (Exception exception)
                {
                    Done = true;
                    Error = "AudioClip.SetData: " + exception.Message;
                    Destroy(_uploadClip);
                    _uploadClip = null;
                    return;
                }
                _uploadOffsetFrames += frames;
            }
            UploadMs += upload.ElapsedMilliseconds;

            if (_uploadOffsetFrames >= _uploadTotalFrames)
            {
                Clip = _uploadClip;
                _uploadClip = null;
                _uploadSamples = null;
                _chunkBuffer = null;
                _flac.Samples = null;
                Done = true;
            }
        }

        private void BeginFlac()
        {
            try
            {
                _thread = new Thread(RunFlac);
                _thread.IsBackground = true;
                _thread.Name = "LiveMusicFlac";
                _thread.Start();
            }
            catch (Exception exception)
            {
                Done = true;
                Error = "FLAC thread: " + exception.Message;
            }
        }

        private void RunFlac()
        {
            try
            {
                _flac = FlacDecoder.DecodeFile(Path, true, true, () => _cancel, StartFrame);
            }
            catch (Exception exception)
            {
                _flacError = exception.Message;
            }
            finally
            {
                _flacDone = true;
            }
        }

        internal void Cancel()
        {
            if (Done && Clip == null && NativeOwner == null) return;

            _cancel = true;
            if (_native != null) _native.Cancel();

            if (_uploadClip != null)
            {
                Destroy(_uploadClip);
                _uploadClip = null;
            }

            if (Clip != null)
            {
                Destroy(Clip);
                Clip = null;
            }

            if (NativeOwner != null)
            {
                NativeOwner.DisposeNow();
                NativeOwner = null;
            }

            _uploadSamples = null;
            _chunkBuffer = null;
            Done = true;
        }

        private static void Destroy(AudioClip clip)
        {
            if (clip == null) return;
            try
            {
                UnityEngine.Object.Destroy(clip);
            }
            catch (Exception)
            {
                // 已经销毁/不是 Unity 对象：无需补救。
            }
        }

        internal string TimingText()
        {
            return "source=" + Source + " wall=" + TotalMs + "ms download=" + DownloadMs
                + "ms decode=" + DecodeMs + "ms create=" + CreateMs + "ms upload=" + UploadMs
                + "ms bytes=" + FileBytes + " stream=" + (StreamInfo ?? "n/a")
                + " pollFrame=" + PollFrameMs + "ms pcmEst=" + ToMb(EstimatedPcmBytes)
                + "MB startFrame=" + StartFrame + " path=" + Path;
        }
    }
}
