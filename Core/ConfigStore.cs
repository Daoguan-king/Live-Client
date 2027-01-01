using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace Live.Core
{
    /// <summary>
    /// 基于 BepInEx ConfigFile 的模块配置持久化。
    ///
    /// 磁盘布局：每个模块一个 section —— "Module." + Module.Name；
    /// section 内 "enabled" 存开关（"1"/"0"），其余每个 key 存一条 setting.Serialize()，
    /// 读回一律走 setting.Deserialize()。
    ///
    /// 载入阶段直接调用 ModuleBase.SetEnabled 恢复开关，**不**走 ModuleManager.SetEnabled，
    /// 因此不会触发 StateChanged（否则载入会立刻写盘并弹出提示，形成循环）。
    ///
    /// key 转义方案：ConfigFile 的 section/key 会被写成 INI 的 "[section]" 与 "key = value"，
    /// 含 '='、'['、']'、'#'、';'、换行或首尾空白的字符会破坏解析。
    /// 这里把 [A-Za-z0-9_-.] 之外的每个字符转义为 "%XXXX"（UTF-16 码元的 4 位大写十六进制），
    /// '%' 自身转义为 "%0025"，因此映射无歧义且可逆（见 UnescapeKey）。
    /// 正常的标识符 key/Name 不含非法字符，写盘内容与原文完全一致。
    ///
    /// 值转义：INI 解析会修剪首尾空白、换行会截断行。因此凡含首尾空白、制表符、换行，
    /// 或以 '~' 开头的值，写盘时整体编码为 "~" + 转义串（\\ \n \r \t \s(空格) \~），
    /// 读回时再解码；不需要转义的值原样写入，对数字/枚举等类型零影响（见 EncodeValue/DecodeValue）。
    ///
    /// 跨版本的 schema 与模块改名迁移拆在 ConfigMigrations：LoadAll 先收集旧段值再 Restore、最后补历史键，
    /// SaveAll 写 [LiveMeta] Schema。本类只负责「一个模块怎么读写自己的段」。
    /// </summary>
    public sealed class ConfigStore
    {
        private const string EnabledKey = "enabled";

        /// <summary>自动保存去抖窗口（秒）：窗口内的连续改动合并为一次写盘。</summary>
        private const float SaveDebounce = 1f;

        private readonly ConfigFile _config;
        private readonly ModuleManager _modules;
        private readonly HashSet<ModuleBase> _hooked = new HashSet<ModuleBase>();

        private bool _dirty;
        private float _dirtyAt;

        public ConfigStore(ConfigFile config, ModuleManager modules)
        {
            _config = config;
            _modules = modules;

            if (_modules != null)
            {
                _modules.Registered += OnModuleRegistered;
                _modules.StateChanged += OnStateChanged;
            }

            // ConfigStore 不是 MonoBehaviour；用隐藏对象驱动去抖落盘。
            ConfigStoreTicker.Attach(this);
        }

        /// <summary>恢复所有已注册模块；构造后新注册的模块由 Registered 事件单独恢复。</summary>
        public void LoadAll()
        {
            if (_config == null || _modules == null) return;

            // H5：整批恢复期间关闭 BepInEx 的 SaveOnConfigSet（每次 set 即整文件写盘），末尾只写一次。
            WithBatchSave(() =>
            {
                ConfigMigrations.LogSchemaUpgrade(_config);
                // 必须在 Restore 之前：Restore 只读新段，先把旧段的值取出来交给它当 Bind 的默认值，
                // 新段因此由 Restore 自己创建——两次启动写出的条目顺序 / 注释完全一致。
                Dictionary<string, Dictionary<string, string>> carried =
                    ConfigMigrations.CollectRenamedValues(_config, ModuleAliases.Renames, IsLiveModuleName);
                // M4：设置项改 key 时，旧 key 的值只在新 key 缺失时当 Bind 默认值，不覆盖已有新键。
                Dictionary<string, Dictionary<string, string>> aliases =
                    ConfigMigrations.CollectSettingAliasDefaults(_config, SettingAliases.Renames);

                IReadOnlyList<ModuleBase> all = _modules.Modules;
                for (int i = 0; i < all.Count; i++) Restore(all[i], carried, aliases);

                // 旧段里还有模块已不声明的键（历史设置）：照样搬进新段，旧段保留。
                ConfigMigrations.BindUnclaimed(_config, carried);

                // 恢复过程本身不产生待写盘状态。
                _dirty = false;

                // schema 值迁移（如 Ninja 无人机防护默认开）放在恢复之后：
                // 它经 BoolSetting.Value 触发 Changed → 去抖落盘，不会被上面的 _dirty=false 抹掉。
                ConfigMigrations.MigrateSchemaValues(_config, _modules);

                try { _config.Save(); }
                catch (Exception e) { LivePlugin.Log?.LogError("配置写盘失败: " + e); }
            });
        }

        /// <summary>
        /// 模块实例被整体重建后重新挂钩并恢复：旧实例的订阅必须丢弃，
        /// 否则 Changed 事件会继续写一个永远不会再被读的孤儿设置对象。
        /// </summary>
        internal void Reload()
        {
            _hooked.Clear();
            LoadAll();
        }

        /// <summary>立即把全部模块状态写入配置文件。</summary>
        public void SaveAll()
        {
            _dirty = false;
            if (_config == null || _modules == null) return;

            // H5：WriteSchema + 全部 Persist 的 entry.Value 赋值都在关自动保存期间完成，末尾一次 Save。
            WithBatchSave(() =>
            {
                ConfigMigrations.WriteSchema(_config);

                IReadOnlyList<ModuleBase> all = _modules.Modules;
                for (int i = 0; i < all.Count; i++) Persist(all[i]);

                try { _config.Save(); }
                catch (Exception e) { LivePlugin.Log?.LogError("配置写盘失败: " + e); }
            });
        }

        /// <summary>
        /// H5：临时关闭 BepInEx 的 SaveOnConfigSet（默认 true：每次 entry.Value 赋值都会整文件序列化写盘），
        /// 无论 action 是否抛异常都在 finally 恢复。显式 _config.Save() 仍正常写盘。
        /// </summary>
        internal void WithBatchSave(Action action)
        {
            if (_config == null) { action(); return; }
            bool previous = _config.SaveOnConfigSet;
            _config.SaveOnConfigSet = false;
            try { action(); }
            finally { _config.SaveOnConfigSet = previous; }
        }

        internal void Tick()
        {
            if (!_dirty) return;
            if (Time.realtimeSinceStartup - _dirtyAt < SaveDebounce) return;
            SaveAll();
        }

        internal void Flush()
        {
            if (_dirty) SaveAll();
        }

        private void MarkDirty()
        {
            _dirty = true;
            _dirtyAt = Time.realtimeSinceStartup;
        }

        private void OnSettingChanged() => MarkDirty();

        private void OnStateChanged(ModuleBase module) => MarkDirty();

        private void OnModuleRegistered(ModuleBase module)
        {
            // 迟到的模块（LoadAll 之后才注册）也必须立刻恢复。
            // 注册常发生在语言重建的 RegisterAll 循环里：这里同样关自动保存，最终由随后的 LoadAll 统一写一次。
            WithBatchSave(() => Restore(module, null, null));
        }

        private void Hook(ModuleBase module)
        {
            if (module == null) return;
            if (!_hooked.Add(module)) return;

            IReadOnlyList<Setting> settings = module.Settings;
            for (int i = 0; i < settings.Count; i++) settings[i].Changed += OnSettingChanged;
        }

        /// <summary>该名字当前是否还是活模块——对得上模块表就不是孤儿段。</summary>
        private bool IsLiveModuleName(string name)
        {
            IReadOnlyList<ModuleBase> all = _modules.Modules;
            for (int i = 0; i < all.Count; i++)
            {
                ModuleBase module = all[i];
                if (module != null && string.Equals(module.Name, name, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>
        /// 恢复一个模块。<paramref name="carried"/>（可空）是改名迁移从旧段取来的值：
        /// 只当 Bind 的默认值用——新段已有键时 BepInEx 保留文件原值，因此不会覆盖，也不会重复写。
        /// 被用掉的键从 carried 里移除，剩下的交给 BindUnclaimed。
        /// <paramref name="aliasDefaults"/>（可空）是 M4 设置项改 key 迁移取来的旧值：只在新 key
        /// 不在文件里时当 Bind 的默认值。
        /// </summary>
        private void Restore(ModuleBase module, Dictionary<string, Dictionary<string, string>> carried,
            Dictionary<string, Dictionary<string, string>> aliasDefaults)
        {
            if (module == null) return;
            Hook(module);

            string section = ConfigMigrations.SectionNameOf(module);
            Dictionary<string, string> pending = null;
            if (carried != null) carried.TryGetValue(section, out pending);
            Dictionary<string, string> aliasMap = null;
            if (aliasDefaults != null) aliasDefaults.TryGetValue(section, out aliasMap);

            try
            {
                IReadOnlyList<Setting> settings = module.Settings;
                for (int i = 0; i < settings.Count; i++)
                {
                    Setting setting = settings[i];
                    if (!setting.Persistent) continue;
                    string key = KeyOf(setting.Key);
                    string raw = EncodeValue(setting.Serialize());
                    if (pending != null && pending.TryGetValue(key, out string carriedRaw))
                    {
                        raw = carriedRaw;
                        pending.Remove(key);
                    }
                    else if (aliasMap != null && aliasMap.TryGetValue(key, out string aliasRaw))
                    {
                        // M4：只在新 key 不在文件里时才会走到这里（CollectSettingAliasDefaults 已判过）。
                        raw = aliasRaw;
                    }
                    ConfigEntry<string> entry = _config.Bind(section, key, raw, Describe(setting));
                    setting.Deserialize(DecodeValue(entry.Value));
                }

                string enabledRaw = module.Enabled ? "1" : "0";
                if (pending != null && pending.TryGetValue(EnabledKey, out string carriedEnabled))
                {
                    enabledRaw = carriedEnabled;
                    pending.Remove(EnabledKey);
                }
                ConfigEntry<string> enabledEntry = _config.Bind(section, EnabledKey, enabledRaw, EnabledDescription);
                // 直接改模块，绕开 ModuleManager.SetEnabled 的 StateChanged。
                // L2：与 BoolSetting 共用同一解析规则（"1" 或 "true"）。
                // 恢复期间置标记：OnEnable 不做打开窗口等 UI 副作用（启动 / 语言重建都不弹窗）。
                bool prevRestoring = ModuleBase.RestoringFromConfig;
                ModuleBase.RestoringFromConfig = true;
                try { module.SetEnabled(BoolSetting.IsTrue(enabledEntry.Value)); }
                finally { ModuleBase.RestoringFromConfig = prevRestoring; }
            }
            catch (Exception e)
            {
                LivePlugin.Log?.LogError("配置恢复失败 " + module.Name + ": " + e);
            }
        }

        private void Persist(ModuleBase module)
        {
            if (module == null) return;

            string section = ConfigMigrations.SectionNameOf(module);
            try
            {
                IReadOnlyList<Setting> settings = module.Settings;
                for (int i = 0; i < settings.Count; i++)
                {
                    Setting setting = settings[i];
                    if (!setting.Persistent) continue;
                    string raw = EncodeValue(setting.Serialize());
                    ConfigEntry<string> entry = _config.Bind(section, KeyOf(setting.Key), raw, Describe(setting));
                    entry.Value = raw;
                }

                ConfigEntry<string> enabledEntry = _config.Bind(section, EnabledKey,
                    module.Enabled ? "1" : "0", EnabledDescription);
                enabledEntry.Value = module.Enabled ? "1" : "0";
            }
            catch (Exception e)
            {
                LivePlugin.Log?.LogError("配置保存失败 " + module.Name + ": " + e);
            }
        }

        private static string EnabledDescription
            => L.T("模块开关：\"1\" = 启用，\"0\" = 禁用。", "Module switch: \"1\" = enabled, \"0\" = disabled.");

        private static string Describe(Setting setting)
            => setting.GetType().Name + " " + setting.Label + L.T("（以 Serialize() 字符串保存）", " (stored as Serialize() string)");

        private static string KeyOf(string key) => EscapeKey(key);

        private const char ValueEscapeMarker = '~';

        /// <summary>只有会被 INI 解析破坏的值才需要转义。</summary>
        private static bool NeedsValueEscape(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            if (raw[0] == ValueEscapeMarker) return true;
            if (char.IsWhiteSpace(raw[0]) || char.IsWhiteSpace(raw[raw.Length - 1])) return true;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '\r' || c == '\n' || c == '\t') return true;
            }
            return false;
        }

        internal static string EncodeValue(string raw)
        {
            if (!NeedsValueEscape(raw)) return raw;

            StringBuilder sb = new StringBuilder(raw.Length + 8);
            sb.Append(ValueEscapeMarker);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case ' ': sb.Append("\\s"); break;
                    case '~': sb.Append("\\~"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        internal static string DecodeValue(string stored)
        {
            if (string.IsNullOrEmpty(stored) || stored[0] != ValueEscapeMarker || stored.Length == 1)
                return stored;

            StringBuilder sb = new StringBuilder(stored.Length);
            for (int i = 1; i < stored.Length; i++)
            {
                char c = stored[i];
                if (c != '\\' || i + 1 >= stored.Length)
                {
                    sb.Append(c);
                    continue;
                }
                char n = stored[++i];
                switch (n)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 's': sb.Append(' '); break;
                    case '\\': sb.Append('\\'); break;
                    case '~': sb.Append('~'); break;
                    default: sb.Append('\\').Append(n); break;
                }
            }
            return sb.ToString();
        }

        private static bool IsPlainKeyChar(char c)
            => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
               || c == '_' || c == '-' || c == '.';

        /// <summary>把非法字符转义为 %XXXX；全字符合法时原样返回。</summary>
        internal static string EscapeKey(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "_";

            StringBuilder sb = null;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (IsPlainKeyChar(c))
                {
                    sb?.Append(c);
                    continue;
                }
                if (sb == null)
                {
                    sb = new StringBuilder(raw.Length + 8);
                    sb.Append(raw, 0, i);
                }
                sb.Append('%').Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            }
            return sb == null ? raw : sb.ToString();
        }

        /// <summary>EscapeKey 的逆运算（两半成对放在本类，保证可逆）；非法 % 序列原样保留。</summary>
        internal static string UnescapeKey(string escaped)
        {
            if (string.IsNullOrEmpty(escaped)) return escaped;

            StringBuilder sb = new StringBuilder(escaped.Length);
            for (int i = 0; i < escaped.Length; i++)
            {
                char c = escaped[i];
                if (c == '%' && i + 4 < escaped.Length
                    && int.TryParse(escaped.Substring(i + 1, 4), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out int code))
                {
                    sb.Append((char)code);
                    i += 4;
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// 每帧驱动 ConfigStore 的去抖落盘（ConfigStore 本身不是 MonoBehaviour），
    /// 并在退出时补一次未落盘的保存。
    /// </summary>
    public sealed class ConfigStoreTicker : MonoBehaviour
    {
        private ConfigStore _owner;

        internal static ConfigStoreTicker Attach(ConfigStore owner)
        {
            try
            {
                var go = new GameObject("Live.ConfigStore");
                go.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(go);

                ConfigStoreTicker ticker = go.AddComponent<ConfigStoreTicker>();
                ticker._owner = owner;
                return ticker;
            }
            catch (Exception e)
            {
                LivePlugin.Log?.LogError("配置自动保存定时器创建失败: " + e);
                return null;
            }
        }

        private void Update()
        {
            if (_owner == null) return;
            try { _owner.Tick(); }
            catch (Exception e) { LivePlugin.Log?.LogError("配置自动保存失败: " + e); }
        }

        private void OnApplicationQuit()
        {
            if (_owner == null) return;
            try { _owner.Flush(); }
            catch (Exception e) { LivePlugin.Log?.LogError("退出时保存配置失败: " + e); }
        }
    }
}
