using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using UnityEngine;
using GD = Live.GUI.Draw;
using UGUI = UnityEngine.GUI;

namespace Live.Modules.Render
{
    /// <summary>
    /// 灵魂出窍 / 自由相机。AsmScan 已核实游戏自带的自由相机链路：
    ///   PlayerCamera::HandleCameraPosition 的 IL：若 PlayerCamera.isFreecam 为真，
    ///     target = ConsoleScript.instance.freecamPos（Vector2 隐式转 Vector3），lookOffset = 0，speed /= 4，
    ///     之后仍用 Vector2.Lerp 把 transform.position 拉向 target，并按 WorldGeneration.world 宽高
    ///     与 Camera.main.orthographicSize 钳制到地图范围内。
    ///   ConsoleScript::Update 的 IL：isFreecam 为真时读方向键（273/274/275/276，Shift 加速）累加到 freecamPos。
    ///   ⇒ 本模块只做两件事：置 PlayerCamera.isFreecam = true，并用 WASD + 两个速度滑条直接写 freecamPos。
    ///     方向键仍由游戏处理，两者可同时用。
    ///
    /// 出窍期间本体静止（原实现的漏洞：只有勾了「冻结角色」才压，默认没压，所以 WASD 还在带着本体跑）：
    ///   · 输入源取证：Body::moveDir（public Vector2）是唯一的移动输入源——PlayerCamera::HandleInput 的 IL
    ///     开头就是 body.moveDir.x = 0f; body.moveDir.y = 0f;，随后才读 Input.GetAxisRaw/GetKey 写入 moveDir，
    ///     并且在同一方法里 `if (craftingPanel.activeSelf || tradeMenu.activeSelf || body.forceNoMovement) return;`
    ///     就发生在读键之前（Body::FixedUpdate 只用 moveDir.x 决定左右推力，另见其 IL_00a9-0117）。
    ///   · 所以压制手段用游戏自己的机制而不是自造：Body::forceNoMovement = true（游戏过场/剧情动画用的就是它，
    ///     写点见 BlueHeart::Update、EndLabScript/<EscapeCoroutine>、WorldGeneration/<SurfaceBreachCutscene> 等）
    ///     ＋每帧把 moveDir 清零（防上一帧残留）。两者都在 PlayerCamera::HandleInput 的 Harmony postfix 里补一次，
    ///     保证是「游戏写完 WASD → 我们清零」的顺序；模块 Update 里也清一次，覆盖 GUI 打开时
    ///     Live/Patches/PlayerCameraPatches.cs 把 Update/LateUpdate 整体跳过（Body.HandleInput 根本没跑）的情形。
    ///   · 进入时记下 forceNoMovement / moveDir 的原始值，退出（含换图、被禁用的情形）完整还原。
    ///
    /// 关闭时：isFreecam 还原为进入前的值，freecamPos 还原为进入前的位置，forceNoMovement 与 moveDir 还原为进入前的值。
    /// 轨迹用 Draw.White 画的旋转四边形（与飞行轨迹同一手法），按时间淡出，不使用任何新纹理。
    /// </summary>
    public sealed class Freecam : ModuleBase
    {
        internal static bool Active;
        internal static Freecam Instance;

        private const int MaxPoints = 240;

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
        private readonly BoolSetting _link;
        private readonly ColorSetting _linkColor;

        private readonly List<TrailPoint> _points = new List<TrailPoint>();

        private PlayerCamera _camera;
        private bool _engaged;
        private bool _restoreFreecam;
        private Vector2 _restorePosition;

        private Body _body;
        private bool _suppressed;
        private bool _restoreForceNoMovement;
        private Vector2 _restoreMoveDir;

        public Freecam()
        {
            _horizontal = Add(new SliderSetting("horizontal", L.T("水平速度", "Horizontal speed"), 10.0, 1.0, 40.0, 1, " m/s"));
            _vertical = Add(new SliderSetting("vertical", L.T("垂直速度", "Vertical speed"), 8.0, 1.0, 40.0, 1, " m/s"));
            _trail = Add(new BoolSetting("trail", L.T("显示轨迹", "Show trail"), true));
            _trailColor = Add(new ColorSetting("trailColor", L.T("轨迹颜色", "Trail colour"), Theme.Hex("#00D9FF")));
            _trailLife = Add(new SliderSetting("trailLife", L.T("轨迹淡出", "Trail fade"), 1.5, 0.2, 5.0, 1, " s"));
            _link = Add(new BoolSetting("link", L.T("指向角色", "Line to body"), true));
            _linkColor = Add(new ColorSetting("linkColor", L.T("连线颜色", "Line colour"), Theme.Accent));
        }

        public override string Name => "Freecam";

        public override string DisplayName => L.T("灵魂出窍", "Freecam");

        public override string Description => L.T(
            "接管游戏自己的自由相机（PlayerCamera.isFreecam + ConsoleScript.freecamPos），WASD 按滑条速度移动，本体在出窍期间静止不动，带渐隐轨迹。关闭即把相机还给角色并还原本体的移动状态。",
            "Takes over the game's own free camera (PlayerCamera.isFreecam + ConsoleScript.freecamPos); WASD moves the camera at the slider speeds while your body stands still, with a fading trail. Disabling hands the camera back and restores the body's movement state.");

        public override ModuleCategory Category => ModuleCategory.Render;

        public override void OnEnable()
        {
            Active = true;
            Instance = this;
        }

        public override void OnDisable()
        {
            Active = false;
            Instance = null;
            Release();
        }

        public override void OnUpdate()
        {
            try
            {
                Tick();
            }
            catch (Exception e)
            {
                RenderLog.Once("Freecam.Update", e);
            }
        }

        private void Tick()
        {
            PlayerCamera camera = PlayerCamera.main;
            if (camera == null) return;

            // 换图/重载会换掉 PlayerCamera.main；先归还旧相机再把新相机接管，否则关闭时新相机会一直停在 isFreecam。
            if (_engaged && _camera != camera) Release();

            if (!_engaged) Engage(camera);

            camera.isFreecam = true;

            ConsoleScript console = ConsoleScript.instance;
            if (console != null)
            {
                Vector2 delta = Vector2.zero;
                if (Input.GetKey(KeyCode.D)) delta.x += 1f;
                if (Input.GetKey(KeyCode.A)) delta.x -= 1f;
                if (Input.GetKey(KeyCode.W)) delta.y += 1f;
                if (Input.GetKey(KeyCode.S)) delta.y -= 1f;

                if (delta.sqrMagnitude > 0f)
                {
                    delta.x *= _horizontal.ValueF * Time.unscaledDeltaTime;
                    delta.y *= _vertical.ValueF * Time.unscaledDeltaTime;
                    console.freecamPos += delta;
                }
            }

            Suppress(camera.body);
            RecordTrail(camera.transform.position);
        }

        private void Engage(PlayerCamera camera)
        {
            _engaged = true;
            _camera = camera;
            _restoreFreecam = camera.isFreecam;

            ConsoleScript console = ConsoleScript.instance;
            if (console != null)
            {
                _restorePosition = console.freecamPos;
                console.freecamPos = camera.transform.position;
            }
            else
            {
                _restorePosition = camera.transform.position;
            }

            camera.isFreecam = true;
            CaptureBody(camera.body);
            Suppress(camera.body);
            _points.Clear();
            LivePlugin.Log?.LogInfo("[Render] Freecam engaged");
        }

        /// <summary>按名字取样而不是只认一个实例：出窍期间角色可能重生，换 Body 时先还原旧的再接管新的。</summary>
        private void CaptureBody(Body body)
        {
            if (body == null)
            {
                _body = null;
                _suppressed = false;
                return;
            }

            if (_suppressed && !ReferenceEquals(body, _body)) RestoreBody();

            _body = body;
            _restoreForceNoMovement = body.forceNoMovement;
            _restoreMoveDir = body.moveDir;
            _suppressed = true;
        }

        /// <summary>出窍期间的每帧压制：forceNoMovement 走游戏的过场冻结机制，moveDir 清零兜底。</summary>
        private void Suppress(Body body)
        {
            if (body == null) return;
            if (!_suppressed || !ReferenceEquals(body, _body)) CaptureBody(body);

            try
            {
                body.forceNoMovement = true;
                body.moveDir = Vector2.zero;
            }
            catch (Exception e)
            {
                RenderLog.Once("Freecam.Suppress", e);
            }
        }

        /// <summary>PlayerCamera::HandleInput 的 postfix：游戏刚把 WASD 写进 moveDir，这里立刻清掉并冻结。</summary>
        internal static void SuppressAfterInput()
        {
            if (!Active) return;

            Freecam instance = Instance;
            if (instance == null) return;

            try
            {
                PlayerCamera camera = PlayerCamera.main;
                Body body = instance._body != null ? instance._body : (camera != null ? camera.body : null);
                if (body == null) return;

                if (!instance._suppressed) instance.CaptureBody(body);
                body.forceNoMovement = true;
                body.moveDir = Vector2.zero;
            }
            catch (Exception e)
            {
                RenderLog.Once("Freecam.HandleInput", e);
            }
        }

        private void Release()
        {
            _points.Clear();
            if (!_engaged) return;
            _engaged = false;

            // 相机可能在 Engage 之后被销毁（换图/重载），先取 Body 再清空 _camera，否则冻结永远还原不回来。
            Body body = _body != null ? _body : (_camera != null ? _camera.body : null);

            try
            {
                if (_camera != null) _camera.isFreecam = _restoreFreecam;
                ConsoleScript console = ConsoleScript.instance;
                if (console != null) console.freecamPos = _restorePosition;
            }
            catch (Exception e)
            {
                RenderLog.Once("Freecam.Release", e);
            }

            if (_suppressed && !ReferenceEquals(body, _body)) CaptureBody(body);
            RestoreBody();
            _camera = null;
            LivePlugin.Log?.LogInfo("[Render] Freecam released");
        }

        /// <summary>完整还原本体：forceNoMovement 与 moveDir 都回到进入出窍前的值。</summary>
        private void RestoreBody()
        {
            Body body = _body;
            bool suppressed = _suppressed;
            _body = null;
            _suppressed = false;
            if (!suppressed || body == null) return;

            try
            {
                body.forceNoMovement = _restoreForceNoMovement;
                body.moveDir = _restoreMoveDir;
            }
            catch (Exception e)
            {
                RenderLog.Once("Freecam.RestoreBody", e);
            }
        }

        private void RecordTrail(Vector3 position)
        {
            if (!_trail.Value) return;

            float now = Time.unscaledTime;
            _points.Add(new TrailPoint { Pos = position, Time = now });

            float life = _trailLife.ValueF;
            int drop = 0;
            while (drop < _points.Count && (now - _points[drop].Time > life || _points.Count - drop > MaxPoints)) drop++;
            if (drop > 0) _points.RemoveRange(0, drop);
        }

        public override void OnGui()
        {
            try
            {
                RenderTrail();
                RenderLink();
            }
            catch (Exception e)
            {
                RenderLog.Once("Freecam.Gui", e);
            }
        }

        private void RenderTrail()
        {
            if (!_trail.Value || _points.Count < 2) return;

            Camera camera = Camera.main;
            if (camera == null) return;

            float life = _trailLife.ValueF;
            float now = Time.unscaledTime;
            float width = Mathf.Max(1f, 1.5f * Theme.Scale);
            Color baseColor = _trailColor.Value;

            Matrix4x4 saved = UGUI.matrix;
            try
            {
                for (int i = 0; i + 1 < _points.Count; i++)
                {
                    float age = now - _points[i].Time;
                    float alpha = Mathf.Clamp01(1f - age / life);
                    if (alpha <= 0.01f) continue;

                    Vector3 a3 = camera.WorldToScreenPoint(_points[i].Pos);
                    Vector3 b3 = camera.WorldToScreenPoint(_points[i + 1].Pos);
                    if (a3.z <= 0f || b3.z <= 0f) continue;

                    Vector2 a = new Vector2(a3.x, Screen.height - a3.y);
                    Vector2 b = new Vector2(b3.x, Screen.height - b3.y);
                    Vector2 delta = b - a;
                    float len = delta.magnitude;
                    if (len < 0.5f) continue;

                    UGUI.matrix = saved;
                    GUIUtility.RotateAroundPivot(Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg, a);
                    UGUI.color = Theme.WithAlpha(baseColor, alpha);
                    UGUI.DrawTexture(new Rect(a.x, a.y - width * 0.5f, len, width), GD.White, ScaleMode.StretchToFill, true);
                }
            }
            finally
            {
                UGUI.matrix = saved;
                UGUI.color = Color.white;
            }
        }

        /// <summary>
        /// 灵魂出窍时从画面中心（相机位置）到角色身体中心画一条实线：离体后仍能一眼看出身体在哪个方向，
        /// 视角里身体被地形挡住时尤其有用。坐标全走 Camera.WorldToScreenPoint，不做任何世界扫描。
        /// </summary>
        private void RenderLink()
        {
            if (!_link.Value || !_engaged) return;

            Camera camera = Camera.main;
            if (camera == null) return;

            Body body = EntityCache.PlayerBody;
            if (body == null) return;

            Vector3 head = camera.WorldToScreenPoint(body.transform.position);
            if (head.z <= 0f) return;

            Vector2 from = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            Vector2 to = new Vector2(head.x, Screen.height - head.y);
            Vector2 delta = to - from;
            float len = delta.magnitude;
            if (len < 1f) return;

            float width = Mathf.Max(1f, 1.5f * Theme.Scale);
            Matrix4x4 saved = UGUI.matrix;
            try
            {
                GUIUtility.RotateAroundPivot(Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg, from);
                UGUI.color = _linkColor.Value;
                UGUI.DrawTexture(new Rect(from.x, from.y - width * 0.5f, len, width), GD.White, ScaleMode.StretchToFill, true);
            }
            finally
            {
                UGUI.matrix = saved;
                UGUI.color = Color.white;
            }
        }
    }

    /// <summary>在游戏把 WASD 写进 Body.moveDir 之后立刻清零并冻结（顺序由 postfix 保证）。</summary>
    [HarmonyLib.HarmonyPatch(typeof(PlayerCamera), "HandleInput")]
    internal static class FreecamInputPatch
    {
        [HarmonyLib.HarmonyPostfix]
        private static void Postfix() => Freecam.SuppressAfterInput();
    }
}
