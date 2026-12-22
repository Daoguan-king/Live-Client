using System;
using System.Collections.Generic;

namespace Live.Core
{
    /// <summary>
    /// 模块日志的唯一实现：前缀随实例固定。
    /// 同一 key 的异常首次记 Error；之后只累计，每新增 100 次或距上次汇总满 60 秒输出一条 Warn（key ×N），
    /// 既不刷屏也不把复发故障永久静默。Reset/ResetAll 在语言重建 / 场景卸载 / 世界重载时清表（H11）。
    /// </summary>
    internal sealed class ModuleLog
    {
        private const int SummaryEvery = 100;
        private const int SummaryIntervalMs = 60000;

        private struct Entry
        {
            public int Count;       // 含首条 Error 的总次数
            public int Reported;    // 已对外报告过的次数
            public int LastReportMs; // Environment.TickCount：不依赖 UnityEngine，后台线程也安全
        }

        private readonly string _prefix;
        private readonly object _gate = new object();
        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        private static readonly object AllGate = new object();
        private static readonly List<ModuleLog> All = new List<ModuleLog>();

        public ModuleLog(string prefix)
        {
            _prefix = prefix ?? string.Empty;
            lock (AllGate) All.Add(this);
        }

        public void Once(string key, Exception e)
        {
            key = key ?? string.Empty;
            string full = _prefix + key;
            bool first = false;
            bool summarize = false;
            int count = 0;
            int suppressed = 0;

            lock (_gate)
            {
                Entry entry;
                if (!_entries.TryGetValue(full, out entry))
                {
                    _entries[full] = new Entry { Count = 1, Reported = 1, LastReportMs = Environment.TickCount };
                    first = true;
                }
                else
                {
                    entry.Count++;
                    count = entry.Count;
                    suppressed = entry.Count - entry.Reported;
                    int now = Environment.TickCount;
                    if (suppressed >= SummaryEvery || (suppressed > 0 && unchecked(now - entry.LastReportMs) >= SummaryIntervalMs))
                    {
                        entry.Reported = entry.Count;
                        entry.LastReportMs = now;
                        summarize = true;
                    }
                    _entries[full] = entry;
                }
            }

            if (first)
                LivePlugin.Log?.LogError(_prefix + " " + key + ": " + e);
            else if (summarize)
                LivePlugin.Log?.LogWarning(_prefix + " " + key + " ×" + count + "（本次新增 " + suppressed + " 次），最近一次: " + e);
        }

        public void Info(string message) { LivePlugin.Log?.LogInfo(_prefix + " " + message); }

        public void Warn(string message) { LivePlugin.Log?.LogWarning(_prefix + " " + message); }

        /// <summary>清空本实例的去重/计数表：下一次同 key 故障重新留下首条 Error。</summary>
        public void Reset()
        {
            lock (_gate) _entries.Clear();
        }

        /// <summary>清空本进程内所有已创建的 ModuleLog 表（语言重建 / 场景卸载 / 世界重载时由 Plugin 调用）。</summary>
        public static void ResetAll()
        {
            lock (AllGate)
            {
                for (int i = 0; i < All.Count; i++) All[i].Reset();
            }
        }
    }
}
