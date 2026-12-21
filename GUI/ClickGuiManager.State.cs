// ClickGuiManager 分部：ConfigEntry 绑定与外观设置装配（BindAppearance）、外观载入/写盘（去抖）、
// LoadState/SaveState 的实现。

using System;
using Live.Core;
using Live.GUI.Hud;
using UnityEngine;

namespace Live.GUI
{
    public sealed partial class ClickGuiManager
    {
        private void BindAppearance()
        {
            if (_config != null)
            {
                _scaleEntry = _config.Bind(Section, "Scale", 1f, "全局 GUI 缩放（0.5–2.0）");
                _opacityEntry = _config.Bind(Section, "Opacity", 0.85f, "窗口不透明度（0.3–1.0）");
                _accentEntry = _config.Bind(Section, "Accent", "#00D900", "强调色（#RRGGBB）");
                _scrollInvertEntry = _config.Bind(Section, "ScrollInvert", false, "滚轮反转（勾选后滚轮方向与列表滚动方向相反）");
                _hideHudEntry = _config.Bind(Section, "HideHudOutsideGame", true,
                    "非游戏界面隐藏 HUD（暂停/主菜单/世界生成时不画，默认开）");
                // 首次启动提示：默认 false；老版本升级（配置文件里没有这个键）同样取到默认 false → 弹窗。
                _firstRunNoticeEntry = _config.Bind(Section, "FirstRunNotice", false,
                    "初次启动的开源免费声明提示是否已确认（false 时显示弹窗；确认后写入 true）");
            }

            _firstRunNoticePending = _firstRunNoticeEntry != null && !_firstRunNoticeEntry.Value;

            CreateAppearanceSettings();

            _scaleSetting.Changed += OnScaleChanged;
            _opacitySetting.Changed += OnOpacityChanged;
            _accentSetting.Changed += OnAccentChanged;
            _languageSetting.Changed += OnLanguageChanged;
            _scrollInvertSetting.Changed += OnScrollInvertChanged;
            _hideHudSetting.Changed += OnHideHudChanged;
        }

        private void LoadAppearance()
        {
            _appearanceLocked = true;
            try
            {
                if (_scaleEntry != null) Theme.ApplyScale(_scaleEntry.Value);
                if (_opacityEntry != null) Theme.ApplyOpacity(_opacityEntry.Value);
                if (_accentEntry != null && ColorUtility.TryParseHtmlString(_accentEntry.Value, out Color accent))
                    Theme.ApplyAccent(accent);

                if (_scrollInvertEntry != null) _scrollInvertSetting.Value = _scrollInvertEntry.Value;

                if (_hideHudEntry != null)
                {
                    // 值相同时 Changed 不触发，所以这里再显式同步一次 HudLayer 的静态开关。
                    _hideHudSetting.Value = _hideHudEntry.Value;
                    HudLayer.HideOutsideGame = _hideHudEntry.Value;
                }

                _scaleSetting.Value = Theme.Scale;
                _opacitySetting.Value = Theme.Opacity;
                // 配置读写只用用户色：彩虹/节日叠加层不改写 Theme.UserAccent。
                _accentSetting.Value = Theme.UserAccent;
            }
            finally
            {
                _appearanceLocked = false;
            }
            _appearanceDirty = false;
        }

        /// <summary>把当前 Theme 外观写回 ConfigFile 段 LiveGUI（IO 异常不外泄到渲染容错计数）。</summary>
        private void FlushAppearance()
        {
            if (!_appearanceDirty || _config == null) return;
            _appearanceDirty = false;
            try
            {
                if (_scaleEntry != null) _scaleEntry.Value = Theme.Scale;
                if (_opacityEntry != null) _opacityEntry.Value = Theme.Opacity;
                if (_accentEntry != null) _accentEntry.Value = "#" + ColorUtility.ToHtmlStringRGB(Theme.UserAccent);
                if (_scrollInvertEntry != null) _scrollInvertEntry.Value = _scrollInvertSetting.Value;
                if (_hideHudEntry != null) _hideHudEntry.Value = _hideHudSetting.Value;
                _config.Save();
            }
            catch (Exception exception)
            {
                LogWarning("ClickGUI 外观设置保存失败: " + exception);
            }
        }

        private void MarkAppearanceDirty()
        {
            if (_appearanceLocked) return;
            _appearanceDirty = true;
        }

        // ───────────────────────────── 持久化实现 ─────────────────────────────

        private void LoadStateCore()
        {
            if (_config == null) return;
            try
            {
                LoadAppearance();

                for (int i = 0; i < _windows.Count; i++)
                {
                    GuiWindow window = _windows[i];
                    WindowState state;
                    if (!_states.TryGetValue(window.Id, out state) || state.X == null) continue;
                    window.X = state.X.Value;
                    window.Y = state.Y.Value;
                    window.Collapsed = state.Collapsed.Value;
                    window.Scroll = Mathf.Max(0f, state.Scroll.Value);
                }

                if (_openKeyEntry != null)
                {
                    int raw = _openKeyEntry.Value;
                    _openKey = Enum.IsDefined(typeof(KeyCode), raw) ? (KeyCode)raw : KeyCode.RightShift;
                }
            }
            catch (Exception exception)
            {
                LogWarning("ClickGUI 状态载入失败: " + exception);
            }
        }

        private void SaveStateCore()
        {
            if (_config == null) return;
            try
            {
                FlushAppearance();

                for (int i = 0; i < _windows.Count; i++)
                {
                    GuiWindow window = _windows[i];
                    WindowState state;
                    if (!_states.TryGetValue(window.Id, out state) || state.X == null) continue;
                    state.X.Value = window.X;
                    state.Y.Value = window.Y;
                    state.Collapsed.Value = window.Collapsed;
                    state.Scroll.Value = window.Scroll;
                }

                if (_openKeyEntry != null) _openKeyEntry.Value = (int)_openKey;
                _config.Save();
            }
            catch (Exception exception)
            {
                LogWarning("ClickGUI 状态保存失败: " + exception);
            }
        }
    }
}
