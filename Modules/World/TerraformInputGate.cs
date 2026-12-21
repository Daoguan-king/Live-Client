using System;
using HarmonyLib;

namespace Live.Modules.World
{
    /// <summary>
    /// 创世神绘制时的游戏鼠标门禁（只拦鼠标动作，不碰键盘移动）。
    ///
    /// 取证（AsmScan il，2026-12-15 版 Assembly-CSharp.dll）：
    ///   · Settings::DefaultSettings："attack" 默认 KeyCode 323 = Mouse0（IL_0d43-0d53），
    ///     "iteminteract" 默认 KeyCode 324 = Mouse1（IL_0d90-0d9b），"throw" 默认 KeyCode 116（键盘键，不是鼠标）。
    ///   · PlayerCamera::HandleAttacks（private Void，无参）：唯一调用点是 PlayerCamera::HandleInput 末尾（IL_0581）。
    ///     方法体只有 "attack" 键 → Body::UseItemInHand()：
    ///       GetKey 分支（持 usableWithLMB && autoAttack 的物品时持续 UseItemInHand）；
    ///       GetKeyDown 分支（body.allowUseItem → UseItemInHand，否则 Talk("refuse") + UseFailUnhappiness）。
    ///     未持物：Body::UseItemInHand → Body::DoUnarmedAttack → Body::Attack（DoUnarmedAttack 唯一调用点）；
    ///     持武器/工具/可放置物：走物品行为的 Body::Attack / 放置 / 使用。
    ///   · PlayerCamera::HandleDragging（private Void，唯一调用点 PlayerCamera::Update IL_0067）：
    ///       iteminteract GetKeyDown → HandleStartDragging（→TryPickupFromUI / TryPickupFromWorld）；
    ///       GetKeyUp → HandleReleaseDragging（→TryPerformUIActions / TryPerformWorldActions：丢弃、入箱、开容器）；
    ///       每帧 HandleWhileDragging（拖拽图标/容器/饮水）。
    ///   · 移动（WASD）、跳跃、下蹲、throw 都在 PlayerCamera::HandleInput 里读键写 Body.moveDir（IL_0273-0512），
    ///     本门禁不碰 HandleInput ⇒ 边走边画不受影响；HandleInput 里的 iteminteract 只用于 craftingPanel 开关
    ///     （IL_0168-018c），不在正常世界绘制路径上。
    ///   · 现有补丁 MeleeRange / MeleeSpeed / SuperMiner 挂 Body.Attack，NoPlaceLimit 挂 Body.UseItemInHand；
    ///     本门禁挂在它们上游的 PlayerCamera 两个方法，条件不满足返回 true 放行，不与它们冲突。
    ///
    /// 仅当 Terraform 启用、左/右键按住、指针在当前世界绘图区内且不在任何面板/游戏 UI 上时跳过两个方法；
    /// 松手立即放行（游戏的 GetKeyUp 收尾照常跑）。异常时 Prefix 返回 true（放行原方法），绝不把输入卡死。
    /// </summary>
    [HarmonyPatch(typeof(PlayerCamera), "HandleAttacks")]
    internal static class TerraformAttackGatePatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            try
            {
                return !Terraform.ShouldSuppressGameMouse();
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.AttackGate", e);
                return true;
            }
        }
    }

    /// <summary>右键 "iteminteract" 的拾取 / 拖拽 / 丢弃链：仅在创世神正在世界绘图区按着左/右键时跳过。</summary>
    [HarmonyPatch(typeof(PlayerCamera), "HandleDragging")]
    internal static class TerraformDragGatePatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            try
            {
                return !Terraform.ShouldSuppressGameMouse();
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.DragGate", e);
                return true;
            }
        }
    }
}
