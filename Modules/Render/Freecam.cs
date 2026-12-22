using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Patches;
using UnityEngine;
using GD = Live.GUI.Draw;
using UGUI = UnityEngine.GUI;

namespace Live.Modules.Render
{
    /// <summary>
    /// 灵魂出窍 / 自由相机。AsmScan 取证（全为游戏原始 IL，不是猜测）：
    ///
    /// 相机是怎么被从 body 上摘下来的：
    ///   · PlayerCamera::HandleCameraPosition 的 IL_019c-01c1：PlayerCamera.isFreecam 为真时
    ///     target = ConsoleScript.instance.freecamPos（Vector2 隐式转 Vector3）、lookOffset = 0、speed /= 4；
    ///     IL_022a-0234 再用 Vector2.Lerp 把 transform.position 拉向 target。⇒ isFreecam 一置真，相机就不再跟随本体。
    ///   · 相机钳制（IL_0239-02ce，落在 transform.position 上，不在 freecamPos 上）：
    ///       limitY = WorldGeneration.world.height * 0.5 - Camera.main.orthographicSize
    ///       limitX = WorldGeneration.world.width  * 0.5 - Camera.main.orthographicSize * Camera.main.aspect
    ///     IL_0293-02bc 对 position.y / position.x 各做一次 Mathf.Clamp(v, -limit, +limit)，范围关于原点对称。
    ///     坐标系原点即地图中心：ConsoleScript::ParsePosition 的 IL_0058-0095 用
    ///     Random.Range(-1,1) * world.halfWidth / halfHeight 取随机点，不存在任何偏移量。
    ///   · ConsoleScript::Update 的 IL_0090-0176：isFreecam 为真时读方向键（273/274/275/276，Shift=304 加速）
    ///     累加到 freecamPos。⇒ 本模块只做两件事：置 PlayerCamera.isFreecam = true，并用 WASD 直接写 freecamPos。
    ///
    /// 移动被谁挡住（唯一一根闩）：
    ///   · PlayerCamera::HandleInput 是唯一的移动输入源：IL_00f8-011d 先 body.moveDir = 0，
    ///     IL_01cb-01d8 读 body.forceNoMovement，为真就 ret —— 在按键读取之前。
    ///     于是 moveDir 恒为 0，Body::FixedUpdate 的 IL_00a9-0117 / IL_010c-0117 永远不会 AddForce。
    ///   · 所以冻结本体只需 Body.forceNoMovement = true（游戏自己的过场冻结机制，唯一写点是
    ///     BlueHeart / EndLabScript / WorldGeneration 等过场协程）；同时每帧清 moveDir 兜底。
    ///   · 本模块从不写 rb.velocity / gravityScale / Time.timeScale，这三项没有需要还原的状态。
    ///
    /// 已修的 Bug（边界不同步）：freecamPos 是**未钳制**的目标点 —— 游戏自己的箭头键输入（ConsoleScript::Update
    ///   IL_0090-0176）和本模块的 WASD 都往它上面累加，而 transform.position 却在上面那段里被钳到 ±limit。
    ///   于是出窍后按到地图边缘，相机停在 ±limit 不再前进，freecamPos 却继续往界外跑：操纵与视野错位，
    ///   而且这段偏移会一直累积，越往界外按偏得越远。现在 Tick 每帧把 freecamPos 回钳到同一范围
    ///   （ClampToCameraBounds，范围逐帧由 WorldGeneration + Camera.main 现取，与游戏 IL 同一表达式、
    ///   同一坐标系，不硬编码 0..width），越界那一帧就把目标点钉回边界值，相机 Lerp 的终点因此和钳制后的位置一致。
    ///
    /// 已修的 Bug：旧版 SuppressAfterInput 只要 Active 就冻结（不看是否已 Engage），而 Engage 又无条件调
    ///   CaptureBody 重新采样 forceNoMovement。OnEnable 到第一次 Tick 之间只要 HandleInput 跑过一次，
    ///   快照就被采成 true（我们自己刚写进去的值），Release 时把 true 写回去 ⇒ 关掉模块后输入闩永久闩死，
    ///   连回体也动不了。现在：快照只在「这个 body 从未被本模块冻结过」时采一次（Freeze 里的 _frozen 守卫），
    ///   Engage 不再重采；未 Engage 时 postfix 不冻结；Release 无条件 Thaw（幂等）；OnEnable 先 Thaw 收残留。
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
        private bool _hasRestorePosition;

        // 被冻结的本体与它的原始 forceNoMovement。_frozen 为真期间绝不再采样（否则会把我们写的 true 当原值）。
        private Body _frozenBody;
        private bool _frozen;
        private bool _frozenWasNoMovement;

        public Freecam()
        {
            _horizontal = Add(new SliderSetting("horizontal", L.K("freecam_horizontal_speed"), 10.0, 1.0, 40.0, 1, " m/s"));
            _vertical = Add(new SliderSetting("vertical", L.K("freecam_vertical_speed"), 8.0, 1.0, 40.0, 1, " m/s"));
            _trail = Add(new BoolSetting("trail", L.K("freecam_show_trail"), true));
            _trailColor = Add(new ColorSetting("trailColor", L.K("freecam_trail_color"), Theme.Hex("#00D9FF")));
            _trailLife = Add(new SliderSetting("trailLife", L.K("freecam_trail_fade"), 1.5, 0.2, 5.0, 1, " s"));
            _link = Add(new BoolSetting("link", L.K("freecam_line_to_body"), true));
            // 默认色取用户自定义色（Theme.UserAccent），不能用 Theme.Accent：后者在节日/彩虹时是叠加显示层，
            // 拿它当默认值会把当天的节日色写进配置。
            _linkColor = Add(new ColorSetting("linkColor", L.K("freecam_line_color"), Theme.UserAccent));
        }

        public override string Name => "Freecam";

        public override string DisplayName => L.K("freecam");

        public override string Description => L.K("tooltip_freecam");

        public override ModuleCategory Category => ModuleCategory.Render;

        public override void OnEnable()
        {
            // 幂等收尾：上一次禁用路径若被异常打断，先把残留的冻结/release 掉。
            Release();
            Active = true;
            Instance = this;
        }

        public override void OnDisable()
        {
            Active = false;
            Release();
            Instance = null;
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
            if (camera == null)
            {
                // 换图/进菜单期间相机消失：立刻松手，别把上一张图的冻结留在身上。
                if (_engaged) Release();
                return;
            }

            // 换图/重载会换掉 PlayerCamera.main；先归还旧相机再把新相机接管。
            if (_engaged && _camera != camera) Release();

            if (!_engaged) Engage(camera);
            else camera.isFreecam = true;

            ConsoleScript console = ConsoleScript.instance;
            if (console != null)
            {
                // M28：输入被阻断（ClickGUI 打开 / HUD 面板接管键鼠）时不读 WASD —— 否则在搜索框里输入含 wasd 的
                // 文本时相机会持续漂移。isFreecam/冻结/钳制仍照常维持（不提前 return）。
                if (!GameInputBlocker.Blocked && !HudLayer.WantsInput)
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

                // 回写：相机 transform 被游戏钳在 ±limit 内，freecamPos 不受约束 —— 到边界后继续按方向键
                // 目标点会一直往界外漂，画面却停住。这里每帧把目标点钉回同一范围（含游戏自己箭头键写进去的值）。
                // 未越界时 Vector2 的 != 走近似相等，不会每帧无谓写字段。
                Vector2 bounded = ClampToCameraBounds(console.freecamPos);
                if (bounded != console.freecamPos) console.freecamPos = bounded;
            }

            Freeze(camera.body);
            RecordTrail(camera.transform.position);
        }

        /// <summary>
        /// 把自由相机目标点回钳到 PlayerCamera::HandleCameraPosition 用的同一范围（IL_0239-02ce）：
        ///   limitY = WorldGeneration.world.height * 0.5 - Camera.main.orthographicSize
        ///   limitX = WorldGeneration.world.width  * 0.5 - Camera.main.orthographicSize * Camera.main.aspect
        /// 表达式与游戏逐字一致（世界坐标以地图中心为原点，ParsePosition 的 random 分支可证），
        /// 范围每帧现取 —— orthographicSize 被别的模块（如 Fov）改动时也自动同源，不硬编码 0..width。
        /// 只算数，不写任何游戏字段；world / 主相机缺失时原样返回（换图/进菜单期间不做无依据的钳制）。
        /// </summary>
        private static Vector2 ClampToCameraBounds(Vector2 pos)
        {
            WorldGeneration world = WorldGeneration.world;
            Camera view = Camera.main;
            if (world == null || view == null) return pos;

            float limitY = world.height * 0.5f - view.orthographicSize;
            float limitX = world.width * 0.5f - view.orthographicSize * view.aspect;
            pos.y = Mathf.Clamp(pos.y, -limitY, limitY);
            pos.x = Mathf.Clamp(pos.x, -limitX, limitX);
            return pos;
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
                _hasRestorePosition = true;
                console.freecamPos = camera.transform.position;
            }
            else
            {
                _restorePosition = camera.transform.position;
                _hasRestorePosition = true;
            }

            camera.isFreecam = true;
            // 注意：这里只 Freeze，绝不重新采样快照 —— 若 postfix 已在同一帧先冻过，采样就会把 true 当原值。
            Freeze(camera.body);
            _points.Clear();
            LivePlugin.Log?.LogInfo("[Render] Freecam engaged");
        }

        /// <summary>
        /// 冻结本体：只有「这个 body 还没被本模块冻结过」时才记录原始 forceNoMovement。
        /// 这样无论 Tick / postfix / 重复 Engage 谁先跑，快照都只可能是真正的原值。
        /// </summary>
        private void Freeze(Body body)
        {
            if (body == null) return;

            // 角色换了（重生 / 过场换 body）：先把旧的放开，再接管新的。
            if (_frozen && !ReferenceEquals(body, _frozenBody)) Thaw();

            if (!_frozen)
            {
                _frozenBody = body;
                _frozenWasNoMovement = body.forceNoMovement;
                _frozen = true;
            }

            try
            {
                body.forceNoMovement = true;
                body.moveDir = Vector2.zero;
            }
            catch (Exception e)
            {
                RenderLog.Once("Freecam.Freeze", e);
            }
        }

        /// <summary>
        /// 释放输入闩：forceNoMovement 回到被冻结前的值，并清掉冻结标记（幂等，重复调用无副作用）。
        /// moveDir 不回填旧值 —— PlayerCamera::HandleInput 每帧都会重写它，0 才是中性值。
        /// </summary>
        private void Thaw()
        {
            Body body = _frozenBody;
            bool wasFrozen = _frozen;
            bool baseline = _frozenWasNoMovement;
            _frozenBody = null;
            _frozen = false;
            _frozenWasNoMovement = false;

            if (!wasFrozen || body == null) return;

            try
            {
                // moveDir 不回填也不清零：PlayerCamera::HandleInput 的 IL_00f8-011d 每帧开头都会重写它，
                // 否则回体这一帧的按键会被我们抹掉。
                body.forceNoMovement = baseline;
            }
            catch (Exception e)
            {
                RenderLog.Once("Freecam.Thaw", e);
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
                // 未接管（还没 Engage / 已在 Release）时一律不动 —— 旧版在这里抢先冻结，污染了快照。
                if (!instance._engaged) return;

                PlayerCamera camera = PlayerCamera.main;
                Body body = instance._frozenBody != null
                    ? instance._frozenBody
                    : (camera != null ? camera.body : null);
                instance.Freeze(body);
            }
            catch (Exception e)
            {
                RenderLog.Once("Freecam.HandleInput", e);
            }
        }

        /// <summary>关模块 / 换图 / 相机消失 / OnEnable 收尾都走这一条：先还相机，再无条件下闩。</summary>
        private void Release()
        {
            _points.Clear();

            PlayerCamera camera = _camera;
            bool engaged = _engaged;
            bool restoreFreecam = _restoreFreecam;
            Vector2 restorePosition = _restorePosition;
            bool hasRestorePosition = _hasRestorePosition;

            _engaged = false;
            _camera = null;
            _hasRestorePosition = false;

            if (engaged)
            {
                try
                {
                    if (camera != null) camera.isFreecam = restoreFreecam;

                    ConsoleScript console = ConsoleScript.instance;
                    if (console != null && hasRestorePosition) console.freecamPos = restorePosition;
                }
                catch (Exception e)
                {
                    RenderLog.Once("Freecam.Release", e);
                }

                LivePlugin.Log?.LogInfo("[Render] Freecam released");
            }

            // 无论 _engaged 与否都要尝试释放：这是「回体后能立刻移动」的唯一保证，且天然幂等。
            Thaw();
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
            // M25：纯绘制入口，只在 Repaint 趟跑（轨迹投影/旋转每帧只需一次）。
            Event current = Event.current;
            if (current != null && current.type != EventType.Repaint) return;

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

                    // 改前：两个 WorldToScreenPoint + 「任一点 z<=0 跳过」+ 各自 y 翻转 —— 即 WorldProject.TryProjectPair。
                    if (!WorldProject.TryProjectPair(camera, _points[i].Pos, _points[i + 1].Pos,
                                                     out Vector2 a, out Vector2 b)) continue;
                    Vector2 delta = b - a;
                    float len = delta.magnitude;
                    if (len < 0.5f) continue;

                    UGUI.matrix = saved;
                    GUIUtility.RotateAroundPivot(WorldProject.ScreenAngle(a, b), a);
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
        /// 视角里身体被地形挡住时尤其有用。坐标全走 WorldProject（内部就是 Camera.WorldToScreenPoint），不做任何世界扫描。
        /// </summary>
        private void RenderLink()
        {
            if (!_link.Value || !_engaged) return;

            Camera camera = Camera.main;
            if (camera == null) return;

            Body body = EntityCache.PlayerBody;
            if (body == null) return;

            // 改前：身体中心投影 + z<=0 丢弃 + y 翻转；起点仍是屏幕正中（相机位置），不走投影。
            if (!WorldProject.TryProject(camera, body.transform.position, out Vector2 to)) return;

            Vector2 from = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            Vector2 delta = to - from;
            float len = delta.magnitude;
            if (len < 1f) return;

            float width = Mathf.Max(1f, 1.5f * Theme.Scale);
            Matrix4x4 saved = UGUI.matrix;
            try
            {
                GUIUtility.RotateAroundPivot(WorldProject.ScreenAngle(from, to), from);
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

    /// <summary>在游戏把 WASD 写进 Body.moveDir 之后立刻冻结（顺序由 postfix 保证）。</summary>
    [HarmonyLib.HarmonyPatch(typeof(PlayerCamera), "HandleInput")]
    internal static class FreecamInputPatch
    {
        [HarmonyLib.HarmonyPostfix]
        private static void Postfix()
        {
            if (!Freecam.Active) return;
            Freecam.SuppressAfterInput();
        }
    }
}
