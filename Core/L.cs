using System;
using System.Collections.Generic;

namespace Live.Core
{
    /// <summary>
    /// 轻量本地化：调用处直接给出中/英两份文案，避免维护独立的键表。
    /// 语言在启动时由 Plugin 从配置读出（早于模块构造），运行期切换对「绘制时解析」的文案立即生效；
    /// 在模块构造函数里一次性写死的设置项标签要重启游戏才会更新，这一条写进了设置项说明。
    /// </summary>
    public static class L
    {
        public enum Lang { Chinese, English }

        private static Lang _language = Lang.Chinese;

        public static event Action Changed;

        public static Lang Language
        {
            get { return _language; }
            set
            {
                if (_language == value) return;
                _language = value;
                Action handler = Changed;
                if (handler != null) handler();
            }
        }

        public static void SetLanguage(Lang lang) { Language = lang; }

        private static readonly Dictionary<string, string> Overrides = new Dictionary<string, string>();

        public static string T(string zh, string en) => Language == Lang.Chinese ? zh : en;

        /// <summary>允许运行期用配置文件覆盖某条文案（key 为原文中文串）。</summary>
        public static void Override(string zh, string text) => Overrides[zh] = text;

        public static string Of(string zh, string en)
            => Overrides.TryGetValue(zh, out var v) ? v : T(zh, en);
    }
}
