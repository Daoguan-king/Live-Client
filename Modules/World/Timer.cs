using System;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 时间控制器（Timer /「天堂制造」）：自定义游戏时间流速（0.1–25x）+ 时间静止开关与快捷键。
    ///
    /// 取证（Tools/AsmScan，Assembly-CSharp.dll 2026-12-15 版）：
    ///   · 全程序集写 Time.timeScale 的位置只有 20 处调用点（calls 'set_timeScale|get_timeScale' TOTAL=20），
    ///     真正的写入者：PlayerCamera::SetTimeScale（唯一的按档位写入口，见下）、PauseHandler::Update、
    ///     WorldGeneration::Update（地震触发时直接写 1，IL_0169-016e）、PreRunScript::Start（写 1）、
    ///     ConsoleScript 的 timescale 控制台命令、以及 WorldGeneration/<MercEnding|SurfaceBreachCutscene|ReloadScene>
    ///     与 PlayerCamera/<EndSequence> 等过场协程（写 1 或经 SetTimeScale 写 0）。
    ///   · PlayerCamera::SetTimeScale(SpeedType, switchSound, force) 的 IL switch 顺序给出档位值：
    ///       Normal=0 → 1f；Fast=1 → 5f；SuperFast=2 → 20f；UnconsciousFast=3 → 25f；
    ///       DyingFast=4 → 3.5f；Slowmo=5 → 0.16f；Paused=6 → 0f。
    ///     开头守卫：if ((PauseHandler.paused || selfDestructActive || didDeathScreen || body.forceNoMovement) && !force) return;
    ///     —— 即游戏自己的「何时不该动 timeScale」判据，本模块的 CanControl() 与之一致并再排除 cutscene/generatingWorld。
    ///   · PauseHandler::Update 用 Time.unscaledDeltaTime 推进 pauseProgress，仅在两个跃变点经由 PlayerCamera.SetTimeScale
    ///     写 timeScale：pauseProgress≥1 且 timeScale!=0 → SetTimeScale(Paused=6, false, true) 写 0；
    ///     pauseProgress<1 且 timeScale==0 → SetTimeScale(Normal=0, false, true) 写 1。
    ///     ⇒ 时间静止（非暂停状态下把 timeScale 压到 0）会被 PauseHandler::Update 每帧当成「暂停结束」写回 1，
    ///       所以不能只在 Plugin.Update（模块 OnUpdate）里写一次：必须在其写完之后再压回。
    ///   · PlayerCamera::HandleInput 的 speed1/speed2/speed3 键分别调用 SetTimeScale(Normal/Fast/SuperFast)，
    ///     HandleUnconsciousScreen 在昏迷时自动切 UnconsciousFast(25x)/DyingFast(3.5x)，GrabberPlant/SpiderHandler 等
    ///     强制切回 Normal —— 全部经过 SetTimeScale，所以用 [HarmonyPostfix] 在它执行完后再写回我们的目标值，
    ///     既覆盖暂停切换，也覆盖游戏自己的提速/减速请求；暂停/过场/死亡/强制过场状态下 CanControl() 为 false，
    ///     后置补丁不动手，游戏自己的 0（暂停）或过场值原样保留。
    ///   · GlobalDark::Update 只用 get_unscaledDeltaTime，不写 timeScale，不受影响。
    ///   · 为什么上限是 25x：游戏自身全域最高档位就是 UnconsciousFast=25x（正常速度键最高 SuperFast=20x）。
    ///     超过 5x 后游戏自己的降载分支已全面生效：Item::Update 把 Rigidbody2D.simulated 置 false（timeScale>5）、
    ///     BuildingEntity::Update 改 bodyType=Static(2)、PistonScript 改 Discrete 碰撞、FluidManager 跳过水流音效、
    ///     PlayerCamera::HandleAmbientSound 把 AudioMixer GlobalPitch 压到 0.66、HandleInput 禁用投掷/布娃娃。
    ///     固定步长：WorldGeneration::Update 每帧写 Time.fixedDeltaTime = 0.02（timeScale≥5 且 blackAmount≥1 时 0.05）；
    ///     ConsoleScript::Start 写 Time.maximumDeltaTime = 0.5。60fps 下 25x → deltaTime≈0.417s（未触顶 0.5s）→
    ///     约 21 次 0.02s 物理子步/帧，已是游戏自身允许的最坏情形（上限 0.5/0.02=25 步/帧）。
    ///     再往上（例如 50x）：deltaTime 会被 maximumDeltaTime=0.5 截断（60fps 实际只到 ~30x），
    ///     且没有任何游戏代码路径验证过 >25x，只会继续线性放大每帧增量累加器（Body 体温/饥饿/口渴/出血/感染、
    ///     MineScript 0.8s 引信、GuardSpawner/CaveTickSpawner 刷怪计时、WaitForSeconds 协程等）与物理子步碰撞隧穿风险。
    ///     因此滑条范围定为 0.1–25x（步进 0.1，支持点数值手动输入）：满足 >20x 要求且有游戏自身最高档位背书。
    ///
    /// 行为：
    ///   · 生效条件 CanControl()：有世界且未在生成/过场；未暂停；PlayerCamera 存在且未死亡画面/自毁；body 存在且未 forceNoMovement。
    ///   · 首次真正接管时记录基准值 _baseScale = 接管前的 Time.timeScale（≤0 时按 1f 处理）；
    ///   · 禁用时：未暂停且（仍处于可接管状态，或当前 timeScale 仍是最后写入的目标值）→ 无条件写回 _baseScale；
    ///     暂停中（游戏自己持有 0）或过场里游戏已写入自己的值时不覆盖，暂停/过场语义不被破坏。
    ///   · 冻结状态（freeze）目标值 = 0；滑条目标值 = speed。
    ///   · 离开世界（world 消失/不再 worldExists）且 timeScale 仍是我们的目标值时，自动还原基准值，避免把自定义流速带进主菜单。
    /// </summary>
    public sealed class Timer : ModuleBase
    {
        internal const float MinScale = 0.1f;
        internal const float MaxScale = 25f;

        private readonly SliderSetting _speed;
        private readonly BoolSetting _freeze;
        private readonly KeybindSetting _freezeKey;
        private readonly BoolSetting _exclude;

        private static Timer _instance;

        private float _baseScale = 1f;
        private float _lastApplied = 1f;
        private bool _captured;
        private bool _applied;

        /// <summary>
        /// 1.4.0：自然加速接管标志。exclude_natural 开启且游戏经 PlayerCamera.SetTimeScale 应用了
        /// UnconsciousFast(25x)/DyingFast(3.5x) 时为 true；期间 Apply()（每帧 OnUpdate 与所有 Reassert）直接返回，
        /// 不压回目标值，也不动 _baseScale/_lastApplied/_applied。游戏把速度设回 Normal(1x) 或其他非自然档位时清掉，
        /// Timer 随后重新写回目标值。
        /// </summary>
        private bool _naturalOverride;

        public Timer()
        {
            _speed = Add(new SliderSetting("speed", L.K("timer_time_scale"), 1.0, MinScale, MaxScale, 1, "x"));
            _freeze = Add(new BoolSetting("freeze", L.K("timer_time_freeze"), false));
            _freezeKey = Add(new KeybindSetting("freezeKey", L.K("timer_freeze_key"), KeyCode.None));
            // 默认开：让昏迷/濒死/睡眠等游戏自己的自动加速保持原样（用户 1.4.0 反馈的默认痛点）。
            _exclude = Add(new BoolSetting("exclude_natural", L.K("timer_exclude_natural"), true));
            _exclude.Changed += OnExcludeChanged;
        }

        public override string Name => "Timer";

        public override string DisplayName => L.K("timer");

        public override string Description => L.K("tooltip_timer");

        public override ModuleCategory Category => ModuleCategory.World;

        private float TargetScale => _freeze.Value ? 0f : Mathf.Clamp(_speed.ValueF, MinScale, MaxScale);

        public override void OnEnable()
        {
            _instance = this;
            _captured = false;
            _applied = false;
            _naturalOverride = false;
            TryCaptureBase();
        }

        public override void OnDisable()
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
            try
            {
                // 自然加速接管期间（昏迷/濒死等）timeScale 属于游戏，禁用时不能把 _baseScale 写回去盖掉它。
                if (!_naturalOverride && _applied && _captured && !PauseHandler.paused)
                {
                    // 可接管状态下无条件还原基准值；不可接管（过场/生成/死亡等）时只在当前值仍是
                    // 我们最后写入的目标值时才还原，避免冲掉游戏自己写进去的值。暂停中（游戏持有 0）不写。
                    // L13：冻结（_lastApplied == 0）时不可拿「当前值 == 0」当证据 —— 过场/暂停也会写 0。
                    // 只有目标值 > 0 才允许按「仍是我们的值」在不可接管状态下还原。
                    if (CanControl() || (_lastApplied > 0f && Mathf.Approximately(Time.timeScale, _lastApplied)))
                        Time.timeScale = _baseScale;
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("Timer.Disable", e);
            }
            finally
            {
                _applied = false;
                _captured = false;
                _naturalOverride = false;
            }
        }

        public override void OnUpdate()
        {
            try
            {
                LivePlugin plugin = LivePlugin.Instance;
                bool capturing = plugin != null && plugin.ClickGui != null && plugin.ClickGui.CapturingKey;
                if (!capturing && _freezeKey.Value != KeyCode.None && Input.GetKeyDown(_freezeKey.Value))
                    _freeze.Value = !_freeze.Value;

                Apply();
            }
            catch (Exception e)
            {
                WorldLog.Once("Timer.Update", e);
            }
        }

        private void OnExcludeChanged()
        {
            if (!_exclude.Value) _naturalOverride = false;
            Reassert();
        }

        private void TryCaptureBase()
        {
            try
            {
                if (!CanControl()) return;
                TakeBase();
            }
            catch (Exception e)
            {
                WorldLog.Once("Timer.Capture", e);
            }
        }

        private void TakeBase()
        {
            float current = Time.timeScale;
            _baseScale = current > 0f ? current : 1f;
            _captured = true;
        }

        /// <summary>游戏当前是否处于「允许我们接管 timeScale」的状态（与 PlayerCamera::SetTimeScale 的守卫同源）。</summary>
        internal static bool CanControl()
        {
            if (PauseHandler.paused) return false;
            WorldGeneration world = WorldGeneration.world;
            if (world == null || !world.worldExists) return false;
            if (world.generatingWorld || world.cutsceneActive) return false;
            PlayerCamera camera = PlayerCamera.main;
            if (camera == null || camera.didDeathScreen || camera.selfDestructActive) return false;
            Body body = camera.body;
            if (body == null || body.forceNoMovement) return false;
            return true;
        }

        private void Apply()
        {
            // 自然加速期间不覆盖游戏速度；用户关掉开关后立刻释放接管并照常写回目标值。
            if (_naturalOverride)
            {
                if (_exclude.Value) return;
                _naturalOverride = false;
            }

            if (!CanControl())
            {
                HandleLossOfControl();
                return;
            }

            if (!_captured) TakeBase();

            float target = TargetScale;
            if (Mathf.Abs(Time.timeScale - target) > 1e-4f) Time.timeScale = target;
            _lastApplied = target;
            _applied = true;
        }

        /// <summary>
        /// 暂时或永久失去接管条件：
        ///   · 暂停/过场/死亡 → 游戏自己接管 timeScale，什么都不写；
        ///   · 世界生成中（H9）：生成协程/看门狗走的是缩放时间，冻结时 timeScale 留在 0 会让它们永久停摆。
        ///     若当前值仍是我们最后写入的目标值，就写回基准值并置 _applied=false —— 生成以正常速度进行，
        ///     结束后 Apply 重新接管（_captured 保留，基准值不重采）。
        ///   · 世界已不在（回主菜单/重载场景）且当前值仍是我们的目标值 → 还原基准值，防止把流速泄漏到菜单。
        /// </summary>
        private void HandleLossOfControl()
        {
            if (!_applied || !_captured) return;
            if (PauseHandler.paused) return;
            WorldGeneration world = WorldGeneration.world;
            if (world != null && world.worldExists)
            {
                if (world.generatingWorld && Mathf.Approximately(Time.timeScale, _lastApplied))
                {
                    Time.timeScale = _baseScale;
                    _applied = false;
                }
                return;
            }
            if (Mathf.Approximately(Time.timeScale, _lastApplied))
            {
                Time.timeScale = _baseScale;
                _applied = false;
                _captured = false;
            }
        }

        /// <summary>
        /// 哪些 SpeedType 算「游戏自然加速」（IL 取证，Assembly-CSharp.dll）：
        ///   · UnconsciousFast(3)=25x 与 DyingFast(4)=3.5x 只由 PlayerCamera::HandleUnconsciousScreen 传入
        ///     （IL_0121 ldc.i4.4 濒死；IL_012f ldc.i4.3 昏迷/睡眠黑屏），没有其他调用方 → 纯自然加速；
        ///   · Fast(1)=5x、SuperFast(2)=20x 由 PlayerCamera::HandleInput 的 speed2/speed3 手动速度键传入
        ///     （IL_0213 / IL_022d）；PlayerCamera::AutoTimeScaleSet 也转发任意档位，但全程序集无调用方。
        ///     二者属玩家手动档位，不算自然加速；
        ///   · Normal(0) 是多处恢复动作（HandleUnconsciousScreen 苏醒分支、OnBecameConscious、PauseHandler 解除暂停、
        ///     HandleInput 左右移动等）→ 清 _naturalOverride 让 Timer 重新接管；
        ///   · Slowmo(5)/Paused(6) 也不是自然加速（阅读笔记慢动作 / 暂停）。
        /// 因此仅凭 SpeedType 即可区分自然加速与手动档位（无需调用栈）。
        /// </summary>
        internal static bool IsNaturalSpeed(PlayerCamera.SpeedType speed)
            => speed == PlayerCamera.SpeedType.UnconsciousFast || speed == PlayerCamera.SpeedType.DyingFast;

        /// <summary>
        /// PlayerCamera::SetTimeScale 的 Prefix 后记录：<paramref name="applied"/> 表示原函数守卫已放行
        /// （暂停/自毁/死亡画面/forceNoMovement 且 !force 时原函数直接 return，此时不改状态）。
        /// </summary>
        internal static void NoteGameSpeedRequest(PlayerCamera.SpeedType speed, bool applied)
        {
            Timer timer = _instance;
            if (timer == null || !timer.Enabled || !applied) return;
            try
            {
                if (timer._exclude.Value && IsNaturalSpeed(speed))
                {
                    timer._naturalOverride = true;
                    return;
                }
                // 非自然档位（Normal 恢复、玩家手动速度键、慢动作、暂停）：退出自然加速接管，
                // 随后的 Reassert 会把 Timer 目标值写回。
                timer._naturalOverride = false;
            }
            catch (Exception e)
            {
                WorldLog.Once("Timer.NoteSpeed", e);
            }
        }

        /// <summary>PlayerCamera::SetTimeScale / WorldGeneration::Update 后置补丁的入口。</summary>
        internal static void Reassert()
        {
            Timer timer = _instance;
            if (timer == null || !timer.Enabled) return;
            try
            {
                timer.Apply();
            }
            catch (Exception e)
            {
                WorldLog.Once("Timer.Reassert", e);
            }
        }
    }

    /// <summary>
    /// 在游戏写完 timeScale 之后再写回我们的目标值：
    ///   · PlayerCamera::SetTimeScale —— 暂停/解除暂停、速度键、昏迷自动提速、脚本强制 Normal 都走这里；
    ///   · WorldGeneration::Update —— 地震触发时绕过 SetTimeScale 直接 Time.timeScale = 1。
    /// 暂停/过场/死亡/生成世界时 CanControl() 为 false，Reassert 不动手，游戏自己的值原样保留。
    /// </summary>
    [HarmonyPatch(typeof(PlayerCamera), "SetTimeScale")]
    internal static class TimerSetTimeScalePatch
    {
        /// <summary>Prefix 记录：SpeedType 档位 + 原函数守卫是否放行（复制 IL_0000-IL_0027 的判据）。</summary>
        private struct CallState
        {
            public PlayerCamera.SpeedType Speed;
            public bool Applied;
        }

        private static bool Prefix(PlayerCamera __instance, PlayerCamera.SpeedType speed, bool force,
            out CallState __state)
        {
            bool blocked = PauseHandler.paused || __instance == null || __instance.selfDestructActive
                           || __instance.didDeathScreen
                           || (__instance.body != null && __instance.body.forceNoMovement);
            __state = new CallState { Speed = speed, Applied = force || !blocked };
            return true;
        }

        private static void Postfix(CallState __state)
        {
            Timer.NoteGameSpeedRequest(__state.Speed, __state.Applied);
            Timer.Reassert();
        }
    }

    [HarmonyPatch(typeof(WorldGeneration), "Update")]
    internal static class TimerWorldUpdatePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            Timer.Reassert();
        }
    }
}
