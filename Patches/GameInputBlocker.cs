using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using Live.Core;
using UnityEngine;

namespace Live.Patches
{
    /// <summary>
    /// ClickGUI 输入阻断的唯一状态源与执行器。
    ///
    /// 契约（Plugin.Update 每帧写入）：<c>GameInputBlocker.Blocked = ClickGui.Visible</c>。
    /// 写同一值不产生任何副作用（setter 首行即短路），Blocked=false 时全类不做任何工作。
    ///
    /// 职责：
    ///   1. 状态切换时停用/精确恢复 EventSystem.current（纯反射，不新增 UnityEngine.UI 引用）；
    ///   2. 鼠标按住期间被阻断造成的“丢帧释放”在恢复时清理，避免卡在拖拽/抓握态：
    ///      物品拖拽只清引用不回放世界侧松手（M6，避免把物品丢到世界），小游戏抓握仍调 ForceUngrab；
    ///   3. 命中日志（Debug，每个阻断周期每种命中一次）+ 异常一次性日志（Error）。
    /// </summary>
    public static class GameInputBlocker
    {
        private const string EventSystemTypeName = "UnityEngine.EventSystems.EventSystem, UnityEngine.UI";
        private const string Prefix = "[输入阻断] ";

        private static bool _blocked;

        /// <summary>每种命中在每个阻断周期只记一次，避免 Debug 刷屏。</summary>
        private static readonly HashSet<string> Hits = new HashSet<string>();

        /// <summary>H11：改用 ModuleLog（首次 Error、之后每 100 次或 60s 一条计数 Warn；Plugin 统一 ResetAll）。</summary>
        private static readonly ModuleLog Log = new ModuleLog(Prefix.Trim());

        // ── EventSystem 反射缓存 ──
        private static Type _eventSystemType;
        private static PropertyInfo _eventSystemCurrent;
        private static PropertyInfo _behaviourEnabled;

        /// <summary>L3：阻断期间可能切换多个 EventSystem 实例——每个被我们停用的实例都记下原状态，恢复时逐个还原。</summary>
        private struct DisabledEventSystem
        {
            public object Instance;
            public bool SavedEnabled;
        }

        private static readonly List<DisabledEventSystem> DisabledEventSystems = new List<DisabledEventSystem>();

        // ── 拖拽回放所需的反射缓存 ──
        private static object _camera;
        private static object _minigame;
        private static FieldInfo _dragItemField;
        private static MethodInfo _forceUngrabMethod;

        private static InputBlockerDriver _driver;

        /// <summary>true = ClickGUI 打开，游戏侧输入全部失效。</summary>
        public static bool Blocked
        {
            get { return _blocked; }
            set
            {
                if (value == _blocked) return;
                _blocked = value;
                try { OnChanged(value); }
                catch (Exception e) { LogErrorOnce("toggle", e); }
            }
        }

        // ───────────────────────── 状态切换 ─────────────────────────

        private static void OnChanged(bool blocked)
        {
            Hits.Clear();

            if (blocked)
            {
                LogInfo(Prefix + "游戏侧输入已阻断（PlayerCamera / 小程序 / 按键绑定 / EventSystem）");
                EnsureDriver();
                Enforce();
                return;
            }

            RestoreEventSystem();
            ReleaseStaleGestures();
            LogInfo(Prefix + "游戏侧输入已恢复");
        }

        // ───────────────────── 每帧维持（仅阻断期间） ─────────────────────

        /// <summary>EventSystem.current 可能被重建，阻断期间每帧重新确认。</summary>
        internal static void Enforce()
        {
            try
            {
                if (!ResolveEventSystem()) return;

                object current = _eventSystemCurrent.GetValue(null, null);
                if (ReferenceEquals(current, null)) return;

                for (int i = 0; i < DisabledEventSystems.Count; i++)
                {
                    if (!ReferenceEquals(DisabledEventSystems[i].Instance, current)) continue;
                    // 已由我们停用；若被游戏重新启用则再次停用（保持“打开期间始终失效”）。
                    if (ReadEnabled(current)) WriteEnabled(current, false);
                    return;
                }

                // 首次，或场景重建后出现了新的 EventSystem 实例：逐个记录，旧实例状态不丢（L3）。
                DisabledEventSystems.Add(new DisabledEventSystem { Instance = current, SavedEnabled = ReadEnabled(current) });
                WriteEnabled(current, false);
                Hit("EventSystem.current.enabled=false");
            }
            catch (Exception e) { LogErrorOnce("enforce", e); }
        }

        private static void RestoreEventSystem()
        {
            try
            {
                for (int i = 0; i < DisabledEventSystems.Count; i++)
                {
                    DisabledEventSystem record = DisabledEventSystems[i];
                    if (ReferenceEquals(record.Instance, null)) continue;
                    if (!IsAlive(record.Instance)) continue; // 实例已被销毁/替换：新实例本来就是启用状态
                    WriteEnabled(record.Instance, record.SavedEnabled);
                }
            }
            catch (Exception e) { LogErrorOnce("restore", e); }
            finally { DisabledEventSystems.Clear(); }
        }

        private static bool ResolveEventSystem()
        {
            if (_eventSystemType != null && _eventSystemCurrent != null && _behaviourEnabled != null) return true;

            Type type = FindType(EventSystemTypeName);
            if (type == null) { LogErrorOnce("es-type", new InvalidOperationException("未找到 UnityEngine.EventSystems.EventSystem 类型")); return false; }

            _eventSystemCurrent = type.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
            if (_eventSystemCurrent == null) { LogErrorOnce("es-current", new InvalidOperationException(type.FullName + ".current 不存在")); return false; }

            // EventSystem 继承 Behaviour，enabled 定义在基类上。
            _behaviourEnabled = type.GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
            if (_behaviourEnabled == null) { LogErrorOnce("es-enabled", new InvalidOperationException(type.FullName + ".enabled 不存在")); return false; }

            _eventSystemType = type;
            return true;
        }

        private static bool ReadEnabled(object behaviour) { return (bool)_behaviourEnabled.GetValue(behaviour, null); }

        private static void WriteEnabled(object behaviour, bool enabled) { _behaviourEnabled.SetValue(behaviour, enabled, null); }

        // ───────────────────── 拖拽 / 抓握残留清理（需求 6） ─────────────────────

        /// <summary>
        /// 阻断期间游戏读不到鼠标抬起，真实手势状态会停滞。恢复时：
        ///   · 鼠标仍按住 → 抬起事件尚未发生，游戏状态自洽，不干预；
        ///   · 鼠标已松开 → 释放事件被吞掉：物品拖拽只清引用（M6），小游戏抓握回放 ForceUngrab。
        /// </summary>
        private static void ReleaseStaleGestures()
        {
            try
            {
                if (Input.GetKey(KeyCode.Mouse0)) { Hit("gesture.stillHeld"); return; }
                ReleaseCameraDrag();
                ForceMinigameUngrab();
            }
            catch (Exception e) { LogErrorOnce("gestures", e); }
        }

        private static void ReleaseCameraDrag()
        {
            object camera = _camera;
            if (ReferenceEquals(camera, null)) return;
            if (!IsAlive(camera)) { _camera = null; return; }

            if (_dragItemField == null)
                _dragItemField = camera.GetType().GetField("dragItem", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (_dragItemField == null) { LogErrorOnce("dragItem", new MissingFieldException("PlayerCamera.dragItem 不存在")); return; }

            if (ReferenceEquals(_dragItemField.GetValue(camera), null)) return; // 未处于拖拽态

            // M6：GUI 期间松手时玩家是在界面上松手，不是在世界坐标丢下。AsmScan 取证
            // PlayerCamera.HandleReleaseDragging(uiCasts) 在 uiCasts 为空时会走 TryPerformWorldActions()，
            // 原实现用空射线列表回放 = 把背包物品丢到世界/实体身上。默认改为只清拖拽引用，不触发世界侧动作。
            ClearDragReference(camera, "GUI 期间松手：只清理拖拽引用，不回放世界侧松手");
            Hit("PlayerCamera.dragItem(cleared)");
        }

        /// <summary>清掉拖拽引用并隐藏拖拽图标，避免幽灵拖拽；不调用游戏的世界侧松手动作。</summary>
        private static void ClearDragReference(object camera, string reason)
        {
            LogInfo(Prefix + reason);
            _dragItemField.SetValue(camera, null);
            HideMember(camera, "dragImage");
            HideMember(camera, "playerDragIndicator");
        }

        private static void ForceMinigameUngrab()
        {
            object minigame = _minigame;
            if (ReferenceEquals(minigame, null)) return;
            if (!IsAlive(minigame)) { _minigame = null; return; }

            if (_forceUngrabMethod == null)
                _forceUngrabMethod = minigame.GetType().GetMethod("ForceUngrab", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (_forceUngrabMethod == null) { LogErrorOnce("forceUngrab", new MissingMethodException("MinigameBase.ForceUngrab 不存在")); return; }

            // 原方法自带 handClicking 守卫：没在抓着东西时直接返回。
            _forceUngrabMethod.Invoke(minigame, null);
            Hit("MinigameBase.ForceUngrab(replay)");
        }

        private static void HideMember(object target, string fieldName)
        {
            try
            {
                FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                object component = field == null ? null : field.GetValue(target);
                if (ReferenceEquals(component, null) || !IsAlive(component)) return;
                PropertyInfo enabled = component.GetType().GetProperty("enabled", BindingFlags.Instance | BindingFlags.Public);
                if (enabled != null) enabled.SetValue(component, false, null);
            }
            catch (Exception e) { LogErrorOnce("hide:" + fieldName, e); }
        }

        // ───────────────────── patch 侧入口 ─────────────────────

        /// <summary>PlayerCamera.Update 前缀在阻断期间调用：缓存实例（恢复时回放释放动作）。</summary>
        internal static void NoteCamera(object instance) { _camera = instance; }

        /// <summary>MinigameBase.Update 前缀在阻断期间调用。</summary>
        internal static void NoteMinigame(object instance) { _minigame = instance; }

        /// <summary>命中日志：每个阻断周期每种命中一次，Info 级别（用户日志默认可见，便于自诊断）。</summary>
        internal static void Hit(string tag)
        {
            // 日志绝不能反过来影响 patch 判定：整段吞异常。
            try
            {
                ManualLogSource log = LivePlugin.Log;
                if (log == null) return;
                if (!Hits.Add(tag)) return;
                log.LogInfo(Prefix + "命中 " + tag);
            }
            catch { /* 忽略 */ }
        }

        // ───────────────────── 基础设施 ─────────────────────

        private static void EnsureDriver()
        {
            try
            {
                if (_driver != null) return;
                var host = new GameObject("Live.InputBlocker");
                host.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(host);
                _driver = host.AddComponent<InputBlockerDriver>();
            }
            catch (Exception e) { LogErrorOnce("driver", e); }
        }

        private static Type FindType(string qualifiedName)
        {
            Type type = Type.GetType(qualifiedName, false);
            if (type != null) return type;

            string fullName = qualifiedName;
            int comma = qualifiedName.IndexOf(',');
            if (comma > 0) fullName = qualifiedName.Substring(0, comma).Trim();

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                try
                {
                    type = assemblies[i].GetType(fullName, false);
                    if (type != null) return type;
                }
                catch { /* 单个程序集失败不影响整体探测 */ }
            }
            return null;
        }

        /// <summary>Unity 对象是否仍存活（非 UnityEngine.Object 视为存活）。</summary>
        private static bool IsAlive(object instance)
        {
            UnityEngine.Object unityObject = instance as UnityEngine.Object;
            return ReferenceEquals(unityObject, null) || unityObject != null;
        }

        internal static void LogInfo(string message)
        {
            try
            {
                ManualLogSource log = LivePlugin.Log;
                if (log != null) log.LogInfo(message);
            }
            catch { /* 忽略 */ }
        }

        internal static void LogErrorOnce(string key, Exception exception)
        {
            try
            {
                if (LivePlugin.Log == null) return;
                // H11：常量 key 拼上异常类型与消息——同一位置的不同故障各自留下首条 Error，不再互相遮蔽。
                Log.Once(key + " 失败 [" + exception.GetType().Name + ": " + exception.Message + "]", exception);
            }
            catch { /* 忽略 */ }
        }
    }

    /// <summary>
    /// 阻断期间每帧维持 EventSystem 失效的宿主；首次打开 ClickGUI 时创建并常驻（未阻断时仅一次布尔判断）。
    /// </summary>
    internal sealed class InputBlockerDriver : MonoBehaviour
    {
        private void Update()
        {
            if (!GameInputBlocker.Blocked) return;

            // 自愈：Blocked 只在"确实有界面要鼠标"时允许生效（ClickGUI 可见，或有 HUD 元素自己
            // 声明要输入，例如寻路的快速导航面板）。若某一帧刷新被异常跳过导致它闩死在 true，
            // 这里立刻放开，避免"GUI 能开关但游戏键鼠全哑"。
            // 注意：只认 ClickGUI.Visible 会让「只有 HUD 要输入」的帧被判成闩死，于是每帧
            // 阻断→放开→阻断地抖动（日志里会看到成对的"已阻断/已恢复"），HUD 按钮也点不中。
            Live.GUI.ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            bool clickGuiVisible = gui != null && gui.Visible;
            if (!clickGuiVisible && !Live.GUI.Hud.HudLayer.WantsInput)
            {
                GameInputBlocker.Blocked = false;
                return;
            }

            GameInputBlocker.Enforce();
        }
    }
}
