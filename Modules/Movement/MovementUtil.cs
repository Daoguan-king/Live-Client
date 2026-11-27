using UnityEngine;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 移动模块共用的入口解析。AsmScan 复核：
    ///   PlayerCamera::main（静态）+ PlayerCamera::body 是玩家唯一的引用链（成员表无相机字段）；
    ///   KeyBinds::GetBind(String) 是游戏自己的按键绑定入口，ClickGUI 打开时被 Live.Patches.GameInputBlocker
    ///   改成返回 KeyCode.None，因此这里读键天然跟随“GUI 打开则不响应”。
    /// </summary>
    internal static class MovementUtil
    {
        /// <summary>玩家本体；未进游戏/玩家已销毁时为 null。</summary>
        public static Body PlayerBody
        {
            get
            {
                PlayerCamera cam = PlayerCamera.main;
                if (cam == null) return null;
                return cam.body != null ? cam.body : null;
            }
        }

        /// <summary>patch 只作用于玩家，NPC 与其它 Body 行为保持原样。</summary>
        public static bool IsPlayer(Body body)
        {
            if (body == null) return false;
            PlayerCamera cam = PlayerCamera.main;
            return cam != null && cam.body == body;
        }

        /// <summary>ClickGUI 打开时游戏侧输入处于阻断状态。</summary>
        public static bool InputBlocked
        {
            get { return Live.Patches.GameInputBlocker.Blocked; }
        }

        /// <summary>游戏自身的按键绑定（"left"/"right"/"up"/"down"/"jump"）。</summary>
        public static KeyCode Bind(string action)
        {
            return KeyBinds.GetBind(action);
        }

        public static bool KeyHeld(string action)
        {
            KeyCode key = KeyBinds.GetBind(action);
            return key != KeyCode.None && Input.GetKey(key);
        }

        public static bool KeyPressed(string action)
        {
            KeyCode key = KeyBinds.GetBind(action);
            return key != KeyCode.None && Input.GetKeyDown(key);
        }
    }
}
