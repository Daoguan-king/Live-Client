using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 全知之眼：解除「未植入芯片 ⇒ 视野被压缩成一个扇形、墙后的东西看不见」这条限制。
    ///
    /// 取证（AsmScan 原始输出，不是猜测）：
    ///   · WorldGeneration::get_lineOfSightEnabled 的 IL 是
    ///       ldsfld world; ldfld lineOfSight; brtrue →return true;
    ///       ldsfld world; ldfld unchippedMode; ret
    ///     ⇒ 只要 unchippedMode（没植芯片）为真，视野遮罩就一直在工作。
    ///   · PlayerCamera::HandleLineOfSight 开头 IL_0101 call get_lineOfSightEnabled; brtrue; ret，
    ///     然后每帧按 lineOfSightRes 条射线做 WorldGeneration::Linecast，命中点交
    ///     VisionMask::UpdateMask(origin, list)（IL_01e1-01ee）——这是程序集里 UpdateMask 的唯一调用点
    ///     （AsmScan calls VisionMask::UpdateMask TOTAL=1）。
    ///   · WorldGeneration::SetUnchipped 是 unchippedMode 的唯一写点；植入芯片时它调用
    ///     LOSHole.GetComponent<VisionMask>().ClearMask()。
    ///   · 所以「墙后看不见」= 扇形遮罩 + 扇形以外的黑，单一写入点就是 HandleLineOfSight。
    ///
    /// 改法：Harmony prefix 拦掉 HandleLineOfSight，自己用同样一条全周无遮挡的 64 点圆环喂 UpdateMask
    ///   （半径 300 世界单位，远大于 FOV 模块放大后的半屏尺寸；UpdateMask 还会再沿法线外推 farDistance）。
    ///   ⇒ 扇形变成整圆，遮罩覆盖整屏，不再有「墙后不可见」的区域。关闭模块后 prefix 直接放行，
    ///   游戏下一帧自己重画回受限视野，不需要额外还原。
    /// 附带设置「显示医疗面板」（show_health_panel，默认开）：未植芯片时游戏会把伤口视图/状态面板/图标藏起来，
    ///   这里交给 EyeHealth 的补丁按「Eye 已启用 && 设置打开 && world.unchippedMode」放行（见 EyeHealth.cs 的取证）。
    /// 不做的事：不改 unchippedMode / lineOfSight（那是存档与芯片逻辑用的状态），也不每帧做射线（我们只写 64 个顶点）。
    /// </summary>
    public sealed class Eye : ModuleBase
    {
        internal static bool Active;
        internal static bool ThroughWalls = true;
        internal static bool ShowHealthPanel = true;

        private const int RingSteps = 64;
        private const float Radius = 300f;

        /// <summary>VisionMask 的黑带宽度（farDistance 默认 50，见 VisionMask::.ctor 的 IL_0000-0006），留一点余量。</summary>
        private const float BandMargin = 60f;

        private static readonly List<Vector2> _ring = new List<Vector2>(RingSteps);
        private static Type _maskType;
        private static MethodInfo _updateMask;
        private static MethodInfo _clearMask;
        private static Component _mask;
        private static bool _missingMethodLogged;

        private readonly BoolSetting _walls;
        private readonly BoolSetting _health;

        public Eye()
        {
            _walls = Add(new BoolSetting("walls", L.K("eye_drop_the_vision_mask_see_through_walls"), true));
            _health = Add(new BoolSetting("show_health_panel", L.K("eye_show_health_panel"), true));
            _health.Changed += OnHealthChanged;
        }

        public override string Name => "Eye";

        public override string DisplayName => L.K("eye");

        public override string Description => L.K("tooltip_eye");

        public override ModuleCategory Category => ModuleCategory.Render;

        public override void OnEnable()
        {
            ThroughWalls = _walls.Value;
            ShowHealthPanel = _health.Value;
            Active = true;
            EyeHealth.Refresh();
        }

        public override void OnDisable()
        {
            Active = false;
            ThroughWalls = false;
            // 关闭模块后要立刻把被放行的 disableWhenUnchipped 对象藏回去（游戏只在 SetUnchipped 时刷新它们）。
            EyeHealth.Refresh();
        }

        public override void OnUpdate()
        {
            ThroughWalls = _walls.Value;
            ShowHealthPanel = _health.Value;
        }

        /// <summary>医疗面板设置变化：先同步静态判据再刷新游戏 UI（模块未启用时不必刷新，下次 OnEnable 会做）。</summary>
        private void OnHealthChanged()
        {
            ShowHealthPanel = _health.Value;
            if (!Active) return;
            EyeHealth.Refresh();
        }

        /// <summary>返回 true 表示已经接管这一帧的遮罩（要跳过游戏的 HandleLineOfSight）。</summary>
        internal static bool Replace()
        {
            // 玩家对象只认 PlayerCamera.main.body（硬约束）。
            PlayerCamera camera = PlayerCamera.main;
            if (camera == null || !Resolve(camera)) return false;

            WorldGeneration world = WorldGeneration.world;
            if (world == null) return false;

            // 与 WorldGeneration::get_lineOfSightEnabled 的 IL 等价：lineOfSight || unchippedMode。
            bool maskOn = world.lineOfSight || world.unchippedMode;
            if (!maskOn)
            {
                // 芯片已植入：游戏自己会清空遮罩，这里再清一次，避免我们上一帧画的整圆留在屏上。
                try { _clearMask?.Invoke(_mask, null); }
                catch (Exception e) { RenderLog.Once("Eye.Clear", e); }
                return true;
            }

            // 圆心：平时是本体；自由相机离体后必须跟着相机，否则那圈黑带仍钉在身体位置上——
            // 玩家在几十米外就看到一个巨大的中空黑圆（PlayerCamera::HandleCameraPosition 的 IL_019c-01c1
            // 表明 isFreecam 为真时相机改用 ConsoleScript.freecamPos，与 body 完全脱钩）。
            // 这里无状态：isFreecam 一变就自动换圆心，回体当帧就恢复成绕本体的圆，不需要额外还原路径。
            Vector2 origin;
            if (camera.isFreecam)
            {
                origin = camera.transform.position;
            }
            else
            {
                Body body = camera.body;
                if (body == null) return false;
                origin = body.transform.position;
            }

            float radius = RequiredRadius();
            _ring.Clear();
            for (int i = 0; i < RingSteps; i++)
            {
                float angle = i * Mathf.PI * 2f / RingSteps;
                _ring.Add(origin + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius);
            }

            try { _updateMask.Invoke(_mask, new object[] { origin, _ring }); }
            catch (Exception e) { RenderLog.Once("Eye.Mask", e); return false; }
            return true;
        }

        /// <summary>
        /// 环半径必须把屏幕整个包住：VisionMask::UpdateMask 的 IL_0029-005b 把每个顶点沿法线外推 farDistance，
        /// IL_0098-00ea 再把「命中环 → 外推环」缝成一条黑带 —— 这条带子就是玩家看到的黑边。
        /// 圆心在屏幕上时，半径小于屏幕半对角线，带子就会横在画面里。
        /// </summary>
        private static float RequiredRadius()
        {
            Camera view = Camera.main;
            if (view == null || !view.orthographic) return Radius;

            float halfHeight = view.orthographicSize;
            float halfWidth = halfHeight * view.aspect;
            float corner = Mathf.Sqrt(halfWidth * halfWidth + halfHeight * halfHeight);
            return Mathf.Max(Radius, corner + BandMargin);
        }

        /// <summary>
        /// VisionMask 是游戏自己的组件，csproj 不保证可见性 ⇒ 反射取（M23：与 Fov 共用 RenderTypes.VisionMask，
        /// GetType → AccessTools.TypeByName → 组件名兜底；解析失败由 RenderTypes 记一次日志，不再静默无效）。
        /// </summary>
        private static bool Resolve(PlayerCamera camera)
        {
            try
            {
                Type maskType = RenderTypes.VisionMask;
                if (maskType == null) return false;
                if (camera == null || camera.LOSHole == null) return false;

                // 组件被销毁（换图/层重建）或类型变化时重取；旧的 _mask 引用由 Unity 的 == 重载识别。
                if (_mask == null || _maskType != maskType)
                {
                    Component found = RenderTypes.FindVisionMask(camera.LOSHole);
                    if (found == null) return false;

                    _mask = found;
                    _maskType = maskType;
                    _updateMask = null;
                    _clearMask = null;
                }
                else if (_updateMask != null) return true;

                if (_updateMask == null)
                {
                    _updateMask = maskType.GetMethod("UpdateMask", new[] { typeof(Vector2), typeof(List<Vector2>) });
                    if (_updateMask == null)
                    {
                        if (!_missingMethodLogged)
                        {
                            _missingMethodLogged = true;
                            RenderLog.Once("Eye.UpdateMask", new MissingMethodException(maskType.FullName, "UpdateMask"));
                        }
                        return false;
                    }
                }
                if (_clearMask == null)
                    _clearMask = maskType.GetMethod("ClearMask", Type.EmptyTypes);

                return true;
            }
            catch (Exception e)
            {
                RenderLog.Once("Eye.Resolve", e);
                return false;
            }
        }
    }

    /// <summary>拦掉游戏的视野遮罩构建（唯一写入点），换成整圆。</summary>
    [HarmonyPatch(typeof(PlayerCamera), "HandleLineOfSight")]
    internal static class EyeLineOfSightPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            if (!Eye.Active) return true;
            if (!Eye.ThroughWalls) return true;
            try
            {
                return !Eye.Replace();
            }
            catch (Exception e)
            {
                RenderLog.Once("Eye.LineOfSight", e);
                return true;
            }
        }
    }
}
