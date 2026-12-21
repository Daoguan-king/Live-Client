using System;
using HarmonyLib;

namespace Live.Modules.World
{
    /// <summary>
    /// 创世神「凝固液体模拟」开关的门禁（只在模块启用且勾选 freeze_fluid、游戏内时生效）。
    ///
    /// 取证（AsmScan il / members，2026-12-15 版 Assembly-CSharp.dll）：
    ///   · FluidManager : MonoBehaviour，public Byte[,] fluid（InstantiateWorld 里 new Byte[width, height]；0 = 空，1..7 = 液体），
    ///     public Void SimulationStep() —— 唯一调用点是 FluidManager::FixedUpdate（每物理帧无条件调用）；
    ///     SimulationStep 对 SimulationRangeIndex() 圈出的玩家 ±64 列 / 112 行滚动窗口里每个非 0 格做：下落 Swap / 贴底清零 /
    ///     水音效 / 荧光藻与水的反应 / 左右扩散 Swap —— 刚画下的液体会被立刻流走、冲淡甚至清零。
    ///   · FluidManager::Update 每 0.1s（unscaled）调 RenderFluids()，只读 fluid 与 LiquidParticlePrefabs，不写 fluid，
    ///     所以冻结只需拦 SimulationStep，渲染照常显示刚画的液体；一旦取消勾选，下一物理帧起模拟继续。
    ///   · 没有现成的 Live 补丁挂 FluidManager（只有 Timer.cs 里一处注释），不与其它模块冲突。
    ///
    /// Prefix 返回 false = 跳过原方法（不跑模拟）；条件不满足或异常时返回 true 放行原方法。
    /// </summary>
    [HarmonyPatch(typeof(FluidManager), "SimulationStep")]
    internal static class TerraformFluidFreezePatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            try
            {
                return !Terraform.ShouldFreezeFluids();
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.FluidFreeze", e);
                return true;
            }
        }
    }
}
