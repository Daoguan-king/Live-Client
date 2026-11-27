using System;
using HarmonyLib;

namespace Live.Patches
{
    /// <summary>
    /// 需求 3（uGUI 直读鼠标）：AdaptiveButton 是游戏自己的屏幕按钮脚本，它在 Update 里
    /// 直接读 UnityEngine.Input::GetMouseButtonDown，不经过 EventSystem，因此停用 EventSystem
    /// 拦不住它，必须单独补。
    ///
    /// 目标签名（Tools/AsmScan il 复核）：private Void AdaptiveButton::Update()
    ///
    /// 只读该脚本的展示/点击逻辑；跳过 Update 不会改游戏数据，恢复后一切照常。
    /// </summary>
    [HarmonyPatch(typeof(AdaptiveButton))]
    internal static class UiButtonPatches
    {
        [HarmonyPatch("Update")]
        [HarmonyPrefix]
        private static bool UpdatePrefix()
        {
            if (!GameInputBlocker.Blocked) return true;

            try
            {
                GameInputBlocker.Hit("AdaptiveButton.Update");
                return false;
            }
            catch (Exception e)
            {
                GameInputBlocker.LogErrorOnce("patch.adaptivebutton", e);
                return true;
            }
        }
    }
}
