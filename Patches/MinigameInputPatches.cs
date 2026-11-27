using System;
using HarmonyLib;

namespace Live.Patches
{
    /// <summary>
    /// 需求 3（小程序）：阻断小游戏的鼠标/键盘读取。
    ///
    /// 目标签名（Tools/AsmScan il 复核）：private Void MinigameBase::Update()
    ///   → currentMinigame 有效时转调 ActiveMinigameUpdate()，无效时只做关闭动画。
    ///
    /// ActiveMinigameUpdate() 的调用表（Cecil 复核）里包含 UpdateHandPhysics()、
    /// Minigame::PhysicsUpdate(...)、UpdateHandVisuals()、UIUtil.GetEventSystemRaycastResults(...)、
    /// Minigame::Update(...) —— 即 MinigameBase 的两个 Input 点（GetMousePos 的 mousePosition、
    /// UpdateHandVisuals 的 attack 键）与 13 个小游戏子类各自的 Update/PhysicsUpdate（只接受
    /// List<RaycastResult> 形参、全部由这里派发）都在这条链上。
    ///
    /// 因此一个前置补丁即可覆盖全部小游戏，无需按子类逐个补（子类的 Update 是普通实例方法，
    /// 不是 Unity 消息，Unity 不会直接调用它们）。
    /// </summary>
    [HarmonyPatch(typeof(MinigameBase))]
    internal static class MinigameInputPatches
    {
        [HarmonyPatch("Update")]
        [HarmonyPrefix]
        private static bool UpdatePrefix(MinigameBase __instance)
        {
            if (!GameInputBlocker.Blocked) return true;

            try
            {
                GameInputBlocker.NoteMinigame(__instance);
                GameInputBlocker.Hit("MinigameBase.Update");
                return false;
            }
            catch (Exception e)
            {
                GameInputBlocker.LogErrorOnce("patch.minigame.update", e);
                return true;
            }
        }
    }
}
