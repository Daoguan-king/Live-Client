using System;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 反屏幕特效。每一项都对应 PlayerCamera::HandleScreenShaders 里真实存在的材质参数
    /// （AsmScan 读出的 IL 中 ldstr + Material::SetFloat 序列，见各分组注释）：
    ///   mainScreenPass（14 个 float：_Pain/_LowOxyAmt/_BloodAmount/_Stamina/_Consciousness/_FrostAmount/
    ///   _OverheatAmount/_BadFocusAmount/_InsanityFX/_BrightMult/_Dirtyness/_SaturationMult/_Brightness/
    ///   _PosterizeSteps/_NightVisAmount）、blurPass（5）、damagePass（_EyeDamage/_BrainDamage/_Bloodloss/
    ///   _DirectionMult/_RadAmount）、bonusPass（3）、
    ///   consciousnessVignette / consciousnessFade / blindingImage（Image，csproj 未引用 UnityEngine.UI ⇒ 反射），
    ///   GlobalDark（public 类型，直接调用 SetDarkAmount(0)），
    ///   URP 后处理卷（PlayerCamera.volume : UnityEngine.Rendering.Volume；AsmScan: WorldGeneration::UpdateBiomePostProcess
    ///   只调用 Volume::get_profile/set_profile —— 具体特效在 profile 资源里，程序集看不到，所以只给一个总的"关掉后处理卷"开关；
    ///   csproj 未引用 URP ⇒ 反射取字段后按 UnityEngine.Behaviour.enabled 关掉）。
    /// 材质参数每帧被游戏重写，所以补丁是"每帧清零"式：关闭开关后游戏值立刻回来。
    ///
    /// 关于"血迹"（已核实的 IL）：_BloodAmount 在 PlayerCamera::HandleScreenShaders 里的唯一来源是
    ///   mainScreenPass.SetFloat("_BloodAmount", body.mindWipe.active ? 0f : body.bloodVolume * 0.01f)
    /// 即它是「血量归一化值」，不是血迹贴图：健康≈1.0，失血 / mindWipe 过场才写 0（那正是游戏自己的去饱和灰屏）。
    /// 旧实现把 _BloodAmount 清零，等价于每帧强制"失血灰视"⇒ 用户看到的"关血迹变黑白"。
    /// 现在：绝不写 _BloodAmount（保留游戏自身的血量着色），血迹叠层改由 damagePass 的 _Bloodloss 承担。
    /// </summary>
    public sealed class AntiEffects : ModuleBase
    {
        internal static AntiEffects Current;
        internal static bool Active;

        internal readonly BoolSetting Everything;
        internal readonly BoolSetting Pain;
        internal readonly BoolSetting Blood;
        internal readonly BoolSetting Oxygen;
        internal readonly BoolSetting Temperature;
        internal readonly BoolSetting Insanity;
        internal readonly BoolSetting Dirt;
        internal readonly BoolSetting Focus;
        internal readonly BoolSetting Blur;
        internal readonly BoolSetting Damage;
        internal readonly BoolSetting Bonus;
        internal readonly BoolSetting Vignette;
        internal readonly BoolSetting Blinding;
        internal readonly BoolSetting Darken;
        internal readonly BoolSetting PostFx;
        // 下面 8 项是第二轮补出来的遗漏参数（都是 mainScreenPass / damagePass 上真实存在的 SetFloat）
        internal readonly BoolSetting Stamina;
        internal readonly BoolSetting Fogginess;
        internal readonly BoolSetting Saturation;
        internal readonly BoolSetting Bright;
        internal readonly BoolSetting BrightMult;
        internal readonly BoolSetting Posterize;
        internal readonly BoolSetting NightVis;
        internal readonly BoolSetting Mirror;

        private static readonly string[] ImageNames = { "consciousnessVignette", "consciousnessFade", "blindingImage" };
        private FieldInfo[] _imageFields;
        private PropertyInfo[] _imageEnabled;
        private readonly bool[] _imageOriginal = new bool[3];
        private readonly bool[] _imageCaptured = new bool[3];

        public AntiEffects()
        {
            Everything = Add(new BoolSetting("everything", L.T("全部关闭", "Disable all"), false));
            Pain = Add(new BoolSetting("pain", L.T("疼痛红屏 _Pain", "Pain tint _Pain"), false));
            Blood = Add(new BoolSetting("blood", L.T("血迹 _Bloodloss", "Blood overlay _Bloodloss"), false));
            Oxygen = Add(new BoolSetting("oxygen", L.T("低氧 _LowOxyAmt", "Low oxygen _LowOxyAmt"), false));
            Temperature = Add(new BoolSetting("temperature", L.T("霜冻/过热 _FrostAmount", "Frost/overheat"), false));
            Insanity = Add(new BoolSetting("insanity", L.T("精神错乱 _InsanityFX", "Insanity"), false));
            Dirt = Add(new BoolSetting("dirt", L.T("脏污 _Dirtyness", "Dirt _Dirtyness"), false));
            Focus = Add(new BoolSetting("focus", L.T("失焦 _BadFocusAmount", "Bad focus"), false));
            Blur = Add(new BoolSetting("blur", L.T("模糊/饥渴/疾病 _BlurIntensity", "Blur/hunger/sickness"), false));
            Damage = Add(new BoolSetting("damage", L.T("伤害特效 _EyeDamage 等", "Damage FX"), false));
            Bonus = Add(new BoolSetting("bonus", L.T("增益光效/扭曲 _Intensity", "Bonus FX"), false));
            Vignette = Add(new BoolSetting("vignette", L.T("晕屏暗角 consciousnessVignette", "Unconscious vignette"), false));
            Blinding = Add(new BoolSetting("blinding", L.T("致盲白屏 blindingImage", "Blinding flash"), false));
            Darken = Add(new BoolSetting("dark", L.T("全局变暗 GlobalDark", "Global darkening"), false));
            PostFx = Add(new BoolSetting("postfx", L.T("URP 后处理卷 PlayerCamera.volume", "URP post volume"), false));
            Stamina = Add(new BoolSetting("stamina", L.T("体力暗角 _Stamina", "Stamina vignette _Stamina"), false));
            Fogginess = Add(new BoolSetting("fog", L.T("雾/昏迷暗度 _Consciousness", "Fog / consciousness dim _Consciousness"), false));
            Saturation = Add(new BoolSetting("saturation", L.T("饱和度 _SaturationMult（刺激剂）", "Saturation _SaturationMult"), false));
            Bright = Add(new BoolSetting("bright", L.T("亮度参数 _Brightness（会与夜视全亮互相覆盖）", "Brightness param _Brightness"), false));
            BrightMult = Add(new BoolSetting("brightmult", L.T("生成期黑屏 _BrightMult", "World-gen fade _BrightMult"), false));
            Posterize = Add(new BoolSetting("posterize", L.T("色阶分层 _PosterizeSteps", "Posterize _PosterizeSteps"), false));
            NightVis = Add(new BoolSetting("nightvis", L.T("夜视角色叠层 _NightVisAmount", "Night-vision layer _NightVisAmount"), false));
            Mirror = Add(new BoolSetting("mirror", L.T("屏幕左右镜像 _DirectionMult", "Screen mirroring _DirectionMult"), false));
        }

        public override string Name => "AntiEffects";

        public override string DisplayName => L.T("反屏幕特效", "Anti effects");

        public override string Description => L.T(
            "逐项关闭游戏真实存在的屏幕特效（屏幕材质参数 / 晕屏暗角 / 致盲 / 全局变暗）。程序集里不存在的特效不会列出。",
            "Turns off the screen effects the game actually has (material params, vignette, blinding flash, global darkening). No invented entries.");

        public override ModuleCategory Category => ModuleCategory.Render;

        public override void OnEnable()
        {
            Active = true;
            Current = this;
        }

        public override void OnDisable()
        {
            Active = false;
            RestoreImages();
            RestoreVolume();
            Current = null;
        }

        internal void Apply(PlayerCamera camera)
        {
            if (camera == null) return;
            bool all = Everything.Value;

            Material main = camera.mainScreenPass;
            if (main != null)
            {
                if (all || Pain.Value) main.SetFloat("_Pain", 0f);
                if (all || Oxygen.Value) main.SetFloat("_LowOxyAmt", 0f);
                if (all || Temperature.Value)
                {
                    main.SetFloat("_FrostAmount", 0f);
                    main.SetFloat("_OverheatAmount", 0f);
                }
                if (all || Insanity.Value) main.SetFloat("_InsanityFX", 0f);
                if (all || Dirt.Value) main.SetFloat("_Dirtyness", 0f);
                if (all || Focus.Value) main.SetFloat("_BadFocusAmount", 0f);
                // 第二轮补齐：这些参数同样在 HandleScreenShaders 里每帧被写，观感见各项标签。
                if (all || Stamina.Value) main.SetFloat("_Stamina", 1f);
                if (all || Fogginess.Value) main.SetFloat("_Consciousness", 1f);
                if (all || Saturation.Value) main.SetFloat("_SaturationMult", 1f);
                if (all || Bright.Value) main.SetFloat("_Brightness", 1f);
                if (all || BrightMult.Value) main.SetFloat("_BrightMult", 1f);
                // 非夜视角色游戏写 124（色阶分层数），夜视角色写 800；取 800 = 不分层。
                if (all || Posterize.Value) main.SetFloat("_PosterizeSteps", 800f);
                if (all || NightVis.Value) main.SetFloat("_NightVisAmount", 0f);
            }

            Material blur = camera.blurPass;
            if (blur != null)
            {
                if (all || Blur.Value)
                {
                    blur.SetFloat("_BlurIntensity", 0f);
                    blur.SetFloat("_HungerIntensity", 0f);
                    blur.SetFloat("_SicknessAmount", 0f);
                    blur.SetFloat("_DropletAmount", 0f);
                }
                if (all || Insanity.Value) blur.SetFloat("_Insanity", 0f);
            }

            Material damage = camera.damagePass;
            if (damage != null)
            {
                if (all || Damage.Value)
                {
                    damage.SetFloat("_EyeDamage", 0f);
                    damage.SetFloat("_BrainDamage", 0f);
                    damage.SetFloat("_RadAmount", 0f);
                }
                // 血迹/失血叠层是 damagePass 的 _Bloodloss；只有它能在不影响配色的前提下被清零。
                if (all || Blood.Value) damage.SetFloat("_Bloodloss", 0f);
                // _DirectionMult 是方向倍率（reversedControls / 中风时屏幕镜像），中性值 1，不是 0。
                if (all || Mirror.Value) damage.SetFloat("_DirectionMult", 1f);
            }

            Material bonus = camera.bonusPass;
            if (bonus != null && (all || Bonus.Value))
            {
                bonus.SetFloat("_Intensity", 0f);
                bonus.SetFloat("_Distort", 0f);
                bonus.SetFloat("_FlipScreen", 0f);
            }

            ApplyImages(camera, all);
            ApplyVolume(camera, all);
        }

        private static FieldInfo _volumeField;
        private static bool _volumeCaptured;
        private static bool _volumeOriginal;

        private void ApplyVolume(PlayerCamera camera, bool all)
        {
            if (_volumeField == null)
                _volumeField = typeof(PlayerCamera).GetField("volume", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (_volumeField == null) return;

            object volume = _volumeField.GetValue(camera);
            Behaviour behaviour = volume as Behaviour;
            if (behaviour == null) return;

            bool suppress = all || PostFx.Value;
            if (suppress)
            {
                if (!_volumeCaptured)
                {
                    _volumeOriginal = behaviour.enabled;
                    _volumeCaptured = true;
                }
                if (behaviour.enabled) behaviour.enabled = false;
                return;
            }

            if (!_volumeCaptured) return;
            _volumeCaptured = false;
            if (behaviour.enabled != _volumeOriginal) behaviour.enabled = _volumeOriginal;
        }

        private static void RestoreVolume()
        {
            if (!_volumeCaptured) return;
            _volumeCaptured = false;
            try
            {
                PlayerCamera camera = PlayerCamera.main;
                if (camera == null || _volumeField == null) return;
                Behaviour behaviour = _volumeField.GetValue(camera) as Behaviour;
                if (behaviour != null) behaviour.enabled = _volumeOriginal;
            }
            catch (Exception e)
            {
                RenderLog.Once("AntiEffects.RestoreVolume", e);
            }
        }

        private void ResolveImages()
        {
            if (_imageFields != null) return;
            _imageFields = new FieldInfo[3];
            _imageEnabled = new PropertyInfo[3];
            for (int i = 0; i < 3; i++)
            {
                _imageFields[i] = typeof(PlayerCamera).GetField(
                    ImageNames[i],
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (_imageFields[i] != null)
                    _imageEnabled[i] = _imageFields[i].FieldType.GetProperty("enabled", BindingFlags.Instance | BindingFlags.Public);
            }
        }

        private void ApplyImages(PlayerCamera camera, bool all)
        {
            ResolveImages();
            bool vignette = all || Vignette.Value;
            bool blinding = all || Blinding.Value;
            if (!vignette && !blinding) return;

            SetImage(camera, 0, vignette);
            SetImage(camera, 1, vignette);
            SetImage(camera, 2, blinding);
        }

        private void SetImage(PlayerCamera camera, int index, bool suppress)
        {
            FieldInfo field = _imageFields[index];
            PropertyInfo enabled = _imageEnabled[index];
            if (field == null || enabled == null) return;

            object image = field.GetValue(camera);
            if (image == null) return;

            if (suppress)
            {
                if (!_imageCaptured[index])
                {
                    _imageOriginal[index] = (bool)enabled.GetValue(image);
                    _imageCaptured[index] = true;
                }
                if ((bool)enabled.GetValue(image)) enabled.SetValue(image, false);
                return;
            }

            // 未压制时只还原一次就停手，避免每帧把游戏自己关掉的 Image 又打开。
            if (!_imageCaptured[index]) return;
            _imageCaptured[index] = false;
            if ((bool)enabled.GetValue(image) != _imageOriginal[index])
                enabled.SetValue(image, _imageOriginal[index]);
        }

        private static FieldInfo _darkeningField;
        private static FieldInfo _regenField;

        /// <summary>
        /// GlobalDark 状态机修复（取证见类顶部注释与报告）：
        ///   GlobalDark::Update 的 IL 只有两件事——darkProgress = MoveTowards(darkProgress, darkening ? 1 : 0, ...)，
        ///   然后 if (darkProgress >= 1f && !stayDark) darkening = false；而 GlobalDark::IsDarkening() 只返回 darkening 字段。
        ///   旧实现每帧 SetDarkAmount(0f) 把 darkProgress 按在 0 ⇒ darkening 永不复位 ⇒ 所有
        ///   WaitUntil(!IsDarkening()) 的协程死等（RegenerateWorld 的 doingRegen 卡死 = 跳层卡死；
        ///   ScrollableText::Update 不 Destroy ⇒ textExists 恒 true ⇒ Time.timeScale 卡在 0.16）。
        /// 现在：屏幕照样压成透明，但每帧补一次 darkening 收敛，让状态机复位。
        /// 世界重生成期间（generatingWorld / doingRegen）完全不写，交给游戏自己的时序。
        /// </summary>
        internal void SuppressDark(GlobalDark dark)
        {
            if (dark == null) return;

            WorldGeneration world = WorldGeneration.world;
            if (world != null && (world.generatingWorld || IsRegenerating(world))) return;

            dark.SetDarkAmount(0f);
            ConvergeDarkening(dark);
        }

        /// <summary>doingRegen 在 WorldGeneration 里是 private 字段（AsmScan members: "F private Boolean doingRegen"）⇒ 反射。</summary>
        private static bool IsRegenerating(WorldGeneration world)
        {
            if (_regenField == null)
                _regenField = typeof(WorldGeneration).GetField("doingRegen", BindingFlags.Instance | BindingFlags.NonPublic);
            if (_regenField == null) return false;

            object value = _regenField.GetValue(world);
            return value is bool && (bool)value;
        }

        /// <summary>
        /// darkening 是 GlobalDark 的 private 字段（AsmScan members: "F private Boolean darkening"），
        /// 唯一的写点只有 Darken()（置 true）与 Update 自己（darkProgress >= 1 时置 false）⇒ 反射写回。
        /// 关闭模块时不还原：写回 true 在 darkProgress = 0 时会把屏幕推到全黑，遇 stayDark
        /// （PauseHandler::TryQuit / MercEnding）就永远不解除；而 false 正是游戏 Update 本会写的值。
        /// </summary>
        private static void ConvergeDarkening(GlobalDark dark)
        {
            if (!dark.IsDarkening()) return;

            if (_darkeningField == null)
                _darkeningField = typeof(GlobalDark).GetField("darkening", BindingFlags.Instance | BindingFlags.NonPublic);
            if (_darkeningField == null) return;

            _darkeningField.SetValue(dark, false);
        }

        private void RestoreImages()
        {
            PlayerCamera camera = PlayerCamera.main;
            if (camera == null || _imageFields == null) return;
            for (int i = 0; i < 3; i++)
            {
                if (!_imageCaptured[i]) continue;
                try
                {
                    object image = _imageFields[i].GetValue(camera);
                    PropertyInfo enabled = _imageEnabled[i];
                    if (image != null && enabled != null) enabled.SetValue(image, _imageOriginal[i]);
                }
                catch (Exception e)
                {
                    RenderLog.Once("AntiEffects.RestoreImages", e);
                }
            }
            Array.Clear(_imageCaptured, 0, _imageCaptured.Length);
        }
    }

    [HarmonyPatch(typeof(PlayerCamera), "HandleScreenShaders")]
    internal static class AntiEffectsScreenPatch
    {
        [HarmonyPostfix]
        private static void Postfix(PlayerCamera __instance)
        {
            if (!AntiEffects.Active) return;
            AntiEffects module = AntiEffects.Current;
            if (module == null) return;
            try
            {
                module.Apply(__instance);
            }
            catch (Exception e)
            {
                RenderLog.Once("AntiEffects.Screen", e);
            }
        }
    }

    [HarmonyPatch(typeof(GlobalDark), "Update")]
    internal static class AntiEffectsDarkPatch
    {
        [HarmonyPostfix]
        private static void Postfix(GlobalDark __instance)
        {
            if (!AntiEffects.Active) return;
            AntiEffects module = AntiEffects.Current;
            if (module == null) return;
            if (!module.Everything.Value && !module.Darken.Value) return;
            try
            {
                module.SuppressDark(__instance);
            }
            catch (Exception e)
            {
                RenderLog.Once("AntiEffects.Dark", e);
            }
        }
    }
}
