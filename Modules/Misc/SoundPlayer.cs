using System;
using System.Collections.Generic;
using System.Diagnostics;
using Live.Core;
using Live.GUI;
using Live.Modules.Misc.Music;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 音响：本地音乐播放器 + 歌词。
    ///
    /// 结构（需求指定的拆分）：
    ///   · MusicLibrary —— 递归扫描 %USERPROFILE%\Music\LiveMusic（设置里可改），收 .wav/.ogg/.mp3/.flac；
    ///   · Lyrics       —— 解析同名 .lrc / .zh.lrc / .en.lrc / .json 双字段或音频内嵌标签，按 L.Language 选；
    ///   · MusicWindow  —— HUD 播放器窗口（拖拽 + 位置记忆 + HudLayer.WantsInput 输入闩）；
    ///   · SpeechChannel—— 把当前歌词逐句送进游戏自己的说话/字幕通道（Body.talker.Talk）。
    ///
    /// 播放：自建常驻 GameObject + AudioSource。wav/ogg/mp3 走游戏同款
    /// UnityWebRequestMultimedia.GetAudioClip（反射，见 AudioLoader.cs）；FLAC 由纯 C# FlacDecoder
    /// 后台线程解码，主线程 AudioClip.Create + 分块 SetData。当前曲目播放时会提前预载下一首。
    /// 歌词：每句只在「当前行号变化」时送一次，暂停/停止时调 Talker.Skip() 收声；
    /// 「让角色说歌词」关掉时只画 HUD 字幕，不调用 Talker.Talk（没有嘴型/说话音效）。
    /// 说话通道不可用（无角色/昏迷/脑损伤）时由本类 OnGui 画 HUD 字幕条兜底，窗口里明确标注原因。
    /// </summary>
    public sealed class SoundPlayer : ModuleBase
    {
        /// <summary>音频解码失败时最多提示几次，避免「自动下一首」把日志/Toast 刷爆。</summary>
        private const int MaxLoadFailureToasts = 3;

        private readonly TextSetting _folder;
        private readonly SliderSetting _volume;
        private readonly BoolSetting _loop;
        private readonly BoolSetting _speak;
        private readonly BoolSetting _debug;
        private readonly BoolSetting _flacGate;
        private readonly SliderSetting _flacMemory;
        private readonly HashSet<string> _flacSkipNotified = new HashSet<string>();

        private readonly MusicLibrary _library = new MusicLibrary();
        private readonly SpeechChannel _speech = new SpeechChannel();

        private MusicWindow _window;
        private GameObject _host;
        private AudioSource _source;
        private AudioClip _clip;
        private AudioLoadRequest _clipOwner;
        private MusicClipRequest _request;
        private MusicClipRequest _preload;
        private AudioClip _preloadClip;
        private AudioLoadRequest _preloadOwner;
        private long _preloadPcmEstimate;
        private long _currentPcmEstimate;
        private int _preloadIndex = -1;
        private string _preloadAttemptedPath;
        private Stopwatch _switchTimer;

        private int _index = -1;
        private string _currentPath;
        private bool _started;
        private bool _paused;
        private int _playFrame = -1;
        private int _lastResumeFrame = -1000;
        private float _lastPosition;
        private float _duration;

        private LyricSheet _sheet = new LyricSheet();
        private int _lineIndex = -1;

        private string _error;
        private int _loadFailureToasts;

        public SoundPlayer()
        {
            _folder = Add(new TextSetting("folder", L.K("music_folder"), MusicLibrary.DefaultFolder));
            _volume = Add(new SliderSetting("volume", L.K("music_volume"), 0.8, 0, 1, 2));
            _loop = Add(new BoolSetting("loop", L.K("music_loop"), false));
            _speak = Add(new BoolSetting("speak", L.K("music_speak"), true));
            _debug = Add(new BoolSetting("debug_timing", L.K("music_debug_timing"), false));
            _flacGate = Add(new BoolSetting("flac_memory_gate", L.K("music_flac_gate"), true));
            _flacMemory = Add(new SliderSetting("flac_memory_mb", L.K("music_flac_memory"),
                300, 100, 1000, 0, " MB"));
            _flacMemory.DependsOn(_flacGate);
            Add(new ActionSetting("open", OpenWindowText, ToggleWindow));

            _folder.Changed += OnFolderChanged;
            _volume.Changed += OnVolumeChanged;
            _loop.Changed += OnLoopChanged;
            _speak.Changed += OnSpeakChanged;
        }

        public override string Name
        {
            get { return "SoundPlayer"; }
        }

        public override string DisplayName
        {
            get { return L.K("soundplayer"); }
        }

        public override string Description
        {
            get { return L.K("tooltip_soundplayer"); }
        }

        public override ModuleCategory Category
        {
            get { return ModuleCategory.Misc; }
        }

        // ───────────────────────────── 生命周期 ─────────────────────────────

        public override void OnEnable()
        {
            EnsureHost();
            Rescan();
        }

        public override void OnDisable()
        {
            CloseWindow();
            StopPlayback();
            DestroyHost();
        }

        public override void OnUpdate()
        {
            TickLoad();
            if (_request != null) return;
            if (!_started || _paused) return;
            if (_source == null || _source.clip == null) return;

            // 是否播完只看「播放位置到没到结尾」。旧实现用 !isPlaying 判定：切到别的应用时
            // Unity/声卡会把 AudioSource 置为暂停（isPlaying=false，但 time 停在中间），
            // 回来第一帧就被误判成播完而切下一首。
            if (Time.frameCount > _playFrame + 1 && PlaybackReachedEnd())
            {
                PlayNextAuto();
                return;
            }

            // 失焦/设备暂停：位置没到结尾就不许切歌，只尝试恢复播放。
            if (!_source.isPlaying && Time.frameCount > _playFrame + 2
                && Time.frameCount - _lastResumeFrame > 30)
            {
                _lastResumeFrame = Time.frameCount;

                // 少数声卡/Unity 组合会在失焦时把 AudioSource 的 time 归零；
                // 有上一帧位置就恢复它，别让「回来继续播」变成「从头播」。
                AudioClip clip = _source.clip;
                if (_source.time <= 0.01f && _lastPosition > 1f && clip != null
                    && _lastPosition < clip.length - 0.5f)
                    _source.time = _lastPosition;

                if (_source.time <= 0.01f) _source.Play();
                else _source.UnPause();
            }
            else if (_source.isPlaying)
            {
                _lastPosition = _source.time;
            }

            UpdateLyrics();
        }

        /// <summary>播放位置到结尾才算播完；timeSamples/samples 比 isPlaying 可靠（失焦不会再误切）。</summary>
        private bool PlaybackReachedEnd()
        {
            try
            {
                AudioClip clip = _source == null ? null : _source.clip;
                if (clip == null || clip.length <= 0.05f) return false;

                int samples = clip.samples;
                if (samples > 0 && _source.timeSamples >= samples - 1) return true;

                return _source.time >= clip.length - 0.05f;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>说话通道不可用时的自绘 HUD 字幕条。只在真的降级时画，且窗口里同步标注原因。</summary>
        public override void OnGui()
        {
            if (!_started || _paused || !_speech.UsingFallback) return;

            string text = _sheet.TextAt(_lineIndex);
            if (string.IsNullOrEmpty(text)) return;

            float scale = Mathf.Max(0.5f, Theme.Scale);
            float width = Mathf.Min(Screen.width - 40f * scale, 760f * scale);
            float height = Mathf.Max(Theme.RowHeight * 1.5f, Theme.LineHeight + Theme.Padding * 6f);
            float x = (Screen.width - width) * 0.5f;
            float y = Mathf.Max(0f, Screen.height - Theme.FooterReserve - height - 10f * scale);
            Rect bar = new Rect(x, y, width, height);

            Draw.Fill(bar, Theme.WithAlpha(Color.black, 0.58f));
            Draw.Border(bar, Theme.WithAlpha(Theme.Accent, 0.6f), Theme.OutlineWidth);
            Draw.Text(new Rect(bar.x + Theme.Padding * 2f, bar.y,
                    Mathf.Max(0f, bar.width - Theme.Padding * 4f), bar.height),
                text, GuiStyles.Center, Theme.Text);
        }

        // ───────────────────────────── 窗口给的状态 ─────────────────────────────

        internal MusicLibrary Library
        {
            get { return _library; }
        }

        internal int CurrentIndex
        {
            get { return _index; }
        }

        internal bool IsStarted
        {
            get { return _started; }
        }

        internal bool IsPaused
        {
            get { return _paused; }
        }

        internal bool IsLoading
        {
            get { return _request != null; }
        }

        internal float Duration
        {
            get { return _duration; }
        }

        internal float Position
        {
            get { return _started && _source != null && _source.clip != null ? _source.time : 0f; }
        }

        internal bool LoopEnabled
        {
            get { return _loop.Value; }
        }

        internal float VolumeValue
        {
            get { return _volume.ValueF; }
        }

        internal LyricSheet Sheet
        {
            get { return _sheet; }
        }

        internal int LineIndex
        {
            get { return _lineIndex; }
        }

        internal SpeechChannel Speech
        {
            get { return _speech; }
        }

        internal string ErrorText
        {
            get { return _error; }
        }

        internal string FolderPath
        {
            get { return string.IsNullOrEmpty(_library.Folder) ? MusicLibrary.NormalizeFolder(_folder.Value) : _library.Folder; }
        }

        internal bool FolderExists
        {
            get { return _library.FolderExists; }
        }

        internal string ScanError
        {
            get { return _library.ScanError; }
        }

        private long MemoryLimitBytes
        {
            get
            {
                return _flacGate.Value ? (long)(_flacMemory.Value * 1024.0 * 1024.0) : 0L;
            }
        }

        internal string TrackTitle
        {
            get
            {
                if (_index < 0 || _index >= _library.Tracks.Count) return null;
                return _library.Tracks[_index].Title;
            }
        }

        // ───────────────────────────── 窗口调用 ─────────────────────────────

        internal void PlayTrack(int index)
        {
            PlayIndex(index);
        }

        internal void TogglePlayPause()
        {
            if (_request != null) return;   // 正在解码：按了也不排队，避免连点起多个请求

            if (!_started)
            {
                if (_library.Tracks.Count == 0) Rescan();
                if (_library.Tracks.Count == 0) return;
                int index = _index >= 0 && _index < _library.Tracks.Count ? _index : 0;
                PlayIndex(index);
                return;
            }

            if (_source == null) return;

            if (_paused)
            {
                _source.UnPause();
                _paused = false;
                _lineIndex = -1;      // 恢复播放时把当前这句重新送一次
                UpdateLyrics();
            }
            else
            {
                _source.Pause();
                _paused = true;
                _speech.Silence();
            }
        }

        internal void PlayNext()
        {
            if (_library.Tracks.Count == 0) return;
            int next = _index + 1;
            if (next < 0 || next >= _library.Tracks.Count) next = 0;
            PlayIndex(next);
        }

        internal void PlayPrevious()
        {
            if (_library.Tracks.Count == 0) return;
            int previous = _index - 1;
            if (previous < 0) previous = _library.Tracks.Count - 1;
            PlayIndex(previous);
        }

        internal void SetVolume(float value)
        {
            _volume.Value = Mathf.Clamp01(value);
        }

        internal void ToggleLoop()
        {
            _loop.Value = !_loop.Value;
        }

        internal void Rescan()
        {
            CancelPreload();
            _flacSkipNotified.Clear();
            string playing = _currentPath;
            _library.Scan(_folder.Value);

            if (_started || _request != null)
            {
                int again = _library.IndexOf(playing);
                if (again < 0)
                {
                    StopPlayback();
                    _currentPath = null;
                    _index = -1;
                }
                else
                {
                    _index = again;
                }
            }
            else if (_index >= _library.Tracks.Count)
            {
                _index = -1;
            }

            if (_started) StartPreloadNext();
        }

        internal void CloseWindow()
        {
            if (_window != null) _window.Close();
        }

        // ───────────────────────────── 设置项回调 ─────────────────────────────

        private string OpenWindowText()
        {
            return _window != null && _window.IsOpen ? L.K("music_close_window") : L.K("music_open_window");
        }

        private void ToggleWindow()
        {
            if (!Enabled)
            {
                Notifications.Show(L.K("music_enable_first"), false);
                return;
            }

            if (_window == null) _window = new MusicWindow(this);
            if (_window.IsOpen) _window.Close();
            else _window.Open();
        }

        private void OnFolderChanged()
        {
            if (!Enabled) return;
            StopPlayback();
            _currentPath = null;
            _index = -1;
            Rescan();
        }

        private void OnVolumeChanged()
        {
            if (_source != null) _source.volume = _volume.ValueF;
        }

        private void OnLoopChanged()
        {
            if (_source != null) _source.loop = _loop.Value;
        }

        private void OnSpeakChanged()
        {
            _speech.Silence();
            _lineIndex = -1;
            if (_started && !_paused) UpdateLyrics();
        }

        // ───────────────────────────── 播放 ─────────────────────────────

        private void EnsureHost()
        {
            if (_host != null) return;

            try
            {
                _host = new GameObject("LiveMusicPlayer");
                _host.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(_host);

                _source = _host.AddComponent<AudioSource>();
                _source.playOnAwake = false;
                _source.spatialBlend = 0f;   // 2D：不随距离衰减
                _source.ignoreListenerPause = true;   // 暂停菜单 AudioListener.pause 不该切掉音乐
                _source.volume = _volume.ValueF;
                _source.loop = _loop.Value;
            }
            catch (Exception exception)
            {
                // OnEnable 由 ModuleBase.SetEnabled 直接调用（没有 try）：这里绝不能把异常抛出去。
                MiscLog.Once("SoundPlayer.EnsureHost", exception);
                if (_host != null)
                {
                    UnityEngine.Object.Destroy(_host);
                    _host = null;
                }
                _source = null;
            }
        }

        private void DestroyHost()
        {
            if (_host != null)
            {
                UnityEngine.Object.Destroy(_host);
                _host = null;
            }
            _source = null;
        }

        private void PlayIndex(int index)
        {
            if (index < 0 || index >= _library.Tracks.Count) return;

            _switchTimer = Stopwatch.StartNew();

            // 预载的下一首正好是它：clip 直接接管；还在上传/下载就把请求转成当前请求，
            // 不取消、不重新下载，切歌只花一次 clip 赋值。
            AudioClip carriedClip = null;
            AudioLoadRequest carriedOwner = null;
            long carriedEstimate = 0;
            MusicClipRequest carriedRequest = null;
            if (_preloadIndex == index)
            {
                if (_preloadClip != null)
                {
                    carriedClip = _preloadClip;
                    carriedOwner = _preloadOwner;
                    carriedEstimate = _preloadPcmEstimate;
                    _preloadClip = null;
                    _preloadOwner = null;
                    _preloadPcmEstimate = 0;
                }
                else if (_preload != null)
                {
                    carriedRequest = _preload;
                    _preload = null;
                }
            }

            StopCurrent();
            CancelPreload();

            MusicTrack track = _library.Tracks[index];
            _index = index;
            _currentPath = track.Path;
            _error = null;
            _sheet = Lyrics.Load(track.Path, L.Language == L.Lang.Chinese);

            if (carriedClip != null)
            {
                StartClip(carriedClip, carriedOwner, carriedEstimate);
                LogSwitch("preload", null);
                StartPreloadNext();
            }
            else if (carriedRequest != null)
            {
                _request = carriedRequest;
                _currentPcmEstimate = carriedRequest.EstimatedPcmBytes;
                StartPreloadNext();   // 当前还在解码/上传时就开始预载下一首，别等它开播
            }
            else
            {
                _request = MusicClipRequest.Begin(track.Path, _debug.Value,
                    MemoryLimitBytes, 0);
                _currentPcmEstimate = _request.EstimatedPcmBytes;
                StartPreloadNext();
            }
        }

        private void TickLoad()
        {
            if (_request != null)
            {
                _request.Poll();
                if (_request.Done)
                {
                    MusicClipRequest done = _request;
                    _request = null;

                    if (done.Clip == null)
                    {
                        if (done.MemoryLimited) SkipFlac(done);
                        else FailLoad(done.Error);
                        CancelPreload();
                    }
                    else
                    {
                        AudioLoadRequest owner = done.NativeOwner;
                        done.NativeOwner = null;
                        StartClip(done.Clip, owner, done.EstimatedPcmBytes);
                        done.Clip = null;
                        LogSwitch(done.Source, done);
                        StartPreloadNext();
                    }
                }
            }

            TickPreload();
        }

        private void SkipFlac(MusicClipRequest done)
        {
            long mb = done.EstimatedPcmBytes / (1024L * 1024L);
            long limitMb = MemoryLimitBytes / (1024L * 1024L);
            _error = L.K("music_flac_too_large") + " · " + mb + " / " + limitMb + " MB";

            if (_flacSkipNotified.Add(done.Path))
            {
                Notifications.Show(_error, false);
                MiscLog.Info("SoundPlayer FLAC skipped: " + done.Error + " · " + done.Path);
            }

            _started = false;
            _paused = false;
            _lineIndex = -1;
            _lastPosition = 0f;
            _duration = 0f;
            _currentPcmEstimate = 0;
        }

        private void FailLoad(string reason)
        {
            _error = L.K("music_load_failed");
            MiscLog.Info("SoundPlayer: 解码失败 " + (reason ?? "?") +
                         (_currentPath == null ? "" : " · " + _currentPath));

            if (_loadFailureToasts < MaxLoadFailureToasts)
            {
                _loadFailureToasts++;
                Notifications.Show(L.K("music_load_failed"), false);
            }
            _started = false;
            _paused = false;
            _lineIndex = -1;
            _lastPosition = 0f;
        }

        private void StartClip(AudioClip clip, AudioLoadRequest owner, long pcmEstimate)
        {
            _clip = clip;
            _clipOwner = owner;
            _currentPcmEstimate = pcmEstimate;
            if (_source == null)
            {
                ReleaseClip();
                return;
            }

            _source.clip = _clip;
            _source.loop = _loop.Value;
            _source.volume = _volume.ValueF;
            _source.time = 0f;
            _source.Play();

            _started = true;
            _paused = false;
            _playFrame = Time.frameCount;
            _lastPosition = 0f;
            _duration = _clip.length;
            _lineIndex = -1;
            UpdateLyrics();
        }

        private void TickPreload()
        {
            if (_preload == null) return;

            _preload.Poll();
            if (!_preload.Done) return;

            MusicClipRequest done = _preload;
            _preload = null;
            if (done.Clip != null)
            {
                _preloadClip = done.Clip;
                _preloadOwner = done.NativeOwner;
                _preloadPcmEstimate = done.EstimatedPcmBytes;
                done.NativeOwner = null;
                done.Clip = null;
                if (_debug.Value)
                    MiscLog.Info("SoundPlayer preload ready: index=" + _preloadIndex
                                 + " pollFrame=" + done.PollFrameMs + "ms");
            }
            else
            {
                    _preloadIndex = -1;
                if (_debug.Value)
                    MiscLog.Info("SoundPlayer preload failed: " + (done.Error ?? "?"));
            }
        }

        private void StartPreloadNext()
        {
            bool active = _started || _request != null;
            if (!active || _library.Tracks.Count < 2 || _index < 0) return;
            if (_request != null && _request.MemoryLimited) return;

            int next = _index + 1;
            if (next >= _library.Tracks.Count) next = 0;
            if (next == _index) return;

            string path = _library.Tracks[next].Path;
            if (_preloadIndex == next && (_preload != null || _preloadClip != null)) return;
            if (_preloadAttemptedPath == path) return;   // 失败过就不在同一首上反复重试

            CancelPreload();
            _preloadIndex = next;
            _preloadAttemptedPath = path;
            _preload = MusicClipRequest.Begin(path, _debug.Value, MemoryLimitBytes, _currentPcmEstimate);
            if (_debug.Value)
                MiscLog.Info("SoundPlayer preload start: index=" + next + " · " + path);
        }

        private void CancelPreload()
        {
            if (_preload != null)
            {
                _preload.Cancel();
                _preload = null;
            }
            if (_preloadClip != null)
            {
                UnityEngine.Object.Destroy(_preloadClip);
                _preloadClip = null;
            }
            if (_preloadOwner != null)
            {
                _preloadOwner.DisposeNow();
                _preloadOwner = null;
            }
            _preloadPcmEstimate = 0;
            _preloadIndex = -1;
            _preloadAttemptedPath = null;
        }

        private void LogSwitch(string source, MusicClipRequest request)
        {
            if (!_debug.Value) return;
            long total = _switchTimer == null ? 0 : _switchTimer.ElapsedMilliseconds;
            string detail = request == null ? "" : " " + request.TimingText();
            MiscLog.Info("SoundPlayer switch: source=" + source + " total=" + total + "ms" + detail);
        }

        private void PlayNextAuto()
        {
            if (_library.Tracks.Count == 0) return;
            int next = _index + 1;
            if (next < 0 || next >= _library.Tracks.Count) next = 0;   // 播完一轮回到第一首；单曲循环由 AudioSource.loop 负责
            PlayIndex(next);
        }

        private void StopCurrent()
        {
            _speech.Silence();

            if (_request != null)
            {
                _request.Cancel();
                _request = null;
            }

            if (_source != null)
            {
                _source.Stop();
                _source.clip = null;
            }

            ReleaseClip();

            _started = false;
            _paused = false;
            _lineIndex = -1;
            _lastPosition = 0f;
            _duration = 0f;
            _currentPcmEstimate = 0;
        }

        private void StopPlayback()
        {
            StopCurrent();
            CancelPreload();
        }

        private void ReleaseClip()
        {
            if (_clip != null)
            {
                UnityEngine.Object.Destroy(_clip);
                _clip = null;
            }
            if (_clipOwner != null)
            {
                _clipOwner.DisposeNow();
                _clipOwner = null;
            }
        }

        private void UpdateLyrics()
        {
            if (!_sheet.HasText || _source == null || _source.clip == null) return;

            int line = _sheet.IndexAt(_source.time);
            if (line == _lineIndex) return;

            _lineIndex = line;
            string text = _sheet.TextAt(line);
            if (string.IsNullOrEmpty(text)) return;

            _speech.Speak(text, _speak.Value);
        }
    }
}