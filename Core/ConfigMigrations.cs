using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Configuration;

namespace Live.Core
{
    /// <summary>
    /// M4：模块侧配置值迁移钩子。schema 低于 ConfigMigrations.CurrentSchema 时由
    /// ConfigMigrations.MigrateSchemaValues 调用；模块可借此迁移自己的历史值，而不必把特例写进 Core。
    /// </summary>
    internal interface IConfigMigration
    {
        void MigrateConfig(ConfigFile config, int fromSchema);
    }

    /// <summary>
    /// 配置的「跨版本」部分：[LiveMeta] schema 与模块改名迁移；ConfigStore 只管单模块读写。
    /// 流程（ConfigStore.LoadAll 驱动，顺序不可换）：CollectRenamedValues 只读取出旧段值 →
    /// ConfigStore.Restore 当作 Bind 默认值写进新段（新段已有键保留文件原值，不覆盖）→
    /// BindUnclaimed 补模块已不声明的历史键（旧段一律保留）。
    /// 两次启动写出的条目顺序 / 注释一致，所以重复启动不改文件内容。
    /// 段名归属由 TryParseSection 做 EscapeKey/UnescapeKey 往返判定；旧名仍是活模块或新名不在模块表时不碰任何段。
    /// </summary>
    internal static class ConfigMigrations
    {
        internal const string ModuleSectionPrefix = "Module.";

        /// <summary>[LiveMeta] 段：记录配置自身版本的元数据，不属于任何模块。</summary>
        internal const string LiveMetaSection = "LiveMeta";
        internal const string SchemaKey = "Schema";

        /// <summary>
        /// 当前配置 schema 版本。改字段语义 / 改模块内部名时 +1（改名同时要在 ModuleAliases 登记）。
        /// </summary>
        internal const int CurrentSchema = 3;

        // L2：写进 cfg 的注释跟随当前界面语言（英文玩家不再只看到中文）。
        private static string SchemaDescription
            => L.T("配置格式版本，供改名 / 字段迁移使用，请勿手改。", "Config format version used for renames / field migrations; do not edit by hand.");

        private static string MigratedDescription
            => L.T("由模块改名迁移自段 ", "Migrated from module section ");

        /// <summary>模块在配置文件里的段名（写侧唯一入口；反解见 TryParseSection）。</summary>
        internal static string SectionNameOf(ModuleBase module)
            => module == null ? null : ModuleSectionPrefix + ConfigStore.EscapeKey(module.Name);

        /// <summary>
        /// 把 "Module.&lt;escaped&gt;" 段名反解回模块内部 Name（UnescapeKey 的唯一真实读侧）。
        /// 不是模块段、或转义往返对不上（手写段名 / 伪 %序列）时返回 false，调用方据此拒绝认领该段。
        /// </summary>
        internal static bool TryParseSection(string section, out string moduleName)
        {
            moduleName = null;
            if (string.IsNullOrEmpty(section)) return false;
            if (!section.StartsWith(ModuleSectionPrefix, StringComparison.Ordinal)) return false;

            string escaped = section.Substring(ModuleSectionPrefix.Length);
            if (escaped.Length == 0) return false;

            string name = ConfigStore.UnescapeKey(escaped);
            // 往返必须回到原串：否则这个段名不是 SectionNameOf 写出来的，归属不可信。
            if (!string.Equals(ConfigStore.EscapeKey(name), escaped, StringComparison.Ordinal)) return false;

            moduleName = name;
            return true;
        }

        /// <summary>把 [LiveMeta] 的 Schema 对齐到 CurrentSchema（每次 SaveAll 都会执行）。</summary>
        internal static void WriteSchema(ConfigFile config)
        {
            if (config == null) return;
            bool previousSave = config.SaveOnConfigSet;
            try
            {
                // H5：即便被单独调用也不触发逐次 set 写盘（整批写盘由调用方的 WithBatchSave + Save 完成）。
                config.SaveOnConfigSet = false;
                ConfigEntry<int> schema = config.Bind(LiveMetaSection, SchemaKey, CurrentSchema, SchemaDescription);
                if (schema.Value != CurrentSchema) schema.Value = CurrentSchema;
            }
            catch (Exception e)
            {
                // 用户把 Schema 手改成非整数时 Bind<int> 会抛；不能因此中断模块配置写盘。
                LivePlugin.Log?.LogError("配置版本写入失败: " + e.Message);
            }
            finally
            {
                config.SaveOnConfigSet = previousSave;
            }
        }

        /// <summary>
        /// 读磁盘上的 schema（M4）：有 [LiveMeta] Schema 用它；没有 [LiveMeta] 但已有 [Module.*]
        /// 的旧配置按 schema 0 处理（不能当成 CurrentSchema 新装）；文件不存在/完全为空才是新装。
        /// </summary>
        private static int ReadDiskSchema(ConfigFile config)
        {
            string path = config == null ? null : config.ConfigFilePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return CurrentSchema;

            Dictionary<string, HashSet<string>> sections = ReadSectionKeys(path);
            if (sections.TryGetValue(LiveMetaSection, out HashSet<string> metaKeys) && metaKeys.Contains(SchemaKey))
            {
                ConfigFile reader = OpenReadOnlyReader(path);
                if (reader == null) return CurrentSchema;
                try
                {
                    return reader.Bind(LiveMetaSection, SchemaKey, CurrentSchema, SchemaDescription).Value;
                }
                catch (Exception e)
                {
                    // 非整数等坏值：不猜版本，按当前 schema 处理以避免误迁移用户配置。
                    LivePlugin.Log?.LogWarning("配置 schema 读取失败，按当前版本处理: " + e.Message);
                    return CurrentSchema;
                }
            }

            foreach (string section in sections.Keys)
                if (section.StartsWith(ModuleSectionPrefix, StringComparison.Ordinal)) return 0;
            return CurrentSchema;
        }

        /// <summary>读一次旧版本号用于日志（修 M4：此前 TryGetEntry 在 Bind 前恒 false，从不打印）。</summary>
        internal static void LogSchemaUpgrade(ConfigFile config)
        {
            if (config == null) return;
            try
            {
                int schema = ReadDiskSchema(config);
                if (schema == CurrentSchema) return;
                LivePlugin.Log?.LogInfo("[Config] 配置 schema " + schema + " → " + CurrentSchema +
                                        "（改名的段按 ModuleAliases 迁移，其余原样保留）");
            }
            catch (Exception e)
            {
                LivePlugin.Log?.LogWarning("配置版本读取失败: " + e.Message);
            }
        }


        /// <summary>
        /// schema 1→2 的值迁移：Ninja 的冷冻无人机防护从「默认关的试验项」升为正式功能。
        /// 旧版 drone/follow 默认关、tooltip 还宣称「纯Bug，暂时修不了」，用户谈不上有意义的「主动关」；
        /// 修复后（Open 发现拦截 + FireShot/接触/追随拦截，drone/follow 默认开）把这两个键一次性抬到新默认开。
        /// 只在磁盘 schema 低于 2 时执行；新装配置没有 [LiveMeta]，新默认值已由 Bind 生效，无需迁移。
        /// 通过 BoolSetting.Value 赋值触发 Changed → ConfigStore 去抖落盘并写 Schema=2，重复启动幂等。
        /// </summary>
        internal static void MigrateSchemaValues(ConfigFile config, ModuleManager modules)
        {
            if (config == null || modules == null) return;
            try
            {
                // M4：从磁盘语义读 schema——无 [LiveMeta] 但有 [Module.*] 的老配置按 0 处理；
                // 新装（文件不存在/无模块段）按 CurrentSchema 直接跳过。
                int fromSchema = ReadDiskSchema(config);
                if (fromSchema >= CurrentSchema) return;
                // 注意：这里故意不 Bind [LiveMeta]——迁移只改模块设置值（经 Changed 标脏 → 去抖 SaveAll）；
                // SaveAll 的 WriteSchema 与值落盘在同一次写盘里完成。若提前 Bind，LoadAll 末尾的保存会把
                // Schema 先升到当前版本而迁移值还没写盘，崩溃就会留下「已升级但未迁移」的半截配置。

                IReadOnlyList<ModuleBase> all = modules.Modules;
                for (int i = 0; i < all.Count; i++)
                {
                    ModuleBase module = all[i];
                    IConfigMigration hook = module as IConfigMigration;
                    if (hook == null) continue;
                    try { hook.MigrateConfig(config, fromSchema); }
                    catch (Exception hookError)
                    {
                        LivePlugin.Log?.LogError("配置值迁移失败 " + module.Name + ": " + hookError);
                    }
                }

                // 历史特例兜底：Ninja 尚未迁到 IConfigMigration 钩子前，Core 代它做 schema 1→2 的迁移。
                // Ninja 自己实现 IConfigMigration 后这里自动让位（不再执行硬编码）。
                ModuleBase ninja = null;
                for (int i = 0; i < all.Count; i++)
                    if (all[i] != null && all[i].Name == "Ninja") { ninja = all[i]; break; }
                // schema 2→3（SoundPlayer 音量改百分数）：Ninja 的 1→2 默认值抬升只应在 fromSchema < 2 时执行，
                // 否则 schema 2 用户已经把 drone/follow 主动关掉，升级到 3 又会被强行打开。
                if (ninja != null && fromSchema < 2 && !(ninja is IConfigMigration))
                {
                    int bumped = 0;
                    IReadOnlyList<Setting> settings = ninja.Settings;
                    for (int i = 0; i < settings.Count; i++)
                    {
                        if (settings[i] is BoolSetting b && (b.Key == "drone" || b.Key == "follow") && !b.Value)
                        {
                            b.Value = true;
                            bumped++;
                        }
                    }
                    if (bumped > 0)
                        LivePlugin.Log?.LogInfo("[Config] schema " + fromSchema + " → " + CurrentSchema +
                                                "：Ninja 冷冻无人机防护（drone/follow）按新默认开启 " + bumped + " 项");
                }
            }
            catch (Exception e)
            {
                LivePlugin.Log?.LogError("配置值迁移失败: " + e);
            }
        }

        /// <summary>收集阶段：异常不冒泡，迁移失败不能挡住模块配置恢复。</summary>
        internal static Dictionary<string, Dictionary<string, string>> CollectRenamedValues(
            ConfigFile config, IReadOnlyDictionary<string, string> renames, Func<string, bool> isLiveModule)
        {
            try
            {
                return CollectRenamedValues(config, renames, isLiveModule, message => LivePlugin.Log?.LogInfo(message));
            }
            catch (Exception e)
            {
                LivePlugin.Log?.LogError("配置别名迁移失败: " + e);
                return null;
            }
        }

        /// <summary>
        /// 别名迁移的读取阶段（不依赖实例，便于临时工程直接验证）：
        /// 对每个「旧名 → 新名」，把 "Module.&lt;旧名&gt;" 段里的每个键值取出来，按新段名分组返回。
        /// 只读，不写盘——真正落盘由 Restore（模块声明的键）和 BindUnclaimed（历史键）完成。
        /// 旧段不删；新段已有键时 BepInEx 的 Bind 保留文件原值，所以不会覆盖。
        /// </summary>
        /// <returns>新段名 → (键 → 文件里的原始值)。空表 = 无事可做。</returns>
        internal static Dictionary<string, Dictionary<string, string>> CollectRenamedValues(
            ConfigFile config, IReadOnlyDictionary<string, string> renames,
            Func<string, bool> isLiveModule, Action<string> log)
        {
            var staged = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            if (config == null || renames == null || renames.Count == 0) return staged;

            Dictionary<string, HashSet<string>> sections = ReadSectionKeys(config.ConfigFilePath);
            if (sections.Count == 0) return staged;

            ConfigFile reader = null;
            foreach (KeyValuePair<string, string> pair in renames)
            {
                string oldName = pair.Key;
                string newName = pair.Value;
                if (string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newName) ||
                    string.Equals(oldName, newName, StringComparison.Ordinal))
                    continue;

                string oldSection = ModuleSectionPrefix + ConfigStore.EscapeKey(oldName);
                string newSection = ModuleSectionPrefix + ConfigStore.EscapeKey(newName);

                // 段归属靠反解校验：对不上这个别名的段一律不碰。
                if (!TryParseSection(oldSection, out string parsedOld) ||
                    !string.Equals(parsedOld, oldName, StringComparison.Ordinal)) continue;
                if (!TryParseSection(newSection, out string parsedNew) ||
                    !string.Equals(parsedNew, newName, StringComparison.Ordinal)) continue;

                // 旧名仍是活模块 = 那段属于活模块，不是孤儿；新名不在模块表 = 别名已过期。
                if (isLiveModule != null &&
                    (isLiveModule(parsedOld) || !isLiveModule(parsedNew))) continue;

                if (!sections.TryGetValue(oldSection, out HashSet<string> oldKeys) || oldKeys.Count == 0)
                    continue;   // 文件里没有旧段：无需迁移（首次运行 / 已迁过且旧段被手工删掉）

                // 新段当前已有的键：只用于「这次到底补了几个键」的日志，不用于跳过——
                // 全部键都交下去，Bind 会用文件原值，所以既不会覆盖也保证两次启动的写盘布局一致。
                sections.TryGetValue(newSection, out HashSet<string> newKeys);
                var present = new HashSet<string>(StringComparer.Ordinal);
                if (newKeys != null) present.UnionWith(newKeys);
                foreach (ConfigDefinition definition in config.Keys)
                    if (string.Equals(definition.Section, newSection, StringComparison.Ordinal))
                        present.Add(definition.Key);

                if (reader == null)
                {
                    reader = OpenReadOnlyReader(config.ConfigFilePath);
                    if (reader == null) return staged;
                }

                var keys = new List<string>(oldKeys);
                keys.Sort(StringComparer.Ordinal);   // 固定搬运顺序，写盘布局可复现

                var carried = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < keys.Count; i++)
                {
                    string key = keys[i];
                    // 值仍由 BepInEx 解析（引号 / 注释 / 转义规则不自己实现一遍）。
                    carried[key] = reader.Bind<string>(oldSection, key, "").Value;
                }
                if (carried.Count == 0) continue;

                // 同一个新段可能由多条别名指向（A→B→C），合并而不是覆盖已收集的值。
                if (!staged.TryGetValue(newSection, out Dictionary<string, string> target))
                {
                    target = new Dictionary<string, string>(StringComparer.Ordinal);
                    staged[newSection] = target;
                }
                foreach (KeyValuePair<string, string> kv in carried)
                    if (!target.ContainsKey(kv.Key)) target[kv.Key] = kv.Value;

                int added = 0;
                foreach (string key in carried.Keys)
                    if (!present.Contains(key)) added++;

                // 只有真的补进了新键才打日志：稳态启动不刷屏。
                if (added > 0 && log != null)
                    log("[Config] 模块改名迁移 " + oldName + " → " + newName + "：补入 " + added +
                        " 个键到段 " + newSection + "（旧段 " + oldSection + " 保留）");
            }
            return staged;
        }

        /// <summary>Restore 吃剩下的旧段键（模块已不声明）也搬进新段；每次 LoadAll 对齐，所以幂等。</summary>
        internal static void BindUnclaimed(ConfigFile config, Dictionary<string, Dictionary<string, string>> carried)
        {
            if (config == null || carried == null || carried.Count == 0) return;

            bool previousSave = config.SaveOnConfigSet;
            bool wrote = false;
            config.SaveOnConfigSet = false;   // 整批只写一次盘
            try
            {
                foreach (KeyValuePair<string, Dictionary<string, string>> section in carried)
                {
                    if (section.Value.Count == 0) continue;
                    var keys = new List<string>(section.Value.Keys);
                    keys.Sort(StringComparer.Ordinal);
                    for (int i = 0; i < keys.Count; i++)
                    {
                        config.Bind(section.Key, keys[i], section.Value[keys[i]], MigratedDescription);
                        wrote = true;
                    }
                }
                if (wrote) config.Save();
            }
            catch (Exception e)
            {
                LivePlugin.Log?.LogError("配置别名迁移写盘失败: " + e);
            }
            finally
            {
                config.SaveOnConfigSet = previousSave;
            }
        }

        /// <summary>
        /// M4：设置项改 key 的读取阶段（只读，不写盘）：对每条「段名 → 旧 key → 新 key」，
        /// 仅当文件里已有旧 key、且新 key 不在该段时，取出旧 key 的原始文本作为 Bind(newKey) 的默认值。
        /// 旧 key 原样保留在文件里（不做删除性操作）；新 key 一旦存在就永远以新 key 为准。
        /// </summary>
        internal static Dictionary<string, Dictionary<string, string>> CollectSettingAliasDefaults(
            ConfigFile config, IReadOnlyDictionary<string, Dictionary<string, string>> aliases)
        {
            var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            if (config == null || aliases == null || aliases.Count == 0) return result;
            string path = config.ConfigFilePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return result;

            Dictionary<string, HashSet<string>> sections = ReadSectionKeys(path);
            if (sections.Count == 0) return result;

            ConfigFile reader = null;
            foreach (KeyValuePair<string, Dictionary<string, string>> sectionPair in aliases)
            {
                string section = sectionPair.Key;
                if (string.IsNullOrEmpty(section) || sectionPair.Value == null || sectionPair.Value.Count == 0) continue;
                if (!sections.TryGetValue(section, out HashSet<string> keys) || keys.Count == 0) continue;

                foreach (KeyValuePair<string, string> pair in sectionPair.Value)
                {
                    if (string.IsNullOrEmpty(pair.Key) || string.IsNullOrEmpty(pair.Value)) continue;
                    string oldKey = ConfigStore.EscapeKey(pair.Key);
                    string newKey = ConfigStore.EscapeKey(pair.Value);
                    if (string.Equals(oldKey, newKey, StringComparison.Ordinal)) continue;
                    if (keys.Contains(newKey) || !keys.Contains(oldKey)) continue;

                    if (reader == null)
                    {
                        reader = OpenReadOnlyReader(path);
                        if (reader == null) return result;
                    }
                    string raw = reader.Bind<string>(section, oldKey, "").Value;
                    Dictionary<string, string> map;
                    if (!result.TryGetValue(section, out map))
                    {
                        map = new Dictionary<string, string>(StringComparer.Ordinal);
                        result[section] = map;
                    }
                    map[newKey] = raw;
                    LivePlugin.Log?.LogInfo("[Config] 设置项改名迁移：段 " + section + " 的 " + oldKey + " → " + newKey);
                }
            }
            return result;
        }

        /// <summary>
        /// 只读探针：额外开一个 ConfigFile 读同一份 ini，把「文件里的原始值」交给 BepInEx 解析，
        /// 并用 SaveOnConfigSet = false 保证它永不写盘（正式 config 仍是唯一写者）。
        /// </summary>
        private static ConfigFile OpenReadOnlyReader(string path)
        {
            try
            {
                var reader = new ConfigFile(path, false);
                reader.SaveOnConfigSet = false;
                return reader;
            }
            catch (Exception e)
            {
                LivePlugin.Log?.LogWarning("配置别名迁移的只读读取器创建失败: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// 扫配置文件文本，收集每个段里的 key 名。
        /// 为什么不用 ConfigFile 枚举：它只暴露「已绑定」的项，而旧段属于已改名的模块，永远没人绑定
        /// （BepInEx 把这些项留在内部 orphan 表里，公开 API 看不到）。
        /// 这里只取名字、不解析值——值由 BepInEx 自己解析。ConfigStore 写出的段名/键都已被 EscapeKey
        /// 转义成 [A-Za-z0-9_\-.%]，因此按行取 "[段]" 与第一个 '=' 前的内容足够。
        /// </summary>
        private static Dictionary<string, HashSet<string>> ReadSectionKeys(string path)
        {
            var sections = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return sections;

            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch (Exception e)
            {
                LivePlugin.Log?.LogWarning("配置别名迁移读取配置失败: " + e.Message);
                return sections;
            }

            HashSet<string> current = null;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;

                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    string section = line.Substring(1, line.Length - 2).Trim();
                    if (!sections.TryGetValue(section, out current))
                    {
                        current = new HashSet<string>(StringComparer.Ordinal);
                        sections[section] = current;
                    }
                    continue;
                }

                if (current == null) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                if (key.Length > 0) current.Add(key);
            }
            return sections;
        }
    }
}
