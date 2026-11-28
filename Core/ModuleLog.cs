using System;
using System.Collections.Generic;

namespace Live.Core
{
    /// <summary>模块日志的唯一实现：前缀随实例固定；同一 key 的异常只记一次，避免每帧刷屏。</summary>
    internal sealed class ModuleLog
    {
        private readonly string _prefix;
        private readonly HashSet<string> _logged = new HashSet<string>();

        public ModuleLog(string prefix) { _prefix = prefix; }

        public void Once(string key, Exception e)
        {
            if (_logged.Add(_prefix + key)) LivePlugin.Log?.LogError(_prefix + " " + key + ": " + e);
        }

        public void Info(string message) { LivePlugin.Log?.LogInfo(_prefix + " " + message); }

        public void Warn(string message) { LivePlugin.Log?.LogWarning(_prefix + " " + message); }
    }
}
