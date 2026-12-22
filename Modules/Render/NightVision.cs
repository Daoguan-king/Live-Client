using System;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 夜视 / 全亮。AsmScan 已核实的三个真实入口：
    ///   1) PlayerCamera::HandleScreenShaders（由 PlayerCamera::LateUpdate 每帧调用）里
    ///      IL_05d7  mainScreenPass.SetFloat("_Brightness", ldsfld PlayerCamera::brightness)；
    ///      IL_0614  mainScreenPass.SetFloat("_NightVisAmount", body.charType == 1 ? 0.2 : 0)。
    ///      ⇒ 后置补丁在游戏写完这一帧后重新写入：_Brightness 乘倍率，_NightVisAmount 取下限。
    ///      游戏下一帧会再次写入自己的值，所以关闭后自动还原。
    ///   2) WorldGeneration::UpdateAmbientLight（由 WorldGeneration::Update 每帧调用）里
    ///      WorldGeneration.ambientLight.intensity = 0 / 0.12 / 0.4（全亮或双目失明时 0.7）。
    ///      ambientLight 的类型是 UnityEngine.Rendering.Universal.Light2D（csproj 未引用 URP）⇒ 反射。
    ///   不使用全屏叠加色，因此与其它叠加功能天然共存。
    /// </summary>
    public sealed class NightVision : ModuleBase
    {
        internal static bool Active;
        internal static float BrightnessValue = 1f;
        internal static float GammaValue;
        internal static float AmbientValue;

        private readonly SliderSetting _brightness;
        private readonly SliderSetting _gamma;
        private readonly SliderSetting _ambient;

        private static FieldInfo _ambientField;
        private static PropertyInfo _intensityProp;
        private static bool _resolved;
        private static int _resolveAttempts;
        private static float _nextResolveAt;
        private const int MaxResolveAttempts = 5;
        private const float ResolveRetryDelay = 5f;
        private static bool _hasOriginalAmbient;
        private static float _originalAmbient;
        // 真正写入过的 Light2D 实例。ambientLight 是 INSTANCE 字段（AsmScan: F WorldGeneration::ambientLight : Light2D public），
        // 旧代码在还原时用 GetValue(null) 反射 → System.Reflection.TargetException: Non-static field requires a target。
        private static object _ambientObject;

        public NightVision()
        {
            _brightness = Add(new SliderSetting("brightness", L.K("nightvision_brightness"), 1.6, 1.0, 6.0, 1, "x"));
            _gamma = Add(new SliderSetting("gamma", L.K("nightvision_night_vision"), 0.55, 0.0, 1.0, 2));
            _ambient = Add(new SliderSetting("ambient", L.K("nightvision_ambient_light"), 0.7, 0.0, 1.0, 2));
        }

        public override string Name => "NightVision";

        public override string DisplayName => L.K("nightvision");

        public override string Description => L.K("tooltip_nightvision");

        public override ModuleCategory Category => ModuleCategory.Render;

        public override void OnEnable()
        {
            Push();
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            BrightnessValue = 1f;
            GammaValue = 0f;
            AmbientValue = 0f;
            RestoreAmbient();
        }

        public override void OnUpdate() => Push();

        private void Push()
        {
            BrightnessValue = _brightness.ValueF;
            GammaValue = _gamma.ValueF;
            AmbientValue = _ambient.ValueF;
        }

        private static void Resolve()
        {
            if (_resolved) return;
            if (_resolveAttempts > 0 && Time.unscaledTime < _nextResolveAt) return;

            _ambientField = typeof(WorldGeneration).GetField(
                "ambientLight",
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            _intensityProp = _ambientField != null
                ? _ambientField.FieldType.GetProperty("intensity", BindingFlags.Instance | BindingFlags.Public)
                : null;

            // H10：成功路径末尾才置 _resolved。旧实现在反射之前就置真，一次失败 ⇒ 整个会话静默无效。
            if (_ambientField != null && _intensityProp != null)
            {
                _resolved = true;
                _resolveAttempts = 0;
                return;
            }

            _resolveAttempts++;
            _nextResolveAt = Time.unscaledTime + ResolveRetryDelay;
            if (_resolveAttempts == 1 || _resolveAttempts == MaxResolveAttempts)
            {
                RenderLog.Once("NightVision.Resolve." + _resolveAttempts,
                    new MissingMemberException("WorldGeneration.ambientLight / intensity not found (attempt " + _resolveAttempts + ")"));
            }
            if (_resolveAttempts >= MaxResolveAttempts) _resolved = true;   // 重试用尽，放弃（不再每 5s 反射一次）
        }

        private static object GetAmbientLight(WorldGeneration instance)
        {
            Resolve();
            if (_ambientField == null) return null;
            if (_ambientField.IsStatic) return _ambientField.GetValue(null);
            WorldGeneration target = instance != null ? instance : WorldGeneration.world;
            if (target == null) return null;
            return _ambientField.GetValue(target);
        }

        internal static void RestoreAmbient()
        {
            if (!_hasOriginalAmbient) return;
            _hasOriginalAmbient = false;

            object cached = _ambientObject;
            _ambientObject = null;

            try
            {
                // 缓存的是场景里的 Light2D：换图后它可能已被销毁，Unity 的 == 重载能识别，
                // 此时退回 WorldGeneration.world 重新取一次，而不是把已销毁对象塞进反射。
                if (cached is UnityEngine.Object cachedObject && cachedObject == null) cached = null;

                object light = cached ?? GetAmbientLight(null);
                if (light == null || _intensityProp == null) return;
                _intensityProp.SetValue(light, _originalAmbient);
            }
            catch (Exception e)
            {
                RenderLog.Once("NightVision.RestoreAmbient", e);
            }
        }

        internal static void ApplyAmbient(WorldGeneration instance)
        {
            if (AmbientValue <= 0f) return;
            Resolve();
            if (_ambientField == null || _intensityProp == null) return;

            object light = GetAmbientLight(instance);
            if (light == null) return;
            _ambientObject = light;

            float current = (float)_intensityProp.GetValue(light);
            if (!_hasOriginalAmbient)
            {
                _originalAmbient = current;
                _hasOriginalAmbient = true;
            }

            float target = Mathf.Max(current, AmbientValue);
            if (target > current) _intensityProp.SetValue(light, target);
        }

        internal static void ApplyScreen(PlayerCamera camera)
        {
            if (camera == null) return;

            Material main = camera.mainScreenPass;
            if (main == null) return;

            if (!Mathf.Approximately(BrightnessValue, 1f))
                main.SetFloat("_Brightness", main.GetFloat("_Brightness") * BrightnessValue);

            if (GammaValue > 0f)
            {
                float nightVision = main.GetFloat("_NightVisAmount");
                if (nightVision < GammaValue) main.SetFloat("_NightVisAmount", GammaValue);
            }
        }
    }

    /// <summary>
    /// M27 仲裁：_Brightness / _NightVisAmount 同时被 AntiEffects 与本模块写。
    /// 约定：NightVision 开着时由它独占这两个参数（AntiEffects 跳过），且本 Postfix 用 Priority.Last
    /// 保证排在 AntiEffects 之后执行 —— 结果不再取决于补丁注册顺序。
    /// </summary>
    [HarmonyPatch(typeof(PlayerCamera), "HandleScreenShaders")]
    internal static class NightVisionScreenPatch
    {
        [HarmonyPriority(Priority.Last)]
        [HarmonyPostfix]
        private static void Postfix(PlayerCamera __instance)
        {
            if (!NightVision.Active) return;
            try
            {
                NightVision.ApplyScreen(__instance);
            }
            catch (Exception e)
            {
                RenderLog.Once("NightVision.Screen", e);
            }
        }
    }

    [HarmonyPatch(typeof(WorldGeneration), "UpdateAmbientLight")]
    internal static class NightVisionAmbientPatch
    {
        [HarmonyPostfix]
        private static void Postfix(WorldGeneration __instance)
        {
            if (!NightVision.Active) return;
            try
            {
                NightVision.ApplyAmbient(__instance);
            }
            catch (Exception e)
            {
                RenderLog.Once("NightVision.Ambient", e);
            }
        }
    }
}
