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

    /// <summary>gravityScale 写入者优先级（数值越大越优先）：Flight &gt; Jesus &gt; AntiGravity。</summary>
    internal enum GravityOwner
    {
        None = 0,
        AntiGravity = 1,
        Jesus = 2,
        Flight = 3
    }

    /// <summary>
    /// 重力仲裁器（M7）：Flight / Jesus / AntiGravity 的 Body::FixedUpdate Postfix 各自在「即将写 gravityScale」
    /// 之前调 Claim。同一次 FixedUpdate 内高优先级可抢占低优先级（后跑的高优先级仍会覆盖），低优先级在高优先级
    /// 已声明后不再写。这样三个 Postfix 的执行顺序不再决定最终值，Flight 关闭时由 AntiGravity.OnFlightStopped 决定写回值。
    /// </summary>
    internal static class GravityArbiter
    {
        private static GravityOwner _owner;
        private static int _frame = -1;

        internal static bool Claim(GravityOwner who)
        {
            int frame = Time.frameCount;
            if (frame != _frame)
            {
                _frame = frame;
                _owner = GravityOwner.None;
            }
            if (who > _owner) _owner = who;
            return _owner == who;
        }
    }
}
