using System;
using System.Collections.Generic;

namespace Live.GUI.Hud
{
    /// <summary>
    /// HUD 绘制层（Plugin.OnGUI 接线，由 Lead 调用 Render）。
    ///
    /// 设计约束：
    ///   1. 按注册顺序绘制；元素自身负责读取 Theme.Scale，本层不写任何像素常量。
    ///   2. 单个元素抛异常时只记一次日志并继续下一个 —— 一个坏元素不能连带整层消失；
    ///      整层失败（含 InGame 判定抛异常）同样按类型名只记一条，绝不静默。
    ///   3. 快照数组只在注册/注销时失效重建，稳态下 Render 零分配。
    ///   4. 注销即刻生效：即使注销发生在遍历过程中，后续元素也不会被画（用 _live 集合判定）。
    /// </summary>
    public static class HudLayer
    {
        private static readonly List<IHudElement> Elements = new List<IHudElement>();
        private static readonly HashSet<IHudElement> Live = new HashSet<IHudElement>();
        private static readonly HashSet<string> Logged = new HashSet<string>();

        /// <summary>注册/注销时置空，下次 Render 重建。</summary>
        private static IHudElement[] _snapshot;

        /// <summary>
        /// 由 Plugin 每帧写入 = ClickGUI 是否可见。为 false 时 HUD 元素不得接管鼠标
        /// （否则点 HUD 会同时穿透到游戏，例如左键既拖雷达又开枪）。
        /// </summary>
        public static bool EditMode;

        /// <summary>
        /// 某个 HUD 元素自己需要鼠标（例如寻路的快速导航面板）：置真时 Plugin 会把游戏输入一并阻断，
        /// 并把 EditMode 打开，元素的点击才拿得到。元素关闭时必须复位，否则游戏键鼠会被一直吃掉。
        /// </summary>
        public static bool WantsInput;

        /// <summary>
        /// 由 ClickGUI 的「界面设置」写入（默认隐藏）。为 true 时 HUD 元素在非游戏状态
        /// （主菜单 / 暂停菜单 / 世界生成中）不绘制；为 false 时照常显示。
        /// 元素自己决定是否遵守（雷达原本就只在游戏内画，它可选忽略本开关）。
        /// </summary>
        public static bool HideOutsideGame = true;

        /// <summary>当前是否处于可游玩状态：世界存在且不在生成、有玩家身体、没有暂停菜单。</summary>
        public static bool InGame
        {
            get
            {
                try
                {
                    WorldGeneration world = WorldGeneration.world;
                    if (world == null || !world.worldExists || world.generatingWorld) return false;
                    if (PauseHandler.paused) return false;
                    PlayerCamera camera = PlayerCamera.main;
                    return camera != null && camera.body != null;
                }
                catch (Exception ex)
                {
                    // 这里过去是「catch 掉一切、直接 return false」：一旦世界查询抛异常，
                    // 所有遵守 HideOutsideGame 的元素会集体消失，而日志里一个字都没有。
                    // 语义仍然是「判定不了就不算在游戏内」，但失败必须留痕（同类型只记一次）。
                    LogOnce("InGame." + ex.GetType().FullName, ex);
                    return false;
                }
            }
        }

        public static void Register(IHudElement e)
        {
            if (e == null) return;
            if (!Live.Add(e)) return;
            Elements.Add(e);
            _snapshot = null;
        }

        public static void Unregister(IHudElement e)
        {
            if (e == null) return;
            if (!Live.Remove(e)) return;
            Elements.Remove(e);
            _snapshot = null;
        }

        public static void Render()
        {
            try
            {
                IHudElement[] snapshot = _snapshot;
                if (snapshot == null)
                {
                    snapshot = Elements.ToArray();
                    _snapshot = snapshot;
                }

                for (int i = 0; i < snapshot.Length; i++)
                {
                    IHudElement e = snapshot[i];
                    if (e == null || !Live.Contains(e)) continue;

                    // 单个元素抛异常只影响它自己：按异常类型名去重记一次日志，然后继续画下一个元素。
                    try
                    {
                        if (e.Visible) e.Draw();
                    }
                    catch (Exception ex)
                    {
                        LogOnce(e.GetType().FullName ?? e.GetType().Name, ex);
                    }
                }
            }
            catch (Exception ex)
            {
                // 走到这里说明是整层级别的失败（快照重建等），只记一条，绝不让异常冒到 OnGUI。
                LogOnce("Render", ex);
            }
        }

        /// <summary>同 key 只写一次日志：HUD 每帧都跑，重复堆栈只会把日志刷爆。</summary>
        private static void LogOnce(string key, Exception ex)
        {
            if (key == null) key = "Unknown";
            if (!Logged.Add(key)) return;
            LivePlugin.Log?.LogError("[HUD] " + key + ": " + ex);
        }
    }
}
