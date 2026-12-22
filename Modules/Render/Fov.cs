using System;
using System.Collections.Generic;
using System.Reflection;
using Live.Core;
using Live.GUI;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.Modules.Render
{
    /// <summary>
    /// 视野 (FOV)：让玩家在同一屏里看到更多、更远的东西。
    ///
    /// 为什么原实现「看着没效果」（已定位，不是猜测）：
    ///   · 换算基准取的是 60 度（ReferenceAngle = 60），正交相机下 orthographicSize = base * tan(fov/2)/tan(30)，
    ///     于是滑条在 60 度时倍率恰好是 1.00 —— 而旧滑条范围是 30–140，低半段倍率 &lt; 1（视野反而更小），
    ///     用户从默认 80 往下拉时看到的是「没变化 / 更近」，所以整条滑条像坏的。
    ///   · 写入时机在 ModuleManager.UpdateAll（每帧）里，早于 PlayerCamera.Update/LateUpdate；
    ///     现在改成 OnUpdate + PlayerCamera.LateUpdate 的 Harmony postfix 两层写，后者一定在游戏自己的
    ///     相机逻辑（HandleCameraPosition 写 transform.position）之后、渲染之前。
    ///
    /// 为什么这样写就一定是生效的（AsmScan 取证）：
    ///   · calls "UnityEngine.Camera::" 全程序集 TOTAL=43，其中只有 get_main / WorldToScreenPoint /
    ///     ScreenToWorldPoint / WorldToViewportPoint / get_orthographicSize / get_aspect；
    ///     没有任何 set_orthographicSize / set_fieldOfView / set_orthographic（这三个 setter 的 TOTAL=0）。
    ///   · PlayerCamera::HandleCameraPosition 的 IL 只把 orthographicSize 读出来做地图边界钳制
    ///     （world.height*0.5 - orthographicSize，width*0.5 - orthographicSize*aspect），从不回写。
    ///     ⇒ 我们写的 orthographicSize 不会再被游戏覆盖。
    ///   · 唯一的例外嫌疑是 Unity 2D 的 PixelPerfectCamera（Unity.2D.PixelPerfect.dll 里含
    ///     set_orthographicSize / LateUpdate / OnPreCull，会在自己的 LateUpdate 里把 size 拉回整数倍）。
    ///     主相机上若存在该组件，本模块会把它 disable 掉并记日志（当前资产里它只出现在类型注册表，
    ///     没有出现在任何场景文件，属于防御性处理）。
    ///
    /// 换算：滑条 60–140 表示「视野角度」。正交相机以 60 度为 1.00× 基准，
    ///   size = base * tan(角度/2)/tan(30°)（140° ⇒ 4.76×，90° ⇒ 1.73×，60° ⇒ 1.00×）。
    ///   透视相机直接写 fieldOfView = 角度。GUI 读数显示实际生效倍率与 base，若写入被外部改写会标出来。
    /// 叠加层（"一层不透明的长方形"）的根因，同样有取证：
    ///   · 全程序集 Camera::get_orthographicSize 只有 1 个读点（PlayerCamera::HandleCameraPosition，只用于地图边界钳制），
    ///     Camera::get_aspect 也只有 1 个读点；PlayerCamera::Start/Awake 的 IL 里没有任何 localScale/orthographic/Quad。
    ///     ⇒ 没有任何代码按相机尺寸实时计算叠加层尺寸，它们是场景/prefab 里按「相机默认尺寸」写死的本地缩放。
    ///   · 这些叠加层就是相机子物体上的 Renderer（WorldGeneration.fogSprite 这种 SpriteRenderer 就是典型：
    ///     WorldGeneration::SetFog 只改它 color 的 alpha（雾/雨地貌写 1.0、0.8 ⇒ 完全不透明），尺寸谁都不管）。
    ///   · 相机一旦放大取景，叠加层不再覆盖整屏，于是露出它自己的矩形边界。
    ///   · 视野遮罩 VisionMask 同理：WorldGeneration::SetFog 之外，PlayerCamera::HandleLineOfSight 每帧调
    ///     VisionMask::UpdateMask，扇形半径写死 50（IL_0116 ldc.r4 50），放大后扇形盖不满屏。
    /// 处理方式（固定「隐藏」，没有选项）：
    ///   · 把相机子物体上的 Renderer 逐个 enabled = false（用户的诉求就是「别让它们铺满屏」），
    ///     关模块/切相机时按捕获时的 enabled 状态逐个写回 ⇒ 还原是无损的。
    ///   · 为什么只保留「隐藏」：这些叠加层的尺寸是 prefab 里按默认相机尺寸写死的（取证见上），
    ///     放大取景后「同步缩放」只等于把写死的矩形边界等比放大（边界照样露出来），还会同比放大
    ///     相机子物体里按屏幕像素对齐的小贴图（见副作用②）；enabled 是唯一能真正让它不参与渲染的原生开关。
    ///     用户明确要求删掉这个选项、固定为隐藏，所以 overlayMode 与 keepFog 两个设置项已移除。
    ///   · 旧 INI 里残留的 overlayMode / keepFog 变成孤儿键，不会报错：ConfigStore::Restore 只按模块
    ///     当前注册的 setting 逐个 Bind（Live/Core/ConfigStore.cs:130-138），从不枚举 INI 里的其它键；
    ///     本 section 里更早版本的孤儿键 overlay = 0 就是这么一直留着的。
    /// VisionMask 不隐藏：它决定「看不见的区域」（PlayerCamera::HandleLineOfSight → VisionMask::UpdateMask），
    ///   藏掉等于删掉视野语义；改为由「同步遮罩半径」单独控制 farDistance 乘倍率，
    ///   否则放大后扇形盖不满屏，屏幕边缘会留下「本该可见却被标成盲区」的条带。
    /// 副作用（已记录）：① 雾/雨层一起隐藏（雾色/雨幕消失，纯观感，不影响判定）；
    ///   ② VisionMask.farDistance 放大后玩家「看得见」的扇形半径变大（本来就是本模块的目的），关掉该项即保持游戏原值；
    ///   ③ 相机子物体只在开模块/切相机/子物体数量变化/层重建（M24/M30）时枚举（不是每帧全场景扫描），enabled 写回只发生在关闭、切相机时。
    ///
    /// 另外（已记录）：HandleCameraPosition 用 orthographicSize 钳制相机活动范围，视野放大后可平移到的地图边缘反而收窄；关闭模块立即还原。
    /// </summary>
    public sealed class Fov : ModuleBase
    {
        internal static bool Active;
        internal static Fov Instance;

        private const float ReferenceAngle = 60f;
        private const float MinAngle = 60f;
        private const float MaxAngle = 140f;

        private readonly SliderSetting _fov;
        private readonly BoolSetting _readout;

        private Camera _camera;
        private bool _captured;
        private float _baseSize;
        private float _baseFov;
        private float _appliedScale = 1f;
        private bool _rewritten;
        private Behaviour _pixelPerfect;
        private bool _pixelPerfectWasEnabled;

        private const int OverlayLimit = 128;

        private readonly BoolSetting _maskScale;
        private readonly List<Renderer> _overlays = new List<Renderer>();
        private readonly List<bool> _overlayEnabled = new List<bool>();
        private bool _overlaysResolved;
        private int _overlaysChildCount = -1;
        private Component _mask;
        private FieldInfo _maskFar;
        private float _maskFarBase;
        private bool _maskApplied;
        private float _nextMaskResolve;
        private bool _maskResolveLogged;

        public Fov()
        {
            _fov = Add(new SliderSetting("fov", L.K("fov_field_of_view"), 90.0, MinAngle, MaxAngle, 0, " deg"));
            _readout = Add(new BoolSetting("readout", L.K("fov_show_multiplier"), true));
            _maskScale = Add(new BoolSetting("maskScale", L.K("fov_scale_vision_mask_radius"), true));
        }

        public override string Name => "Fov";

        public override string DisplayName => L.K("fov_2");

        public override string Description => L.K("tooltip_fov");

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
            Restore();
        }

        public override void OnUpdate()
        {
            try { Apply(); }
            catch (Exception e) { RenderLog.Once("Fov.Update", e); }
        }

        /// <summary>PlayerCamera.LateUpdate 的 postfix 调用：保证写点在游戏相机逻辑之后。</summary>
        internal static void ApplyLate()
        {
            Fov instance = Instance;
            if (!Active || instance == null) return;
            try { instance.Apply(); }
            catch (Exception e) { RenderLog.Once("Fov.Late", e); }
        }

        private void Apply()
        {
            Camera camera = Camera.main;
            if (camera == null)
            {
                // M22：相机短暂丢失（过场/换图/读档）时保留 _camera/_captured/_baseSize，等相机回来继续用同一基线。
                // 旧实现在这里清 _captured ⇒ 相机回来时把「已按当前倍率放大过的 size」当新基线，
                // 每丢一次基线就乘一次倍率（滑条读数恒 1.00× 而画面越来越远）。
                // 真换相机的场景由下面的 ReferenceEquals 分支处理（那里会重采基线）。
                return;
            }

            if (!ReferenceEquals(camera, _camera))
            {
                RestoreOverlays();
                _camera = camera;
                _captured = false;
                _pixelPerfect = null;
            }

            if (!_captured)
            {
                _baseSize = camera.orthographicSize;
                _baseFov = camera.fieldOfView;
                _captured = true;
                NeutralisePixelPerfect(camera);
            }

            float angle = Mathf.Clamp(_fov.ValueF, MinAngle, MaxAngle);
            float scale = Mathf.Tan(angle * 0.5f * Mathf.Deg2Rad) / Mathf.Tan(ReferenceAngle * 0.5f * Mathf.Deg2Rad);
            _appliedScale = scale;

            if (camera.orthographic)
            {
                float wanted = _baseSize * scale;
                camera.orthographicSize = wanted;
                _rewritten = Mathf.Abs(camera.orthographicSize - wanted) > 1e-3f;
            }
            else
            {
                camera.fieldOfView = angle;
                _rewritten = Mathf.Abs(camera.fieldOfView - angle) > 1e-2f;
            }

            ApplyOverlays(camera, scale);
        }

        /// <summary>
        /// 处理「按相机固定尺寸画的叠加层」：只有隐藏一条路径（见类注释），另外按「同步遮罩半径」处理 VisionMask。
        /// 只在开模块/切相机/子物体数量变化/层重建时枚举（不是每帧全场景扫描，M24/M30）。
        /// </summary>
        private void ApplyOverlays(Camera camera, float scale)
        {
            // M24：只有枚举成功才置 _overlaysResolved；相机子物体数量变化（世界期才创建 fogSprite 等）也重枚举，
            // 不再「主菜单阶段启用一次枚举后，世界期的子物体永远捕获不到」。
            if (!_overlaysResolved || camera.transform.childCount != _overlaysChildCount) ResolveOverlays(camera);

            HideOverlays();
            ApplyMask(scale);
        }

        /// <summary>隐藏：只写 enabled（可无损还原）。</summary>
        private void HideOverlays()
        {
            for (int i = 0; i < _overlays.Count; i++)
            {
                Renderer renderer = _overlays[i];
                if (renderer == null) continue;
                if (!renderer.enabled) continue;
                renderer.enabled = false;
            }
        }

        private void ResolveOverlays(Camera camera)
        {
            // M24：重枚举前先记住旧捕获的原始 enabled —— 已被本模块隐藏（enabled=false）的 renderer 不能被当成
            // 「原本就关着」再采一遍，否则关模块后它永远不会恢复。
            Dictionary<Renderer, bool> previous = new Dictionary<Renderer, bool>();
            for (int i = 0; i < _overlays.Count; i++)
            {
                Renderer old = _overlays[i];
                if (old != null) previous[old] = _overlayEnabled[i];
            }

            RestoreMask();          // 层重建后 VisionMask 可能换实例：先无损还原旧值，再重解析
            _overlays.Clear();
            _overlayEnabled.Clear();
            _overlaysResolved = false;

            try
            {
                // 相机子物体 = 屏幕空间叠加层；它们的尺寸是 prefab 里按默认相机尺寸写死的（见类注释的取证）。
                Renderer[] renderers = camera.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length && _overlays.Count < OverlayLimit; i++)
                {
                    Renderer renderer = renderers[i];
                    if (renderer == null) continue;
                    Transform t = renderer.transform;
                    if (t == null || t == camera.transform) continue;
                    _overlays.Add(renderer);
                    bool was;
                    _overlayEnabled.Add(previous.TryGetValue(renderer, out was) ? was : renderer.enabled);
                }
                _overlaysChildCount = camera.transform.childCount;
                _overlaysResolved = true;     // 枚举成功之后才置真（旧实现在 try 之前）
            }
            catch (Exception e)
            {
                RenderLog.Once("Fov.ResolveOverlays", e);
                return;   // 失败保持未解析，下一趟重试
            }

            if (_maskScale.Value) ResolveMask();

            LivePlugin.Log?.LogInfo(string.Format(
                "[Render] Fov: {0} camera overlay renderer(s) captured (hidden), VisionMask {1}",
                _overlays.Count, _mask != null ? "found" : "not found"));
        }

        /// <summary>
        /// VisionMask 是游戏自己的组件，csproj 不保证它的可见性 ⇒ 反射取（M23：与 Eye 共用 RenderTypes.VisionMask：
        /// GetType → AccessTools.TypeByName → 组件名兜底；失败记日志而不是静默 return）。
        /// </summary>
        private void ResolveMask()
        {
            // 旧实现只判 _maskFar != null：组件被销毁（换图/层重建）后永远不会重取。
            if (_maskFar != null && _mask != null) return;
            try
            {
                PlayerCamera playerCamera = PlayerCamera.main;
                if (playerCamera == null || playerCamera.LOSHole == null) return;

                Component component = RenderTypes.FindVisionMask(playerCamera.LOSHole);
                if (component == null) return;

                if (_maskFar == null)
                {
                    Type maskType = component.GetType();
                    FieldInfo far = maskType.GetField("farDistance", BindingFlags.Instance | BindingFlags.Public);
                    if (far == null || far.FieldType != typeof(float))
                    {
                        if (!_maskResolveLogged)
                        {
                            _maskResolveLogged = true;
                            RenderLog.Once("Fov.ResolveMask.Field", new MissingFieldException(maskType.FullName, "farDistance"));
                        }
                        return;
                    }
                    _maskFar = far;
                }

                _mask = component;
                _maskFarBase = (float)_maskFar.GetValue(component);
            }
            catch (Exception e)
            {
                RenderLog.Once("Fov.ResolveMask", e);
            }
        }

        /// <summary>VisionMask 不隐藏（它决定「看不见的区域」），只把盲区扇形半径乘倍率，让遮罩仍盖住放大后的屏幕。</summary>
        private void ApplyMask(float scale)
        {
            if (!_maskScale.Value)
            {
                RestoreMask();
                return;
            }

            // M23/M24：解析失败/组件被销毁时按 2s 间隔重试（不每帧反射），不再一次失败整会话静默无效。
            if ((_maskFar == null || _mask == null) && Time.unscaledTime >= _nextMaskResolve)
            {
                _nextMaskResolve = Time.unscaledTime + 2f;
                ResolveMask();
            }
            if (_maskFar == null || _mask == null) return;

            try
            {
                float wanted = _maskFarBase * scale;
                if (_maskApplied && Mathf.Abs((float)_maskFar.GetValue(_mask) - wanted) < 1e-3f) return;
                _maskFar.SetValue(_mask, wanted);
                _maskApplied = true;
            }
            catch (Exception e)
            {
                RenderLog.Once("Fov.ApplyMask", e);
            }
        }

        private void RestoreMask()
        {
            if (_maskFar != null && _mask != null && _maskApplied)
            {
                try { _maskFar.SetValue(_mask, _maskFarBase); }
                catch (Exception e) { RenderLog.Once("Fov.RestoreMask", e); }
            }

            _mask = null;
            _maskFar = null;
            _maskFarBase = 0f;
            _maskApplied = false;
        }

        /// <summary>M30：层重建统一失效入口（RenderRegenerateWorldPatch 调用）：下一趟 Apply 重枚举叠加层与 VisionMask。</summary>
        internal static void InvalidateOverlays()
        {
            Fov instance = Instance;
            if (instance == null) return;
            instance._overlaysResolved = false;
            instance._overlaysChildCount = -1;
        }

        /// <summary>逐个写回捕获时的 enabled（无损还原，本模块从不改 localScale），再还原 VisionMask，最后清空捕获。</summary>
        private void RestoreOverlays()
        {
            for (int i = 0; i < _overlays.Count; i++)
            {
                Renderer renderer = _overlays[i];
                if (renderer == null) continue;
                try
                {
                    if (renderer.enabled != _overlayEnabled[i]) renderer.enabled = _overlayEnabled[i];
                }
                catch (Exception e)
                {
                    RenderLog.Once("Fov.RestoreOverlays", e);
                }
            }

            RestoreMask();

            _overlays.Clear();
            _overlayEnabled.Clear();
            _overlaysResolved = false;
        }

        /// <summary>
        /// 主相机上的 PixelPerfectCamera 会在自己 LateUpdate 里重写 orthographicSize，
        /// 使本模块的写入变成无效；这里按类型名反射禁用（程序集有 Unity.2D.PixelPerfect.dll，但不能硬引用，避免多版本冲突）。
        /// </summary>
        private void NeutralisePixelPerfect(Camera camera)
        {
            try
            {
                Component[] components = camera.GetComponents<Component>();
                for (int i = 0; i < components.Length; i++)
                {
                    Component component = components[i];
                    if (component == null) continue;
                    if (component.GetType().Name != "PixelPerfectCamera") continue;

                    Behaviour behaviour = component as Behaviour;
                    if (behaviour == null) continue;

                    _pixelPerfectWasEnabled = behaviour.enabled;
                    _pixelPerfect = behaviour;
                    behaviour.enabled = false;
                    LivePlugin.Log?.LogInfo("[Render] Fov: PixelPerfectCamera on the main camera disabled (it rewrites orthographicSize every frame)");
                    break;
                }
            }
            catch (Exception e)
            {
                RenderLog.Once("Fov.PixelPerfect", e);
            }
        }

        private void Restore()
        {
            RestoreOverlays();

            Camera camera = _camera;
            _camera = null;
            if (camera == null || !_captured) return;

            try
            {
                camera.orthographicSize = _baseSize;
                camera.fieldOfView = _baseFov;
            }
            catch (Exception e)
            {
                RenderLog.Once("Fov.Restore", e);
            }

            try
            {
                if (_pixelPerfect != null && _pixelPerfectWasEnabled) _pixelPerfect.enabled = true;
            }
            catch (Exception e)
            {
                RenderLog.Once("Fov.RestorePixelPerfect", e);
            }

            _pixelPerfect = null;
            _appliedScale = 1f;
            _rewritten = false;
            _captured = false;
        }

        public override void OnGui()
        {
            // M25：纯绘制入口，只在 Repaint 趟跑（字符串拼装与 Measure 不再每趟重复）。
            Event current = Event.current;
            if (current != null && current.type != EventType.Repaint) return;
            if (!_readout.Value) return;

            Camera camera = Camera.main;
            if (camera == null) return;

            string text;
            if (camera.orthographic)
            {
                float baseSize = _captured ? _baseSize : camera.orthographicSize;
                float actual = baseSize > 1e-4f ? camera.orthographicSize / baseSize : 1f;
                text = string.Format("FOV {0:0} deg = {1:0.00}x  (size {2:0.00} / base {3:0.00})",
                    _fov.Value, actual, camera.orthographicSize, baseSize);
            }
            else
            {
                text = string.Format("FOV {0:0} deg = {1:0.00}x  (vertical FOV {2:0.0})",
                    _fov.Value, _appliedScale, camera.fieldOfView);
            }

            if (_rewritten) text += L.K("fov_rewritten");

            try
            {
                int fontSize = Mathf.Max(8, Mathf.RoundToInt(11f * Theme.Scale));
                GUIStyle style = GuiStyles.Get(TextAnchor.MiddleLeft, fontSize);
                Vector2 size = GD.Measure(text, style);
                float pad = 4f * Theme.Scale;
                float boxW = size.x + pad * 2f;
                float boxH = size.y + pad;
                // 左上角被游戏自己的手持物槽位和「战斗」窗口占着，读数移到底部居中（底部中央平时是空的）。
                Rect box = new Rect(Mathf.Round((Screen.width - boxW) * 0.5f), Screen.height - boxH - Theme.RowHeight * 2.4f, boxW, boxH);
                GD.Fill(box, Theme.WithAlpha(Theme.Background, 0.65f));
                GD.Text(box, text, style, _rewritten ? Theme.Accent : Theme.TextDim);
            }
            catch (Exception e)
            {
                RenderLog.Once("Fov.Gui", e);
            }
        }
    }

    /// <summary>在 PlayerCamera.LateUpdate 之后（游戏相机逻辑写完之后、渲染之前）强制施加视野。</summary>
    [HarmonyLib.HarmonyPatch(typeof(PlayerCamera), "LateUpdate")]
    internal static class FovLatePatch
    {
        [HarmonyLib.HarmonyPostfix]
        private static void Postfix()
        {
            if (!Fov.Active) return;
            Fov.ApplyLate();
        }
    }
}
