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
            // L1：按分隔符分词后整词比较，避免 showTracers / allowDiagonal 这类普通 key 被误判成调试项。
            string[] parts = key.Split(new[] { '_', '-', '.' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Equals("debug", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("verbose", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("trace", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("diag", StringComparison.OrdinalIgnoreCase)) return true;
            }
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
            if (module == null) return;
            if (enabled)
            {
                if (module.Running) return;
                // 重新开启即视为「用户要求再试一次」：清掉上一次的自停用记录，
                // 否则一次换图瞬时的 NRE 会让该模块整个会话再也开不起来。
                ClearFailures(module);
            }
            else if (!module.Enabled && !module.Faulted)
            {
                return;
            }

            // M1 + H4：OnEnable 失败由 ModuleBase 回滚 Enabled=false，这里标 Faulted 并记录；
            // OnDisable 异常已由 ModuleBase 记 Error。两种情况都必须照常触发 StateChanged（toast/标脏）。
            int changesBefore = _stateChangeCount;
            try { module.SetEnabled(enabled); }
            catch (Exception e)
            {
                if (enabled) module.Faulted = true;
                LivePlugin.Log?.LogError("[Module] " + module.DisplayName + (enabled ? " 启用失败，已回滚: " : " 停用失败: ") + e);
            }
            // 一次性模块在 OnEnable 内自关：内层 SetEnabled(this,false) 已经触发过本模块的 StateChanged（toast/标脏各一次），
            // 外层再补发只会重复弹一条相同通知。故障路径 Faulted=true 仍然补发（文案是「因异常已停用」）。
            if (_stateChangeCount != changesBefore && ReferenceEquals(_lastStateChanged, module) && !module.Enabled && !module.Faulted) return;
            RaiseStateChanged(module);
        }

        private ModuleBase _lastStateChanged;
        private int _stateChangeCount;

        private void RaiseStateChanged(ModuleBase module)
        {
            _lastStateChanged = module;
            _stateChangeCount++;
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
                if (!m.Enabled && !m.Faulted) continue;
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

        // 故障态（Enabled=true、Faulted=true）按「未运行」处理：按一次热键/GUI 点击即重试启用。
        public void Toggle(ModuleBase module) => SetEnabled(module, !module.Running);

        /// <summary>每帧处理模块自定义快捷键。</summary>
        public void HandleKeybinds()
        {
            for (int i = 0; i < _modules.Count; i++)
            {
                ModuleBase m = _modules[i];
                // 这里不能按 Running 过滤：关闭或故障的模块正是要靠热键重新打开/重试的。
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
                if (!m.Running) continue;
                try { m.OnUpdate(); }
                catch (System.Exception e) { Fail(m, "OnUpdate", e); }
            }
        }

        public void GuiAll()
        {
            for (int i = 0; i < _modules.Count; i++)
            {
                ModuleBase m = _modules[i];
                if (!m.Running) continue;
                try { m.OnGui(); }
                catch (System.Exception e) { Fail(m, "OnGui", e); }
            }
        }

        private static readonly System.Collections.Generic.HashSet<string> Failed = new System.Collections.Generic.HashSet<string>();

        /// <summary>
        /// 单个模块抛异常不得冒泡出 Plugin.Update：否则同一帧后续的输入阻断/EditMode 刷新被跳过，
        /// Blocked 会闩死在上一帧（GUI 还能开关，但游戏键鼠全哑）。抛一次的模块直接关掉并记一条日志。
        /// </summary>
        private void Fail(ModuleBase module, string where, System.Exception e)
        {
            string key = module.GetType().Name + "." + where;
            if (Failed.Add(key))
            {
                BepInEx.Logging.ManualLogSource log = LivePlugin.Log;
                if (log != null) log.LogError("[Module] " + module.DisplayName + "." + where + " 异常，因异常已停用（故障态）: " + e);
            }
            // H4：不再把 Enabled 写 0（用户意图与运行态分离，故障不落盘、OnDisable 不在这里被吞异常）。
            module.Faulted = true;
            RaiseStateChanged(module);
        }

        public void DisableAll()
        {
            for (int i = 0; i < _modules.Count; i++)
                if (_modules[i].Enabled || _modules[i].Faulted) SetEnabled(_modules[i], false);
        }
    }
}
