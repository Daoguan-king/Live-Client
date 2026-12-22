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
            catch (ReflectionTypeLoadException e)
            {
                types = e.Types;
                // L32：类型加载失败必须逐条留痕（此前 LoaderExceptions 被整个吞掉）。
                Exception[] loaderErrors = e.LoaderExceptions;
                bool any = false;
                if (loaderErrors != null)
                {
                    for (int i = 0; i < loaderErrors.Length; i++)
                    {
                        Exception loader = loaderErrors[i];
                        if (loader == null) continue;
                        any = true;
                        LivePlugin.Log?.LogWarning("[ModuleRegistry] 类型加载失败（" + loader.GetType().Name + "）: " + loader.Message);
                    }
                }
                if (!any)
                    LivePlugin.Log?.LogWarning("[ModuleRegistry] GetTypes 部分类型加载失败，但 LoaderExceptions 为空");
            }

            foreach (Type type in types)
            {
                if (type == null || type.IsAbstract || !typeof(ModuleBase).IsAssignableFrom(type)) continue;
                // L32：同时接受非 public 的无参构造（内部/嵌套模块）。
                ConstructorInfo ctor = type.GetConstructor(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (ctor == null) continue;
                try
                {
                    manager.Register((ModuleBase)ctor.Invoke(null));
                }
                catch (Exception ex)
                {
                    LivePlugin.Log?.LogError("模块实例化失败 " + type.Name + ": " + ex);
                }
            }
        }
    }
}
