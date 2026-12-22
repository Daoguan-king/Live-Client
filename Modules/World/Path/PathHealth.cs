using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>
    /// 寻路子系统补丁/反射的一次性健康检查（M19，由 Baritone.OnEnable 调用；缺失即拒绝启用）：
    ///   · WorldGeneration.SetBlock(Vector2Int, ushort) 的 Postfix —— 拆/放方块后按格缓存失效；
    ///   · WorldGeneration.RegenerateWorld 的 Postfix —— 重生成后整表作废 + 当前搜索作废；
    ///   · ConsoleScript.TryExecuteCommand 的 Prefix —— 终端 # 命令入口；
    ///   · Body.origColSize 字段句柄 / ConsoleScript.LogToConsole 方法句柄。
    /// Harmony.GetPatchInfo 在方法还没被任何补丁挂过时返回 null，这里按缺失处理。
    /// </summary>
    internal static class PathHealth
    {
        internal static bool Check(out string problem)
        {
            string missing = "";
            if (!HasPatch(typeof(WorldGeneration), "SetBlock", new[] { typeof(Vector2Int), typeof(ushort) }, true))
                missing += "WorldGeneration.SetBlock postfix; ";
            if (!HasPatch(typeof(WorldGeneration), "RegenerateWorld", null, true))
                missing += "WorldGeneration.RegenerateWorld postfix; ";
            if (!HasPatch(typeof(ConsoleScript), "TryExecuteCommand", null, false))
                missing += "ConsoleScript.TryExecuteCommand prefix; ";
            if (!PathBox.OrigColSizeResolved) missing += "Body.origColSize field; ";
            if (!PathCommands.ProbeConsoleLog()) missing += "ConsoleScript.LogToConsole method; ";
            problem = missing.Length == 0 ? null : missing.Trim();
            return missing.Length == 0;
        }

        private static bool HasPatch(Type type, string method, Type[] args, bool postfix)
        {
            try
            {
                MethodInfo mi = FindMethod(type, method, args);
                if (mi == null) return false;
                HarmonyLib.Patches info = Harmony.GetPatchInfo(mi);
                if (info == null) return false;
                var list = postfix ? info.Postfixes : info.Prefixes;
                for (int i = 0; i < list.Count; i++)
                    if (list[i] != null && list[i].owner == LivePlugin.Guid) return true;
                return false;
            }
            catch (Exception e)
            {
                WorldLog.Once("PathHealth." + method, e);
                return false;
            }
        }

        private static MethodInfo FindMethod(Type type, string method, Type[] args)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo[] all = type.GetMethods(flags);
            for (int i = 0; i < all.Length; i++)
            {
                MethodInfo m = all[i];
                if (m.Name != method) continue;
                if (args == null) return m;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != args.Length) continue;
                bool match = true;
                for (int p = 0; p < ps.Length; p++)
                    if (ps[p].ParameterType != args[p]) { match = false; break; }
                if (match) return m;
            }
            return null;
        }
    }
}
