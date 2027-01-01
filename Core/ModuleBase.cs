using System.Collections.Generic;
using System;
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

        /// <summary>
        /// ConfigStore 正在按配置恢复模块开关（启动加载 / 语言切换重建）。此时 OnEnable 不得打开窗口等 UI 副作用，
        /// 否则每次启动 / 切语言都会把窗口重新弹出来；用户手动拨开关走 ModuleManager.SetEnabled，此标记为 false。
        /// </summary>
        internal static bool RestoringFromConfig;

        public bool Enabled { get; private set; }

        /// <summary>
        /// 运行期故障标记（H4）：Enabled 保留用户意图（故障不落盘），Faulted=true 表示本实例因异常停跑。
        /// 调度一律看 Running；用户重新启用时清掉 Faulted 并重试 OnEnable。
        /// </summary>
        public bool Faulted { get; internal set; }

        /// <summary>实际调度判据：用户意图开启且未处于故障态。</summary>
        public bool Running => Enabled && !Faulted;

        public KeybindSetting Bind { get; }

        public IReadOnlyList<Setting> Settings => _settings;

        protected ModuleBase()
        {
            Bind = Add(new KeybindSetting("bind", L.K("keybind"), KeyCode.None));
        }

        protected T Add<T>(T setting) where T : Setting
        {
            _settings.Add(setting);
            return setting;
        }

        public void SetEnabled(bool enabled)
        {
            if (enabled)
            {
                if (Enabled && !Faulted) return;

                if (Enabled)
                {
                    // 运行期故障后的重试：先把上一次 OnEnable 可能已经拿到的状态归还，再重新启用。
                    try { OnDisable(); }
                    catch (Exception e) { LivePlugin.Log?.LogError("[Module] " + Name + " OnDisable 异常: " + e); }
                    Enabled = false;
                    Faulted = false;
                }

                // 一次性模块（Blink / Immortal / Baritone 健康检查）在 OnEnable 内部走 Manager.SetEnabled(this, false) 自关：
                // 自关路径要求此刻 Enabled 已经为 true，否则 ModuleManager 的「未启用且未故障」早退会把自关请求丢掉。
                // 因此先置位再调用 OnEnable；OnEnable 抛出时回滚为未启用并继续向上抛（M1），由 ModuleManager 记录/标故障。
                Enabled = true;
                Faulted = false;
                try { OnEnable(); }
                catch
                {
                    Enabled = false;
                    Faulted = false;
                    throw;
                }
                // 不在这里重写 Enabled：OnEnable 内已经自关的模块必须保持关闭（Enabled=false）。
                return;
            }

            if (!Enabled)
            {
                Faulted = false;
                return;
            }

            // H4：OnDisable 异常必须 LogError（绝不静默），同时保证状态仍落到未启用。
            try { OnDisable(); }
            catch (Exception e) { LivePlugin.Log?.LogError("[Module] " + Name + " OnDisable 异常: " + e); }
            finally
            {
                Enabled = false;
                Faulted = false;
            }
        }

        public void Toggle() => SetEnabled(!Enabled);

        public virtual void OnEnable() { }
        public virtual void OnDisable() { }
        public virtual void OnUpdate() { }
        public virtual void OnGui() { }

        public override string ToString() => Name;
    }
}
