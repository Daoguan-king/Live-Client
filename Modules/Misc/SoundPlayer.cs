using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using BepInEx.Configuration;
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
    public sealed class SoundPlayer : ModuleBase, IConfigMigration
    {
        /// <summary>音频解码失败时最多提示几次，避免「自动下一首」把日志/Toast 刷爆。</summary>
        private const int MaxLoadFailureToasts = 3;
        private const int MaxAutoSkipChain = 10;

        private readonly TextSetting _folder;
        private readonly SliderSetting _volume;
        private readonly BoolSetting _loop;
        private readonly BoolSetting _shuffle;
        private readonly BoolSetting _speak;
        private readonly SliderSetting _gameBgm;
        private readonly BoolSetting _debug;
        private readonly BoolSetting _flacGate;
        private readonly SliderSetting _flacMemory;
        private readonly KeybindSetting _windowKey;
        private readonly HashSet<string> _flacSkipNotified = new HashSet<string>();

        private readonly MusicLibrary _library = new MusicLibrary();
        private readonly SpeechChannel _speech = new SpeechChannel();
        private readonly GameBgmDucker _bgmDuck = new GameBgmDucker();
        private readonly List<int> _shuffleOrder = new List<int>();
        private readonly System.Random _random = new System.Random();

        private MusicWindow _window;
        private GameObject _host;
        private AudioSource _source;
        private BgmDuckLateUpdate _bgmDuckHost;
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
        private float _clipOffset;
        private int _shufflePos = -1;
        private bool _seekInProgress;
        private bool _seekPaused;
        private float _seekTargetSeconds;
        private bool _seekBlocked;
        private int _seekVerifyFrame = -1;
        private float _seekVerifyTarget;
        private bool _seekVerifyPaused;

        private LyricSheet _sheet = new LyricSheet();
        private int _lineIndex = -1;

        private string _error;
        private int _loadFailureToasts;
        private int _skipChain;
        private bool _windowKeyConflictLogged;

        public SoundPlayer()
        {
            _folder = Add(new TextSetting("folder", L.K("music_folder"), MusicLibrary.DefaultFolder));
            // 1.4.0：音量设置项统一为百分数（0–100，默认 80%，整数），与 game_bgm_volume 一致。
            // 内部接口 VolumeValue/SetVolume 仍是 0..1，MusicWindow 与 AudioSource 无需感知单位。
            _volume = Add(new SliderSetting("volume", L.K("music_volume"), 80, 0, 100, 0, "%"));
            _loop = Add(new BoolSetting("loop", L.K("music_loop"), false));
            _shuffle = Add(new BoolSetting("shuffle", L.K("music_shuffle"), false));
            _speak = Add(new BoolSetting("speak", L.K("music_speak"), true));
            _gameBgm = Add(new SliderSetting("game_bgm_volume", L.K("music_game_bgm_volume"),
                100, 0, 100, 0, "%"));
            _debug = Add(new BoolSetting("debug_timing", L.K("music_debug_timing"), false));
            _flacGate = Add(new BoolSetting("flac_memory_gate", L.K("music_flac_gate"), true));
            _flacMemory = Add(new SliderSetting("flac_memory_mb", L.K("music_flac_memory"),
                300, 100, 1000, 0, " MB"));
            _flacMemory.DependsOn(_flacGate);
            _windowKey = Add(new KeybindSetting("window_key", L.K("music_window_key"), KeyCode.None));
            Add(new ActionSetting("open", OpenWindowText, ToggleWindow));

            _folder.Changed += OnFolderChanged;
            _volume.Changed += OnVolumeChanged;
            _loop.Changed += OnLoopChanged;
            _shuffle.Changed += OnShuffleChanged;
            _speak.Changed += OnSpeakChanged;
            _gameBgm.Changed += OnGameBgmChanged;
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

        /// <summary>
        /// 配置 schema 3：音量设置项从 0..1 小数改成 0..100 百分数（默认 80%）。
        /// 由 ConfigMigrations.MigrateSchemaValues 在模块配置 Restore 之后调用；
        /// 只处理 schema &lt; 3 的旧配置（fromSchema ≥ 3 不再迁移，避免把新版的 1% 当成旧版 100%）。
        /// 段名同 ConfigStore："Module." + EscapeKey(Name) = "Module.SoundPlayer"。
        /// 旧文件里 volume 是 0..1 小数（如 0.8）：≤ 1.0 视为旧单位 → ×100；&gt; 1 视为已是百分数不动。
        /// 通过 _volume.Value 赋值触发 Changed → ConfigStore 去抖落盘（与 Ninja 迁移同一路径）。
        /// </summary>
        public void MigrateConfig(ConfigFile config, int fromSchema)
        {
            if (fromSchema >= 3 || config == null) return;
            string section = ConfigMigrations.SectionNameOf(this);
            string raw = config.Bind<string>(section, "volume", "").Value;
            if (string.IsNullOrEmpty(raw)) return;
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return;
            if (value < 0.0 || value > 1.0) return;   // 已是百分数（或坏值）：不动

            double percent = Math.Round(value * 100.0);
            if (Math.Abs(_volume.Value - percent) > 1e-9) _volume.Value = percent;
            LivePlugin.Log?.LogInfo("[Config] SoundPlayer 音量迁移：旧小数 " +
                                    value.ToString("R", CultureInfo.InvariantCulture) + " → " +
                                    percent.ToString("R", CultureInfo.InvariantCulture) + "%");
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
            _bgmDuck.Restore();
            DestroyHost();
        }

        public override void OnUpdate()
        {
            TickWindowHotkey();
            TickLoad();
            if (_request != null) return;
            TickSeekVerify();
            if (!_started || _paused) return;
            if (_source == null || _source.clip == null) return;

            // 是否播完只看「播放位置到没到结尾」。旧实现用 !isPlaying 判定：切到别的应用时
            // Unity/声卡会把 AudioSource 置为暂停（isPlaying=false，但 time 停在中间），
            // 回来第一帧就被误判成播完而切下一首。
            // source.loop 为 true 时循环由 AudioSource 自己处理；只有 FLAC 跳转后的尾段
            // （_clipOffset > 0）才需要在这里把循环拉回整首开头。
            if (!_source.loop && Time.frameCount > _playFrame + 1 && PlaybackReachedEnd())
            {
                if (_loop.Value && _clipOffset > 0.001f)
                {
                    SeekTo(0f);
                    return;
                }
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
            get
            {
                if (!_started || _source == null || _source.clip == null)
                    return _seekInProgress ? _seekTargetSeconds : 0f;
                float position = _clipOffset + _source.time;
                return _duration > 0f ? Mathf.Clamp(position, 0f, _duration) : position;
            }
        }

        internal bool SeekAvailable
        {
            get
            {
                return _started && _request == null && _source != null && _clip != null
                    && _duration > 0.05f && !_seekBlocked;
            }
        }

        internal bool SeekBlocked
        {
            get { return _seekBlocked; }
        }

        internal bool LoopEnabled
        {
            get { return _loop.Value; }
        }

        internal bool ShuffleEnabled
        {
            get { return _shuffle.Value; }
        }

        /// <summary>音量（0..1）：设置项以百分数保存，这里换算给窗口与 AudioSource。</summary>
        internal float VolumeValue
        {
            get { return _volume.ValueF / 100f; }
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
            _skipChain = 0;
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
                _skipChain = 0;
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
                ApplyBgmDucking();
            }
            else
            {
                _source.Pause();
                _paused = true;
                _speech.Silence();
                _bgmDuck.Restore();
            }
        }

        internal void PlayNext()
        {
            if (_library.Tracks.Count == 0) return;
            _skipChain = 0;
            int next;
            if (_shuffle.Value)
            {
                next = StepShuffle(1);
            }
            else
            {
                next = _index + 1;
                if (next < 0 || next >= _library.Tracks.Count) next = 0;
            }
            if (next >= 0) PlayIndex(next);
        }

        internal void PlayPrevious()
        {
            if (_library.Tracks.Count == 0) return;
            _skipChain = 0;
            int previous;
            if (_shuffle.Value)
            {
                previous = StepShuffle(-1);
            }
            else
            {
                previous = _index - 1;
                if (previous < 0) previous = _library.Tracks.Count - 1;
            }
            if (previous >= 0) PlayIndex(previous);
        }

        internal void ToggleShuffle()
        {
            _shuffle.Value = !_shuffle.Value;
        }

        internal void SeekTo(float seconds)
        {
            if (!SeekAvailable) return;

            float target = Mathf.Clamp(seconds, 0f, Mathf.Max(0f, _duration - 0.25f));
            if (MusicClipRequest.IsFlac(_currentPath))
            {
                BeginFlacSeek(target);
                return;
            }

            try
            {
                _source.time = target;
                _lastPosition = _source.time;
                _lineIndex = -1;
                UpdateLyrics();

                // streamAudio 的 AudioClip 由 Unity 边下边解；若它实际拒绝改 time，
                // 下一帧位置校验会发现并禁用进度条，界面明确提示。
                if (_clipOwner != null && _clipOwner.Streaming)
                {
                    _seekVerifyFrame = Time.frameCount + 2;
                    _seekVerifyTarget = target;
                    _seekVerifyPaused = _paused;
                }
            }
            catch (Exception exception)
            {
                _seekBlocked = true;
                MiscLog.Info("SoundPlayer seek failed: " + exception.Message + " · " + _currentPath);
            }
        }

        internal void ApplyBgmDucking()
        {
            bool active = Enabled && _started && !_paused && _request == null;
            _bgmDuck.Apply(active, _gameBgm.ValueF / 100f);
        }

        /// <summary>窗口拖拽传入 0..1；设置项按百分数保存（Clamp01 后再 ×100）。</summary>
        internal void SetVolume(float value)
        {
            _volume.Value = Mathf.Clamp01(value) * 100f;
        }

        internal void ToggleLoop()
        {
            _loop.Value = !_loop.Value;
        }

        internal void Rescan()
        {
            _skipChain = 0;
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

            if (_shuffle.Value) RebuildShuffleOrder(_index);
            else
            {
                _shuffleOrder.Clear();
                _shufflePos = -1;
            }

            if (_started || _request != null) StartPreloadNext();
        }

        internal void CloseWindow()
        {
            if (_window != null) _window.Close();
        }

        // ───────────────────────────── 随机顺序 ─────────────────────────────

        private void RebuildShuffleOrder(int anchorIndex)
        {
            _shuffleOrder.Clear();
            _shufflePos = -1;
            int count = _library.Tracks.Count;
            for (int i = 0; i < count; i++) _shuffleOrder.Add(i);
            for (int i = count - 1; i > 0; i--)
            {
                int j = _random.Next(i + 1);
                int swap = _shuffleOrder[i];
                _shuffleOrder[i] = _shuffleOrder[j];
                _shuffleOrder[j] = swap;
            }
            if (anchorIndex >= 0 && anchorIndex < count)
                _shufflePos = _shuffleOrder.IndexOf(anchorIndex);
        }

        /// <summary>当前曲目必须落在本轮 shuffle 顺序里；库变化/手动点歌后按当前曲目对齐位置。</summary>
        private void EnsureShuffleOrderForCurrent()
        {
            int count = _library.Tracks.Count;
            if (count == 0)
            {
                _shuffleOrder.Clear();
                _shufflePos = -1;
                return;
            }

            bool valid = _shuffleOrder.Count == count && _index >= 0 && _index < count
                && _shufflePos >= 0 && _shufflePos < count && _shuffleOrder[_shufflePos] == _index;
            if (!valid) RebuildShuffleOrder(_index);
        }

        private void UpdateShufflePosition(int index)
        {
            if (!_shuffle.Value) return;
            int count = _library.Tracks.Count;
            if (_shuffleOrder.Count != count || index < 0 || index >= count)
            {
                RebuildShuffleOrder(index);
                return;
            }

            int pos = _shuffleOrder.IndexOf(index);
            if (pos < 0) RebuildShuffleOrder(index);
            else _shufflePos = pos;
        }

        /// <summary>按本轮打乱顺序走一步；前进到末尾时开新一轮，且保证新首不是当前曲目。</summary>
        private int StepShuffle(int direction)
        {
            int count = _library.Tracks.Count;
            if (count == 0) return -1;
            EnsureShuffleOrderForCurrent();
            if (count == 1) return _shuffleOrder[0];

            if (direction > 0)
            {
                int next = _shufflePos + 1;
                if (_shufflePos < 0 || next >= count)
                {
                    int current = _index;
                    RebuildShuffleOrder(-1);
                    if (_shuffleOrder[0] == current)
                    {
                        int swap = _shuffleOrder[0];
                        _shuffleOrder[0] = _shuffleOrder[1];
                        _shuffleOrder[1] = swap;
                    }
                    _shufflePos = 0;
                    return _shuffleOrder[0];
                }
                _shufflePos = next;
                return _shuffleOrder[_shufflePos];
            }

            if (_shufflePos < 0)
            {
                RebuildShuffleOrder(-1);
                _shufflePos = count - 1;
            }
            else
            {
                _shufflePos = _shufflePos == 0 ? count - 1 : _shufflePos - 1;
            }
            return _shuffleOrder[_shufflePos];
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
            _window.SuppressKeysThisFrame();
        }

        /// <summary>音乐窗口快捷键：仅在模块启用（OnUpdate 被调用）时轮询；改键/文本编辑期间不触发。</summary>
        private void TickWindowHotkey()
        {
            KeyCode key = _windowKey.Value;
            if (key == KeyCode.None || !Input.GetKeyDown(key)) return;

            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.CapturingKey) return;

            if (Bind.Value == key)
            {
                if (!_windowKeyConflictLogged)
                {
                    _windowKeyConflictLogged = true;
                    MiscLog.Info("SoundPlayer window hotkey conflicts with module bind: " + key);
                }
                return;
            }

            _windowKeyConflictLogged = false;
            ToggleWindow();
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
            if (_source != null) _source.volume = VolumeValue;
        }

        private void OnLoopChanged()
        {
            if (_source == null) return;
            _source.loop = _loop.Value && _clipOffset <= 0.001f;
        }

        private void OnShuffleChanged()
        {
            if (_shuffle.Value) RebuildShuffleOrder(_index);
            else
            {
                _shuffleOrder.Clear();
                _shufflePos = -1;
            }
            CancelPreload();
            if (_started || _request != null) StartPreloadNext();
        }

        private void OnGameBgmChanged()
        {
            if (!Enabled)
            {
                _bgmDuck.Restore();
                return;
            }
            ApplyBgmDucking();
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
                _source.volume = VolumeValue;
                _source.loop = _loop.Value;

                _bgmDuckHost = _host.AddComponent<BgmDuckLateUpdate>();
                _bgmDuckHost.Player = this;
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
            _bgmDuck.Restore();
            if (_host != null)
            {
                UnityEngine.Object.Destroy(_host);
                _host = null;
            }
            _bgmDuckHost = null;
            _source = null;
        }

        /// <summary>跳转相关 8 个字段的唯一重置入口；切歌、加载失败、停止、跳转开始与成功时统一调用。</summary>
        private void ResetSeekState()
        {
            _clipOffset = 0f;
            _seekInProgress = false;
            _seekPaused = false;
            _seekTargetSeconds = 0f;
            _seekBlocked = false;
            _seekVerifyFrame = -1;
            _seekVerifyTarget = 0f;
            _seekVerifyPaused = false;
        }

        /// <summary>单曲解码失败/FLAC 超限：连续失败少于 10 次才自动跳过，成功加载后清零。</summary>
        private void TryAutoSkipAfterFailure()
        {
            if (_library.Tracks.Count <= 1) return;
            if (_skipChain >= MaxAutoSkipChain)
            {
                MiscLog.Info("SoundPlayer auto-skip limit reached: " + _skipChain);
                return;
            }
            _skipChain++;
            MiscLog.Info("SoundPlayer auto-skip failed track " + _skipChain + "/" + MaxAutoSkipChain
                         + " · " + (_currentPath ?? "?"));
            PlayNextAuto();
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
            ResetSeekState();
            UpdateShufflePosition(index);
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
                        ResetSeekState();
                        CancelPreload();
                        TryAutoSkipAfterFailure();
                    }
                    else
                    {
                        AudioLoadRequest owner = done.NativeOwner;
                        done.NativeOwner = null;
                        bool seek = _seekInProgress;
                        float offset = seek ? _seekTargetSeconds : 0f;
                        bool startPaused = seek && _seekPaused;
                        ResetSeekState();
                        StartClip(done.Clip, owner, done.EstimatedPcmBytes, offset, startPaused);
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
            ResetSeekState();
            _bgmDuck.Restore();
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
            _duration = 0f;
            _currentPcmEstimate = 0;
            ResetSeekState();
            _bgmDuck.Restore();
        }

        private void StartClip(AudioClip clip, AudioLoadRequest owner, long pcmEstimate,
            float clipOffset = 0f, bool startPaused = false)
        {
            _clip = clip;
            _clipOwner = owner;
            _currentPcmEstimate = pcmEstimate;
            ResetSeekState();
            _clipOffset = Mathf.Max(0f, clipOffset);
            if (_source == null)
            {
                ReleaseClip();
                return;
            }

            _source.clip = _clip;
            // 跳转后的 FLAC 尾段只能从 clip 开头播；整首循环由 OnUpdate 在本段播完时回到 0。
            _source.loop = _loop.Value && _clipOffset <= 0.001f;
            _source.volume = VolumeValue;
            _source.time = 0f;
            _source.Play();

            _started = true;
            _paused = false;
            _playFrame = Time.frameCount;
            _lastPosition = 0f;
            _duration = _clipOffset + _clip.length;
            _lineIndex = -1;
            _skipChain = 0;
            if (startPaused)
            {
                _source.Pause();
                _paused = true;
            }
            UpdateLyrics();
            ApplyBgmDucking();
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

            int next;
            if (_shuffle.Value)
            {
                // 当前是本轮最后一首时，下一次前进会重开一轮随机顺序；此时无法预知下一首，跳过预载。
                EnsureShuffleOrderForCurrent();
                if (_shufflePos < 0 || _shufflePos + 1 >= _shuffleOrder.Count) return;
                next = _shuffleOrder[_shufflePos + 1];
            }
            else
            {
                next = _index + 1;
                if (next >= _library.Tracks.Count) next = 0;
            }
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
            if (_shuffle.Value)
            {
                int shuffled = StepShuffle(1);
                if (shuffled >= 0) PlayIndex(shuffled);
                return;
            }

            int next = _index + 1;
            if (next < 0 || next >= _library.Tracks.Count) next = 0;   // 播完一轮回到第一首；单曲循环由 AudioSource.loop 负责
            PlayIndex(next);
        }

        private void StopCurrent()
        {
            _bgmDuck.Restore();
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
            ResetSeekState();
        }

        private void StopPlayback()
        {
            _skipChain = 0;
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

        /// <summary>FLAC 跳转：释放当前 PCM，重新解码并只保留目标帧之后的尾段，作为带 offset 的新 clip 播放。</summary>
        private void BeginFlacSeek(float target)
        {
            if (_clip == null || _source == null) return;

            int frequency = Mathf.Max(1, _clip.frequency);
            // _clip 可能是上一次跳转后的尾段，samples 只是尾段长度；整首帧数必须由 _duration 计算。
            long totalFrames = (long)Math.Round((double)_duration * frequency);
            long startFrame = (long)Math.Floor((double)target * frequency);
            if (startFrame < 0) startFrame = 0;
            if (totalFrames > 0 && startFrame >= totalFrames) startFrame = totalFrames - 1;
            float offset = startFrame / (float)frequency;
            bool paused = _paused;

            CancelPreload();
            _speech.Silence();
            _source.Stop();
            _source.clip = null;
            ReleaseClip();

            _error = null;
            _started = false;
            _paused = paused;
            _lineIndex = -1;
            _lastPosition = 0f;
            ResetSeekState();
            _seekInProgress = true;
            _seekPaused = paused;
            _seekTargetSeconds = offset;
            _request = MusicClipRequest.Begin(_currentPath, _debug.Value, MemoryLimitBytes, 0L, startFrame);
            _currentPcmEstimate = _request.EstimatedPcmBytes;
        }

        /// <summary>streamAudio 跳转后校验 time 是否真的生效；不生效则禁用进度条并提示。</summary>
        private void TickSeekVerify()
        {
            if (_seekVerifyFrame < 0 || Time.frameCount < _seekVerifyFrame) return;
            float target = _seekVerifyTarget;
            bool wasPaused = _seekVerifyPaused;
            _seekVerifyFrame = -1;
            _seekVerifyTarget = 0f;
            _seekVerifyPaused = false;
            if (_request != null || !_started || _source == null || _source.clip == null) return;

            float actual = _source.time;
            bool ok = wasPaused
                ? Mathf.Abs(actual - target) <= 0.25f
                : actual >= target - 0.1f && actual <= target + 1.0f;
            if (ok) return;

            _seekBlocked = true;
            MiscLog.Info("SoundPlayer seek unsupported: target=" + target + " actual=" + actual
                         + " · " + _currentPath);
        }

        private void UpdateLyrics()
        {
            if (!_sheet.HasText || _source == null || _source.clip == null) return;

            int line = _sheet.IndexAt(Position);
            if (line == _lineIndex) return;

            _lineIndex = line;
            if (_paused) return;   // 暂停时只更新当前行号，恢复播放时再重新送这句
            string text = _sheet.TextAt(line);
            if (string.IsNullOrEmpty(text)) return;

            _speech.Speak(text, _speak.Value);
        }
    }
}