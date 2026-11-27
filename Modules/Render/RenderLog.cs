using System;
using System.Collections.Generic;

namespace Live.Modules.Render
{
    /// <summary>视觉模块共用的异常记录器：同一 key 只记一次，避免每帧刷屏。</summary>
    internal static class RenderLog
    {
        private static readonly HashSet<string> Logged = new HashSet<string>();

        public static void Once(string key, Exception e)
        {
            if (Logged.Add(key)) LivePlugin.Log?.LogError("[Render] " + key + ": " + e);
        }
    }
}
