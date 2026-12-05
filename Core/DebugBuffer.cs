using System;
using System.Text;
using BepInEx.Logging;

namespace Live.Core
{
    /// <summary>
    /// 调试面板的唯一数据源：固定 256 条的环形缓冲。
    ///
    /// 来源：LivePlugin.Log（BepInEx ManualLogSource）自身的 LogEvent —— 这就是 Live 自己的日志入口，
    /// ModuleLog / WorldLog / HUD / ClickGUI 的每一条都经由它，因此一次挂钩覆盖全部模块。
    /// 刻意不订阅 BepInEx.Logging.Logger.Listeners：那是全进程广播，会把游戏控制台与其它插件的输出一起抓进来。
    ///
    /// 开销：写入 O(1)。槽位在第 0 次分配时就固定下来，稳态写入只是「一次字符串格式化 + 两次数组赋值 + 一次模运算」，
    /// 不 new 数组、不扩容、不搬移；被覆盖的旧行只做计数（Dropped），不参与任何判定。
    /// 绘制端只读已格式化的字符串，不再拼装（级别与时间在写入时就进了行文本，级别另存一列用于着色）。
    ///
    /// 线程：BepInEx 日志可能来自后台线程，读写统一在 Sync 上串行化（Monitor 稳态无分配）。
    /// </summary>
    public static class DebugBuffer
    {
        /// <summary>环形缓冲容量（条）。</summary>
        public const int Capacity = 256;

        /// <summary>行级别：只用于面板着色，不参与过滤。</summary>
        public enum Severity
        {
            Error = 0,
            Warning = 1,
            Info = 2,
            Debug = 3
        }

        private static readonly string[] Lines = new string[Capacity];
        private static readonly byte[] Severities = new byte[Capacity];
        private static readonly object Sync = new object();

        /// <summary>下一条要写的槽位；_count 达到 Capacity 后即最旧的槽位。</summary>
        private static int _next;

        private static int _count;
        private static int _dropped;

        private static ManualLogSource _source;
        private static readonly EventHandler<LogEventArgs> Handler = OnLogEvent;

        /// <summary>当前缓冲里的行数（≤ Capacity）。</summary>
        public static int Count { get { lock (Sync) return _count; } }

        /// <summary>因环形覆盖而丢弃的旧行总数（只用于读数）。</summary>
        public static int Dropped { get { lock (Sync) return _dropped; } }

        /// <summary>
        /// 挂到 Live 自己的日志入口上。幂等；日志源变了（理论上不会）会换挂并解掉旧的。
        /// 打开面板与 ClickGUI 构造时各调一次，前者保证「从没开过面板」也能留住日志。
        /// </summary>
        public static void EnsureHooked()
        {
            try
            {
                ManualLogSource source = LivePlugin.Log;
                if (source == null || ReferenceEquals(source, _source)) return;

                if (_source != null) _source.LogEvent -= Handler;
                _source = source;
                _source.LogEvent += Handler;
            }
            catch (Exception)
            {
                // 挂钩失败不能让调用方（GUI 构造 / 打开面板）炸掉：面板顶多少几行日志。
            }
        }

        /// <summary>写一行。newestIndex = 0 读到的就是这一行。</summary>
        public static void Write(LogLevel level, string message)
        {
            if (message == null) message = string.Empty;
            // 栈是多行的：面板是逐行列表，换行会把一行撑成几条，压成单行。
            if (message.IndexOf('\n') >= 0 || message.IndexOf('\r') >= 0)
                message = message.Replace('\r', ' ').Replace('\n', ' ');

            Severity severity = SeverityOf(level);
            string line = DateTime.Now.ToString("HH:mm:ss") + " " + TagOf(severity) + " " + message;

            lock (Sync)
            {
                Lines[_next] = line;
                Severities[_next] = (byte)severity;
                _next++;
                if (_next >= Capacity) _next = 0;
                if (_count < Capacity) _count++;
                else _dropped++;
            }
        }

        /// <summary>按「最新在前」读：index = 0 是最后写入的一行。</summary>
        public static bool TryRead(int index, out string text, out Severity severity)
        {
            lock (Sync)
            {
                if (index < 0 || index >= _count)
                {
                    text = null;
                    severity = Severity.Info;
                    return false;
                }

                int slot = _next - 1 - index;
                if (slot < 0) slot += Capacity;
                text = Lines[slot];
                severity = (Severity)Severities[slot];
                return text != null;
            }
        }

        /// <summary>清空：只把计数归零，数组本身不释放（避免生成器式地反复 new 大数组）。</summary>
        public static void Clear()
        {
            lock (Sync)
            {
                Array.Clear(Lines, 0, Lines.Length);
                _next = 0;
                _count = 0;
                _dropped = 0;
            }
        }

        /// <summary>
        /// 「复制全部」的正文：表头 + 按时间顺序（最旧 → 最新）的全部行。
        /// 只在点击时调用，允许分配（StringBuilder 容量按 256 行预估，避免中途扩容）。
        /// </summary>
        public static string DumpText()
        {
            StringBuilder builder = new StringBuilder(Capacity * 48);
            builder.AppendLine(L.T("Live 调试日志", "Live debug log") + "  " +
                               DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            builder.AppendLine(L.T("容量 ", "capacity ") + Capacity + L.T(" 条，现存 ", ", present ") +
                               Count + L.T(" 条，已覆盖 ", ", overwritten ") + Dropped + L.T(" 条", ""));

            lock (Sync)
            {
                for (int index = _count - 1; index >= 0; index--)
                {
                    int slot = _next - 1 - index;
                    if (slot < 0) slot += Capacity;
                    string line = Lines[slot];
                    if (line == null) continue;
                    builder.AppendLine(line);
                }
            }

            return builder.ToString();
        }

        private static void OnLogEvent(object sender, LogEventArgs args)
        {
            try
            {
                if (args == null) return;
                object data = args.Data;
                Write(args.Level, data == null ? string.Empty : data.ToString());
            }
            catch (Exception)
            {
                // 记录器自己抛异常会把写日志的调用方（可能是 Harmony 补丁）带崩，这里一律吞掉。
            }
        }

        private static Severity SeverityOf(LogLevel level)
        {
            switch (level)
            {
                case LogLevel.Fatal:
                case LogLevel.Error: return Severity.Error;
                case LogLevel.Warning: return Severity.Warning;
                case LogLevel.Debug: return Severity.Debug;
                default: return Severity.Info;
            }
        }

        /// <summary>单字符级别标记：与时间戳一起在写入时定稿，绘制端不再拼字符串。</summary>
        private static string TagOf(Severity severity)
        {
            switch (severity)
            {
                case Severity.Error: return "E";
                case Severity.Warning: return "W";
                case Severity.Debug: return "D";
                default: return "I";
            }
        }
    }
}
