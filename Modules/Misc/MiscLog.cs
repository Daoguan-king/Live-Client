using System;
using Live.Core;

namespace Live.Modules.Misc
{
    /// <summary>杂项模块共用日志：同一 key 只记一次，避免每帧刷屏。</summary>
    internal static class MiscLog
    {
        private static readonly ModuleLog Shared = new ModuleLog("[Misc]");

        public static void Once(string key, Exception e) { Shared.Once(key, e); }

        public static void Info(string message) { Shared.Info(message); }
    }
}
