using System;
using HarmonyLib;
using Live.Core;

namespace Live.Modules.World
{
    /// <summary>
    /// 秒撬锁。AsmScan 复核（types / members / fld / il）：
    ///   Openable : MonoBehaviour { public bool instantOpen; public bool isKeypad;
    ///                              public float lockpickAnglePrecision; private string code; public void OnUse(); }
    ///   `fld "^Openable::instantOpen"` TOTAL=1：全程序集只有 Openable::OnUse 读它，0 处写。
    ///   `il "Openable::OnUse"`：开头 ldfld instantOpen -> brfalse 正常分支；为 true 时
    ///       GetComponent&lt;BuildingEntity&gt;().health = 0f; ret（与撬锁成功/密码正确的收尾完全同一条路径）。
    ///   正常分支才会 new LockpingMinigame / KeypadMinigame 并 StartMinigame。
    /// 因此这里不写 instantOpen 字段（避免留下被改状态），而是在 OnUse 前缀里直接执行游戏自己的
    /// instantOpen 那一行：building.health = 0f，并跳过原方法。关闭模块即恢复完整撬锁流程。
    /// </summary>
    public sealed class QuickLockpick : ModuleBase
    {
        internal static bool Active;

        public override string Name => "QuickLockpick";

        public override string DisplayName => L.T("秒撬锁", "Instant lockpick");

        public override string Description => L.T(
            "对上锁的门/箱/密码门使用即开：跳过撬锁小游戏，直接执行游戏的 instantOpen 分支（建筑血量清零，照常破坏掉落）。",
            "Opening a locked door/container runs the game's instantOpen branch instead of the lockpicking minigame.");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnEnable() => Active = true;

        public override void OnDisable() => Active = false;
    }

    [HarmonyPatch(typeof(Openable), "OnUse")]
    internal static class QuickLockpickPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Openable __instance)
        {
            if (!QuickLockpick.Active) return true;
            try
            {
                if (__instance == null) return true;
                BuildingEntity building = __instance.GetComponent<BuildingEntity>();
                if (building == null) return true;
                building.health = 0f;
                return false;
            }
            catch (Exception e)
            {
                WorldLog.Once("QuickLockpick.Prefix", e);
                return true;
            }
        }
    }
}
