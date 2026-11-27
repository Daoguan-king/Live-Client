using System;
using System.Reflection;
using Live.Core;

namespace Live.Modules
{
    /// <summary>
    /// 反射自动注册：Modules/ 下任何公开、无参可构造的 ModuleBase 子类都会被加载。
    /// 新增作弊模块只需新增一个文件，无需修改这里。
    /// </summary>
    public static class ModuleRegistry
    {
        public static void RegisterAll(ModuleManager manager)
        {
            Assembly asm = typeof(ModuleRegistry).Assembly;
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }

            foreach (Type type in types)
            {
                if (type == null || type.IsAbstract || !typeof(ModuleBase).IsAssignableFrom(type)) continue;
                if (type.GetConstructor(Type.EmptyTypes) == null) continue;
                try
                {
                    manager.Register((ModuleBase)Activator.CreateInstance(type));
                }
                catch (Exception ex)
                {
                    LivePlugin.Log?.LogError("模块实例化失败 " + type.Name + ": " + ex);
                }
            }
        }
    }
}
