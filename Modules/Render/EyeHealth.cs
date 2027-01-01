using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 全知之眼 · 医疗面板：在未植入芯片（world.unchippedMode）时仍放行被游戏隐藏的健康信息 UI。
    ///
    /// 取证（当前程序集，AsmScan 原始输出见交付报告）：
    ///   · AsmScan calls 'WorldGeneration::get_unchipped' 命中 19 个（类, 方法）组合，其中 13 个信息 UI 方法各 1 处调用：
    ///       MoodleManager.AddMoodle / AddAllMoodles、WoundView.UpdateView / Update、
    ///       PlayerCamera.HandleWoundView / HandleUnconsciousScreen / HandleScreenShaders /
    ///       HandleHealthPanelButtonSprite / HandleGunMenu / SetUnchippedUI、
    ///       Body.HandleCirculation、DislocationMinigame.Update、MusicManager.Update。
    ///   · PlayerCamera.SetUnchippedUI(Boolean unchipped) 的 IL：
    ///       IL_0006 call WorldGeneration::get_unchipped → IL_000e depthMeter.SetActive(!返回值)
    ///       IL_002c-0030 遍历 WoundView.view.disableWhenUnchipped，go.SetActive(!unchipped)
    ///     ⇒ 只换 get_unchipped() 的返回值不够：disableWhenUnchipped 用的是方法实参，必须再用 prefix 改参。
    ///   · WorldGeneration::SetUnchipped 的 IL_000d 是 PlayerCamera::SetUnchippedUI 的唯一调用点
    ///     （AsmScan calls 'PlayerCamera::SetUnchippedUI' TOTAL=1）；所以改设置 / 开关模块时要主动刷新一次，
    ///     否则 disableWhenUnchipped 那组对象要等下次芯片状态变化才更新。
    ///   · WorldGeneration::get_unchipped 的 IL：ldsfld world; ldfld unchippedMode; ret。
    ///
    /// 改法（与第三方 Unchipped 参考实现同构）：
    ///   · transpiler 把 13 个方法里对 get_unchipped 的调用换成 EyeHealth.Unchipped()；
    ///   · prefix 在显示条件成立时把 PlayerCamera.SetUnchippedUI 的实参改成 false；
    ///   · 补丁由 Plugin 的 PatchAll 统一安装，条件在补丁内动态求值：Eye 模块关闭或设置关闭时
    ///     Unchipped() 按原值返回、prefix 不改参，游戏立即回到原行为，不装/卸补丁。
    ///   · 不改 unchippedMode / lineOfSight / Fullbright，也不改 Eye 原有的 HandleLineOfSight 补丁。
    /// </summary>
    internal static class EyeHealth
    {
        /// <summary>
        /// 是否放行被 unchipped 隐藏的医疗 UI：全知之眼已启用 && show_health_panel 打开 &&
        /// 世界存在且处于未植入芯片模式（条件组成见任务约束）。
        /// </summary>
        internal static bool Show
        {
            get
            {
                if (!Eye.Active || !Eye.ShowHealthPanel) return false;
                WorldGeneration world = WorldGeneration.world;
                return world != null && world.unchippedMode;
            }
        }

        /// <summary>
        /// 替换 WorldGeneration::get_unchipped 的调用。返回值语义与原属性一致：
        /// true = 未植芯片（隐藏信息 UI）；Show 成立时强制 false（当作已植芯片，让 UI 显示）。
        /// world 为空时返回 false（原属性直接 ldfld 会抛 NRE，这里更保守且等价于未植芯片的假分支）。
        /// </summary>
        internal static bool Unchipped()
        {
            if (Show) return false;
            WorldGeneration world = WorldGeneration.world;
            return world != null && world.unchippedMode;
        }

        /// <summary>
        /// 刷新 disableWhenUnchipped 那组对象（SetUnchippedUI 的实参分支）。
        /// 照第三方 Tick 的三重门禁：SetUnchippedUI 直接解引用 WoundView.view.disableWhenUnchipped
        /// （IL_0013-0018 无判空），视图没建好时调用会 NRE；异常一律吞掉并只记一次日志。
        /// </summary>
        internal static void Refresh()
        {
            try
            {
                if (WorldGeneration.world == null) return;
                PlayerCamera camera = PlayerCamera.main;
                if (camera == null) return;
                if (WoundView.view == null) return;
                camera.SetUnchippedUI(WorldGeneration.unchipped);
            }
            catch (Exception e) { RenderLog.Once("EyeHealth.Refresh", e); }
        }

        /// <summary>
        /// Harmony transpiler：把 code 里对 WorldGeneration::get_unchipped 的 call/callvirt 换成
        /// EyeHealth.Unchipped 的 call（同签名静态方法，栈行为不变）。
        /// 找不到调用点时不抛异常（避免拖垮 PatchAll），只记一次日志原样返回。
        /// </summary>
        internal static IEnumerable<CodeInstruction> ReplaceUnchipped(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            List<CodeInstruction> code = instructions.ToList();
            try
            {
                MethodInfo from = AccessTools.PropertyGetter(typeof(WorldGeneration), "unchipped");
                MethodInfo to = typeof(EyeHealth).GetMethod(nameof(Unchipped),
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (from == null || to == null)
                {
                    RenderLog.Once("EyeHealth.Resolve", new MissingMethodException(
                        "WorldGeneration.unchipped / EyeHealth.Unchipped 解析失败（游戏更新？），医疗面板放行不生效"));
                    return code;
                }

                int replaced = 0;
                for (int i = 0; i < code.Count; i++)
                {
                    CodeInstruction item = code[i];
                    if ((item.opcode == OpCodes.Call || item.opcode == OpCodes.Callvirt) && Equals(item.operand, from))
                    {
                        item.opcode = OpCodes.Call;
                        item.operand = to;
                        replaced++;
                    }
                }

                if (replaced == 0)
                {
                    string name = original == null ? "?" : original.DeclaringType?.Name + "." + original.Name;
                    RenderLog.Once("EyeHealth.NoCall." + name, new InvalidOperationException(
                        name + " 内没有 get_unchipped 调用（游戏更新？），该方法的 unchipped 隐藏行为不会被放行"));
                }
            }
            catch (Exception e) { RenderLog.Once("EyeHealth.Transpiler", e); }
            return code;
        }
    }

    // ───────────────────────── 13 个信息 UI 方法的 transpiler（方法名已用反射核对，均无重载） ─────────────────────────

    [HarmonyPatch(typeof(MoodleManager), "AddMoodle")]
    internal static class EyeHealthMoodleAddPatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(MoodleManager), "AddAllMoodles")]
    internal static class EyeHealthMoodleAddAllPatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(WoundView), "UpdateView")]
    internal static class EyeHealthWoundViewUpdateViewPatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(WoundView), "Update")]
    internal static class EyeHealthWoundViewUpdatePatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(PlayerCamera), "HandleWoundView")]
    internal static class EyeHealthHandleWoundViewPatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(PlayerCamera), "HandleUnconsciousScreen")]
    internal static class EyeHealthHandleUnconsciousScreenPatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(PlayerCamera), "HandleScreenShaders")]
    internal static class EyeHealthHandleScreenShadersPatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(PlayerCamera), "HandleHealthPanelButtonSprite")]
    internal static class EyeHealthHandleHealthPanelButtonSpritePatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(PlayerCamera), "HandleGunMenu")]
    internal static class EyeHealthHandleGunMenuPatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    /// <summary>
    /// SetUnchippedUI 独占两处：prefix 改实参（disableWhenUnchipped 分支），transpiler 改内部
    /// depthMeter.SetActive(!get_unchipped()) 那一处调用。
    /// </summary>
    [HarmonyPatch(typeof(PlayerCamera), "SetUnchippedUI")]
    internal static class EyeHealthSetUnchippedUiPatch
    {
        [HarmonyPrefix]
        private static void Prefix(ref bool unchipped)
        {
            if (EyeHealth.Show) unchipped = false;
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(Body), "HandleCirculation")]
    internal static class EyeHealthHandleCirculationPatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(DislocationMinigame), "Update")]
    internal static class EyeHealthDislocationMinigameUpdatePatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }

    [HarmonyPatch(typeof(MusicManager), "Update")]
    internal static class EyeHealthMusicManagerUpdatePatch
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            => EyeHealth.ReplaceUnchipped(instructions, original);
    }
}
