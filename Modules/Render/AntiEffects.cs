using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using Live.Modules.World;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 反屏幕特效。每一项都对应 PlayerCamera::HandleScreenShaders 里真实存在的材质参数
    /// （AsmScan 读出的 IL 中 ldstr + Material::SetFloat 序列，见各分组注释）：
    ///   mainScreenPass（15 个 float：_Pain/_LowOxyAmt/_BloodAmount/_Stamina/_Consciousness/_FrostAmount/
    ///   _OverheatAmount/_BadFocusAmount/_InsanityFX/_BrightMult/_Dirtyness/_SaturationMult/_Brightness/
    ///   _PosterizeSteps/_NightVisAmount）、blurPass（5）、damagePass（5：_EyeDamage/_BrainDamage/_Bloodloss/
    ///   _DirectionMult/_RadAmount）、bonusPass（3）、
    ///   consciousnessVignette / consciousnessFade / blindingImage（Image，csproj 未引用 UnityEngine.UI ⇒ 反射）、
    ///   brainFlash（RawImage，第三轮并入 BrainFlash；另有 MindwipeVignette / Mindwipe 见下），
    ///   GlobalDark（public 类型，直接调用 SetDarkAmount(0)），
    ///   URP 后处理卷（PlayerCamera.volume : UnityEngine.Rendering.Volume；AsmScan: WorldGeneration::UpdateBiomePostProcess
    ///   只调用 Volume::get_profile/set_profile —— 具体特效在 profile 资源里，程序集看不到，所以只给一个总的"关掉后处理卷"开关；
    ///   csproj 未引用 URP ⇒ 反射取字段后按 UnityEngine.Behaviour.enabled 关掉）。
    /// 材质参数每帧被游戏重写，所以补丁是"每帧清零"式：关闭开关后游戏值立刻回来。
    ///
    /// 关于"血迹"（已核实的 IL，当前程序集 PlayerCamera::HandleScreenShaders IL_03ea-042b）：
    ///   mainScreenPass.SetFloat("_BloodAmount", (body.mindWipe != null && body.mindWipe.active) ? 0f : body.bloodVolume * 0.01f)
    /// 即它是「血量归一化值」，不是血迹贴图：健康≈1.0。旧实现把它清零，等价于每帧强制"失血灰视"⇒ 用户看到的"关血迹变黑白"。
    /// 所以【未抹除时绝不写 _BloodAmount】；血迹叠层由 damagePass 的 _Bloodloss 承担。
    ///
    /// 第三轮（mindwipe 漏网修）：精神抹除（MindwipeScript.active）时游戏自己把 _BloodAmount 写成 0
    ///   ⇒ 整屏去饱和（用户报的"黑白屏幕"）；同一段 IL_0436-048f 还把 _Stamina 再减 0.7（active 常驻 ⇒ 永久）。
    ///   修法：只在 body.mindWipe != null && mindWipe.active 且 Mindwipe/Everything 开着时，把 _BloodAmount 还原成
    ///   "非抹除分支"同式 Mathf.Clamp01(bloodVolume * 0.01f)；_Stamina 若 Stamina 项没写 1f 则补回公式值。
    ///   另：MindwipeScript.Start / WipeRoutine 末尾在 mainCanvas 下 Instantiate 一张常驻黑色暗角
    ///   Resources("Special/MindwipeVignette")（UnityEngine.UI.Image，sprite "hollowvignette"，锚点 0..1 全屏；
    ///   UnityPy 解 resources.assets 核对：中心 alpha 0、四角 alpha 255）。它不走屏幕材质，材质表盖不到 →
    ///   按名字找到 clone 后 SetActive(false)，关设置/关模块原样放回（不 Destroy）。
    /// 第三轮全量对照（AsmScan il PlayerCamera::HandleScreenShaders：28 处 Material::SetFloat + 3 处 SetVector）：
    ///   mainScreenPass 15 个 float（_Pain/_LowOxyAmt/_BloodAmount/_Stamina/_Consciousness/_FrostAmount/_OverheatAmount/
    ///   _BadFocusAmount/_InsanityFX/_BrightMult/_Dirtyness/_SaturationMult/_Brightness/_PosterizeSteps/_NightVisAmount）
    ///   + blurPass 5 + damagePass 5 + bonusPass 3 = 28，全部有归属（_BloodAmount 归 Mindwipe，且仅 active 时写）。
    ///   3 个 SetVector 是世界坐标（main._PlayerPos / damage._Pos / WorldGeneration.fogMat._PlayerPos），不是特效，不碰。
    ///   HandleScreenShaders 之外只有 PlayerCamera::SetDroplets 写 blurPass 的 _DropletColor/_DropletNoise：
    ///   它们只喂 _DropletAmount（Blur 项已每帧写 0）⇒ 无可视化；shader 67 里没人写的 _WaterAmount 恒为材质默认 0。
    /// 第三轮另补全屏覆盖物：PlayerCamera.brainFlash（RawImage，FlashBrain/FlashBrief 协程的整屏快照闪屏，
    ///   Body::HandlePeriodicChecks / Crystal*::Touched 通过 StartCoroutine("FlashBrain"/"FlashBrief") 触发）
    ///   → 归 BrainFlash 设置关 enabled（协程只改 color.a/enabled，不依赖 enabled 推进，关掉不会卡协程）。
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
        // 第三轮：精神抹除（MindwipeScript.active 时的 _BloodAmount=0 黑白 + 常驻 MindwipeVignette 暗角 + _Stamina -0.7）
        internal readonly BoolSetting Mindwipe;
        // 第三轮：brainFlash（FlashBrain / FlashBrief 协程的整屏快照闪屏 RawImage）
        internal readonly BoolSetting BrainFlash;

        private const int ImageCount = 4;
        // brainFlash 在 ImageNames 里的下标：它的 enabled 由游戏协程自己开关（见 SetImage / RestoreImages 的例外说明）。
        private const int BrainFlashImageIndex = 3;
        private static readonly string[] ImageNames = { "consciousnessVignette", "consciousnessFade", "blindingImage", "brainFlash" };
        private FieldInfo[] _imageFields;
        private PropertyInfo[] _imageEnabled;
        private readonly bool[] _imageOriginal = new bool[ImageCount];
        private readonly bool[] _imageCaptured = new bool[ImageCount];

        public AntiEffects()
        {
            Everything = Add(new BoolSetting("everything", L.K("antieffects_disable_all"), false));
            Pain = Add(new BoolSetting("pain", L.K("antieffects_pain_tint_pain"), false));
            Blood = Add(new BoolSetting("blood", L.K("antieffects_blood_overlay_bloodloss"), false));
            Oxygen = Add(new BoolSetting("oxygen", L.K("antieffects_low_oxygen_lowoxyamt"), false));
            Temperature = Add(new BoolSetting("temperature", L.K("antieffects_frost_overheat"), false));
            Insanity = Add(new BoolSetting("insanity", L.K("antieffects_insanity"), false));
            Dirt = Add(new BoolSetting("dirt", L.K("antieffects_dirt_dirtyness"), false));
            Focus = Add(new BoolSetting("focus", L.K("antieffects_bad_focus"), false));
            Blur = Add(new BoolSetting("blur", L.K("antieffects_blur_hunger_sickness"), false));
            Damage = Add(new BoolSetting("damage", L.K("antieffects_damage_fx"), false));
            Bonus = Add(new BoolSetting("bonus", L.K("antieffects_bonus_fx"), false));
            Vignette = Add(new BoolSetting("vignette", L.K("antieffects_unconscious_vignette"), false));
            Blinding = Add(new BoolSetting("blinding", L.K("antieffects_blinding_flash"), false));
            Darken = Add(new BoolSetting("dark", L.K("antieffects_global_darkening"), false));
            PostFx = Add(new BoolSetting("postfx", L.K("antieffects_urp_post_volume"), false));
            Stamina = Add(new BoolSetting("stamina", L.K("antieffects_stamina_vignette_stamina"), false));
            Fogginess = Add(new BoolSetting("fog", L.K("antieffects_fog_consciousness_dim_consciousness"), false));
            Saturation = Add(new BoolSetting("saturation", L.K("antieffects_saturation_saturationmult"), false));
            Bright = Add(new BoolSetting("bright", L.K("antieffects_brightness_param_brightness"), false));
            BrightMult = Add(new BoolSetting("brightmult", L.K("antieffects_world_gen_fade_brightmult"), false));
            Posterize = Add(new BoolSetting("posterize", L.K("antieffects_posterize_posterizesteps"), false));
            NightVis = Add(new BoolSetting("nightvis", L.K("antieffects_night_vision_layer_nightvisamount"), false));
            Mirror = Add(new BoolSetting("mirror", L.K("antieffects_screen_mirroring_directionmult"), false));
            // 第三轮：精神抹除（黑白/暗角）与整屏快照闪屏，各自独立开关；everything 一并覆盖。
            Mindwipe = Add(new BoolSetting("mindwipe", L.K("antieffects_mindwipe_grayscale_vignette"), false));
            BrainFlash = Add(new BoolSetting("brainflash", L.K("antieffects_brain_flash"), false));
        }

        public override string Name => "AntiEffects";

        public override string DisplayName => L.K("antieffects");

        public override string Description => L.K("tooltip_antieffects");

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
            RestoreMindwipeVignette();
            Current = null;
        }

        internal void Apply(PlayerCamera camera)
        {
            if (camera == null) return;
            bool all = Everything.Value;
            // 第三轮：精神抹除态。body.mindWipe 是 Unity 对象，!= null 走 Unity 的重载（已销毁也算 null）。
            Body body = camera.body;
            bool mindwipeActive = body != null && body.mindWipe != null && body.mindWipe.active;
            bool mindwipeSuppress = all || Mindwipe.Value;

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
                // M27：与 NightVision 仲裁 —— 夜视开着时 _Brightness/_NightVisAmount 归 NightVision 写
                // （它的 Postfix 标了 Priority.Last），这里不抢，否则谁生效取决于补丁注册顺序。
                bool nightVisionActive = NightVision.Active;
                if (!nightVisionActive && (all || Bright.Value)) main.SetFloat("_Brightness", 1f);
                if (all || BrightMult.Value) main.SetFloat("_BrightMult", 1f);
                // 非夜视角色游戏写 124（色阶分层数），夜视角色写 800；取 800 = 不分层。
                if (all || Posterize.Value) main.SetFloat("_PosterizeSteps", 800f);
                if (!nightVisionActive && (all || NightVis.Value)) main.SetFloat("_NightVisAmount", 0f);
                // 第三轮：只在游戏因 mindwipe 把 _BloodAmount 写成 0 时，把它还原成"非抹除分支"同式（IL_0424-042b）。
                // 未抹除时这里一个字节都不写：_BloodAmount 平时是血量归一值，无条件清零就是旧版"失血灰视"bug。
                if (mindwipeSuppress && mindwipeActive)
                {
                    main.SetFloat("_BloodAmount", Mathf.Clamp01(body.bloodVolume * 0.01f));
                    // _Stamina：游戏的非抹除公式为 Clamp01(stamina*0.01 + 0.3) - thirstSmooth（IL_043b-048f）。
                    // Stamina 项开着时上面已写 1f（更强），只有它没开时才由本项补回被抹除扣掉的 0.7。
                    if (!(all || Stamina.Value))
                        main.SetFloat("_Stamina", Mathf.Clamp01(body.stamina * 0.01f + 0.3f) - camera.thirstSmooth);
                }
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
            ApplyMindwipeVignette(camera, mindwipeSuppress, mindwipeActive);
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
            _imageFields = new FieldInfo[ImageCount];
            _imageEnabled = new PropertyInfo[ImageCount];
            for (int i = 0; i < ImageCount; i++)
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
            bool brainFlash = all || BrainFlash.Value;
            // 第三轮修还原漏洞：旧实现在两项都关时直接 return，"先开后关"根本走不到 SetImage(false) 的还原分支，
            // 被按掉的 Image 会一直保持 disabled 直到整个模块 OnDisable。现在只要有任何捕获过的项就照常走一遍。
            if (!vignette && !blinding && !brainFlash && !AnyImageCaptured()) return;

            SetImage(camera, 0, vignette);
            SetImage(camera, 1, vignette);
            SetImage(camera, 2, blinding);
            // 第三轮：brainFlash（UnityEngine.UI.RawImage）。单独一项，不跟致盲白屏 blindingImage 绑死。
            SetImage(camera, BrainFlashImageIndex, brainFlash);
        }

        private bool AnyImageCaptured()
        {
            for (int i = 0; i < _imageCaptured.Length; i++)
                if (_imageCaptured[i]) return true;
            return false;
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
            // brainFlash 例外：不替它打开 enabled。FlashBrain/FlashBrief 协程每次开头自己 enabled=true、结尾自己
            // enabled=false；若在闪屏中途/结束后被我们还原成 true，会留下一张 alpha=0 的全屏 RawImage，
            // 而 GraphicRaycaster 只按 raycastTarget / canvasRenderer.cull 过滤（alpha=0 不保证被剔除）⇒
            // 可能把整屏 UI 点击挡住。所以释放时只停手，交回游戏协程自己管理。
            if (index == BrainFlashImageIndex) return;
            if ((bool)enabled.GetValue(image) != _imageOriginal[index])
                enabled.SetValue(image, _imageOriginal[index]);
        }

        private static FieldInfo _darkeningField;
        // doingRegen 的反射只在 WorldGenState 里出现一次；这里不再自持一份（读不到时会被当成"没在生成"）。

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
            // 三态判据：Busy/Unknown 都不写，只有确认 Idle 才压暗并收敛 darkening。
            if (world != null && WorldGenState.Phase(world) != WorldGenPhase.Idle) return;

            // H7：fail-open —— darkening 字段解析不到时绝不先 SetDarkAmount(0)。
            // 否则 darkProgress 被按在 0 ⇒ darkening 永不复位 ⇒ WaitUntil(!IsDarkening()) 协程死等；
            // 哪怕我们只压暗、不收敛，也等于把游戏状态机锁死，所以解析失败就完全不碰游戏。
            if (!TryResolveDarkening()) return;

            dark.SetDarkAmount(0f);
            ConvergeDarkening(dark);
        }

        /// <summary>
        /// darkening 是 GlobalDark 的 private 字段（AsmScan members: "F private Boolean darkening"），
        /// 唯一的写点只有 Darken()（置 true）与 Update 自己（darkProgress >= 1 时置 false）⇒ 反射写回。
        /// 关闭模块时不还原：写回 true 在 darkProgress = 0 时会把屏幕推到全黑，遇 stayDark
        /// （PauseHandler::TryQuit / MercEnding）就永远不解除；而 false 正是游戏 Update 本会写的值。
        /// </summary>
        private static bool _darkeningFailed;
        private static float _darkeningRetryAt;

        /// <summary>H7：先解析 darkening 字段（失败记一次日志并在一段时间内不再试），成功才允许写游戏状态。</summary>
        private static bool TryResolveDarkening()
        {
            if (_darkeningField != null) return true;
            if (_darkeningFailed && Time.unscaledTime < _darkeningRetryAt) return false;

            try
            {
                _darkeningField = typeof(GlobalDark).GetField("darkening", BindingFlags.Instance | BindingFlags.NonPublic);
            }
            catch (Exception e)
            {
                _darkeningField = null;
                RenderLog.Once("AntiEffects.DarkeningField", e);
            }

            if (_darkeningField != null)
            {
                _darkeningFailed = false;
                return true;
            }

            _darkeningFailed = true;
            _darkeningRetryAt = Time.unscaledTime + 30f;
            RenderLog.Once("AntiEffects.DarkeningField",
                new MissingFieldException("GlobalDark.darkening not found; darkening suppression disabled (fail-open)"));
            return false;
        }

        private static void ConvergeDarkening(GlobalDark dark)
        {
            if (!dark.IsDarkening()) return;
            if (_darkeningField == null) return;

            _darkeningField.SetValue(dark, false);
        }

        private void RestoreImages()
        {
            PlayerCamera camera = PlayerCamera.main;
            if (camera == null || _imageFields == null) return;
            for (int i = 0; i < _imageFields.Length; i++)
            {
                if (!_imageCaptured[i]) continue;
                // brainFlash（见 SetImage 注释）交回协程自己收尾，模块关闭时也不替它把 enabled 打开。
                if (i == BrainFlashImageIndex) continue;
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

        // ── 第三轮：精神抹除（MindwipeScript）的常驻黑色暗角 ───────────────────────────────
        // 取证（当前程序集 AsmScan il MindwipeScript::Start 与 MindwipeScript/<WipeRoutine>d__5::MoveNext）：
        //   Resources.Load("Special/MindwipeVignette") → Instantiate(..., PlayerCamera.main.mainCanvas.transform)
        //   → SetAsFirstSibling()。Start 在 active 时立刻生成；刚喝下时 WipeRoutine 等 2s、再跑 3s 后生成并置 active=true。
        //   资源核对（UnityPy 读 resources.assets，GameObject path 5342 / 组件 path 12719）：
        //   RectTransform（anchorMin(0,0) anchorMax(1,1) sizeDelta 0 ⇒ 全屏拉伸）+ CanvasRenderer +
        //   UnityEngine.UI.Image（m_Color=(1,1,1,1)，sprite "hollowvignette"：512×512，中心 alpha=0、四角 alpha=255 的黑色暗角）。
        //   它是 mainCanvas 下的普通子物体，不经过任何屏幕材质 ⇒ 材质参数表再怎么覆盖都盖不到它，故单独处理。
        // 策略：只在 Mindwipe/Everything 开着时按名字找 clone → SetActive(false)，记下原本 activeSelf；
        //   开关关掉 / 模块 OnDisable 时原样放回（绝不 Destroy；不碰游戏的 MindwipeScript.active 等存档字段）。
        private static readonly List<GameObject> _vignetteHidden = new List<GameObject>();
        private static readonly List<bool> _vignetteOriginal = new List<bool>();
        private static Transform _vignetteCanvas;
        private static int _vignetteChildCount = -1;
        private static bool _vignetteScanned;
        private static float _vignetteNextScan;
        // csproj 未引用 UnityEngine.UIModule（Canvas 的类型程序集）⇒ 用反射拿 mainCanvas，再以 Component 取 transform。
        private static FieldInfo _mainCanvasField;
        private static bool _mainCanvasFieldLooked;

        private static Transform MainCanvasTransform(PlayerCamera camera)
        {
            if (!_mainCanvasFieldLooked)
            {
                _mainCanvasFieldLooked = true;
                _mainCanvasField = typeof(PlayerCamera).GetField("mainCanvas",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            }
            if (_mainCanvasField == null) return null;
            Component canvas = _mainCanvasField.GetValue(camera) as Component;
            return canvas != null ? canvas.transform : null;
        }

        private void ApplyMindwipeVignette(PlayerCamera camera, bool suppress, bool mindwipeActive)
        {
            if (!suppress)
            {
                RestoreMindwipeVignette();
                return;
            }

            // 已抓住的 clone：每帧确认仍被按掉（列表通常 1 个）；被游戏销毁（换场景/新身体）的摘掉。
            for (int i = _vignetteHidden.Count - 1; i >= 0; i--)
            {
                GameObject go = _vignetteHidden[i];
                if (go == null)
                {
                    _vignetteHidden.RemoveAt(i);
                    _vignetteOriginal.RemoveAt(i);
                    continue;
                }
                if (go.activeSelf) go.SetActive(false);
            }

            Transform root = MainCanvasTransform(camera);
            if (root == null) return;

            // 暗角只在 mindWipe 存在且 active 时存在（生成与 active=true 同帧）；不在抹除态就不扫 mainCanvas，省 GC。
            if (!mindwipeActive) return;

            // 只在 canvas 变了 / 子物体个数变了（Instantiate 会 +1）/ 还没扫过时重扫；
            // 避免每帧对 mainCanvas 所有子物体取 name。另：尚未找到暗角时最多每秒兜底重扫一次
            // （防「新增 clone 与别的子物体移除同帧发生、childCount 净变化为 0」这种极端漏检）。
            bool canvasChanged = !object.ReferenceEquals(_vignetteCanvas, root);
            bool countChanged = _vignetteChildCount != root.childCount;
            bool retryDue = _vignetteHidden.Count == 0 && Time.unscaledTime >= _vignetteNextScan;
            if (!canvasChanged && !countChanged && _vignetteScanned && !retryDue) return;

            _vignetteCanvas = root;
            _vignetteChildCount = root.childCount;
            _vignetteScanned = true;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (child == null) continue;
                string childName = child.name;
                // clone 名可能是 "MindwipeVignette(Clone)" 或带空格写法，统一按包含匹配。
                if (childName == null || childName.IndexOf("MindwipeVignette", StringComparison.OrdinalIgnoreCase) < 0) continue;
                GameObject go = child.gameObject;
                bool known = false;
                for (int j = 0; j < _vignetteHidden.Count; j++)
                {
                    if (object.ReferenceEquals(_vignetteHidden[j], go)) { known = true; break; }
                }
                if (known) continue;
                _vignetteHidden.Add(go);
                _vignetteOriginal.Add(go.activeSelf);
                go.SetActive(false);
            }
            if (_vignetteHidden.Count == 0) _vignetteNextScan = Time.unscaledTime + 1f;
        }

        /// <summary>把被按掉的 MindwipeVignette 还原成捕获时的 activeSelf（设置关闭 / 模块 OnDisable 时调用）。</summary>
        private static void RestoreMindwipeVignette()
        {
            for (int i = 0; i < _vignetteHidden.Count; i++)
            {
                GameObject go = _vignetteHidden[i];
                if (go == null) continue;
                try
                {
                    if (go.activeSelf != _vignetteOriginal[i]) go.SetActive(_vignetteOriginal[i]);
                }
                catch (Exception e)
                {
                    RenderLog.Once("AntiEffects.RestoreMindwipeVignette", e);
                }
            }
            _vignetteHidden.Clear();
            _vignetteOriginal.Clear();
            _vignetteCanvas = null;
            _vignetteChildCount = -1;
            _vignetteScanned = false;
            _vignetteNextScan = 0f;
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
