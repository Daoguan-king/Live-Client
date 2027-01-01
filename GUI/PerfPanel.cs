using System;
using System.Globalization;
using Live.Core;
using Live.GUI.Hud;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    /// <summary>
    /// 性能监视面板（HUD 元素，「界面设置」的「性能监视」按钮打开）：FPS / 帧时间 / 1% Low / 最差帧 /
    /// Time.timeScale / GC 计数 / 托管内存。
    ///
    /// 交互照 StatusHud / Radar / InjectionHud（同一套 HUD 拖动模式，不另造样式）：
    ///   · 只作为 HUD 元素登记进 HudLayer 负责绘制，**永不 RequestInput** —— 不贡献 HudLayer.WantsInput，
    ///     Plugin.SyncInputLock 因此不会因本面板阻断游戏键鼠；Open() 也不再收起 ClickGUI（不挡界面设置）。
    ///   · 只有 HudLayer.EditMode（ClickGUI 可见，或别的 HUD 元素持有输入闩）时才接受鼠标/键盘：
    ///     整窗可拖（标题栏与面板空白处都能起拖；起拖前过 HudLayer.PointerOverClickGui 门禁，
    ///     按住与否轮询 Input.GetMouseButton(0)，不依赖在本游戏里不可靠的 EventType.MouseDrag/MouseUp）、
    ///     标题栏 ✕ / 底部「关闭」/ Esc 关窗；ClickGUI 不可见时只画、不接输入、不消费任何事件。
    ///   · 位置 = 屏幕百分比（posX = 左缘 / 屏宽，posY = 上缘 / 屏高，0–100），CurrentRect 按
    ///     Screen.width/height 换算成像素并钳进屏幕；持久化走 PlayerPrefs（Live.PerfPanel.posX/posY，
    ///     本类不是 ModuleBase 没有模块设置），默认左缘 72% / 上缘 35%。
    ///   · 视觉 = Theme 尺寸（全部随 Theme.Scale）+ Draw 原语 + GuiStyles；
    ///   · Draw 内任何异常都走 Close()（幂等）并只记一条日志。
    ///
    /// 统计口径（不拖累帧率）：
    ///   · 每帧只采样一次（Time.frameCount 去重：OnGUI 一帧会来多趟），样本是 Time.unscaledDeltaTime；
    ///   · 文字每 0.25 秒（RefreshInterval）刷新一次，Draw 只用缓存好的字符串，不做 per-frame 的排序/拼接；
    ///   · FPS 均值 = 最近 4 个刷新区间（≈1 秒）的帧数 / 时间和；
    ///   · 1% Low 与最差帧 = 最近约 5 秒帧时间环形缓冲（RingSize 个样本，按样本累计时间截窗口），
    ///     刷新时拷进预分配 scratch 排序，取 99 百分位帧时间折算 FPS，取最大值为最差帧；
    ///   · GC 速率 = 面板打开以来 Gen0 收集次数增量 ÷ 经过的真实秒数 × 60（每分钟），另列 Gen0/1/2 累计；
    ///   · 托管内存 = GC.GetTotalMemory(false) / 1MB（不强迫 GC）；
    ///   · 面板关闭时不做统计，Open/Close 都清零（ResetStats）。
    /// </summary>
    internal sealed class PerfPanel : IHudElement
    {
        /// <summary>窗口宽基准（× Theme.Scale，与 DebugPanel.WidthBase 同一约定）。</summary>
        private const float WidthBase = 340f;

        /// <summary>文字刷新间隔（秒，真实时间）。</summary>
        private const float RefreshInterval = 0.25f;

        /// <summary>1% Low / 最差帧的样本窗口（秒，按样本累计的 unscaledDeltaTime 截取）。</summary>
        private const float SampleWindowSeconds = 5f;

        /// <summary>帧时间环形缓冲大小：60fps 下约 17 秒，保证 5 秒窗口足够。预分配、稳态零 GC。</summary>
        private const int RingSize = 1024;

        /// <summary>FPS 均值的桶数：4 × 0.25 秒 ≈ 1 秒平滑。</summary>
        private const int FpsBuckets = 4;

        /// <summary>指标行数（FPS / 帧时间 / 1% Low / 最差帧 / 时间倍率 / GC / 内存）。</summary>
        private const int MetricsRows = 7;

        /// <summary>默认位置（屏幕百分比）：左缘 72% / 上缘 35%（屏幕右侧，沿用旧版默认靠右的摆放）。</summary>
        private const float DefaultPosX = 72f;
        private const float DefaultPosY = 35f;

        /// <summary>位置持久化键（PlayerPrefs）。</summary>
        private const string PosXKey = "Live.PerfPanel.posX";
        private const string PosYKey = "Live.PerfPanel.posY";

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static bool _errorLogged;

        /// <summary>唯一实例：界面设置的动作按钮只拿它做 Toggle，不构造第二份状态。</summary>
        internal static readonly PerfPanel Instance = new PerfPanel();

        // ───────────────────────────── 窗口状态 ─────────────────────────────

        private bool _open;
        private bool _dragging;
        private Vector2 _dragOffset;
        private bool _posLoaded;
        private float _posX = DefaultPosX;
        private float _posY = DefaultPosY;
        private bool _posDirty;
        private int _clickFrame = -1;
        private int _escFrame = -1;
        private Vector2 _mouse;

        // ───────────────────────────── 采样状态 ─────────────────────────────

        private readonly float[] _ring = new float[RingSize];
        private readonly float[] _scratch = new float[RingSize];
        private int _ringPos;
        private int _ringCount;

        private readonly int[] _bucketFrames = new int[FpsBuckets];
        private readonly float[] _bucketTime = new float[FpsBuckets];
        private int _bucketPos;
        private int _accFrames;
        private float _accTime;

        private float _refreshAcc;
        private int _sampleFrame = -1;
        private bool _skipFirstSample;

        private int _gcStart0;
        private float _gcStartTime;

        // 缓存的行文本：只在 ResetStats / RefreshStats 里重建，Draw 直接复用（OnGUI 一帧多趟）。
        private string _lineFps = string.Empty;
        private string _lineFrame = string.Empty;
        private string _lineLow = string.Empty;
        private string _lineWorst = string.Empty;
        private string _lineScale = string.Empty;
        private string _lineGc = string.Empty;
        private string _lineMemory = string.Empty;
        private string _lineHint = string.Empty;

        public bool Visible => _open;

        // ───────────────────────────── 生命周期 ─────────────────────────────

        internal static void Toggle()
        {
            if (Instance._open) Instance.Close();
            else Instance.Open();
        }

        internal void Open()
        {
            if (_open) return;

            try
            {
                _open = true;
                _dragging = false;
                ResetStats();
                HudLayer.Register(this);
                // 只登记绘制，不申请输入闩、不收 ClickGUI：用户可在 GUI 开着时拖好位置，再关 GUI 用游戏。
            }
            catch (Exception exception)
            {
                // 打开到一半失败：把已完成的注册回滚。
                Close();
                LogOnce(exception);
            }
        }

        /// <summary>关闭并停止统计（本面板从不持有输入闩）；重复调用无副作用（按钮 / Esc / 绘制异常都走这里）。</summary>
        internal void Close()
        {
            bool wasOpen = _open;
            _open = false;
            _dragging = false;
            SavePosition();
            HudLayer.Unregister(this);
            if (wasOpen) ResetStats();
        }

        public void Draw()
        {
            if (!_open) return;

            try
            {
                SampleFrame();
                DrawCore();
            }
            catch (Exception exception)
            {
                Close();
                LogOnce(exception);
            }
        }

        // ───────────────────────────── 统计 ─────────────────────────────

        /// <summary>清零全部统计并重建占位行（Open/Close 调用；关闭后不再做任何采样）。</summary>
        private void ResetStats()
        {
            _ringPos = 0;
            _ringCount = 0;
            _bucketPos = 0;
            for (int i = 0; i < FpsBuckets; i++)
            {
                _bucketFrames[i] = 0;
                _bucketTime[i] = 0f;
            }
            _accFrames = 0;
            _accTime = 0f;
            _refreshAcc = 0f;
            _sampleFrame = -1;
            _skipFirstSample = true;
            _gcStart0 = GC.CollectionCount(0);
            _gcStartTime = Time.realtimeSinceStartup;

            _lineFps = L.K("perf_fps") + "—";
            _lineFrame = L.K("perf_frame_ms") + "—";
            _lineLow = L.K("perf_low1") + "—";
            _lineWorst = L.K("perf_worst") + "—";
            _lineScale = L.K("perf_timescale") + Time.timeScale.ToString("0.00", Inv) + L.K("perf_unit_x");
            _lineGc = L.K("perf_gc") + "—";
            _lineMemory = L.K("perf_memory") + "—";
            _lineHint = L.K("perf_hint");
        }

        /// <summary>每帧采样一次（Time.frameCount 去重）：只写环形缓冲并累加，不做排序/字符串拼接。</summary>
        private void SampleFrame()
        {
            if (_sampleFrame == Time.frameCount) return;
            _sampleFrame = Time.frameCount;

            float dt = Time.unscaledDeltaTime;
            if (_skipFirstSample)
            {
                // 打开面板那一帧的 dt 包含打开前的等待，丢掉，避免污染最差帧。
                _skipFirstSample = false;
                return;
            }
            if (dt <= 0f) return;

            _ring[_ringPos] = dt;
            _ringPos++;
            if (_ringPos >= RingSize) _ringPos = 0;
            if (_ringCount < RingSize) _ringCount++;

            _accFrames++;
            _accTime += dt;
            _refreshAcc += dt;
            if (_refreshAcc >= RefreshInterval)
            {
                _refreshAcc = 0f;
                RefreshStats();
            }
        }

        /// <summary>每 0.25 秒重建一次全部行文本（排序只在这里做，不在每帧 Draw 里）。</summary>
        private void RefreshStats()
        {
            // FPS 均值：把本刷新区间的帧数/时间写入环形桶，统计最近 4 个区间（≈1 秒）。
            _bucketFrames[_bucketPos] = _accFrames;
            _bucketTime[_bucketPos] = _accTime;
            _bucketPos++;
            if (_bucketPos >= FpsBuckets) _bucketPos = 0;
            _accFrames = 0;
            _accTime = 0f;

            int frames = 0;
            float time = 0f;
            for (int i = 0; i < FpsBuckets; i++)
            {
                frames += _bucketFrames[i];
                time += _bucketTime[i];
            }
            float fps = time > 1e-5f ? frames / time : 0f;
            float avgMs = frames > 0 ? time / frames * 1000f : 0f;

            // 1% Low / 最差帧：最近约 5 秒的帧时间（环形缓冲里从最新往回累加到窗口满）。
            int n = CollectWindow();
            float low1Fps = 0f;
            float p99Ms = 0f;
            float worstMs = 0f;
            if (n > 0)
            {
                Array.Sort(_scratch, 0, n);
                int p99Index = Mathf.Clamp(Mathf.FloorToInt((n - 1) * 0.99f), 0, n - 1);
                float p99 = _scratch[p99Index];
                p99Ms = p99 * 1000f;
                low1Fps = p99 > 1e-6f ? 1f / p99 : 0f;
                worstMs = _scratch[n - 1] * 1000f;
            }

            _lineFps = L.K("perf_fps") + fps.ToString("0.0", Inv);
            _lineFrame = L.K("perf_frame_ms") + avgMs.ToString("0.00", Inv) + L.K("perf_unit_ms");
            _lineLow = L.K("perf_low1") + low1Fps.ToString("0.0", Inv) + L.K("perf_unit_fps")
                     + " (" + p99Ms.ToString("0.0", Inv) + L.K("perf_unit_ms") + ")";
            _lineWorst = L.K("perf_worst") + worstMs.ToString("0.0", Inv) + L.K("perf_unit_ms");
            _lineScale = L.K("perf_timescale") + Time.timeScale.ToString("0.00", Inv) + L.K("perf_unit_x");

            int gen0 = GC.CollectionCount(0);
            int gen1 = GC.CollectionCount(1);
            int gen2 = GC.CollectionCount(2);
            float elapsed = Time.realtimeSinceStartup - _gcStartTime;
            float gcPerMinute = elapsed > 0.001f ? (gen0 - _gcStart0) * 60f / elapsed : 0f;
            _lineGc = L.K("perf_gc") + "+" + gcPerMinute.ToString("0.0", Inv) + L.K("perf_unit_per_min")
                    + " · Gen0 " + gen0.ToString(Inv) + " / Gen1 " + gen1.ToString(Inv) + " / Gen2 " + gen2.ToString(Inv);

            float mb = GC.GetTotalMemory(false) / (1024f * 1024f);
            _lineMemory = L.K("perf_memory") + mb.ToString("0.0", Inv) + L.K("perf_unit_mb");
            _lineHint = L.K("perf_hint");
        }

        /// <summary>把最近约 5 秒的帧时间从环形缓冲倒序拷进 _scratch，返回样本数。</summary>
        private int CollectWindow()
        {
            int count = 0;
            float sum = 0f;
            for (int k = 0; k < _ringCount; k++)
            {
                int index = _ringPos - 1 - k;
                if (index < 0) index += RingSize;
                float dt = _ring[index];
                if (count > 0 && sum + dt > SampleWindowSeconds) break;
                _scratch[count++] = dt;
                sum += dt;
            }
            return count;
        }

        // ───────────────────────────── 绘制 ─────────────────────────────

        private static float PanelHeight()
        {
            return Theme.TitleBarHeight + Theme.Padding
                 + MetricsRows * Theme.OptionRowHeight + Theme.Padding
                 + Theme.OptionRowHeight + Theme.Padding
                 + Theme.ButtonHeight + Theme.Padding;
        }

        private void DrawCore()
        {
            EnsurePosLoaded();
            float width = WidthBase * Theme.Scale;
            float height = PanelHeight();
            Rect panel = CurrentRect(width, height);
            _mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            float row = Theme.OptionRowHeight;
            float pad = Theme.Padding;

            HandleKeys();   // 先处理 Esc：后面任何一行绘制抛异常也不影响关闭
            if (!_open) return;

            GD.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Max(0.88f, Theme.Opacity)));
            GD.Border(panel, Theme.WindowOutline, Theme.OutlineWidth);

            Rect title = new Rect(panel.x, panel.y, panel.width, Theme.TitleBarHeight);
            GD.Fill(title, Theme.TitleBackground);

            float closeSize = Theme.TitleBarHeight;
            Rect closeBox = new Rect(title.xMax - closeSize, title.y, closeSize, closeSize);
            GD.Text(new Rect(title.x + pad, title.y,
                    Mathf.Max(0f, title.width - pad * 2f - closeSize), title.height),
                L.K("perf_panel_title"), GuiStyles.Center, Theme.Text);

            // 交互只在 EditMode（ClickGUI 可见 = HUD 可编辑）且指针不在 ClickGUI 窗口上时生效。
            bool closeHot = Hot(closeBox);
            if (closeHot) GD.Fill(closeBox, Theme.WithAlpha(Color.black, 0.25f));
            GD.Text(closeBox, "✕", GuiStyles.Center, Theme.Text);
            if (Clicked(closeBox))
            {
                Close();
                return;
            }

            float left = panel.x + pad;
            float inner = Mathf.Max(1f, panel.width - pad * 2f);
            float cursor = panel.y + Theme.TitleBarHeight + pad;

            Rect metrics = new Rect(left, cursor, inner, MetricsRows * row);
            GD.Fill(metrics, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(metrics, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);
            DrawMetric(metrics, 0, _lineFps, Theme.Text);
            DrawMetric(metrics, 1, _lineFrame, Theme.Text);
            DrawMetric(metrics, 2, _lineLow, Theme.Text);
            DrawMetric(metrics, 3, _lineWorst, Theme.Text);
            DrawMetric(metrics, 4, _lineScale, Theme.TextDim);
            DrawMetric(metrics, 5, _lineGc, Theme.TextDim);
            DrawMetric(metrics, 6, _lineMemory, Theme.TextDim);
            cursor += metrics.height + pad;

            GD.Text(new Rect(left, cursor, inner, row), _lineHint, GuiStyles.Left,
                Theme.WithAlpha(Theme.TextDim, 0.8f));
            cursor += row + pad;

            if (Button(new Rect(left, cursor, inner, Theme.ButtonHeight), L.K("close")))
            {
                Close();
                return;
            }

            // 整窗可拖（标题栏与面板空白处都行）；只在 EditMode 且起拖点不在 ClickGUI 窗口上时生效。
            HandleDrag(panel);
        }

        private static void DrawMetric(Rect area, int index, string text, Color color)
        {
            float row = Theme.OptionRowHeight;
            GD.Text(new Rect(area.x + Theme.Padding, area.y + index * row,
                    Mathf.Max(0f, area.width - Theme.Padding * 2f), row),
                text, GuiStyles.Left, color);
        }

        // ───────────────────────────── 输入 ─────────────────────────────

        /// <summary>位置只在第一次绘制时从 PlayerPrefs 读入（默认 72% / 35%）。</summary>
        private void EnsurePosLoaded()
        {
            if (_posLoaded) return;
            _posLoaded = true;
            _posX = PlayerPrefs.GetFloat(PosXKey, DefaultPosX);
            _posY = PlayerPrefs.GetFloat(PosYKey, DefaultPosY);
        }

        /// <summary>位置有改动才落盘（拖完松手 / 关窗时调用，逐帧不写磁盘）。</summary>
        private void SavePosition()
        {
            if (!_posLoaded || !_posDirty) return;
            _posDirty = false;
            PlayerPrefs.SetFloat(PosXKey, _posX);
            PlayerPrefs.SetFloat(PosYKey, _posY);
            PlayerPrefs.Save();
        }

        /// <summary>百分比 → 像素（posX = 左缘 / 屏宽，posY = 上缘 / 屏高），并钳进屏幕保证整窗可见。</summary>
        private Rect CurrentRect(float width, float height)
        {
            float screenWidth = Mathf.Max(1f, Screen.width);
            float screenHeight = Mathf.Max(1f, Screen.height);
            float x = Mathf.Clamp(_posX * 0.01f * screenWidth, 0f, Mathf.Max(0f, screenWidth - width));
            float y = Mathf.Clamp(_posY * 0.01f * screenHeight, 0f, Mathf.Max(0f, screenHeight - height));
            return new Rect(Mathf.Round(x), Mathf.Round(y), width, height);
        }

        /// <summary>悬停判定：只在 EditMode 且指针不在 ClickGUI 窗口（画在本层之上）上。只读，不拦输入。</summary>
        private bool Hot(Rect area)
        {
            if (!HudLayer.EditMode) return false;
            if (HudLayer.PointerOverClickGui(_mouse)) return false;
            return area.Contains(_mouse);
        }

        private bool Clicked(Rect area)
        {
            if (!HudLayer.EditMode) return false;
            Event e = Event.current;
            if (e == null || e.type != EventType.MouseDown || e.button != 0) return false;
            if (!area.Contains(_mouse)) return false;
            // ClickGUI 画在本层之上：指针落在它的窗口上时这一下属于它，面板不抢。
            if (HudLayer.PointerOverClickGui(_mouse)) return false;
            // 一帧多趟 OnGUI：一次点击只允许触发一次动作。
            if (_clickFrame == Time.frameCount) return false;
            _clickFrame = Time.frameCount;
            e.Use();
            return true;
        }

        private bool Button(Rect area, string label)
        {
            bool hot = Hot(area);
            GD.Fill(area, Theme.WithAlpha(hot ? Theme.Accent : Color.black, hot ? 0.55f : 0.45f));
            GD.Border(area, hot ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f), Theme.OutlineWidth);
            GD.Text(area, label, GuiStyles.Center, Theme.Text);
            return Clicked(area);
        }

        /// <summary>
        /// 整窗拖动（同 StatusHud.HandleDrag）：只在 EditMode 时接受；起拖防穿透 —— 指针落在画在 HUD 之上的
        /// ClickGUI 窗口上时这一下属于它，面板不起拖、不消费事件（已在拖拽中的帧不受限）。
        /// 续拖 / 松手不认 MouseDrag / MouseUp 事件（本游戏里不可靠，见 SettingsPopup.Slider）：
        /// 按住与否轮询 Input.GetMouseButton(0)，位置取本趟的 _mouse。位置按屏幕百分比记，松手时落盘。
        /// </summary>
        private void HandleDrag(Rect rect)
        {
            if (!HudLayer.EditMode)
            {
                if (_dragging) { _dragging = false; SavePosition(); }
                return;
            }

            Event e = Event.current;
            if (e == null) return;

            if (!_dragging && e.type == EventType.MouseDown && e.button == 0 && rect.Contains(_mouse)
                && HudLayer.PointerOverClickGui(_mouse))
                return;

            if (e.type == EventType.MouseDown && e.button == 0 && rect.Contains(_mouse))
            {
                // 点 ✕ / 「关闭」时 Clicked 已经消费并记了 _clickFrame：那一下不起拖。
                if (_clickFrame == Time.frameCount) return;
                _dragging = true;
                _dragOffset = _mouse - new Vector2(rect.x, rect.y);
                e.Use();
                return;
            }

            if (!_dragging) return;
            if (!Input.GetMouseButton(0))
            {
                _dragging = false;
                SavePosition();
                return;
            }

            Vector2 position = _mouse - _dragOffset;
            _posX = Mathf.Clamp(position.x / Mathf.Max(1f, Screen.width) * 100f, 0f, 100f);
            _posY = Mathf.Clamp(position.y / Mathf.Max(1f, Screen.height) * 100f, 0f, 100f);
            _posDirty = true;
        }

        /// <summary>
        /// Esc 关窗：只在 EditMode（HUD 可编辑）时接受；非 EditMode 时面板不接任何输入，Esc 归游戏。
        /// 走 Input 而不是 IMGUI 焦点，避免依赖事件趟次序。
        /// </summary>
        private void HandleKeys()
        {
            if (!HudLayer.EditMode) return;
            if (_escFrame == Time.frameCount) return;
            if (!Input.GetKeyDown(KeyCode.Escape)) return;

            _escFrame = Time.frameCount;
            Close();
        }

        private static void LogOnce(Exception exception)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            LivePlugin.Log?.LogError("[PerfPanel] " + exception);
        }
    }
}
