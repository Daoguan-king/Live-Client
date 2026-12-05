using System;
using System.Collections.Generic;

namespace Live.Core
{
    /// <summary>
    /// 轻量本地化：调用处直接给出中/英两份文案；真实文案可由 BepInEx/config/Live/lang/*.json 覆盖（见 LangTable）。
    /// 查找顺序：L.Override 的进程内覆盖 → 当前语言的外部语言表 → 调用点内联参数（回退，界面永远不会空白）。
    /// 语言在启动时由 Plugin 从配置读出（早于模块构造），运行期切换对「绘制时解析」的文案立即生效；
    /// 在模块构造函数里一次性写死的设置项标签由 Plugin.ReloadForLanguage 重建模块刷新，这一条写进了设置项说明。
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
                // 表本身与语言无关；重读只为让用户手改过的 JSON 在切换语言时立即生效（读不出来就继续走回退）。
                LangTable.Refresh();
                Action handler = Changed;
                if (handler != null) handler();
            }
        }

        public static void SetLanguage(Lang lang) { Language = lang; }

        private static readonly Dictionary<string, string> Overrides = new Dictionary<string, string>();

        /// <summary>
        /// 兼容原有调用形态：中文/英文原文照旧传进来，调用点不用改。
        /// 命中外部语言表就用表里的译文，未命中回退到参数本身；表缺文件/损坏时行为与改造前完全一致。
        /// </summary>
        public static string T(string zh, string en)
        {
            if (zh != null && zh.Length > 0)
            {
                string custom;
                if (Overrides.TryGetValue(zh, out custom) && !string.IsNullOrWhiteSpace(custom)) return custom;

                string hit = LangTable.Get(zh, _language == Lang.Chinese);
                if (hit != null) return hit;
            }

            return _language == Lang.Chinese ? zh : en;
        }

        /// <summary>允许运行期用配置文件覆盖某条文案（key 为原文中文串），优先级高于 JSON 语言表。</summary>
        public static void Override(string zh, string text) => Overrides[zh] = text;

        public static string Of(string zh, string en) => T(zh, en);
    }
}
