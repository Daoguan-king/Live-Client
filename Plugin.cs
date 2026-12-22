using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules;
using Live.Patches;
using Live.Utils;
using UnityEngine;

namespace Live
{
    [BepInPlugin(Guid, "Live", Version)]
    public sealed class LivePlugin : BaseUnityPlugin
    {
        public const string Guid = "com.live.casualties";
        public const string Version = "1.4.0";

        internal static LivePlugin Instance { get; private set; }

        internal static ManualLogSource Log => Instance == null ? null : Instance.Logger;

        internal ModuleManager Modules { get; private set; }

        internal ClickGuiManager ClickGui { get; private set; }

        /// <summary>界面语言（LiveGUI/Language）：Plugin 先绑定，ClickGuiManager 复用同一条 entry。</summary>
        internal static BepInEx.Configuration.ConfigEntry<int> LanguageEntry { get; private set; }

        private ConfigStore _store;

        private Harmony _harmony;

        // M5：语言重建待办由 Plugin 自己保管——ClickGui.TakeLanguageReload 取走后，
        // 只有整次重建成功才清除；失败按 1 秒退避重试。
        private bool _languageReloadPending;
        private bool _languageReloadEnglish;
        private float _languageReloadRetryAt;

        // H11：世界重载探测（world 由无到有 / 换了一个 WorldGeneration 实例时清空 ModuleLog 去重表）。
        private WorldGeneration _lastWorld;
        private bool _worldWasMissing;
        private bool _worldProbeErrorLogged;

        private void Awake()
        {
            Instance = this;
            UnityEngine.SceneManagement.SceneManager.sceneUnloaded += OnSceneUnloaded;

            // 语言必须在模块构造之前确定：设置项标签是在构造函数里一次性写死的。
            // 首次运行的默认值跟随系统语言：中文系统给中文，其它给英文（面向海外下载）。
            int defaultLanguage = Application.systemLanguage == SystemLanguage.ChineseSimplified
                || Application.systemLanguage == SystemLanguage.ChineseTraditional
                || Application.systemLanguage == SystemLanguage.Chinese ? 0 : 1;
            L.SetLanguage(defaultLanguage == 1 ? L.Lang.English : L.Lang.Chinese);
            LanguageEntry = Config.Bind("LiveGUI", "Language", defaultLanguage,
                L.T("界面语言：0=中文，1=English（运行期切换对模块设置项需重启游戏生效）",
                    "Interface language: 0=Chinese, 1=English (changing it at runtime takes effect for module setting labels after a restart)"));
            L.SetLanguage(LanguageEntry.Value == 1 ? L.Lang.English : L.Lang.Chinese);

            Modules = new ModuleManager();
            ModuleRegistry.RegisterAll(Modules);

            _store = new ConfigStore(Config, Modules);
            // 注意：_store.LoadAll() 会按配置直接 SetEnabled→OnEnable（如 Baritone 的健康检查要数补丁），
            // 必须等下面的 _harmony.PatchAll 全部挂完之后再恢复，否则启动时启用的模块会看到「补丁还没挂」而被拒绝启用。

            ClickGui = new ClickGuiManager(Modules, Config);
            ClickGui.LoadState();

            // 统一在此处接线：任何来源（GUI 点击 / 快捷键）的开关都会弹 toast。
            // 配置恢复走 ModuleBase.SetEnabled，不经过 StateChanged，因此启动时不会刷屏。
            Modules.StateChanged += module =>
            {
                if (module == null) return;
                // H4：故障态不是用户关闭——toast 明确写「因异常已停用」，而不是按 Enabled=true 误报启用。
                if (module.Faulted)
                {
                    Notifications.Show(module.DisplayName + " " + L.T("因异常已停用", "stopped after an error"), false);
                    return;
                }
                Notifications.Show(module.DisplayName, module.Enabled);
            };

            _harmony = new Harmony(Guid);
            // 逐个补丁类挂载：单个补丁类签名不合法只失去它自己，不能拖垮整个模组。
            int failed = 0;
            Type[] types;
            try { types = typeof(LivePlugin).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e)
            {
                // H3：游戏更新删/改任一被补丁类引用的类型时 GetTypes 会抛 ReflectionTypeLoadException；
                // 只丢加载失败的类型（e.Types 里的 null），其余补丁类照常挂载，并逐条输出 LoaderExceptions。
                types = e.Types;
                var messages = new List<string>();
                Exception[] loaders = e.LoaderExceptions;
                if (loaders != null)
                {
                    for (int i = 0; i < loaders.Length; i++)
                    {
                        if (loaders[i] == null) continue;
                        string message = loaders[i].GetType().Name + ": " + loaders[i].Message;
                        if (!messages.Contains(message)) messages.Add(message);
                    }
                }
                Logger.LogError("[Live] 类型加载失败 " + messages.Count + " 条，其余补丁类继续挂载: " +
                    (messages.Count == 0 ? "(LoaderExceptions 为空)" : string.Join(" | ", messages)));
            }
            catch (Exception e)
            {
                types = Type.EmptyTypes;
                Logger.LogError("[Live] 类型枚举失败，跳过全部补丁挂载: " + e);
            }
            foreach (Type type in types)
            {
                if (type == null) continue;
                bool isPatch;
                try { isPatch = IsPatchClass(type); }
                catch (Exception e)
                {
                    Logger.LogError("[Live] 检查补丁类 " + type.FullName + " 失败：" + e.GetType().Name + ": " + e.Message);
                    continue;
                }
                if (!isPatch) continue;
                try { _harmony.PatchAll(type); }
                catch (Exception e)
                {
                    failed++;
                    Logger.LogError("[Live] 补丁类 " + type.FullName + " 挂载失败：" + e.GetType().Name + ": " + e.Message);
                }
            }
            Logger.LogInfo("输入拦截补丁已挂载，覆盖 " + _harmony.GetPatchedMethods().Count() + " 个方法" + (failed > 0 ? "，失败 " + failed + " 个补丁类" : ""));

            // 补丁挂完再按配置恢复模块开关（OnEnable 里做补丁健康检查的模块才看得见已挂的补丁）。
            _store.LoadAll();

            Logger.LogInfo("Live " + Version + " 已加载，模块 " + Modules.Modules.Count + " 个");
        }

        private static bool IsPatchClass(Type type)
        {
            if (type.GetCustomAttributes(typeof(HarmonyPatch), true).Length > 0) return true;
            if (type.GetCustomAttributes(typeof(HarmonyPatchAll), true).Length > 0) return true;
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (method.GetCustomAttributes(typeof(HarmonyPatch), true).Length > 0) return true;
            return false;
        }

        private void Update()
        {
            // 语言切换要重建模块与 GUI：放在帧首做，绝不在 OnGUI 的渲染过程中改建表结构。
            ApplyPendingLanguage();
            DetectWorldReload();

            // 行前与行后各收敛一次：任一模块抛异常也不能让 Blocked 停在旧值上。
            SyncInputLock();

            try
            {
                if (ClickGui != null) ClickGui.HandleInput();

                // 键位捕获/文本编辑期间跳过模块快捷键派发，但 OnUpdate 必须照常跑，
                // 否则正在生效的功能会在编辑输入框时被冻结整段时间。
                if (ClickGui == null || !ClickGui.CapturingKey) Modules.HandleKeybinds();
                Modules.UpdateAll();
            }
            catch (System.Exception e)
            {
                Logger.LogError("[Live] Update 异常: " + e);
            }
            finally
            {
                SyncInputLock();
            }
        }

        private void ApplyPendingLanguage()
        {
            if (ClickGui != null && ClickGui.TakeLanguageReload(out bool english))
            {
                // M5：把待办从 ClickGui 接过来自己保管——重建成功才清掉，失败下帧/1s 后重试。
                _languageReloadPending = true;
                _languageReloadEnglish = english;
            }
            if (!_languageReloadPending) return;
            if (Time.realtimeSinceStartup < _languageReloadRetryAt) return;
            ReloadForLanguage(_languageReloadEnglish);
        }

        /// <summary>
        /// 语言切换的落地点。模块设置项标签与窗口标题都是构造时由 L.T() 生成的字符串，
        /// 就地刷新不可能，只能重建实例；顺序必须是「落盘 → 卸载 → 换语言 → 重建 → 恢复配置」，
        /// 否则新实例会带着默认值起来，把用户没保存的改动冲掉。
        /// </summary>
        internal void ReloadForLanguage(bool english)
        {
            bool wasVisible = ClickGui != null && ClickGui.Visible;
            bool rebuilt = false;

            try
            {
                try { _store?.SaveAll(); }
                catch (Exception e) { Logger.LogError("[Live] 语言切换前保存配置失败: " + e); }
                // H5：重建期间 config 的自动保存（LanguageEntry.Value 赋值等）也并入整批，写盘只由 LoadAll 末尾那一次完成。
                Action rebuild = () =>
                {
                    if (ClickGui != null)
                    {
                        ClickGui.ShutdownForReload();
                        // 旧实例已经收尾（Visible=false、状态已保存）：置空，避免后续步骤抛出时留下一个已关停的实例。
                        ClickGui = null;
                    }

                    Modules.ClearAll();
                    HudLayer.ReleaseAllInput();   // M2：语言重建不保留任何输入闩，并记录被清持有者
                    ModuleLog.ResetAll();          // H11：重建后复发故障重新留下首条 Error
                    L.SetLanguage(english ? L.Lang.English : L.Lang.Chinese);
                    int value = english ? 1 : 0;
                    if (LanguageEntry != null && LanguageEntry.Value != value) LanguageEntry.Value = value;

                    ModuleRegistry.RegisterAll(Modules);
                    if (_store != null) _store.Reload();

                    ClickGui = new ClickGuiManager(Modules, Config);
                    ClickGui.LoadState();
                    if (wasVisible) ClickGui.Toggle();
                };
                if (_store != null) _store.WithBatchSave(rebuild);
                else rebuild();
                rebuilt = true;

                Logger.LogInfo("[Live] 界面语言切换到 " + (english ? "English" : "中文") + "，已重建 " + Modules.Modules.Count + " 个模块");
            }
            catch (Exception e)
            {
                Logger.LogError("[Live] 界面语言重建异常: " + e);
            }
            finally
            {
                if (rebuilt)
                {
                    _languageReloadPending = false;
                }
                else
                {
                    // M5 兜底：至少保证 ClickGui 不是 null（用当前模块表重建一个最小实例）；
                    // 整次重建的标志保留到成功为止，1 秒后再试，绝不每帧刷错。
                    if (ClickGui == null)
                    {
                        try
                        {
                            ClickGui = new ClickGuiManager(Modules, Config);
                            ClickGui.LoadState();
                            if (wasVisible) ClickGui.Toggle();
                        }
                        catch (Exception fallback)
                        {
                            Logger.LogError("[Live] 界面语言重建兜底失败: " + fallback);
                        }
                    }
                    _languageReloadRetryAt = Time.realtimeSinceStartup + 1f;
                }
            }
        }

        /// <summary>
        /// H11：场景卸载时清空全部 ModuleLog 去重/计数表（换图后复发故障重新留下首条 Error）。
        /// </summary>
        private void OnSceneUnloaded(UnityEngine.SceneManagement.Scene scene)
        {
            ModuleLog.ResetAll();
        }

        /// <summary>
        /// H11：世界重载探测。世界由无到有，或 WorldGeneration 实例被替换（读档/新开局）时清表。
        /// 原地 RegenerateWorld（同一个 world 实例、worldExists 始终为真）无法在这里察觉，
        /// 那需要由 RegenerateWorld 的统一失效入口调用 ModuleLog.ResetAll()（见审计 M30/H11）。
        /// </summary>
        private void DetectWorldReload()
        {
            try
            {
                WorldGeneration world = WorldGeneration.world;
                if (world == null || !world.worldExists)
                {
                    _worldWasMissing = true;
                    _lastWorld = null;
                    return;
                }
                if (_worldWasMissing || !ReferenceEquals(world, _lastWorld))
                {
                    _worldWasMissing = false;
                    _lastWorld = world;
                    ModuleLog.ResetAll();
                }
            }
            catch (Exception e)
            {
                if (_worldProbeErrorLogged) return;
                _worldProbeErrorLogged = true;
                Logger.LogError("[Live] 世界重载探测失败: " + e);
            }
        }

        /// <summary>GUI 可见 ⇒ 游戏侧输入整体失效（鼠标不穿透、键盘不操控角色/相机）；HUD 也只在此时接管鼠标。</summary>
        private void SyncInputLock()
        {
            // M2：先剔除已销毁的 Unity 对象与已停用/故障的模块持有者，再求值 WantsInput。
            HudLayer.PruneDead();
            // HUD 元素（如寻路的快速导航）也可能自己需要鼠标：它与 ClickGUI 共用同一套输入闩。
            bool guiVisible = (ClickGui != null && ClickGui.Visible) || HudLayer.WantsInput;
            GameInputBlocker.Blocked = guiVisible;
            HudLayer.SyncEditMode(guiVisible);
        }

        private void OnGUI()
        {
            Modules.GuiAll();
            HudLayer.Render();   // 雷达等常驻 HUD：画在 ClickGUI 之下，GUI 窗口保持置顶
            if (ClickGui != null) ClickGui.Render();
            Notifications.Draw();
        }

        private void OnDestroy()
        {
            try
            {
                UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= OnSceneUnloaded;
                if (_harmony != null) _harmony.UnpatchSelf();
                if (ClickGui != null) ClickGui.SaveState();
                if (_store != null) _store.SaveAll();
            }
            catch (System.Exception e)
            {
                Logger.LogError("保存配置失败: " + e);
            }
            ModuleLog.ResetAll();
            Instance = null;
        }
    }
}
