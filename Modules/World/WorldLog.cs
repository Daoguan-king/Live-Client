using System;
using Live.Core;

namespace Live.Modules.World
{
    /// <summary>世界模块共用的异常记录器：同一 key 只记一次，避免每帧刷屏。</summary>
    internal static class WorldLog
    {
        private static readonly ModuleLog Shared = new ModuleLog("[World]");

        public static void Once(string key, Exception e) { Shared.Once(key, e); }

        public static void Info(string message) { Shared.Info(message); }
    }
}
