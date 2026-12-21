// ClickGuiManager 分部：窗口构造与默认位置、WindowState 绑定、置顶、折叠/展开、重置位置、
// 外观设置对象（缩放/不透明度/强调色/滚轮反转/隐藏 HUD/语言）及其事件处理器、语言重建登记。

using System.Collections.Generic;
using BepInEx.Configuration;
using Live.Core;
using Live.GUI.Hud;
using UnityEngine;

namespace Live.GUI
{
    public sealed partial class ClickGuiManager
    {
        private sealed class WindowState
        {
            internal ConfigEntry<float> X;
            internal ConfigEntry<float> Y;
            internal ConfigEntry<bool> Collapsed;
            internal ConfigEntry<float> Scroll;
        }

        /// <summary>建全部窗口：先按 ModuleCategory.All 建分类窗口，再建「界面设置」窗口（ctor 在 BindAppearance 之后调用）。</summary>
        private void BuildWindows()
        {
            DebugBuffer.EnsureHooked();   // 调试面板的数据源在 Awake 阶段就接上，尽力留住启动后的日志

            for (int i = 0; i < ModuleCategory.All.Count; i++)
            {
                ModuleCategory category = ModuleCategory.All[i];
                Vector2 position = DefaultPosition(category);
                _windows.Add(new GuiWindow(category, position.x, position.y));
                _states[category.Id] = BindState(category.Id, position.x, position.y);
            }

            Vector2 interfacePosition = DefaultInterfacePosition();
            _interfaceWindow = new GuiWindow(InterfaceWindowId, L.K("interface"),
                AppearanceSettings(), AppearanceActions(), interfacePosition.x, interfacePosition.y);
            _windows.Add(_interfaceWindow);
            _states[InterfaceWindowId] = BindState(InterfaceWindowId, interfacePosition.x, interfacePosition.y);
        }

        /// <summary>分类窗口的默认位置（网格排列，随缩放重算）。</summary>
        private static Vector2 DefaultPosition(ModuleCategory category)
        {
            int index = 0;
            for (int i = 0; i < ModuleCategory.All.Count; i++)
            {
                if (!ReferenceEquals(ModuleCategory.All[i], category)) continue;
                index = i;
                break;
            }

            float x = Theme.LayoutMargin + (index % Columns) * (Theme.WindowWidth + Theme.WindowGap);
            float y = Theme.LayoutTop + (index / Columns) * Theme.ColumnPitch;
            return new Vector2(x, y);
        }

        /// <summary>界面设置窗口默认停在右上角。</summary>
        private static Vector2 DefaultInterfacePosition()
        {
            float x = Mathf.Max(0f, Screen.width - Theme.WindowWidth - Theme.LayoutMargin);
            return new Vector2(x, Theme.LayoutTop);
        }

        private WindowState BindState(string id, float x, float y)
        {
            WindowState state = new WindowState();
            if (_config == null) return state;

            string prefix = id + ".";
            state.X = _config.Bind(Section, prefix + "X", x, "窗口左上角 X（像素）");
            state.Y = _config.Bind(Section, prefix + "Y", y, "窗口左上角 Y（像素）");
            state.Collapsed = _config.Bind(Section, prefix + "Collapsed", false, "标题栏是否折叠");
            state.Scroll = _config.Bind(Section, prefix + "Scroll", 0f, "内容滚动位置（像素）");
            return state;
        }

        /// <summary>被点击的窗口在下一帧移到绘制顺序末尾（置顶）。</summary>
        private void PromotePendingTop()
        {
            if (_pendingTop == null) return;
            _windows.Remove(_pendingTop);
            _windows.Add(_pendingTop);
            _pendingTop = null;
        }

        private void ResetWindowPositions()
        {
            for (int i = 0; i < _windows.Count; i++)
            {
                GuiWindow window = _windows[i];
                Vector2 position = window.IsCategory ? DefaultPosition(window.Category) : DefaultInterfacePosition();
                window.X = position.x;
                window.Y = position.y;
                window.Scroll = 0f;
            }
        }

        /// <summary>「全部折叠/全部展开」只作用于分类窗口，否则设置窗口自身收起后就点不到展开了。</summary>
        private void SetCollapsedAll(bool collapsed)
        {
            for (int i = 0; i < _windows.Count; i++)
            {
                if (!_windows[i].IsCategory) continue;
                _windows[i].Collapsed = collapsed;
            }
        }

        // ───────────────────────────── 外观设置对象 ─────────────────────────────

        /// <summary>外观设置对象（构造时创建一次；标签按当前语言立即求值）。</summary>
        private void CreateAppearanceSettings()
        {
            _scaleSetting = new SliderSetting("Scale", L.K("scale"),
                Theme.Scale, Theme.MinScale, Theme.MaxScale, 2, "x");
            _opacitySetting = new SliderSetting("Opacity", L.K("opacity"),
                Theme.Opacity, Theme.MinOpacity, Theme.MaxOpacity, 2);
            _accentSetting = new ColorSetting("Accent", L.K("accent"), Theme.UserAccent);
            _languageEntry = LivePlugin.LanguageEntry;
            _languageSetting = new EnumSetting("Language", L.K("language"),
                new[] { "中文", "English" });
            _languageSetting.Index = _languageEntry != null && _languageEntry.Value == 1 ? 1 : 0;
            _scrollInvertSetting = new BoolSetting("ScrollInvert", L.K("invert_scroll_wheel"), false);
            _hideHudSetting = new BoolSetting("HideHudOutsideGame",
                L.K("hide_hud_outside_game"), HudLayer.HideOutsideGame);
        }

        private IReadOnlyList<Live.Core.Setting> AppearanceSettings()
        {
            return new Live.Core.Setting[]
            {
                _scaleSetting, _opacitySetting, _accentSetting, _scrollInvertSetting, _hideHudSetting, _languageSetting
            };
        }

        private IReadOnlyList<GuiAction> AppearanceActions()
        {
            return new[]
            {
                new GuiAction(() => L.K("debug"), DebugPanel.Toggle),
                new GuiAction(() => L.K("moduledebug_title"), () => _moduleDebug.Toggle()),
                new GuiAction(() => L.K("ime_test"), ImeTestWindow.Toggle),
                new GuiAction(() => L.K("reset_window_positions"), ResetWindowPositions),
                new GuiAction(() => L.K("collapse_all"), () => SetCollapsedAll(true)),
                new GuiAction(() => L.K("expand_all"), () => SetCollapsedAll(false))
            };
        }

        private void OnScaleChanged()
        {
            float value = _scaleSetting.ValueF;
            float snapped = Mathf.Clamp(Mathf.Round(value / ScaleStep) * ScaleStep, Theme.MinScale, Theme.MaxScale);
            if (Mathf.Abs(snapped - value) > 1e-4f) _scaleSetting.Value = snapped; // 触发一次 Changed 后稳定

            Theme.ApplyScale(snapped);
            MarkAppearanceDirty();
        }

        private void OnOpacityChanged()
        {
            Theme.ApplyOpacity(_opacitySetting.ValueF);
            MarkAppearanceDirty();
        }

        private void OnAccentChanged()
        {
            Theme.ApplyAccent(_accentSetting.Value);
            MarkAppearanceDirty();
        }

        private void OnScrollInvertChanged()
        {
            MarkAppearanceDirty();
        }

        /// <summary>
        /// 语言选择改变。设置项标签与窗口标题都是构造时由 L.T() 得到的字符串，
        /// 就地刷新是不可能的——只能换语言后重建模块与窗口，因此这里只登记意图，
        /// 由 Plugin 在下一帧统一执行（重建要动 ModuleManager/ConfigStore，不能在渲染中做）。
        /// </summary>
        private void OnLanguageChanged()
        {
            bool english = _languageSetting.Index == 1;
            if ((L.Language == L.Lang.English) == english) return;

            if (_languageEntry != null)
            {
                _languageEntry.Value = english ? 1 : 0;
                if (_config != null) _config.Save();
            }

            _languageReloadEnglish = english;
            _languageReloadPending = true;
        }

        /// <summary>Plugin 取走一次待执行的语言重建（无待办时返回 false）。</summary>
        internal bool TakeLanguageReload(out bool english)
        {
            english = _languageReloadEnglish;
            if (!_languageReloadPending) return false;
            _languageReloadPending = false;
            return true;
        }

        private void OnHideHudChanged()
        {
            HudLayer.HideOutsideGame = _hideHudSetting.Value;
            MarkAppearanceDirty();
        }
    }
}
