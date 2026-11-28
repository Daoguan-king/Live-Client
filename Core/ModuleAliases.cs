using System;
using System.Collections.Generic;

namespace Live.Core
{
    /// <summary>
    /// 模块内部 Name 的改名登记表：旧 Name → 新 Name。
    ///
    /// 为什么需要：配置段名是 "Module." + EscapeKey(Module.Name)，模块一改名，
    /// 老用户的 [Module.旧名] 段就再没人读，等于配置蒸发。
    /// 在这里登记一行，ConfigStore.LoadAll 会在 Restore 之前把旧段里的键值补进新段：
    ///   * 只补新段缺的键，新段已有值一律不覆盖；
    ///   * 旧段原样保留（不做删除性操作），出问题还能手工回滚；
    ///   * 重复启动是 no-op，第二次不会重复写盘。
    ///
    /// 用法：改 Module.Name 时同时加一行 { "旧名", "新名" }，并把 ConfigMigrations.CurrentSchema 加 1。
    /// 条目请长期保留——老用户的配置可能从任何旧版本跳过来，不要因为「现在没人用」删除。
    /// 段归属由 ConfigMigrations.TryParseSection 反解判定：旧名如果仍在模块表里（还没真改名），
    /// 或新名不在模块表里（别名已过期），这一条就不会动任何文件。
    /// </summary>
    internal static class ModuleAliases
    {
        /// <summary>旧 Name → 新 Name。初始为空：目前没有任何模块改过内部名。</summary>
        internal static readonly Dictionary<string, string> Renames =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                // 示例（仅说明格式，勿取消注释）：
                // { "OldInternalName", "NewInternalName" },
            };
    }
}
