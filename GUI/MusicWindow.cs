using System;
using BepInEx.Configuration;
using Live.Core;
using Live.GUI.Hud;
using Live.Modules.Misc;
using Live.Modules.Misc.Music;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    /// <summary>
    /// 音乐播放器窗口（HUD 元素）。骨架照 DebugPanel / PickerWindow：
    ///   · 输入闩只有一条既有通路：Open() 置 HudLayer.WantsInput、Close() 复位，
    ///     Plugin.SyncInputLock 随即把游戏输入一并阻断；
    ///   · 打开时收起 ClickGUI（按钮就在它的设置弹层里），ClickGUI 再被打开时本窗口让位；
    ///   · 位置落 BepInEx 配置（LiveGUI 段 musicwindow.x/y），标题栏拖拽，Esc 关闭；
    ///   · 绘制只用 Draw / GuiStyles / Theme 现有 API，尺寸全部由 Theme.Scale 派生；
    ///   · Draw 内任何异常都走 Close()（幂等）并只记一条日志——绝不让输入闩留在 true。
    /// 播放/歌词逻辑全部在 SoundPlayer 里，本类只做展示与转发。
    /// </summary>
    internal sealed class MusicWindow : IHudElement
    {
        private const float WidthBase = 560f;
        private const int ListRows = 8;
        private const string Section = "LiveGUI";

        private readonly SoundPlayer _module;

        private ConfigFile _config;
        private ConfigEntry<float> _xEntry;
        private ConfigEntry<float> _yEntry;
        private bool _dirty;

        private bool _open;
        private float _x;
        private float _y;

        private Vector2 _mouse;
        private int _clickFrame = -1;
        private int _keyFrame = -1;
        private int _suppressKeysFrame = -1;
        private int _wheelFrame = -1;

        private bool _dragging;
        private Vector2 _grab;

        private bool _dragVolume;
        private bool _dragSeek;
        private float _seekPreview;
        private int _scroll;

        // 拖拽（窗口 / 音量 / 进度）开始的那一帧：同帧内不判「已松手」，保护极快的点按。
        // 续拖不押在 EventType.MouseDrag / MouseUp 上（本游戏里这两个事件不可靠，见 SettingsPopup.Slider）：
        // 每个 OnGUI 趟用 Input.GetMouseButton(0) 判断是否还按着、用 Pointer()（Input.mousePosition 换算）
        // 取当前指针位置，松手（MouseUp 事件或轮询到已松开）时收尾。同一时刻只会有一个拖拽在进行。
        private int _dragStartFrame = -1;

        // 列表滚动条：_scrollDrag 为按住滑块中，_scrollGrab = 起抓时指针到滑块顶端的像素偏移。
        private bool _scrollDrag;
        private float _scrollGrab;

        private bool _closeGuiPending;
        private bool _errorLogged;

        private sealed class Rects
        {
            internal Rect Bounds;
            internal Rect Title;
            internal Rect Close;
            internal Rect Folder;
            internal Rect Status;
            internal Rect Lyric;
            internal Rect LyricInfo;
            internal Rect ProgressLabel;
            internal Rect ProgressTrack;
            internal Rect ProgressValue;
            internal Rect List;
            internal Rect Prev;
            internal Rect Play;
            internal Rect Next;
            internal Rect Loop;
            internal Rect Shuffle;
            internal Rect Refresh;
            internal Rect VolumeLabel;
            internal Rect VolumeTrack;
            internal Rect VolumeValue;
        }

        internal MusicWindow(SoundPlayer module)
        {
            _module = module;
            BindConfig();
        }

        internal bool IsOpen
        {
            get { return _open; }
        }

        public bool Visible
        {
            get { return _open; }
        }

        // ───────────────────────────── 生命周期 ─────────────────────────────

        internal void Open()
        {
            if (_open) return;

            try
            {
                _open = true;
                _dragging = false;
                _dragVolume = false;
                _dragSeek = false;
                _dragStartFrame = -1;
                _scrollDrag = false;
                _scroll = Mathf.Max(0, _module.CurrentIndex - ListRows / 2);
                HudLayer.Register(this);
                HudLayer.RequestInput(this);

                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                _closeGuiPending = gui != null && gui.Visible;
            }
            catch (Exception exception)
            {
                Close();
                LogOnce(exception);
            }
        }

        internal void Close()
        {
            bool wasOpen = _open;
            _open = false;
            _dragging = false;
            _dragVolume = false;
            _dragSeek = false;
            _dragStartFrame = -1;
            _scrollDrag = false;
            _closeGuiPending = false;

            HudLayer.Unregister(this);
            HudLayer.ReleaseInput(this);

            if (wasOpen) SaveConfig();
        }

        public void Draw()
        {
            if (!_open) return;

            Event current = Event.current;
            if (current == null || current.type == EventType.Layout) return;

            try
            {
                ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
                if (gui != null && gui.Visible && !_closeGuiPending)
                {
                    Close();
                    return;
                }

                if (_closeGuiPending) HideClickGui();

                _mouse = current.mousePosition;
                Rects rects = ComputeRects();
                HandleKeys();

                Paint(rects);
                HandleDrag(rects);

                if (current.type == EventType.MouseDown && rects.Bounds.Contains(_mouse)) current.Use();
            }
            catch (Exception exception)
            {
                Close();
                LogOnce(exception);
            }
        }

        private void HideClickGui()
        {
            _closeGuiPending = false;
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.Visible) gui.Toggle();
        }

        // ───────────────────────────── 几何 ─────────────────────────────

        private float Width
        {
            get { return WidthBase * Theme.Scale; }
        }

        private float Height
        {
            get
            {
                // 与 ComputeRects 完全同一组量：TitleBar + pad(2 行) + pad(2 行) + pad(进度行) + pad(8 行) + pad(按钮) + pad(音量行)。
                return Theme.TitleBarHeight
                     + Theme.SettingPad * 6f
                     + Theme.OptionRowHeight * (2f + 2f + 1f + ListRows + 1f)
                     + Theme.ButtonHeight
                     + Theme.Padding;
            }
        }

        private Rects ComputeRects()
        {
            float width = Mathf.Min(Width, Mathf.Max(240f * Theme.Scale, Screen.width));
            float height = Mathf.Min(Height, Mathf.Max(240f * Theme.Scale, Screen.height));

            float maxX = Mathf.Max(0f, Screen.width - width);
            float maxY = Mathf.Max(0f, Screen.height - height - Theme.FooterReserve);
            _x = Mathf.Clamp(_x, 0f, maxX);
            _y = Mathf.Clamp(_y, 0f, maxY);

            Rects r = new Rects();
            r.Bounds = new Rect(_x, _y, width, height);
            r.Title = new Rect(_x, _y, width, Theme.TitleBarHeight);
            float closeSize = Theme.TitleBarHeight;
            r.Close = new Rect(r.Title.xMax - closeSize, _y, closeSize, closeSize);

            float pad = Theme.SettingPad;
            float row = Theme.OptionRowHeight;
            float button = Theme.ButtonHeight;

            float left = _x + pad;
            float top = _y + Theme.TitleBarHeight + pad;
            float inner = Mathf.Max(1f, width - pad * 2f);

            r.Folder = new Rect(left, top, inner, row);
            r.Status = new Rect(left, top + row, inner, row);

            float lyricTop = top + row * 2f + pad;
            r.Lyric = new Rect(left, lyricTop, inner, row);
            r.LyricInfo = new Rect(left, lyricTop + row, inner, row);

            float progressTop = lyricTop + row * 2f + pad;
            float progressLabelWidth = Mathf.Min(inner * 0.42f, 180f * Theme.Scale);
            float progressValueWidth = 96f * Theme.Scale;
            float progressTrackHeight = Mathf.Max(2f, Theme.ScrollTrackWidth * 1.5f);
            r.ProgressLabel = new Rect(left, progressTop, progressLabelWidth, row);
            r.ProgressValue = new Rect(left + inner - progressValueWidth, progressTop, progressValueWidth, row);
            r.ProgressTrack = new Rect(r.ProgressLabel.xMax + pad,
                progressTop + (row - progressTrackHeight) * 0.5f,
                Mathf.Max(1f, r.ProgressValue.x - pad - (r.ProgressLabel.xMax + pad)),
                progressTrackHeight);

            float listTop = progressTop + row + pad;
            r.List = new Rect(left, listTop, inner, row * ListRows);

            float buttonsTop = listTop + row * ListRows + pad;
            float gap = pad;
            float buttonWidth = Mathf.Max(1f, (inner - gap * 5f) / 6f);
            r.Prev = new Rect(left, buttonsTop, buttonWidth, button);
            r.Play = new Rect(left + (buttonWidth + gap), buttonsTop, buttonWidth, button);
            r.Next = new Rect(left + (buttonWidth + gap) * 2f, buttonsTop, buttonWidth, button);
            r.Loop = new Rect(left + (buttonWidth + gap) * 3f, buttonsTop, buttonWidth, button);
            r.Shuffle = new Rect(left + (buttonWidth + gap) * 4f, buttonsTop, buttonWidth, button);
            r.Refresh = new Rect(left + (buttonWidth + gap) * 5f, buttonsTop, buttonWidth, button);

            float volumeTop = buttonsTop + button + pad;
            float labelWidth = Mathf.Min(inner * 0.3f, 70f * Theme.Scale);
            float valueWidth = 46f * Theme.Scale;
            float trackHeight = Mathf.Max(2f, Theme.ScrollTrackWidth * 1.5f);

            r.VolumeLabel = new Rect(left, volumeTop, labelWidth, row);
            r.VolumeValue = new Rect(left + inner - valueWidth, volumeTop, valueWidth, row);
            r.VolumeTrack = new Rect(r.VolumeLabel.xMax + pad,
                volumeTop + (row - trackHeight) * 0.5f,
                Mathf.Max(1f, r.VolumeValue.x - pad - (r.VolumeLabel.xMax + pad)),
                trackHeight);
            return r;
        }

        // ───────────────────────────── 绘制 ─────────────────────────────

        private void Paint(Rects r)
        {
            GD.Fill(r.Bounds, Theme.WindowBody);
            GD.Border(r.Bounds, Theme.WindowOutline, Theme.OutlineWidth);
            GD.Fill(r.Title, Theme.TitleBackground);
            GD.Text(new Rect(r.Title.x + Theme.Padding * 2f, r.Title.y,
                    Mathf.Max(0f, r.Title.width - Theme.Padding * 4f - r.Close.width), r.Title.height),
                L.K("music_title"), GuiStyles.Center, Theme.WithAlpha(Color.black, 0.85f));

            bool closeHot = r.Close.Contains(_mouse);
            if (closeHot) GD.Fill(r.Close, Theme.WithAlpha(Color.black, 0.25f));
            GD.Text(r.Close, "✕", GuiStyles.Center, Theme.WithAlpha(Color.black, 0.9f));
            if (Clicked(r.Close))
            {
                Close();
                return;
            }

            PaintInfo(r);
            PaintLyrics(r);
            PaintProgress(r);
            PaintList(r);
            PaintControls(r);
            PaintVolume(r);
        }

        private void PaintInfo(Rects r)
        {
            string folder = _module.FolderPath;
            string folderLine = L.K("music_folder") + "  " + folder;
            GD.TextScrolled(r.Folder, folderLine, GuiStyles.Left,
                _module.FolderExists ? Theme.TextDim : Theme.Disabled,
                "Music/folder", r.Folder.Contains(_mouse));

            GD.TextScrolled(r.Status, StatusText(), GuiStyles.Left, StatusColor(),
                "Music/status/" + StatusText(), r.Status.Contains(_mouse));
        }

        private void PaintLyrics(Rects r)
        {
            GD.Fill(new Rect(r.Lyric.x, r.Lyric.y, r.Lyric.width, r.Lyric.height + r.LyricInfo.height),
                Theme.WithAlpha(Color.black, 0.32f));
            GD.Border(new Rect(r.Lyric.x, r.Lyric.y, r.Lyric.width, r.Lyric.height + r.LyricInfo.height),
                Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            GD.TextScrolled(r.Lyric, CurrentLyricText(), GuiStyles.Center, Theme.Text,
                "Music/lyric/" + CurrentLyricText(), false);

            GD.TextScrolled(r.LyricInfo, LyricInfoText(), GuiStyles.Center,
                _module.Speech.UsingFallback ? Theme.Disabled : Theme.TextDim,
                "Music/lyricinfo/" + LyricInfoText(), r.LyricInfo.Contains(_mouse));
        }

        private void PaintList(Rects r)
        {
            GD.Fill(r.List, Theme.WithAlpha(Color.black, 0.35f));
            GD.Border(r.List, Theme.WithAlpha(Theme.TextDim, 0.5f), Theme.OutlineWidth);

            float row = Theme.OptionRowHeight;
            int visible = Mathf.Max(1, Mathf.FloorToInt(r.List.height / Mathf.Max(1f, row)));
            int count = _module.Library.Tracks.Count;
            int maxScroll = Mathf.Max(0, count - visible);
            _scroll = Mathf.Clamp(_scroll, 0, maxScroll);
            // 滚动条交互先于行点击：抓取带压在列表右缘，先命中并 e.Use()，行点击就不会点穿。
            HandleListScrollBar(r.List, visible, maxScroll);

            if (count == 0)
            {
                string empty = !_module.FolderExists ? L.K("music_folder_missing") : L.K("music_no_tracks");
                GD.Text(new Rect(r.List.x + Theme.Padding, r.List.y + Theme.Padding,
                        Mathf.Max(0f, r.List.width - Theme.Padding * 2f), row),
                    empty, GuiStyles.Left, Theme.TextDim);
                GD.Text(new Rect(r.List.x + Theme.Padding, r.List.y + Theme.Padding + row,
                        Mathf.Max(0f, r.List.width - Theme.Padding * 2f), row),
                    L.K("music_formats"), GuiStyles.Left, Theme.TextDim);
            }
            else
            {
                for (int i = 0; i < visible; i++)
                {
                    int index = _scroll + i;
                    if (index >= count) break;

                    MusicTrack track = _module.Library.Tracks[index];
                    if (track == null) continue;

                    Rect line = new Rect(r.List.x, r.List.y + i * row, r.List.width, row);
                    bool current = index == _module.CurrentIndex;
                    float extWidth = 34f * Theme.Scale + (count > visible ? Theme.ScrollBarWidth : 0f);

                    if (current) GD.Fill(line, Theme.WithAlpha(Theme.Accent, 0.3f));
                    else if (line.Contains(_mouse)) GD.Fill(line, Theme.WithAlpha(Color.white, 0.08f));

                    GD.TextScrolled(new Rect(line.x + Theme.Padding, line.y,
                            Mathf.Max(0f, line.width - Theme.Padding * 2f - extWidth), line.height),
                        track.Title, GuiStyles.Left, current ? Theme.Enabled : Theme.Text,
                        "Music/track/" + index + "/" + track.Path, line.Contains(_mouse));

                    GD.Text(new Rect(line.xMax - extWidth - Theme.Padding, line.y,
                            Mathf.Max(0f, extWidth - Theme.Padding), line.height),
                        track.Extension, GuiStyles.Right, Theme.WithAlpha(Theme.TextDim, 0.75f));

                    if (Clicked(line))
                    {
                        _module.PlayTrack(index);
                        return;
                    }
                }
            }

            if (count > visible) DrawScrollBar(r.List, _scroll, count - visible);

            Event currentEvent = Event.current;
            if (currentEvent != null && currentEvent.type == EventType.ScrollWheel
                && r.List.Contains(_mouse) && maxScroll > 0 && _wheelFrame != Time.frameCount)
            {
                _wheelFrame = Time.frameCount;
                int dir = currentEvent.delta.y > 0f ? -1 : 1;
                if (ClickGuiManager.ScrollInverted) dir = -dir;
                _scroll = Mathf.Clamp(_scroll + dir, 0, maxScroll);
                currentEvent.Use();
            }
        }

        private void PaintControls(Rects r)
        {
            string play = _module.IsLoading ? "..." : _module.IsStarted && !_module.IsPaused
                ? L.K("music_pause") : L.K("music_play");

            if (Button(r.Prev, L.K("music_prev"))) _module.PlayPrevious();
            if (Button(r.Play, play, _module.IsStarted && !_module.IsPaused)) _module.TogglePlayPause();
            if (Button(r.Next, L.K("music_next"))) _module.PlayNext();
            if (Button(r.Loop, L.K("music_loop"), _module.LoopEnabled)) _module.ToggleLoop();
            if (Button(r.Shuffle, L.K("music_shuffle"), _module.ShuffleEnabled)) _module.ToggleShuffle();
            if (Button(r.Refresh, L.K("music_refresh"))) _module.Rescan();
        }

        private void PaintProgress(Rects r)
        {
            float duration = _module.Duration;
            bool canSeek = _module.SeekAvailable;
            float position = _dragSeek ? _seekPreview : _module.Position;
            float t = duration > 0.01f ? Mathf.Clamp01(position / duration) : 0f;

            string label = _module.SeekBlocked ? L.K("music_seek_unavailable") : L.K("music_progress");
            GD.TextScrolled(r.ProgressLabel, label, GuiStyles.Left,
                _module.SeekBlocked ? Theme.Disabled : Theme.TextDim, "Music/progress/label", false);

            GD.Fill(r.ProgressTrack, Theme.WithAlpha(Color.black, 0.55f));
            bool active = canSeek || _dragSeek;
            GD.Fill(new Rect(r.ProgressTrack.x, r.ProgressTrack.y, r.ProgressTrack.width * t,
                    r.ProgressTrack.height), Theme.WithAlpha(active ? Theme.Accent : Theme.Disabled, 0.85f));

            float knob = Mathf.Max(2f, Theme.ScrollTrackWidth);
            if (active || t > 0f)
                GD.Fill(new Rect(r.ProgressTrack.x + r.ProgressTrack.width * t - knob * 0.5f,
                        r.ProgressTrack.y - r.ProgressTrack.height * 0.4f, knob, r.ProgressTrack.height * 1.8f),
                    active ? Color.white : Theme.Disabled);

            string value = FormatTime(position) + " / " + FormatTime(duration);
            GD.Text(r.ProgressValue, value, GuiStyles.Right, active ? Theme.Text : Theme.Disabled);

            if (canSeek || _dragSeek) HandleSeekDrag(r.ProgressTrack);
        }

        private void HandleSeekDrag(Rect track)
        {
            Event current = Event.current;
            if (current == null) return;

            if (_dragSeek)
            {
                // 续拖 / 松手不认 MouseDrag / MouseUp 事件（理由见字段 _dragStartFrame 的注释）：
                // 按住与否看 Input，位置取 Pointer()；松手时（MouseUp 事件或轮询到已松开）才真正 SeekTo。
                bool released = current.type == EventType.MouseUp
                    || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0));
                _seekPreview = Mathf.Clamp01((Pointer().x - track.x) / Mathf.Max(1f, track.width)) * _module.Duration;
                if (released)
                {
                    _dragSeek = false;
                    _dragStartFrame = -1;
                    _module.SeekTo(_seekPreview);
                    if (current.type == EventType.MouseUp) current.Use();
                    return;
                }
                if (current.type == EventType.MouseDrag || current.type == EventType.MouseDown) current.Use();
                return;
            }

            if (current.type != EventType.MouseDown || current.button != 0) return;
            Rect hit = new Rect(track.x, track.y - track.height, track.width, track.height * 3f);
            if (!hit.Contains(_mouse)) return;

            if (_clickFrame == Time.frameCount) return;
            _dragSeek = true;
            _dragStartFrame = Time.frameCount;
            _seekPreview = Mathf.Clamp01((Pointer().x - track.x) / Mathf.Max(1f, track.width)) * _module.Duration;
            _clickFrame = Time.frameCount;
            current.Use();
        }

        private void PaintVolume(Rects r)
        {
            GD.Text(r.VolumeLabel, L.K("music_volume"), GuiStyles.Left, Theme.TextDim);

            float t = Mathf.Clamp01(_module.VolumeValue);
            GD.Fill(r.VolumeTrack, Theme.WithAlpha(Color.black, 0.55f));
            GD.Fill(new Rect(r.VolumeTrack.x, r.VolumeTrack.y, r.VolumeTrack.width * t,
                r.VolumeTrack.height), Theme.WithAlpha(Theme.Accent, 0.85f));

            float knob = Mathf.Max(2f, Theme.ScrollTrackWidth);
            GD.Fill(new Rect(r.VolumeTrack.x + r.VolumeTrack.width * t - knob * 0.5f,
                    r.VolumeTrack.y - r.VolumeTrack.height * 0.4f, knob, r.VolumeTrack.height * 1.8f),
                Color.white);

            GD.Text(r.VolumeValue, Mathf.RoundToInt(t * 100f) + "%", GuiStyles.Right, Theme.Text);

            HandleVolumeDrag(r.VolumeTrack);
        }

        /// <summary>列表滚动条几何（屏幕坐标）：滑块高按可见比例（1/(maxScroll+1)）、至少 RowHeight*0.8；span 为滑块行程。</summary>
        private static void ListScrollGeometry(Rect area, int maxScroll, out float thumbH, out float span)
        {
            float ratio = maxScroll <= 0 ? 1f : 1f / (maxScroll + 1f);
            thumbH = Mathf.Min(area.height, Mathf.Max(Theme.RowHeight * 0.8f, area.height * ratio));
            span = Mathf.Max(1f, area.height - thumbH);
        }

        /// <summary>
        /// 列表滚动条交互（_scroll 是行号）：抓取带 = max(ScrollBarWidth, 8*Scale)，先于行点击处理并 e.Use()。
        /// 滑块：MouseDown 抓住，之后每趟用 Input.GetMouseButton(0)/Pointer() 轮询续拖（本游戏 OnGUI 的
        /// MouseDrag/MouseUp 事件不可靠，理由同字段 _dragStartFrame 的注释），指针移出列表/窗口也继续跟随，
        /// 松手结束；像素位置按滑块行程换算成行号（四舍五入）。轨道空白：翻一页（page = 可见行数）。
        /// </summary>
        private void HandleListScrollBar(Rect area, int visible, int maxScroll)
        {
            Event current = Event.current;
            if (current == null) return;

            if (maxScroll <= 0)
            {
                _scrollDrag = false;
                return;
            }

            float thumbH, span;
            ListScrollGeometry(area, maxScroll, out thumbH, out span);
            float t = Mathf.Clamp01((float)_scroll / maxScroll);
            float thumbY = area.y + span * t;

            if (_scrollDrag)
            {
                if (current.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _scrollDrag = false;
                    _dragStartFrame = -1;
                    return;
                }
                float pointerY = Pointer().y;
                float nt = Mathf.Clamp01((pointerY - _scrollGrab - area.y) / span);
                _scroll = Mathf.Clamp(Mathf.RoundToInt(nt * maxScroll), 0, maxScroll);
                return;
            }

            if (current.type != EventType.MouseDown || current.button != 0) return;

            float zone = Mathf.Max(Theme.ScrollBarWidth, 8f * Theme.Scale);
            Rect zoneHit = new Rect(area.xMax - zone, area.y, zone, area.height);
            if (!zoneHit.Contains(_mouse)) return;

            Rect thumbHit = new Rect(area.xMax - zone, thumbY, zone, thumbH);
            if (thumbHit.Contains(_mouse))
            {
                _scrollDrag = true;
                _dragStartFrame = Time.frameCount;
                _scrollGrab = Pointer().y - thumbY;
            }
            else
            {
                int page = Mathf.Max(1, visible);
                _scroll = Mathf.Clamp(_mouse.y < thumbY ? _scroll - page : _scroll + page, 0, maxScroll);
            }
            current.Use();
        }

        private void DrawScrollBar(Rect area, int scroll, int maxScroll)
        {
            float trackWidth = Theme.ScrollBarWidth;
            float x = area.xMax - trackWidth;
            GD.Fill(new Rect(x, area.y, trackWidth, area.height), Theme.WithAlpha(Color.black, 0.35f));

            float thumbH, span;
            ListScrollGeometry(area, maxScroll, out thumbH, out span);
            float t = maxScroll <= 0 ? 0f : Mathf.Clamp01((float)scroll / maxScroll);
            GD.Fill(new Rect(x, area.y + span * t, trackWidth, thumbH),
                Theme.WithAlpha(Theme.Accent, _scrollDrag ? 1f : 0.85f));
        }

        private bool Button(Rect area, string label, bool toggled = false)
        {
            bool hot = area.Contains(_mouse);
            Color fill = toggled ? Theme.Accent : Color.black;
            GD.Fill(area, Theme.WithAlpha(fill, toggled ? 0.55f : (hot ? 0.55f : 0.45f)));
            GD.Border(area, hot || toggled ? Theme.Accent : Theme.WithAlpha(Theme.TextDim, 0.6f),
                Theme.OutlineWidth);
            GD.Text(area, label, GuiStyles.Center, Theme.Text);
            return Clicked(area);
        }

        // ───────────────────────────── 文案 ─────────────────────────────

        private string StatusText()
        {
            int count = _module.Library.Tracks.Count;
            string state;
            if (_module.IsLoading) state = L.K("music_loading");
            else if (!string.IsNullOrEmpty(_module.ErrorText)) state = _module.ErrorText;
            else if (_module.IsStarted && _module.IsPaused) state = L.K("music_paused");
            else if (_module.IsStarted) state = L.K("music_playing");
            else state = L.K("music_stopped");

            string text = state + "  ·  " + L.K("music_track_count") + count;

            if (!string.IsNullOrEmpty(_module.TrackTitle))
                text += "  ·  " + _module.TrackTitle;

            if (_module.IsStarted && _module.Duration > 0.01f)
                text += "  " + FormatTime(_module.Position) + " / " + FormatTime(_module.Duration);

            if (!string.IsNullOrEmpty(_module.ScanError))
                text += "  ·  " + L.K("music_scan_failed");

            return text;
        }

        private Color StatusColor()
        {
            if (!string.IsNullOrEmpty(_module.ErrorText) || !string.IsNullOrEmpty(_module.ScanError))
                return Theme.Disabled;
            if (!_module.FolderExists) return Theme.Disabled;
            return Theme.Text;
        }

        private string CurrentLyricText()
        {
            LyricSheet sheet = _module.Sheet;
            if (sheet == null) return L.K("music_no_lyrics");

            if (sheet.HasText)
            {
                string text = sheet.TextAt(_module.LineIndex);
                if (string.IsNullOrEmpty(text)) text = sheet.TextAt(0);
                return text ?? L.K("music_no_lyrics");
            }

            if (sheet.HasPlainText)
            {
                string[] lines = sheet.PlainText.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                    if (!string.IsNullOrWhiteSpace(lines[i])) return lines[i].Trim();
            }

            return L.K("music_no_lyrics");
        }

        private string LyricInfoText()
        {
            LyricSheet sheet = _module.Sheet;
            if (sheet == null || (!sheet.HasText && !sheet.HasPlainText))
                return L.K("music_no_lyrics");

            string language;
            if (sheet.FromEmbedded) language = L.K("music_lyrics_embedded");
            else if (sheet.UsedLanguage == Lyrics.Chinese) language = "中文";
            else if (sheet.UsedLanguage == Lyrics.English) language = "English";
            else language = L.K("music_lyrics_generic");

            if (sheet.UsedFallback) language += " · " + L.K("music_lyrics_fallback");

            string text = L.K("music_lyrics") + "  " + language;
            if (!sheet.HasText && sheet.HasPlainText)
                text += "  ·  " + L.K("music_lyrics_no_timeline");
            else if (_module.LineIndex >= 0)
                text += "  ·  " + L.K("music_channel_label") + L.K(_module.Speech.StatusKey());
            return text;
        }

        private static string FormatTime(float seconds)
        {
            if (seconds < 0f) seconds = 0f;
            int total = Mathf.FloorToInt(seconds);
            int minutes = total / 60;
            int rest = total % 60;
            return minutes.ToString("00") + ":" + rest.ToString("00");
        }

        // ───────────────────────────── 输入 ─────────────────────────────

        /// <summary>当前指针（GUI 坐标：原点左上、y 向下），由 Input.mousePosition 换算；与 Event.current.mousePosition 同量纲。</summary>
        private static Vector2 Pointer()
        {
            Vector3 p = Input.mousePosition;
            return new Vector2(p.x, Screen.height - p.y);
        }

        private bool Clicked(Rect area)
        {
            Event current = Event.current;
            if (current == null || current.type != EventType.MouseDown || current.button != 0) return false;
            if (!area.Contains(_mouse)) return false;
            if (_clickFrame == Time.frameCount) return false;
            _clickFrame = Time.frameCount;
            current.Use();
            return true;
        }

        private void HandleVolumeDrag(Rect track)
        {
            Event current = Event.current;
            if (current == null) return;

            if (_dragVolume)
            {
                // 续拖 / 松手不认 MouseDrag / MouseUp 事件（理由见字段 _dragStartFrame 的注释）：
                // 按住与否看 Input，位置取 Pointer()（指针移出窗口也继续跟随）。
                if (current.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _dragVolume = false;
                    _dragStartFrame = -1;
                    return;
                }
                _module.SetVolume(Mathf.Clamp01((Pointer().x - track.x) / Mathf.Max(1f, track.width)));
                if (current.type == EventType.MouseDrag || current.type == EventType.MouseDown) current.Use();
                return;
            }

            if (current.type != EventType.MouseDown || current.button != 0) return;

            Rect hit = new Rect(track.x, track.y - track.height, track.width, track.height * 3f);
            if (!hit.Contains(_mouse)) return;

            _dragVolume = true;
            _dragStartFrame = Time.frameCount;
            _module.SetVolume(Mathf.Clamp01((Pointer().x - track.x) / Mathf.Max(1f, track.width)));
            current.Use();
        }

        private void HandleDrag(Rects r)
        {
            Event current = Event.current;
            if (current == null) return;

            if (_dragging)
            {
                // 续拖 / 松手不认 MouseDrag / MouseUp 事件（理由见字段 _dragStartFrame 的注释）。
                if (current.type == EventType.MouseUp || (Time.frameCount != _dragStartFrame && !Input.GetMouseButton(0)))
                {
                    _dragging = false;
                    _dragStartFrame = -1;
                    _dirty = true;
                    SaveConfig();
                    return;
                }
                Vector2 pointer = Pointer();
                _x = pointer.x - _grab.x;
                _y = pointer.y - _grab.y;
                if (current.type == EventType.MouseDrag || current.type == EventType.MouseDown) current.Use();
                return;
            }

            if (current.type != EventType.MouseDown || current.button != 0) return;
            if (r.Close.Contains(_mouse)) return;
            if (!r.Title.Contains(_mouse)) return;

            _dragging = true;
            _dragStartFrame = Time.frameCount;
            _grab = Pointer() - new Vector2(_x, _y);
            current.Use();
        }

        /// <summary>快捷键刚在本帧打开窗口时，不让同一个按键再触发空格播放或 Esc 关窗。</summary>
        internal void SuppressKeysThisFrame()
        {
            _suppressKeysFrame = Time.frameCount;
        }

        /// <summary>Esc 关窗；空格播放/暂停（窗口打开时游戏键位已被阻断，走 Input 才一定收得到）。</summary>
        private void HandleKeys()
        {
            if (_keyFrame == Time.frameCount || _suppressKeysFrame == Time.frameCount) return;

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                _keyFrame = Time.frameCount;
                Close();
                return;
            }

            if (Input.GetKeyDown(KeyCode.Space))
            {
                _keyFrame = Time.frameCount;
                _module.TogglePlayPause();
            }
        }

        // ───────────────────────────── 持久化 ─────────────────────────────

        private void BindConfig()
        {
            LivePlugin plugin = LivePlugin.Instance;
            _config = plugin == null ? null : plugin.Config;
            if (_config == null) return;

            _xEntry = _config.Bind(Section, "musicwindow.x", DefaultX(), "音乐窗口 X 坐标（像素）");
            _yEntry = _config.Bind(Section, "musicwindow.y", DefaultY(), "音乐窗口 Y 坐标（像素）");
            _x = _xEntry.Value;
            _y = _yEntry.Value;
        }

        private static float DefaultX()
        {
            return Mathf.Max(0f, (Screen.width - WidthBase * Theme.Scale) * 0.5f);
        }

        private static float DefaultY()
        {
            return Mathf.Max(0f, (Screen.height - 330f * Theme.Scale) * 0.32f);
        }

        private void SaveConfig()
        {
            if (_config == null || !_dirty)
            {
                _dirty = false;
                return;
            }

            _dirty = false;
            try
            {
                if (_xEntry != null) _xEntry.Value = _x;
                if (_yEntry != null) _yEntry.Value = _y;
                _config.Save();
            }
            catch (Exception exception)
            {
                LogOnce(exception);
            }
        }

        private void LogOnce(Exception exception)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            LivePlugin.Log?.LogError("[MusicWindow] " + exception);
        }
    }
}
