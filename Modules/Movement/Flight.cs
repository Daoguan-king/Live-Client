using System;
using System.Collections.Generic;
using HarmonyLib;
using Live.Core;
using UnityEngine;
using GD = Live.GUI.Draw;
using UGUI = UnityEngine.GUI;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 飞行（轨迹已合并进来）。AsmScan 复核 Body::FixedUpdate（463 条 IL）：
    ///   重力由 Rigidbody2D.gravityScale 表达，每次 FixedUpdate 在 IL_008c / IL_0472 被游戏写成 1（起跳回弹帧写 2.5）；
    ///   水平力由 IL_00c6-00d1 / IL_010c-0117 的 rb.AddForce(±moveDir.x * actualMoveForce) 施加。
    /// 所以：prefix 把 moveDir 清零（本帧不再被自己的移动力拖动；下一帧 PlayerCamera::HandleInput
    /// 会用真实按键重建 moveDir，不会留下脏状态），postfix 在游戏写完物理之后覆盖 velocity 与 gravityScale。
    ///
    /// 轨迹原先是独立模块 FlightTrail，现并入本模块：只在飞行时记录角色中心的世界坐标，
    /// 在 OnGUI 里用 Live.GUI.Draw.White 的 1x1 白纹理按线段旋转绘制（屏幕坐标 = Camera.main.WorldToScreenPoint，
    /// 与游戏控制台 tp 命令同一来源）。配置键为 trail / trailColor / trailLife / trailWidth；点集在关闭时清空。
    /// </summary>
    public sealed class Flight : ModuleBase
    {
        private const int MaxPoints = 240;
        private const float MinStepSqr = 0.0025f;

        internal static bool Active;
        internal static float HorizontalSpeed = 12f;
        internal static float VerticalSpeed = 8f;

        private struct TrailPoint
        {
            public Vector2 Pos;
            public float Time;
        }

        private readonly SliderSetting _horizontal;
        private readonly SliderSetting _vertical;
        private readonly BoolSetting _trail;
        private readonly ColorSetting _trailColor;
        private readonly SliderSetting _trailLife;
        private readonly SliderSetting _trailWidth;

        private readonly List<TrailPoint> _points = new List<TrailPoint>();

        public Flight()
        {
            _horizontal = Add(new SliderSetting("horizontal", L.T("水平速度", "Horizontal speed"), 12.0, 0.0, 40.0, 1, ""));
            _vertical = Add(new SliderSetting("vertical", L.T("垂直速度", "Vertical speed"), 8.0, 0.0, 40.0, 1, ""));
            _trail = Add(new BoolSetting("trail", L.T("飞行轨迹", "Flight trail"), true));
            _trailColor = Add(new ColorSetting("trailColor", L.T("轨迹颜色", "Trail color"), new Color(0.35f, 0.85f, 1f, 0.85f)));
            _trailLife = Add(new SliderSetting("trailLife", L.T("轨迹淡出", "Trail fade"), 1.5, 0.2, 5.0, 1, " s"));
            _trailWidth = Add(new SliderSetting("trailWidth", L.T("轨迹线宽", "Trail width"), 3.0, 1.0, 10.0, 0, " px"));
        }

        public override string Name => "Flight";

        public override string DisplayName => L.T("飞行", "Flight");

        public override string Description => L.T(
            "用移动键（默认 WASD）直接控制飞行：水平/垂直速度分别可调，松手悬停不落，可选在角色中心留下淡出的轨迹线。关闭后立刻恢复重力与原有移动。",
            "Fly with the movement keys; horizontal and vertical speed are set separately, letting go hovers in place, and an optional fading trail marks your path. Gravity and normal movement return on disable.");

        public override ModuleCategory Category => ModuleCategory.Movement;

        public override void OnEnable()
        {
            HorizontalSpeed = (float)_horizontal.Value;
            VerticalSpeed = (float)_vertical.Value;
            _points.Clear();
            SetGravityScale(0f);
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            HorizontalSpeed = 12f;
            VerticalSpeed = 8f;
            _points.Clear();
            try
            {
                SetGravityScale(AntiGravity.Active ? 0f : 1f);
            }
            catch (Exception e)
            {
                MovementLog.Once("Flight.Disable", e);
            }
        }

        public override void OnUpdate()
        {
            HorizontalSpeed = (float)_horizontal.Value;
            VerticalSpeed = (float)_vertical.Value;
            try
            {
                RecordTrail();
            }
            catch (Exception e)
            {
                MovementLog.Once("Flight.Trail", e);
            }
        }

        public override void OnGui()
        {
            if (!_trail.Value || _points.Count < 2) return;
            try
            {
                Camera camera = Camera.main;
                if (camera == null) return;

                float life = Mathf.Max(0.2f, _trailLife.ValueF);
                float width = Mathf.Max(1f, _trailWidth.ValueF);
                float time = Time.time;
                Color baseColor = _trailColor.Value;

                Matrix4x4 saved = UGUI.matrix;
                try
                {
                    for (int i = 0; i + 1 < _points.Count; i++)
                    {
                        TrailPoint p0 = _points[i];
                        TrailPoint p1 = _points[i + 1];
                        float age = time - p1.Time;
                        if (age < 0f || age >= life) continue;

                        float alpha = baseColor.a * (1f - age / life);
                        if (alpha <= 0.01f) continue;

                        Vector3 a3 = camera.WorldToScreenPoint(new Vector3(p0.Pos.x, p0.Pos.y, 0f));
                        Vector3 b3 = camera.WorldToScreenPoint(new Vector3(p1.Pos.x, p1.Pos.y, 0f));
                        if (a3.z <= 0f || b3.z <= 0f) continue;

                        Vector2 a = new Vector2(a3.x, Screen.height - a3.y);
                        Vector2 b = new Vector2(b3.x, Screen.height - b3.y);
                        Vector2 delta = b - a;
                        float len = delta.magnitude;
                        if (len < 0.01f) continue;

                        UGUI.matrix = saved;
                        GUIUtility.RotateAroundPivot(Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg, a);
                        UGUI.color = new Color(baseColor.r, baseColor.g, baseColor.b, alpha);
                        UGUI.DrawTexture(new Rect(a.x, a.y - width * 0.5f, len, width), GD.White, ScaleMode.StretchToFill, true);
                    }
                }
                finally
                {
                    UGUI.matrix = saved;
                    UGUI.color = Color.white;
                }
            }
            catch (Exception e)
            {
                MovementLog.Once("Flight.Gui", e);
            }
        }

        private void RecordTrail()
        {
            if (!_trail.Value || !Active)
            {
                if (_points.Count > 0) _points.Clear();
                return;
            }

            Body body = MovementUtil.PlayerBody;
            if (body == null) return;

            Vector2 now = body.transform.position;
            float time = Time.time;

            if (_points.Count > 0)
            {
                TrailPoint last = _points[_points.Count - 1];
                if ((last.Pos - now).sqrMagnitude < MinStepSqr) return;
            }

            TrailPoint point = new TrailPoint();
            point.Pos = now;
            point.Time = time;
            _points.Add(point);
            if (_points.Count > MaxPoints) _points.RemoveAt(0);

            float life = Mathf.Max(0.2f, _trailLife.ValueF);
            while (_points.Count > 1 && time - _points[0].Time > life) _points.RemoveAt(0);
        }

        private static void SetGravityScale(float scale)
        {
            Body body = MovementUtil.PlayerBody;
            if (body == null || body.rb == null) return;
            body.rb.gravityScale = scale;
        }
    }

    [HarmonyPatch(typeof(Body), "FixedUpdate")]
    internal static class FlightPatch
    {
        [HarmonyPrefix]
        private static void Prefix(Body __instance)
        {
            if (!Flight.Active) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                __instance.moveDir = Vector2.zero;
            }
            catch (Exception e)
            {
                MovementLog.Once("Flight.Prefix", e);
            }
        }

        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!Flight.Active) return;
            try
            {
                if (!MovementUtil.IsPlayer(__instance)) return;
                Rigidbody2D rb = __instance.rb;
                if (rb == null) return;
                float h = (MovementUtil.KeyHeld("right") ? 1f : 0f) - (MovementUtil.KeyHeld("left") ? 1f : 0f);
                float v = (MovementUtil.KeyHeld("up") ? 1f : 0f) - (MovementUtil.KeyHeld("down") ? 1f : 0f);
                rb.gravityScale = 0f;
                rb.velocity = new Vector2(h * Flight.HorizontalSpeed, v * Flight.VerticalSpeed);
            }
            catch (Exception e)
            {
                MovementLog.Once("Flight.Postfix", e);
            }
        }
    }
}
