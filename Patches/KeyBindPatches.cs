using System;
using HarmonyLib;
using UnityEngine;

namespace Live.Patches
{
    /// <summary>
    /// 需求 3（键盘）：阻断时让所有按键绑定返回 KeyCode.None。
    ///
    /// 目标签名（AsmScan il 复核）：public static KeyCode KeyBinds::GetBind(String action)
    ///   IL：cachedBinds.TryGetValue(action, out key) ? key : 0 —— 本方法自带“无绑定 = 0”语义，
    ///   返回 KeyCode.None 与游戏自身语义一致，调用方 Input.GetKey/GetKeyDown/GetKeyUp(None) 恒为 false。
    ///
    /// 覆盖面（AsmScan 调用表逐条核对）：Body::FixedUpdate(ragdoll)、Body::CombineItems(expanddesc)、
    /// CustomItemBehaviour::Update(up/down)、AltHoverScript::Update(altview)、LiquidTransfer::Update(iteminteract)、
    /// ScrollableText::Update(pause)、ConsoleScript::HandleConsoleActiveState(console)、
    /// MinigameBase::UpdateHandVisuals(attack)、PlayerCamera::HandleDragging/HandleInput/HandleAttacks…
    /// 以及 FirstAidCourse/BasicCourse/CraftingCourse 教学序列的按键断言。
    ///
    /// 与整方法跳过相比，这里只让“键”消失：原方法继续跑动画/计时/状态机，风险面最小。
    /// </summary>
    [HarmonyPatch(typeof(KeyBinds))]
    internal static class KeyBindPatches
    {
        [HarmonyPatch("GetBind")]
        [HarmonyPrefix]
        private static bool GetBindPrefix(ref KeyCode __result)
        {
            if (!GameInputBlocker.Blocked) return true;

            try
            {
                __result = KeyCode.None;
                GameInputBlocker.Hit("KeyBinds.GetBind");
                return false;
            }
            catch (Exception e)
            {
                GameInputBlocker.LogErrorOnce("patch.keybinds", e);
                return true;
            }
        }
    }
}
