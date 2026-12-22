using System;
using System.Collections.Generic;

namespace Live.Core
{
    /// <summary>
    /// M4：设置项 key 的改名登记表：配置段名（"Module." + EscapeKey(Module.Name)）→ { 旧 key → 新 key }。
    ///
    /// ConfigStore.LoadAll 在 Restore/Bind 之前读取旧 key 的原始值，只在新 key 不在文件里时把它
    /// 当作 Bind(newKey) 的默认值；新 key 已存在则一律以新 key 为准。旧 key 原样留在文件里不删除。
    ///
    /// 注意：Aim 的 traps→aimTraps、InjectionHud 的 keepLast→keepLastRecord 是模块刻意做的
    /// 「一次性重置默认值」（旧默认值是坏的，换 key 就是为了让旧值不再生效，见 Aim.cs:97-99 与
    /// InjectionHud.cs:124-126 的注释），不是改名迁移，不得登记到这里，否则会把旧坏默认值搬回来。
    /// </summary>
    internal static class SettingAliases
    {
        /// <summary>段名 → (旧 key → 新 key)。当前没有需要搬运取值的改名。</summary>
        internal static readonly Dictionary<string, Dictionary<string, string>> Renames =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
            {
                // 示例（仅说明格式，勿取消注释）：
                // { "Module.ExampleModule", new Dictionary<string, string>(StringComparer.Ordinal) { { "oldKey", "newKey" } } },
            };
    }
}
