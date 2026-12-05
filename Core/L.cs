using System;
using System.Collections.Generic;

namespace Live.Core
{
    /// <summary>
    /// 轻量本地化 v2（《我的世界》模组式）：
    ///   · 文案的唯一文本源是编进 DLL 的语言文件（Live/Lang/{zh-CN,en}.json，csproj 里 EmbeddedResource）；
    ///   · 调用点写语义键 —— L.K("noclip")，不再内联中英双份；
    ///   · 运行期拼串（键无法静态化，例如 "已清理 " + n + " 个物品"）继续用 L.T(中文, English)，
    ///     L.T 的查找顺序仍是「进程内 Override → 语言表（外部覆盖层可用中文原文作键）→ 内联参数」。
    /// 查找顺序（L.K）：嵌入表 → BepInEx/config/Live/lang/*.json 覆盖 → 另一语言 → 键名本身（只记一条日志）。
    /// 语言在启动时由 Plugin 从配置读出（早于模块构造），运行期切换对「绘制时解析」的文案立即生效；
    /// 在模块构造函数里一次性写死的设置项标签由 Plugin.ReloadForLanguage 重建模块刷新。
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
        /// 语义键取文案（v2 的主入口）。键由英文原文按固定规则生成（见 Live/Lang 的说明与迁移报告），
        /// 值来自嵌入语言表，可被 config/Live/lang/*.json 覆盖。两门语言都没有这个键时返回键名本身，
        /// 并按「每键一次」记日志 —— 界面不会空白，也不会每帧刷屏。
        /// </summary>
        public static string K(string key) => LangTable.Resolve(key, _language == Lang.Chinese);

        /// <summary>
        /// 参数化取文案：L.Kf("removed_items", 3)。等价于 string.Format(L.K(key), args)，
        /// 给「模板里带 {0} 占位符」的整句用；占位符写坏时记一条日志并返回未格式化的模板（不抛异常）。
        /// 键缺失时 L.K 返回键名，键名本身不含占位符，因此 Kf 直接返回键名。
        /// </summary>
        public static string Kf(string key, params object[] args)
        {
            string format = K(key);
            if (args == null || args.Length == 0) return format;
            try
            {
                return string.Format(format, args);
            }
            catch (FormatException e)
            {
                LangTable.ReportFormatError(key, e);
                return format;
            }
        }

        /// <summary>
        /// 兼容原有调用形态：中文/英文原文照旧传进来，调用点不用改。
        /// 命中外部语言表就用表里的译文，未命中回退到参数本身；表缺文件/损坏时行为与改造前完全一致。
        /// 只留给无法静态化的运行期拼串（含 + / 插值 / 变量的调用点）。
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
