using Live.Core;
using Live.GUI;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 人生修改器（Player 分类，默认关闭）：把玩家全部可调属性与器官做成一个可编辑窗口。
    ///
    /// 模块本体只做三件事：打开/关闭 <see cref="LifeEditorWindow"/>、把「自动刷新」开关同步过去、跟随模块开关收起窗口。
    /// 另加 window_key 窗口快捷键（OnUpdate 轮询；模块启用时才跑，CapturingKey/文本编辑期间不触发，与模块 Bind 同键只记一次日志）。
    /// 字段清单、值域钳制与日志都在 Live/GUI/LifeEditorWindow.cs（躯干 21 项来自 Live/Modules/Player/BodyFields.cs
    /// 的同一张表，器官来自 Body::limbs 的每个 Limb，技能与经验来自 Body::skills）。
    /// </summary>
    public sealed class LifeEditor : ModuleBase
    {
        private readonly BoolSetting _autoRefresh;
        private readonly KeybindSetting _windowKey;
        private bool _windowKeyConflictLogged;

        public LifeEditor()
        {
            Add(new ActionSetting("open", () => L.K("life_editor_open"), () => LifeEditorWindow.Instance.Toggle()));
            _autoRefresh = Add(new BoolSetting("auto_refresh", L.K("life_editor_auto_refresh"), true));
            _autoRefresh.Changed += ApplyAutoRefresh;
            _windowKey = Add(new KeybindSetting("window_key", L.K("life_editor_window_key"), KeyCode.None));
        }

        public override string Name => "LifeEditor";

        public override string DisplayName => L.K("life_editor");

        public override string Description => L.K("tooltip_life_editor");

        public override ModuleCategory Category => ModuleCategory.Player;

        public override void OnEnable()
        {
            // 配置恢复不会触发 Changed，所以开关打开时再显式同步一次。
            ApplyAutoRefresh();

            // 只在游戏内自动弹出：主菜单弹窗会把输入闩打开、挡住菜单按钮。
            // 主菜单里仍可用设置弹层的「打开 / 收起编辑器」（窗口只显示未进入游戏的提示）。
            if (PlayerUtil.PlayerBody != null) LifeEditorWindow.Instance.Open();
        }

        public override void OnDisable()
        {
            LifeEditorWindow.Instance.Close();
        }

        public override void OnUpdate()
        {
            TickWindowHotkey();
        }

        /// <summary>
        /// 窗口快捷键：OnUpdate 只在模块 Running 时被 ModuleManager.UpdateAll 调用，所以模块关闭时不轮询。
        /// CapturingKey 同时覆盖改键捕获与文本编辑（ClickGuiManager.cs:115），这两种状态下不触发。
        /// 与模块 Bind 同键：只记一次日志并让 Bind 生效，不触发窗口开关。
        /// </summary>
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
                    PlayerLog.Info("LifeEditor window hotkey conflicts with module bind: " + key);
                }
                return;
            }

            _windowKeyConflictLogged = false;
            LifeEditorWindow.Instance.Toggle();
        }

        private void ApplyAutoRefresh()
        {
            LifeEditorWindow.AutoRefresh = _autoRefresh.Value;
        }
    }
}
