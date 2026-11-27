using System.Collections.Generic;
using UnityEngine;

namespace Live.Core
{
    /// <summary>
    /// 功能模块基类。作弊功能全部作为子类挂在 Modules/ 下，
    /// ModuleRegistry 通过反射自动注册（无需手工维护列表）。
    /// </summary>
    public abstract class ModuleBase
    {
        private readonly List<Setting> _settings = new List<Setting>();

        /// <summary>内部标识，用于配置文件与快捷键，保持稳定不变。</summary>
        public abstract string Name { get; }

        public virtual string DisplayName => Name;

        public virtual string Description => "";

        public abstract ModuleCategory Category { get; }

        public bool Enabled { get; private set; }

        public KeybindSetting Bind { get; }

        public IReadOnlyList<Setting> Settings => _settings;

        protected ModuleBase()
        {
            Bind = Add(new KeybindSetting("bind", L.T("快捷键", "Keybind"), KeyCode.None));
        }

        protected T Add<T>(T setting) where T : Setting
        {
            _settings.Add(setting);
            return setting;
        }

        public void SetEnabled(bool enabled)
        {
            if (Enabled == enabled) return;
            Enabled = enabled;
            if (enabled) OnEnable();
            else OnDisable();
        }

        public void Toggle() => SetEnabled(!Enabled);

        public virtual void OnEnable() { }
        public virtual void OnDisable() { }
        public virtual void OnUpdate() { }
        public virtual void OnGui() { }

        public override string ToString() => Name;
    }
}
