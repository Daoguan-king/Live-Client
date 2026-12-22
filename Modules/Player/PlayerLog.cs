using System;
using Live.Core;

namespace Live.Modules.Player
{
    /// <summary>玩家模块共用日志：同一 key 只记一次，避免每帧刷屏。</summary>
    internal static class PlayerLog
    {
        private static readonly ModuleLog Shared = new ModuleLog("[Player]");

        public static void Once(string key, Exception e) { Shared.Once(key, e); }

        public static void Info(string message) { Shared.Info(message); }

        public static void Warn(string message) { Shared.Warn(message); }
    }
}
