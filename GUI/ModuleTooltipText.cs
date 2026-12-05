using Live.Core;

namespace Live.GUI
{
    /// <summary>
    /// 模块悬停说明（逐模块一条）。文案本体住在语言表里，键 = "tooltip_" + 模块 internal Name 的小写形式
    /// （Live/Lang/zh-CN.json 与 en.json 各一条）——键不是显示名：Immortal 显示为「万灵药」，键仍是 tooltip_immortal。
    /// 70 条（模块全覆盖），键 = tooltip_<Name 小写>，文本在 Live/Lang/*.json（编进 DLL）；由 docs/TOOLTIPS.md 同步维护。
    /// 中文保留玩家原文的梗并补一句「这功能到底干什么」；英文按 Mod Menu / Trainer 圈子的说法重写，不作直译。
    /// 长度预算：中文 ≤ 40 字、英文 ≤ 110 字符（气泡约两行，超了会被断行/截断）。
    /// 缺键（外部覆盖层删了键、或新模块还没写文案）回退模块自己的 Description。
    /// </summary>
    internal static class ModuleTooltipText
    {
        private const string KeyPrefix = "tooltip_";

        internal static string Of(ModuleBase module)
        {
            if (module == null) return null;
            if (string.IsNullOrEmpty(module.Name)) return module.Description;

            string key = KeyPrefix + module.Name.ToLowerInvariant();
            string text = L.K(key);
            // L.K 命中后返回原文（空串也算命中，见 Core/LangTable.cs:63-64）；两门语言都缺键才返回键名本身
            // （Core/LangTable.cs:75-76）。两者都按「缺键」处理，保持迁移前回退 Description 的行为。
            if (string.IsNullOrWhiteSpace(text) || text == key) return module.Description;
            return text;
        }
    }
}
