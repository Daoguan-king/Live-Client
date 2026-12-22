using System;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 渲染层共用的游戏类型解析（M23）。VisionMask 不保证在 csproj 的可见引用面里，只能按名字取：
    /// Assembly.GetType → AccessTools.TypeByName → 「宿主物体上按组件类型名找」兜底。
    /// 彻底找不到时只记一次日志，调用方据此放弃本项功能（不再静默无效）。
    /// </summary>
    internal static class RenderTypes
    {
        private static Type _visionMask;
        private static bool _visionMaskLooked;
        private static bool _fallbackLogged;

        /// <summary>VisionMask 类型；解析失败记一次日志并返回 null（结果缓存）。</summary>
        internal static Type VisionMask
        {
            get
            {
                if (_visionMask != null) return _visionMask;
                if (_visionMaskLooked) return null;
                _visionMaskLooked = true;

                try { _visionMask = typeof(PlayerCamera).Assembly.GetType("VisionMask"); }
                catch (Exception e) { RenderLog.Once("RenderTypes.VisionMask", e); }
                if (_visionMask == null)
                {
                    try { _visionMask = HarmonyLib.AccessTools.TypeByName("VisionMask"); }
                    catch (Exception e) { RenderLog.Once("RenderTypes.VisionMask", e); }
                }
                if (_visionMask == null)
                    RenderLog.Once("RenderTypes.VisionMask",
                        new TypeLoadException("VisionMask type not found (Assembly.GetType and AccessTools.TypeByName both failed)"));
                return _visionMask;
            }
        }

        /// <summary>在宿主物体上找 VisionMask：类型解析成功走类型查找，失败则按组件类型名兜底。</summary>
        internal static Component FindVisionMask(GameObject host)
        {
            if (host == null) return null;

            Type type = VisionMask;
            if (type != null) return host.GetComponent(type);

            Component[] components;
            try { components = host.GetComponents<Component>(); }
            catch (Exception e) { RenderLog.Once("RenderTypes.FindVisionMask", e); return null; }

            for (int i = 0; i < components.Length; i++)
            {
                Component c = components[i];
                if (c == null) continue;
                if (c.GetType().Name != "VisionMask") continue;
                if (!_fallbackLogged)
                {
                    _fallbackLogged = true;
                    RenderLog.Info("VisionMask resolved by component name fallback");
                }
                return c;
            }

            RenderLog.Once("RenderTypes.VisionMaskComponent",
                new MissingComponentException("VisionMask component not found on " + host.name));
            return null;
        }
    }
}
