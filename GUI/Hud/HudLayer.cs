using System;
using System.Collections.Generic;
using Live.Core;
using UnityEngine;

namespace Live.GUI.Hud
{
    /// <summary>
    /// HUD 绘制层（Plugin.OnGUI 接线，由 Lead 调用 Render）。
    ///
    /// 设计约束：
    ///   1. 按注册顺序绘制；元素自身负责读取 Theme.Scale，本层不写任何像素常量。
    ///   2. 单个元素抛异常时记日志（经 ModuleLog：首次 Error、之后计数汇总）并继续下一个 —— 一个坏元素不能连带整层消失；
    ///      整层失败（含 InGame 判定抛异常）同样按目标方法名记日志，绝不静默。
    ///   3. 快照数组只在注册/注销时失效重建，稳态下 Render 零分配。
    ///   4. 注销即刻生效：即使注销发生在遍历过程中，后续元素也不会被画（用 _live 集合判定）。
    /// </summary>
    public static class HudLayer
    {
        private static readonly List<IHudElement> Elements = new List<IHudElement>();
        private static readonly HashSet<IHudElement> Live = new HashSet<IHudElement>();

        // H11：改走统一 ModuleLog（首次 Error、之后计数汇总；Plugin 在语言重建/场景卸载/世界重载时 ResetAll）。
        private static readonly ModuleLog Log = new ModuleLog("[HUD]");

        /// <summary>注册/注销时置空，下次 Render 重建。</summary>
        private static IHudElement[] _snapshot;

        /// <summary>
        /// 由 Plugin 每帧写入 = ClickGUI 是否可见。为 false 时 HUD 元素不得接管鼠标
        /// （否则点 HUD 会同时穿透到游戏，例如左键既拖雷达又开枪）。
        /// </summary>
        public static bool EditMode { get; private set; }

        /// <summary>M2：EditMode 的唯一写入口（Plugin.SyncInputLock 调用），外部只读。</summary>
        internal static void SyncEditMode(bool enabled) => EditMode = enabled;

        /// <summary>
        /// 指针是否落在置顶的 ClickGUI 窗口上（GUI 屏幕坐标：左上原点，与 Event.current.mousePosition 同量纲）。
        /// HudLayer.Render 在 Plugin.OnGUI 里先于 ClickGui.Render 执行，所以 HUD 画在 ClickGUI 之下：
        /// 悬浮 HUD 起拖/接点击前必须过这道门禁，否则点在 ClickGUI 窗口上会同时穿透拖动下面的 HUD。
        /// 只读；无插件实例（未初始化/已销毁）时按「不在其上」处理。
        /// </summary>
        internal static bool PointerOverClickGui(Vector2 screenGuiPos)
        {
            LivePlugin plugin = LivePlugin.Instance;
            ClickGuiManager clickGui = plugin == null ? null : plugin.ClickGui;
            return clickGui != null && clickGui.IsPointerOverWindow(screenGuiPos);
        }

        /// <summary>
        /// 申请了鼠标/键盘的 HUD 元素集合：Plugin 在 <see cref="WantsInput"/> 为真时阻断游戏输入并打开 EditMode。
        /// 用「持有者」而不是一个共享布尔——过去是单个 bool，谁关闭都会把别人的闩一起放开
        /// （调试面板 + 快速导航 + 选择器同时打开时，先关的那个会让其它窗口的点击穿透到游戏）。
        /// </summary>
        private static readonly HashSet<object> InputOwners = new HashSet<object>();

        /// <summary>是否有元素正在要输入。由 <see cref="RequestInput"/> / <see cref="ReleaseInput"/> 维护，只读。</summary>
        public static bool WantsInput => InputOwners.Count > 0;

        /// <summary>申请输入闩（幂等）。必须在元素关闭/注销时 <see cref="ReleaseInput"/>，否则游戏键鼠会被一直吃掉。</summary>
        public static void RequestInput(object owner)
        {
            if (owner == null) return;
            InputOwners.Add(owner);
        }

        /// <summary>释放输入闩（幂等）。</summary>
        public static void ReleaseInput(object owner)
        {
            if (owner == null) return;
            InputOwners.Remove(owner);
        }

        /// <summary>
        /// 兜底：元素异常消失时清空所有持有者（Plugin 在语言重建/切换场景/重新加载时调用）。
        /// 清空前把被释放的持有者逐条 LogWarning，便于追查是谁的闩被强拆。
        /// </summary>
        public static int ReleaseAllInput()
        {
            int count = InputOwners.Count;
            if (count == 0) return 0;

            var names = new List<string>(count);
            foreach (object owner in InputOwners)
                names.Add(owner == null ? "<null>" : (owner.GetType().FullName ?? owner.GetType().Name));
            InputOwners.Clear();

            LivePlugin.Log?.LogWarning("[HUD] 强制释放全部输入持有者（" + count + " 个）: " + string.Join(", ", names));
            return count;
        }

        /// <summary>
        /// M2：清理已失效的持有者——Unity 对象已销毁（假 null，含被销毁的 MonoBehaviour 模块），
        /// 或持有者是已停用/故障态的 ModuleBase（Running == false）。返回清理数量。
        /// </summary>
        public static int PruneDead()
        {
            if (InputOwners.Count == 0) return 0;

            List<object> dead = null;
            foreach (object owner in InputOwners)
            {
                bool isDead = false;
                if (owner is UnityEngine.Object unity && unity == null) isDead = true;
                else if (owner is ModuleBase module && !module.Running) isDead = true;
                if (!isDead) continue;
                if (dead == null) dead = new List<object>();
                dead.Add(owner);
            }
            if (dead == null) return 0;

            for (int i = 0; i < dead.Count; i++) InputOwners.Remove(dead[i]);
            LivePlugin.Log?.LogWarning("[HUD] 清理失效的输入持有者 " + dead.Count + " 个: " +
                string.Join(", ", dead.ConvertAll(o => o == null ? "<null>" : o.GetType().FullName).ToArray()));
            return dead.Count;
        }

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
                    Log.Once("HudLayer.InGame", ex);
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

                    // 单个元素抛异常只影响它自己：按「元素类型.Draw」记日志（ModuleLog 负责计数汇总），然后继续画下一个元素。
                    try
                    {
                        if (e.Visible) e.Draw();
                    }
                    catch (Exception ex)
                    {
                        Log.Once((e.GetType().FullName ?? e.GetType().Name) + ".Draw", ex);
                    }
                }
            }
            catch (Exception ex)
            {
                // 走到这里说明是整层级别的失败（快照重建等），只记一条，绝不让异常冒到 OnGUI。
                Log.Once("HudLayer.Render", ex);
            }
        }
    }
}
