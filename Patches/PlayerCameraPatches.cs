using System;
using HarmonyLib;

namespace Live.Patches
{
    /// <summary>
    /// 需求 1：ClickGUI 打开时跳过 PlayerCamera 的整条输入/动作管线。
    ///
    /// 目标签名（Tools/AsmScan il 复核）：
    ///   private Void PlayerCamera::Update()       —— 开头 UIUtil.GetEventSystemRaycastResults(default)，
    ///                                                随后 HandleVariables/HandleInput/HandleWorldUI/HandleDeathScreen/… 
    ///   private Void PlayerCamera::LateUpdate()   —— 读 Input.mousePosition
    ///
    /// 这两条管线覆盖 PlayerCamera 全部 27 个 Input / EventSystem 调用点
    /// （HandleInput、HandleDragging、HandleAttacks、TryPerformUIActions、TryPerformWorldActions…），
    /// 故不需要再对子方法逐个补丁。
    ///
    /// 未阻断时前缀只有一次布尔读，直接放行：不分配、不写日志、不反射。
    /// </summary>
    [HarmonyPatch(typeof(PlayerCamera))]
    internal static class PlayerCameraPatches
    {
        [HarmonyPatch("Update")]
        [HarmonyPrefix]
        private static bool UpdatePrefix(PlayerCamera __instance)
        {
            if (!GameInputBlocker.Blocked) return true;

            try
            {
                GameInputBlocker.NoteCamera(__instance);
                GameInputBlocker.Hit("PlayerCamera.Update");
                return false;
            }
            catch (Exception e)
            {
                GameInputBlocker.LogErrorOnce("patch.camera.update", e);
                return true;
            }
        }

        [HarmonyPatch("LateUpdate")]
        [HarmonyPrefix]
        private static bool LateUpdatePrefix(PlayerCamera __instance)
        {
            if (!GameInputBlocker.Blocked) return true;

            try
            {
                GameInputBlocker.NoteCamera(__instance);
                GameInputBlocker.Hit("PlayerCamera.LateUpdate");
                return false;
            }
            catch (Exception e)
            {
                GameInputBlocker.LogErrorOnce("patch.camera.lateUpdate", e);
                return true;
            }
        }
    }
}
