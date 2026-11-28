using System;
using Live.Core;

namespace Live.Modules.Render
{
    /// <summary>视觉模块共用的异常记录器：同一 key 只记一次，避免每帧刷屏。</summary>
    internal static class RenderLog
    {
        private static readonly ModuleLog Shared = new ModuleLog("[Render]");

        public static void Once(string key, Exception e) { Shared.Once(key, e); }

        public static void Info(string message) { Shared.Info(message); }
    }
}
