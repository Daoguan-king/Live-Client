using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 玩家模块共用入口。AsmScan 复核：PlayerCamera::main（静态）+ PlayerCamera::body 是玩家唯一的引用链，
    /// 因此所有 Body 补丁都用 IsPlayer 门禁，NPC/尸体行为保持原样。
    /// </summary>
    internal static class PlayerUtil
    {
        /// <summary>玩家本体；未进游戏/玩家已销毁时为 null。</summary>
        public static Body PlayerBody
        {
            get
            {
                PlayerCamera cam = PlayerCamera.main;
                if (cam == null) return null;
                return cam.body;
            }
        }

        public static bool IsPlayer(Body body)
        {
            if (body == null) return false;
            PlayerCamera cam = PlayerCamera.main;
            return cam != null && cam.body == body;
        }

        /// <summary>全场景扫描；调用方负责在值变化时才用，避免每帧开销。</summary>
        public static T[] All<T>() where T : Object
        {
            return Object.FindObjectsOfType<T>();
        }
    }
}
