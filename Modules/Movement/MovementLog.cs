using System;
using System.Collections.Generic;

namespace Live.Modules.Movement
{
    /// <summary>移动模块共用的日志：同一 key 只记一次，避免每帧刷屏。</summary>
    internal static class MovementLog
    {
        private static readonly HashSet<string> Logged = new HashSet<string>();

        public static void Once(string key, Exception e)
        {
            if (Logged.Add(key)) LivePlugin.Log?.LogError("[Movement] " + key + ": " + e);
        }

        public static void Info(string message)
        {
            LivePlugin.Log?.LogInfo("[Movement] " + message);
        }
    }
}
