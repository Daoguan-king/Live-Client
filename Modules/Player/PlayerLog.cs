using System;
using System.Collections.Generic;

namespace Live.Modules.Player
{
    /// <summary>玩家模块共用日志：同一 key 只记一次，避免每帧刷屏。</summary>
    internal static class PlayerLog
    {
        private static readonly HashSet<string> Logged = new HashSet<string>();

        public static void Once(string key, Exception e)
        {
            if (Logged.Add(key)) LivePlugin.Log?.LogError("[Player] " + key + ": " + e);
        }

        public static void Info(string message)
        {
            LivePlugin.Log?.LogInfo("[Player] " + message);
        }
    }
}
