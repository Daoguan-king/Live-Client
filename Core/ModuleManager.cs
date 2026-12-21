using System;
using System.Collections.Generic;
using UnityEngine;

namespace Live.Core
{
    /// <summary>
    /// 模块注册表与生命周期调度。插件只把 Unity 回调转发到这里。
    /// </summary>
    public sealed class ModuleManager
    {
        private readonly List<ModuleBase> _modules = new List<ModuleBase>();

        /// <summary>某个模块的开关状态发生变化（快捷键 / GUI / 配置恢复都会触发）。</summary>
        public event Action<ModuleBase> StateChanged;

        public event Action<ModuleBase> Registered;

        public IReadOnlyList<ModuleBase> Modules => _modules;

        public void Register(ModuleBase module)
        {
            if (module == null) return;
            if (_modules.Exists(m => m.Name == module.Name))
            {
                LivePlugin.Log?.LogWarning("重复注册的模块: " + module.Name);
                return;
            }
            _modules.Add(module);
            MarkDebugSettings(module);
            Registered?.Invoke(module);
        }

        /// <summary>
        /// 把模块的调试类设置项（key 为 debug_timing / diag，或含 debug、verbose、trace、diag_ 前缀/后缀）
        /// 标为 IsDebug：这些项从普通设置弹层移入「模块调试」窗口。
        /// 注意 allowDiagonal 这类普通项不算（diag 只在作为独立词时匹配）。
        /// </summary>
        private static void MarkDebugSettings(ModuleBase module)
        {
            IReadOnlyList<Setting> settings = module == null ? null : module.Settings;
            if (settings == null) return;
            for (int i = 0; i < settings.Count; i++)
            {
                Setting setting = settings[i];
                if (setting != null && IsDebugSettingKey(setting.Key)) setting.IsDebug = true;
            }
        }

        private static bool IsDebugSettingKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (key.IndexOf("debug", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (key.IndexOf("verbose", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (key.IndexOf("trace", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (string.Equals(key, "diag", StringComparison.OrdinalIgnoreCase)) return true;
            if (key.StartsWith("diag_", StringComparison.OrdinalIgnoreCase)) return true;
            if (key.EndsWith("_diag", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public ModuleBase Get(string name)
        {
            for (int i = 0; i < _modules.Count; i++)
                if (_modules[i].Name == name) return _modules[i];
            return null;
        }

        public List<ModuleBase> GetCategory(ModuleCategory category)
        {
            var result = new List<ModuleBase>();
            for (int i = 0; i < _modules.Count; i++)
                if (_modules[i].Category == category) result.Add(_modules[i]);
            result.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCulture));
            return result;
        }

        public void SetEnabled(ModuleBase module, bool enabled)
        {
            if (module == null || module.Enabled == enabled) return;
            // 重新开启即视为「用户要求再试一次」：清掉上一次的自停用记录，
            // 否则一次换图瞬时的 NRE 会让该模块整个会话再也开不起来。
            if (enabled) ClearFailures(module);
            module.SetEnabled(enabled);
            StateChanged?.Invoke(module);
        }

        /// <summary>
        /// 卸载全部模块实例（语言切换后重建用）：先逐个关掉让 OnDisable 归还应释放的状态，
        /// 再清空注册表。调用方负责重新 RegisterAll 并恢复配置。
        /// </summary>
        public void ClearAll()
        {
            for (int i = 0; i < _modules.Count; i++)
            {
                ModuleBase m = _modules[i];
                if (!m.Enabled) continue;
                try { m.SetEnabled(false); }
                catch (Exception e) { LivePlugin.Log?.LogError("[Module] 卸载 " + m.Name + " 异常: " + e); }
            }
            _modules.Clear();
            Failed.Clear();
        }

        private static void ClearFailures(ModuleBase module)
        {
            string prefix = module.GetType().Name + ".";
            Failed.RemoveWhere(k => k.StartsWith(prefix, StringComparison.Ordinal));
        }

        public void Toggle(ModuleBase module) => SetEnabled(module, !module.Enabled);

        /// <summary>每帧处理模块自定义快捷键。</summary>
        public void HandleKeybinds()
        {
            for (int i = 0; i < _modules.Count; i++)
            {
                ModuleBase m = _modules[i];
                KeyCode key = m.Bind.Value;
                if (key == KeyCode.None) continue;
                if (Input.GetKeyDown(key)) Toggle(m);
            }
        }

        public void UpdateAll()
        {
            for (int i = 0; i < _modules.Count; i++)
            {
                ModuleBase m = _modules[i];
                if (!m.Enabled) continue;
                try { m.OnUpdate(); }
                catch (System.Exception e) { Fail(m, "OnUpdate", e); }
            }
        }

        public void GuiAll()
        {
            for (int i = 0; i < _modules.Count; i++)
            {
                ModuleBase m = _modules[i];
                if (!m.Enabled) continue;
                try { m.OnGui(); }
                catch (System.Exception e) { Fail(m, "OnGui", e); }
            }
        }

        private static readonly System.Collections.Generic.HashSet<string> Failed = new System.Collections.Generic.HashSet<string>();

        /// <summary>
        /// 单个模块抛异常不得冒泡出 Plugin.Update：否则同一帧后续的输入阻断/EditMode 刷新被跳过，
        /// Blocked 会闩死在上一帧（GUI 还能开关，但游戏键鼠全哑）。抛一次的模块直接关掉并记一条日志。
        /// </summary>
        private static void Fail(ModuleBase module, string where, System.Exception e)
        {
            string key = module.GetType().Name + "." + where;
            if (Failed.Add(key))
            {
                BepInEx.Logging.ManualLogSource log = LivePlugin.Log;
                if (log != null) log.LogError("[Module] " + module.DisplayName + "." + where + " 异常，已停用: " + e);
            }
            try { module.SetEnabled(false); }
            catch { /* 忽略 */ }
        }

        public void DisableAll()
        {
            for (int i = 0; i < _modules.Count; i++)
                if (_modules[i].Enabled) SetEnabled(_modules[i], false);
        }
    }
}
