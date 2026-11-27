using System.Collections.Generic;

namespace Live.Core
{
    /// <summary>
    /// 轻量本地化：调用处直接给出中/英两份文案，避免维护独立的键表。
    /// </summary>
    public static class L
    {
        public enum Lang { Chinese, English }

        public static Lang Language = Lang.Chinese;

        private static readonly Dictionary<string, string> Overrides = new Dictionary<string, string>();

        public static string T(string zh, string en) => Language == Lang.Chinese ? zh : en;

        /// <summary>允许运行期用配置文件覆盖某条文案（key 为原文中文串）。</summary>
        public static void Override(string zh, string text) => Overrides[zh] = text;

        public static string Of(string zh, string en)
            => Overrides.TryGetValue(zh, out var v) ? v : T(zh, en);
    }
}
