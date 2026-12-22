// ClickGuiManager 分部：输入路由（HandleInput）、命中测试、光标锁定/还原、键盘（键位捕获 + 文本编辑）、剪贴板。

using System;
using Live.Core;
using UnityEngine;

namespace Live.GUI
{
    public sealed partial class ClickGuiManager
    {
        public void HandleInput()
        {
            try
            {
                if (Visible) ApplyCursor();

                // 键位捕获期间的按键交给 OnGUI 处理（缩进 HandleKeyboard），这里不抢。
                if (_ctx.Capture != CaptureKind.None) return;

                // 开关键始终生效——包括文本编辑期间，否则输入框会把玩家困在 GUI 里。
                if (_openKey != KeyCode.None && Input.GetKeyDown(_openKey)) Toggle();
            }
            catch (Exception exception)
            {
                if (_inputErrorLogged) return;
                _inputErrorLogged = true;
                LogError("ClickGUI 输入处理异常: " + exception);
            }
        }

        /// <summary>鼠标命中的窗口：拖拽滑条期间锁定在拖拽窗口，否则取最上层窗口。</summary>
        private GuiWindow FindTarget(GuiContext ctx)
        {
            if (ctx.DragSlider != null && ctx.DragWindow != null) return ctx.DragWindow;
            for (int i = _windows.Count - 1; i >= 0; i--)
                if (_windows[i].Contains(ctx.Mouse)) return _windows[i];
            return null;
        }

        /// <summary>
        /// 指针是否落在 ClickGUI 当前绘制、可交互的窗口上（HUD 悬浮窗的「点击不穿透」门禁用）。
        /// 只读。命中口径与 <see cref="FindTarget"/> 一致：窗口 Bounds 包含该点即算。
        /// 折叠窗口不排除：折叠后仍画着标题栏（Bounds 高度 = 标题栏高度），点它命中的是 ClickGUI 而不是下面的 HUD。
        /// 另查「模块调试」浮窗：它不在 _windows 里，但画在普通窗口之上且自己吃鼠标。
        /// </summary>
        internal bool IsPointerOverWindow(Vector2 screenPos)
        {
            if (!Visible) return false;
            for (int i = _windows.Count - 1; i >= 0; i--)
            {
                Rect bounds = _windows[i].Bounds;
                if (bounds.width > 0f && bounds.height > 0f && bounds.Contains(screenPos)) return true;
            }
            if (_moduleDebug != null && _moduleDebug.Contains(screenPos)) return true;
            return false;
        }

        // ───────────────────────────── 光标 ─────────────────────────────

        private static void ApplyCursor()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        private void RestoreCursor()
        {
            if (!_cursorSaved) return;
            _cursorSaved = false;
            Cursor.lockState = _savedLockState;
            Cursor.visible = _savedCursorVisible;
        }

        // ───────────────────────────── 键盘 ─────────────────────────────

        /// <summary>
        /// 捕获期间接受键盘与鼠标键：以前只认 KeyDown，所以中键/侧键这类鼠标键永远绑不上
        /// （用户反馈「中键绑定不了」就是这个）。MouseDown 与启动捕获同帧时要忽略——否则
        /// 点住键位行的那一下会被当成要绑的键。
        /// </summary>
        private static KeyCode CaptureKeyFrom(Event e)
        {
            if (e.type == EventType.KeyDown) return e.keyCode;
            if (e.type == EventType.MouseDown)
            {
                switch (e.button)
                {
                    case 0: return KeyCode.Mouse0;
                    case 1: return KeyCode.Mouse1;
                    case 2: return KeyCode.Mouse2;
                    case 3: return KeyCode.Mouse3;
                    case 4: return KeyCode.Mouse4;
                    default: return KeyCode.None;
                }
            }
            return KeyCode.None;
        }

        private void HandleKeyboard(Event e)
        {
            if (_ctx.Capture != CaptureKind.None)
            {
                KeyCode key = CaptureKeyFrom(e);
                if (key == KeyCode.None) return;
                if (e.type == EventType.MouseDown && _ctx.CaptureFrame == Time.frameCount) return;

                e.Use();

                if (_ctx.Capture == CaptureKind.OpenKey)
                {
                    // 开关键捕获：ESC 仍是「取消」——开关键一旦设成 None，GUI 就再也打不开（仓库里没有第二个入口）。
                    if (key == KeyCode.Escape)
                    {
                        _ctx.Capture = CaptureKind.None;
                        _ctx.CaptureTarget = null;
                        return;
                    }

                    _openKey = key;
                    if (_openKeyEntry != null)
                    {
                        _openKeyEntry.Value = (int)key;
                        if (_config != null) _config.Save();
                    }
                }
                else if (_ctx.CaptureTarget != null)
                {
                    // 模块键位捕获：ESC = 解绑（KeybindSetting.Value 本来就允许 KeyCode.None）。
                    _ctx.CaptureTarget.Value = key == KeyCode.Escape ? KeyCode.None : key;
                }

                _ctx.Capture = CaptureKind.None;
                _ctx.CaptureTarget = null;
                return;
            }

            // 隐藏项不再吃键盘：父开关把正在编辑的设置项隐藏时（模块代码直接改父项），放弃这次编辑。
            if (_ctx.EditTarget != null && !_ctx.EditTarget.IsVisible()) CancelEdit();

            if (e.type != EventType.KeyDown) return;

            if (_ctx.EditTarget == null)
            {
                // 没有捕获、也不在编辑：ESC 直接关掉 GUI（与开关键等价）。
                // 捕获态（上方）与编辑态（下方）都各自消费 ESC，不会被这里截走。
                if (e.keyCode == KeyCode.Escape)
                {
                    e.Use();
                    Toggle();
                }
                return;
            }

            // 编辑态走 IMGUI 原生 TextField（中文输入法）时：字符、退格、方向键、Ctrl+A/V 全部交给
            // Unity 的 TextField 自己处理（它在同一趟稍后绘制时收到这个 KeyDown），这里只截 Enter 提交 /
            // Esc 取消。输入法组合期间（Input.compositionString 非空）连这两个键也不能碰——那是输入法的
            // 选字/取消键，必须原样放行。
            if (_ctx.EditIme && ImeTextInput.Available && _ctx.EditImeFocused)
            {
                if (ImeTextInput.IsComposing()) return;
                if (e.keyCode == KeyCode.Escape)
                {
                    CancelEdit();
                    e.Use();
                    return;
                }
                if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)
                {
                    CommitEdit();
                    e.Use();
                    return;
                }
                return;
            }

            if (e.control || e.command)
            {
                // 旧自绘兜底路径：IMGUI 的 char 事件带不来中文，粘贴必须走系统剪贴板这条独立通道。
                if (e.keyCode == KeyCode.A)
                {
                    SelectAll = true;
                    e.Use();
                    return;
                }
                if (e.keyCode == KeyCode.V)
                {
                    PasteClipboard();
                    e.Use();
                    return;
                }
            }

            // 光标索引：0..EditBuffer.Length。插入/删除都发生在 caret 处，方向键在这里移动它。
            string buffer = _ctx.EditBuffer ?? string.Empty;
            int caret = Mathf.Clamp(_ctx.EditCaret, 0, buffer.Length);

            switch (e.keyCode)
            {
                case KeyCode.Escape:
                    // 取消编辑：丢弃缓冲区，不写回 Setting.Value（滑条也保持原值）。
                    CancelEdit();
                    e.Use();
                    return;
                case KeyCode.Return:
                case KeyCode.KeypadEnter:
                    CommitEdit();
                    e.Use();
                    return;
                case KeyCode.LeftArrow:
                    // 全选时按方向键 = 收拢选区（左=行首、右=行尾），与系统输入框一致。
                    _ctx.EditCaret = SelectAll ? 0 : Mathf.Max(0, caret - 1);
                    SelectAll = false;
                    e.Use();
                    return;
                case KeyCode.RightArrow:
                    _ctx.EditCaret = SelectAll ? buffer.Length : Mathf.Min(buffer.Length, caret + 1);
                    SelectAll = false;
                    e.Use();
                    return;
                case KeyCode.Home:
                    _ctx.EditCaret = 0;
                    SelectAll = false;
                    e.Use();
                    return;
                case KeyCode.End:
                    _ctx.EditCaret = buffer.Length;
                    SelectAll = false;
                    e.Use();
                    return;
                case KeyCode.Delete:
                    // Delete 删光标右侧那个字；全选时等同清空。
                    if (SelectAll)
                    {
                        _ctx.EditBuffer = string.Empty;
                        _ctx.EditCaret = 0;
                        SelectAll = false;
                    }
                    else if (caret < buffer.Length)
                    {
                        _ctx.EditBuffer = buffer.Remove(caret, 1);
                    }
                    e.Use();
                    return;
                case KeyCode.Backspace:
                    // 全选状态下第一次退格 = 清空整行。
                    if (SelectAll)
                    {
                        _ctx.EditBuffer = string.Empty;
                        _ctx.EditCaret = 0;
                        SelectAll = false;
                    }
                    else if (caret > 0)
                    {
                        _ctx.EditBuffer = buffer.Remove(caret - 1, 1);
                        _ctx.EditCaret = caret - 1;
                    }
                    e.Use();
                    return;
            }

            char c = e.character;
            if (c == '\0' || char.IsControl(c)) return;
            InsertText(c.ToString());
            e.Use();
        }

        /// <summary>编辑态插入：全选先清空，然后插在光标处并把光标右移（粘贴也走这里）。</summary>
        private void InsertText(string insert)
        {
            if (string.IsNullOrEmpty(insert)) return;
            string buffer = _ctx.EditBuffer ?? string.Empty;
            int caret = Mathf.Clamp(_ctx.EditCaret, 0, buffer.Length);
            if (SelectAll)
            {
                buffer = string.Empty;
                caret = 0;
                SelectAll = false;
            }
            _ctx.EditBuffer = buffer.Substring(0, caret) + insert + buffer.Substring(caret);
            _ctx.EditCaret = caret + insert.Length;
        }

        /// <summary>点击到别处：提交正在编辑的值（文本/滑条数值）、取消未完成的键位捕获。</summary>
        private void HandleClickAway(Event e)
        {
            if (e.type != EventType.MouseDown) return;
            if (Time.frameCount == _ctx.EditFrame && Time.frameCount == _ctx.CaptureFrame) return;

            // 点在自己正在编辑的输入框上不提交：交给 IMGUI TextField 定位光标/选区，否则每次点击都会
            // 先把缓冲区提交再按 Enter 重新开编辑（输入到一半的非法数值会被丢弃）。
            if (_ctx.EditTarget != null && Time.frameCount != _ctx.EditFrame && !_ctx.EditFieldScreen.Contains(_ctx.Mouse))
                CommitEdit();
            if (_ctx.Capture != CaptureKind.None && Time.frameCount != _ctx.CaptureFrame)
            {
                _ctx.Capture = CaptureKind.None;
                _ctx.CaptureTarget = null;
            }
        }

        /// <summary>
        /// 提交编辑：TextSetting 原样写回文本；SliderSetting 走 SetFromText（非数字保持原值、
        /// 越界由 Value 的 setter 钳到 [Min, Max]）。两条路径都不会抛出。
        /// </summary>
        private void CommitEdit()
        {
            Live.Core.Setting target = _ctx.EditTarget;
            string buffer = _ctx.EditBuffer ?? string.Empty;
            if (target is TextSetting text) text.Value = buffer;
            else if (target is SliderSetting slider) slider.SetFromText(buffer);

            CancelEdit();
        }

        /// <summary>丢弃编辑态（不写回值）：Esc、隐藏、关闭 GUI 都走这里。</summary>
        private void CancelEdit()
        {
            _ctx.EditTarget = null;
            _ctx.EditBuffer = string.Empty;
            _ctx.EditCaret = 0;
            _ctx.EditIme = false;
            _ctx.EditFocusPending = false;
            _ctx.EditImeFocused = false;
            _ctx.EditFieldScreen = new Rect(0f, 0f, 0f, 0f);
            SelectAll = false;
            ImeTextInput.Release();   // IMGUI 失焦：GUIUtility.keyboardControl = 0
        }

        /// <summary>
        /// 粘贴系统剪贴板（Live 的输入框是单行，所以丢弃换行/制表符/控制字符）。
        /// GUIUtility.systemCopyBuffer 可能在特殊平台抛异常，这里只吞掉异常不写日志噪声。
        /// </summary>
        private void PasteClipboard()
        {
            string clip;
            try
            {
                clip = UnityEngine.GUIUtility.systemCopyBuffer;
            }
            catch (Exception)
            {
                return;
            }
            if (string.IsNullOrEmpty(clip)) return;

            char[] buffer = new char[clip.Length];
            int length = 0;
            for (int i = 0; i < clip.Length; i++)
            {
                char ch = clip[i];
                if (ch == '\r' || ch == '\n' || ch == '\t') continue;
                if (char.IsControl(ch)) continue;
                buffer[length++] = ch;
            }
            if (length == 0) return;

            // 粘贴落在光标处（全选时先清空），与 InsertText 同一套规则。
            InsertText(new string(buffer, 0, length));
        }
    }
}
