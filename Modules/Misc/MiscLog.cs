using System;
using System.Collections.Generic;

namespace Live.Modules.Misc
{
    /// <summary>杂项模块共用日志：同一 key 只记一次，避免每帧刷屏。</summary>
    internal static class MiscLog
    {
        private static readonly HashSet<string> Logged = new HashSet<string>();

        public static void Once(string key, Exception e)
        {
            if (Logged.Add(key)) LivePlugin.Log?.LogError("[Misc] " + key + ": " + e);
        }

        public static void Info(string message)
        {
            LivePlugin.Log?.LogInfo("[Misc] " + message);
        }
    }
}
