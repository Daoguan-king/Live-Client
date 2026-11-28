using System;
using Live.Core;

namespace Live.Modules.Movement
{
    /// <summary>移动模块共用的日志：同一 key 只记一次，避免每帧刷屏。</summary>
    internal static class MovementLog
    {
        private static readonly ModuleLog Shared = new ModuleLog("[Movement]");

        public static void Once(string key, Exception e) { Shared.Once(key, e); }

        public static void Info(string message) { Shared.Info(message); }
    }
}
