// 共享的 IMGUI 原生文本输入组件（中文输入法/IME）。
//
// 由来：「输入法测试」窗口实测只有 Unity IMGUI 原生 GUI.TextField 能接中文输入法（ImeTestWindow 方案 b）。
// 这里把方案 b 做成一个通用小部件：调用方在编辑态的同一 rect 上调用 Field(...)，由 Unity 自己画文字、
// 选区、光标与 IME 预编辑/候选窗；调用方只负责在底下画主题框（Draw.Fill/Border）并在提交/取消时调 Release()。
//
// 关键约定：
//   · 控件名 id 必须稳定且全局唯一（GUI.SetNextControlName 用它做跨事件的控制 ID 映射，Layout/Repaint 不一致会丢焦点）。
//   · 进入编辑时调用方把 focusRequested 置 true 并传 ref；首次画完 TextField 后由本组件调用一次 GUI.FocusControl(id)。
//   · 编辑结束后调用 Release()（GUIUtility.keyboardControl = 0 + GUI.FocusControl(null)）失焦。
//   · GUI.color / GUI.contentColor / GUI.backgroundColor 先存后恢复，绝不影响外面的手绘控件。
//   · 任何异常先在内部吞掉并记一条日志、把组件标成不可用（Available=false），调用方据此退回旧的 Event.character 自绘路径。

using System;
using UnityEngine;
using UGUI = UnityEngine.GUI;
using UGUIUtility = UnityEngine.GUIUtility;

namespace Live.GUI
{
    internal static class ImeTextInput
    {
        private static GUIStyle _style;
        private static int _styleSize = -1;
        private static int _stylePadLeft = -1;
        private static int _stylePadRight = -1;
        private static int _stylePadY = -1;
        private static string _focusedId;      // 最后一次请求/确认过的控件名（非空 = 本组件认为它占着键盘焦点）
        private static bool _disabled;         // IMGUI 抛过一次异常：本局不再使用，调用方退回旧路径
        private static bool _releasePending;   // 在 OnGUI 之外调用 Release()：留到下一次 OnGUI 里清键盘焦点
        private static bool _errorLogged;
        private const string LogKey = "ImeTextInput";

        /// <summary>IMGUI 原生输入当前是否可用（未抛过异常）。</summary>
        internal static bool Available => !_disabled;

        /// <summary>输入法是否正在组合（预编辑）中：组合期间的 Enter/Esc 属于输入法，不能拿来提交/取消。</summary>
        internal static bool IsComposing()
        {
            try { return !string.IsNullOrEmpty(Input.compositionString); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// 在 rect 处画 IMGUI 原生 TextField 并同步文本。
        ///   id            稳定且全局唯一的控件名（如 "Live.Settings.Module/key"）。
        ///   rect          GUI 坐标（与 OnGUI 同一坐标系，含 BeginGroup 的组坐标）。
        ///   text          当前文本。
        ///   active        是否处于编辑态；false 时不会绘制，只在本控件上次占着焦点时释放焦点。
        ///   focusRequested 首次进入编辑时为 true，本组件 FocusControl 后清零。
        ///   maxLength     大于 0 时透传给 GUI.TextField 的 maxLength。
        /// 返回 TextField 处理后的文本（未变化时等于传入值；不可用/异常时原样返回）。
        /// </summary>
        internal static string Field(string id, Rect rect, string text, bool active, ref bool focusRequested, int maxLength = 0)
        {
            string value = text ?? string.Empty;
            if (string.IsNullOrEmpty(id)) return value;

            if (!active)
            {
                if (_focusedId == id) Release();
                return value;
            }

            if (_disabled) return value;

            try
            {
                if (_releasePending) Flush();

                GUIStyle style = Style();
                Color prevColor = UGUI.color;
                Color prevContent = UGUI.contentColor;
                Color prevBackground = UGUI.backgroundColor;
                UGUI.color = Color.white;
                UGUI.contentColor = Color.white;
                UGUI.backgroundColor = Color.white;
                try
                {
                    UGUI.SetNextControlName(id);
                    string next;
                    if (maxLength > 0)
                    {
                        next = style != null
                            ? UGUI.TextField(rect, value, maxLength, style)
                            : UGUI.TextField(rect, value, maxLength);
                    }
                    else
                    {
                        next = style != null
                            ? UGUI.TextField(rect, value, style)
                            : UGUI.TextField(rect, value);
                    }

                    // 首次进入（或焦点被系统拿走过）才重新聚焦：Unity 在控件拿到 keyboardControl 的那趟
                    // 会 OnFocus → SelectAll（单行），所以进入编辑时默认全选，随后点击框内即可定位光标。
                    if (focusRequested || _focusedId != id || UGUIUtility.keyboardControl == 0)
                    {
                        UGUI.FocusControl(id);
                        _focusedId = id;
                        focusRequested = false;
                    }
                    return next ?? string.Empty;
                }
                finally
                {
                    UGUI.color = prevColor;
                    UGUI.contentColor = prevContent;
                    UGUI.backgroundColor = prevBackground;
                }
            }
            catch (Exception exception)
            {
                _disabled = true;
                Release();
                LogOnce(exception);
                return value;
            }
        }

        /// <summary>该控件名当前是否真的占着 IMGUI 键盘焦点（GUI.GetNameOfFocusedControl）。调用方用它决定
        /// 是否把按键让给 TextField；返回 false 时（焦点没交接成功）退回旧的 Event.character 路径。</summary>
        internal static bool HasFocus(string id)
        {
            if (string.IsNullOrEmpty(id) || _disabled) return false;
            try { return string.Equals(UGUI.GetNameOfFocusedControl(), id, StringComparison.Ordinal); }
            catch (Exception) { return false; }
        }

        /// <summary>该 id 不再编辑时调用：若它正是当前 IMGUI 焦点就释放（不干扰别的控件）。</summary>
        internal static void Blur(string id)
        {
            if (!string.IsNullOrEmpty(id) && _focusedId == id) Release();
        }

        /// <summary>结束编辑：清 keyboardControl 并取消 FocusControl，Unity 的 TextEditor 随之 OnLostFocus。</summary>
        internal static void Release()
        {
            _focusedId = null;
            // keyboardControl 是原生静态属性，Update 里（Event.current == null）也能清；FocusControl(null)
            // 只能在 OnGUI 内调用，所以那种情况下记一个 pending，由下一次 OnGUI 的 Flush() 补上。
            try
            {
                if (UGUIUtility.keyboardControl != 0) UGUIUtility.keyboardControl = 0;
            }
            catch (Exception) { }
            if (Event.current == null)
            {
                _releasePending = true;
                return;
            }
            _releasePending = false;
            try { UGUI.FocusControl(null); } catch (Exception) { }
        }

        /// <summary>OnGUI 入口调用：补上在 OnGUI 之外（Update）Release 时没能做的 FocusControl(null)。</summary>
        internal static void Flush()
        {
            if (!_releasePending || Event.current == null) return;
            _releasePending = false;
            try { UGUI.FocusControl(null); } catch (Exception) { }
        }

        private static GUIStyle Style()
        {
            int size = GuiStyles.BaseSize;
            int padLeft = Mathf.Max(0, Mathf.RoundToInt(Theme.Padding));
            int padRight = Mathf.Max(0, Mathf.RoundToInt(Theme.Padding * 2f));
            int padY = Mathf.Max(0, Mathf.RoundToInt(Theme.TextInset));
            if (_style != null && _styleSize == size && _stylePadLeft == padLeft
                && _stylePadRight == padRight && _stylePadY == padY) return _style;

            GUIStyle skin = UGUI.skin != null ? UGUI.skin.textField : null;
            GUIStyle style = skin != null ? new GUIStyle(skin) : new GUIStyle();
            style.fontSize = size;
            Font font = GuiStyles.GetFont(size);
            if (font != null) style.font = font;
            style.wordWrap = false;
            style.alignment = TextAnchor.MiddleLeft;
            style.richText = false;
            style.clipping = TextClipping.Clip;
            // 文本左右内缩由 style.padding 负责（TextEditor 的 viewRect/光标坐标都扣 padding），
            // 这样调用方直接把整个输入框矩形传给 TextField：框内任何位置点击都能被 IMGUI 接住并定位光标。
            style.padding = new RectOffset(padLeft, padRight, padY, padY);
            style.margin = new RectOffset(0, 0, 0, 0);
            style.border = new RectOffset(0, 0, 0, 0);

            // 皮肤自带的输入框底图一律去掉：主题框由调用方用 Draw.Fill/Border 在下面画，
            // IMGUI 只负责文字、选区、光标与 IME 预编辑的绘制。
            style.normal.background = null;
            style.hover.background = null;
            style.active.background = null;
            style.focused.background = null;
            style.onNormal.background = null;
            style.onHover.background = null;
            style.onActive.background = null;
            style.onFocused.background = null;

            // 每个状态的文字色都设白色：颜色由外层 GUI.color（已恢复默认）决定，和 Draw 原语的白样式一致。
            style.normal.textColor = Color.white;
            style.hover.textColor = Color.white;
            style.active.textColor = Color.white;
            style.focused.textColor = Color.white;
            style.onNormal.textColor = Color.white;
            style.onHover.textColor = Color.white;
            style.onActive.textColor = Color.white;
            style.onFocused.textColor = Color.white;

            _style = style;
            _styleSize = size;
            _stylePadLeft = padLeft;
            _stylePadRight = padRight;
            _stylePadY = padY;
            return style;
        }

        private static void LogOnce(Exception exception)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            try { LivePlugin.Log?.LogError("[" + LogKey + "] " + exception); }
            catch (Exception) { }
        }
    }
}