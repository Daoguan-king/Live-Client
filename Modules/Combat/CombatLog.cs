using System;
using System.Collections.Generic;

namespace Live.Modules.Combat
{
    /// <summary>战斗模块共用的异常记录器：同一 key 只记一次，避免每帧刷屏。</summary>
    internal static class CombatLog
    {
        private static readonly HashSet<string> Logged = new HashSet<string>();

        public static void Once(string key, Exception e)
        {
            if (Logged.Add(key)) LivePlugin.Log?.LogError("[Combat] " + key + ": " + e);
        }

        /// <summary>自证日志（普通信息级，前缀固定 [Combat]）；调用方自己保证只打一次。</summary>
        public static void Line(string message)
        {
            LivePlugin.Log?.LogInfo("[Combat] " + message);
        }
    }
}
