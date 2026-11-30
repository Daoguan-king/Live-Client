using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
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
    ///   2. 鼠标按住期间被阻断造成的“丢帧释放”在恢复时回放，避免卡在拖拽/抓握态；
    ///   3. 命中日志（Debug，每个阻断周期每种命中一次）+ 异常一次性日志（Error）。
    /// </summary>
    public static class GameInputBlocker
    {
        private const string EventSystemTypeName = "UnityEngine.EventSystems.EventSystem, UnityEngine.UI";
        private const string RaycastResultTypeName = "UnityEngine.EventSystems.RaycastResult, UnityEngine.UI";
        private const string Prefix = "[输入阻断] ";

        private static bool _blocked;

        /// <summary>每种命中在每个阻断周期只记一次，避免 Debug 刷屏。</summary>
        private static readonly HashSet<string> Hits = new HashSet<string>();

        /// <summary>同一故障终身只记一次日志。</summary>
        private static readonly HashSet<string> LoggedErrors = new HashSet<string>();

        // ── EventSystem 反射缓存 ──
        private static Type _eventSystemType;
        private static PropertyInfo _eventSystemCurrent;
        private static PropertyInfo _behaviourEnabled;
        private static object _disabledInstance;
        private static bool _savedEnabled;
        private static bool _hasSavedEnabled;

        // ── 拖拽回放所需的反射缓存 ──
        private static Type _raycastListType;
        private static object _camera;
        private static object _minigame;
        private static FieldInfo _dragItemField;
        private static MethodInfo _releaseDraggingMethod;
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

                if (ReferenceEquals(current, _disabledInstance))
                {
                    // 已由我们停用；若被游戏重新启用则再次停用（保持“打开期间始终失效”）。
                    if (ReadEnabled(current)) WriteEnabled(current, false);
                    return;
                }

                // 首次，或场景重建后出现了新的 EventSystem 实例。
                _savedEnabled = ReadEnabled(current);
                _hasSavedEnabled = true;
                _disabledInstance = current;
                WriteEnabled(current, false);
                Hit("EventSystem.current.enabled=false");
            }
            catch (Exception e) { LogErrorOnce("enforce", e); }
        }

        private static void RestoreEventSystem()
        {
            try
            {
                object instance = _disabledInstance;
                _disabledInstance = null;
                bool restoreTo = _hasSavedEnabled ? _savedEnabled : true;
                _hasSavedEnabled = false;

                if (ReferenceEquals(instance, null)) return;
                if (!IsAlive(instance)) return; // 实例已被销毁/替换：新实例本来就是启用状态

                WriteEnabled(instance, restoreTo);
            }
            catch (Exception e) { LogErrorOnce("restore", e); }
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
        ///   · 鼠标已松开 → 释放事件被吞掉，回放游戏自己的释放路径。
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

            if (_releaseDraggingMethod == null)
                _releaseDraggingMethod = camera.GetType().GetMethod("HandleReleaseDragging", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (_releaseDraggingMethod == null) { ClearDragReference(camera); return; }

            // 传空射线列表 = “不在任何 UI 之上”，与原版松开鼠标时的世界侧落点一致。
            _releaseDraggingMethod.Invoke(camera, new object[] { NewRaycastList() });
            Hit("PlayerCamera.HandleReleaseDragging(replay)");
        }

        /// <summary>兜底：无法回放时至少清掉拖拽引用并隐藏拖拽图标，避免幽灵拖拽。</summary>
        private static void ClearDragReference(object camera)
        {
            LogErrorOnce("release-replay", new MissingMethodException("PlayerCamera.HandleReleaseDragging 不存在，改为清理拖拽引用"));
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

        private static object NewRaycastList()
        {
            if (_raycastListType == null)
            {
                Type raycastResult = FindType(RaycastResultTypeName);
                if (raycastResult == null) throw new MissingMemberException("未找到 UnityEngine.EventSystems.RaycastResult 类型");
                _raycastListType = typeof(List<>).MakeGenericType(raycastResult);
            }
            return Activator.CreateInstance(_raycastListType);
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
                ManualLogSource log = LivePlugin.Log;
                if (log == null) return;
                if (!LoggedErrors.Add(key)) return;
                log.LogError(Prefix + key + " 失败: " + exception);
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
