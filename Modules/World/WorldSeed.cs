using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using Live.GUI;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 世界种子。启用后，每次进入新层级（RegenerateWorld）与首次进入世界（Start 里的 InstantiateWorld）
    /// 在真正开始生成之前弹出 WorldSeedPrompt：默认显示一个随机种子并全选，未修改时倒计时结束自动确认，
    /// 修改/删除后倒计时停止；确认后以 UnityEngine.Random.InitState(seed) 作为本次世界生成的随机数起点。
    ///
    /// 调用链取证（当前 Assembly-CSharp.dll + SaveEditor/work/decompile/WorldGeneration.cs 行号）：
    ///   · 首个层级：WorldGeneration.Start() 末尾 IL_045e-046f `StartCoroutine("InstantiateWorld", true)`（WorldGeneration.cs:485）。
    ///     InstantiateWorld(bool) 是 private，String 版 StartCoroutine 用反射调用它，Harmony 补丁同样命中。
    ///   · 换层：RegenerateWorld(bool twice)（WorldGeneration.cs:1468）：doingRegen=true → GlobalDark.Darken +
    ///     WaitUntil → IncreaseDepthByLayer → biomeDepth 增 1（twice 时增 2，到顶回绕 1）→ Clear() →
    ///     yield return InstantiateWorld(true)。AsmScan calls 的调用方：ContinueRun（下潜面板确认；先关 savePanel、
    ///     清 forceWalk 再 StartCoroutine(RegenerateWorld())）、SurfaceBreachCutscene、BlueHeart.Cutscene、
    ///     ConsoleScript 命令、以及字符串 StartCoroutine("RegenerateWorld", true) 的 DrillPod.Update；
    ///     SkipLayer 走的也是 RegenerateWorld(false)。
    ///   · 没有别的生成入口：AsmScan calls InstantiateWorld 只有 WorldGeneration.Start（字符串）与
    ///     WorldGeneration/<RegenerateWorld>d__170::MoveNext 两处；GenerateWorld 只被 InstantiateWorld 的
    ///     MoveNext 调用。读档也不另走生成：WorldGeneration.Start 先 SaveSystem.TryLoadGame() 只恢复人物/层数等，
    ///     随后仍以 InstantiateWorld(true) 生成。
    ///
    /// 种子控制范围（反编译 WorldGeneration.cs 复核）：
    ///   · 地形/矿脉/结构/实体/战利品全部使用 UnityEngine.Random（该文件 520 处 Random.*）；
    ///   · 地形噪声 FastNoiseLite 的四个实例（WorldGenerateTerrain，WorldGeneration.cs:3242-3256）也直接以
    ///     `new FastNoiseLite(UnityEngine.Random.Range(0, int.MaxValue))` 取种子 —— InitState 同时决定了它们；
    ///   · 全游戏没有 UnityEngine.Random.InitState 调用；System.Random 只出现在 GlobalDark 的确定性效果与
    ///     Utils.Shuffle(seed)，不属于世界生成。因此世界生成的所有随机源都从这一个流派生。
    ///   · 不保证「同种子逐块复现」：生成跨越很多帧，期间其它系统（脚步声、其它脚本 Update）也会消费
    ///     UnityEngine.Random，交错顺序取决于帧时序；本模块只负责在生成开始前设置好种子。
    ///
    /// 挂法：两个 Harmony Prefix 拦截 RegenerateWorld(bool) 与 InstantiateWorld(bool)，返回 false 阻止原协程，
    /// 把 __result 换成自己的驱动协程；用户决定之后才调用原方法（_bypass 重入计数放行），并把原协程 yield 回来。
    /// RegenerateWorld 路径里种子不在确认后立刻设，而是留给其内部对 InstantiateWorld 的调用（_seedArmed 标记）——
    /// 那是紧挨着 GenerateWorld 的最后一刻，且不会再弹第二次窗。
    /// 参数名（twice / generate）取自 AsmScan il 头部：`RegenerateWorld(Boolean twice)`、`InstantiateWorld(Boolean generate)`。
    /// </summary>
    public sealed class WorldSeed : ModuleBase
    {
        /// <summary>供补丁判断模块是否启用（ModuleRegistry 反射构造实例，补丁类拿不到实例就靠静态位）。</summary>
        internal static bool Active;

        /// <summary>弹窗倒计时秒数（OnEnable/OnUpdate 从设置项同步）。</summary>
        internal static float CountdownSeconds = 5f;

        /// <summary>直接命中 InstantiateWorld（= 首个层级）时是否也询问种子。</summary>
        internal static bool AskInitial = true;

        private readonly SliderSetting _countdown;
        private readonly BoolSetting _askInitial;

        public WorldSeed()
        {
            _countdown = Add(new SliderSetting("countdown", L.K("seed_countdown"), 5, 1, 60, 0));
            _askInitial = Add(new BoolSetting("askInitial", L.K("seed_ask_initial"), true));
        }

        public override string Name => "WorldSeed";

        public override string DisplayName => L.K("world_seed");

        public override string Description => L.K("tooltip_world_seed");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnEnable()
        {
            Active = true;
            Sync();
        }

        public override void OnUpdate()
        {
            Sync();
            try { WorldSeedDriver.Tick(); }
            catch (Exception e) { WorldLog.Once("WorldSeed.Tick", e); }
        }

        public override void OnDisable()
        {
            Active = false;
            // 弹窗正开着：取消倒计时、关闭弹窗，驱动协程随即以当前随机状态继续生成（世界不能卡住）。
            try { WorldSeedDriver.OnModuleDisabled(); }
            catch (Exception e) { WorldLog.Once("WorldSeed.OnDisable", e); }
        }

        private void Sync()
        {
            CountdownSeconds = (float)_countdown.Value;
            AskInitial = _askInitial.Value;
        }
    }

    /// <summary>
    /// 世界种子驱动：拦截两个生成入口、等待弹窗结果、在生成开始前落地种子、再放行游戏原协程。
    /// 全程不用阻塞等待：驱动本身是个普通协程，yield return null 轮询弹窗。
    /// </summary>
    internal static class WorldSeedDriver
    {
        /// <summary>我们自己在调用原方法时的重入计数（&gt;0 时补丁直接放行）。</summary>
        private static int _bypass;

        /// <summary>true = 当前有一次生成被我们接管（正在等弹窗，或原协程由我们驱动）。</summary>
        private static bool _episodeActive;

        /// <summary>0 = 等弹窗；1 = 原协程已启动（由我们 yield）。</summary>
        private static int _stage;

        /// <summary>进入 stage 1 的时刻（unscaled），只用于兜底释放卡死的 episode。</summary>
        private static float _stageStarted;

        /// <summary>stage 1 最长持续时间；超过说明驱动协程已死（原协程抛异常），强制释放。</summary>
        private const float StageHardTimeout = 120f;

        private static WorldGeneration _episodeWorld;

        /// <summary>RegenerateWorld 已问过种子：接下来那一次 InstantiateWorld 直接落地种子并放行，不再弹窗。</summary>
        private static bool _seedArmed;
        private static bool _hasSeed;
        private static int _seed;
        private static WorldGeneration _armedWorld;

        private static MethodInfo _instantiateMethod;
        private static FieldInfo _doingRegenField;
        private static bool _missingLogged;

        private static MethodInfo InstantiateMethod
        {
            get
            {
                if (_instantiateMethod != null) return _instantiateMethod;
                try
                {
                    _instantiateMethod = AccessTools.Method(typeof(WorldGeneration), "InstantiateWorld", new[] { typeof(bool) });
                    if (_instantiateMethod == null) Missing("WorldGeneration.InstantiateWorld(bool) not found (game update?); initial-layer seed prompt unavailable");
                }
                catch (Exception e) { WorldLog.Once("WorldSeed.ResolveInstantiate", e); }
                return _instantiateMethod;
            }
        }

        private static FieldInfo DoingRegenField
        {
            get
            {
                if (_doingRegenField != null) return _doingRegenField;
                try
                {
                    _doingRegenField = AccessTools.Field(typeof(WorldGeneration), "doingRegen");
                    if (_doingRegenField == null) Missing("WorldGeneration.doingRegen not found (game update?); save-panel latch not set while prompt is open");
                }
                catch (Exception e) { WorldLog.Once("WorldSeed.ResolveDoingRegen", e); }
                return _doingRegenField;
            }
        }

        private static void Missing(string message)
        {
            if (_missingLogged) return;
            _missingLogged = true;
            LivePlugin.Log?.LogError("[WorldSeed] " + message);
        }

        private static int RollSeed()
        {
            // 与需求一致：默认值/「随机种子」都取 1..999,999,999 的正整数（Random.Range(int,int) 上界不含）。
            return UnityEngine.Random.Range(1, 1000000000);
        }

        // ───────────────────────────── 补丁入口 ─────────────────────────────

        /// <summary>
        /// RegenerateWorld(bool twice) 的前缀。返回 false 并把 __result 换成驱动协程；任何自身异常都 fail-open
        /// （返回 true 让游戏原样执行）——补丁出错绝不能把换层卡死。
        /// </summary>
        internal static bool PrefixRegenerate(WorldGeneration world, bool twice, ref IEnumerator result)
        {
            try
            {
                if (_bypass > 0) return true;
                if (!WorldSeed.Active || world == null) return true;

                RefreshStaleEpisode();
                if (_episodeActive)
                {
                    // 已经有一个弹窗/生成在接管：不再弹第二次，也不重复生成。
                    result = WaitForEpisode(world);
                    return false;
                }

                result = RunRegenerate(world, twice);
                return false;
            }
            catch (Exception e)
            {
                WorldLog.Once("WorldSeed.PrefixRegenerate", e);
                return true;
            }
        }

        /// <summary>
        /// InstantiateWorld(bool generate) 的前缀。两条路都会到这里：
        ///   (1) RegenerateWorld 内部调用 → _seedArmed 为真：在此刻调用 InitState(seed) 后原样放行（不再弹窗）；
        ///   (2) Start() 的字符串 StartCoroutine 调用（首个层级）→ 拦下并弹窗，确认后反射调用原方法。
        /// </summary>
        internal static bool PrefixInstantiate(WorldGeneration world, bool generate, ref IEnumerator result)
        {
            try
            {
                if (_bypass > 0) return true;

                if (_seedArmed)
                {
                    bool apply = _hasSeed;
                    int seed = _seed;
                    WorldGeneration armed = _armedWorld;
                    _seedArmed = false;
                    _hasSeed = false;
                    _armedWorld = null;

                    // 就在原 InstantiateWorld 真正执行之前设种子：它同步走到 StartCoroutine(GenerateWorld())，
                    // 期间没有别的协程插队，地形噪声与后续 Random.* 都从这粒种子起算。
                    if (apply && armed != null && ReferenceEquals(armed, world))
                        UnityEngine.Random.InitState(seed);
                    return true;
                }

                if (!WorldSeed.Active || world == null) return true;
                if (!generate) return true;              // 只搭 chunk 不生成地形：与种子无关
                if (!WorldSeed.AskInitial) return true;  // 直接命中 InstantiateWorld = 首个层级，设置项可关

                RefreshStaleEpisode();
                if (_episodeActive)
                {
                    result = WaitForEpisode(world);
                    return false;
                }

                result = RunInstantiate(world, generate);
                return false;
            }
            catch (Exception e)
            {
                WorldLog.Once("WorldSeed.PrefixInstantiate", e);
                return true;
            }
        }

        // ───────────────────────────── 驱动协程 ─────────────────────────────

        private static IEnumerator RunRegenerate(WorldGeneration world, bool twice)
        {
            WorldSeedPrompt prompt = WorldSeedPrompt.Instance;

            _episodeActive = true;
            _stage = 0;
            _episodeWorld = world;
            _seedArmed = false;
            _hasSeed = false;
            _armedWorld = null;

            prompt.Open(RollSeed(), WorldSeed.CountdownSeconds);
            // 与游戏原协程的同步语义对齐：RegenerateWorld 状态机第一段（IL_002f）就置 doingRegen=true。
            // 我们把协程拦下来等种子，必须先补上这一位，否则等待期间 WorldGeneration.Update 仍认为世界空闲：
            // 会把下潜 savePanel 重新打开、把 body.forceWalk 置 true 残留进新世界，ContinueRun 也可能重复触发。
            // 原协程启动后会自己再置一次，并在 InstantiateWorld 之前按原逻辑清回 false。
            TrySetDoingRegen(world, true);

            while (prompt.IsOpen)
            {
                if (world == null)
                {
                    prompt.Cancel();
                    break;
                }
                prompt.Tick();
                yield return null;
            }

            if (world == null)
            {
                EndEpisode();
                yield break;
            }

            // 无论确认还是取消（Esc），接下来原 RegenerateWorld 内部那次 InstantiateWorld 都必须直接放行、
            // 不能再弹窗；区别只在 _hasSeed：确认 → 落地种子，取消 → 保留当前随机状态。
            // 真正的 InitState 留到那个 InstantiateWorld 入口（PrefixInstantiate 命中 _seedArmed 时）才调用：
            // 原 RegenerateWorld 开头还有暗屏渐变与 Clear()，期间别的脚本会消耗 UnityEngine.Random，越晚越准。
            _seedArmed = true;
            _hasSeed = prompt.Result == WorldSeedPrompt.Outcome.Confirmed;
            _seed = prompt.ConfirmedSeed;
            _armedWorld = world;

            IEnumerator original = InvokeRegenerate(world, twice);
            if (original == null)
            {
                TrySetDoingRegen(world, false);   // 原协程没能创建：把我们提前置的闩还回去
                EndEpisode();
                yield break;
            }

            _stage = 1;
            _stageStarted = Time.unscaledTime;
            yield return original;
            EndEpisode();
        }

        private static IEnumerator RunInstantiate(WorldGeneration world, bool generate)
        {
            WorldSeedPrompt prompt = WorldSeedPrompt.Instance;

            _episodeActive = true;
            _stage = 0;
            _episodeWorld = world;
            _seedArmed = false;
            _hasSeed = false;
            _armedWorld = null;

            prompt.Open(RollSeed(), WorldSeed.CountdownSeconds);

            while (prompt.IsOpen)
            {
                if (world == null)
                {
                    prompt.Cancel();
                    break;
                }
                prompt.Tick();
                yield return null;
            }

            if (world == null)
            {
                EndEpisode();
                yield break;
            }

            if (prompt.Result == WorldSeedPrompt.Outcome.Confirmed)
                UnityEngine.Random.InitState(prompt.ConfirmedSeed);

            IEnumerator original = InvokeInstantiate(world, generate);
            if (original == null)
            {
                EndEpisode();
                yield break;
            }

            _stage = 1;
            _stageStarted = Time.unscaledTime;
            yield return original;
            EndEpisode();
        }

        /// <summary>
        /// 弹窗期间模块被停用：只取消弹窗（驱动协程继续，以当前随机状态放行原协程）。
        /// 弹窗已确认、原协程已在跑时不打扰。
        /// </summary>
        internal static void OnModuleDisabled()
        {
            WorldSeedPrompt prompt = WorldSeedPrompt.Instance;
            if (prompt.IsOpen) prompt.Cancel();
        }

        /// <summary>每帧调用（模块 OnUpdate；弹窗开着时由驱动协程也调一次，内部按帧去重）。</summary>
        internal static void Tick()
        {
            WorldSeedPrompt prompt = WorldSeedPrompt.Instance;
            if (prompt.IsOpen)
            {
                if (!_episodeActive || _episodeWorld == null)
                {
                    // 驱动协程已经没了（世界销毁/场景重载）：不能把弹窗和输入闩留在屏幕上。
                    prompt.Cancel();
                    return;
                }
                prompt.Tick();
                return;
            }
            RefreshStaleEpisode();
        }

        /// <summary>
        /// 兜底释放 episode：原协程中途抛异常或被销毁时，yield 之后的收尾不会执行；
        /// 若世界已不存在或已回到 Idle（不生成、不在换层），就认为这一轮已结束。
        /// 否则 _episodeActive 永远为真，之后每次换层都只会拿到 WaitForEpisode。
        /// </summary>
        private static void RefreshStaleEpisode()
        {
            if (!_episodeActive) return;
            if (WorldSeedPrompt.Instance.IsOpen) return;
            if (_stage == 0) return;
            if (_episodeWorld == null || WorldGenState.Phase(_episodeWorld) == WorldGenPhase.Idle
                || Time.unscaledTime - _stageStarted > StageHardTimeout)
                EndEpisode();
        }

        private static void EndEpisode()
        {
            _episodeActive = false;
            _stage = 0;
            _episodeWorld = null;
            _seedArmed = false;
            _hasSeed = false;
            _armedWorld = null;
        }

        /// <summary>重复命中的拦截（同一时刻又有一个 Regenerate/Instantiate 进来）：不弹第二次，等这一轮结束。</summary>
        private static IEnumerator WaitForEpisode(WorldGeneration world)
        {
            while (_episodeActive && world != null) yield return null;
        }

        // ───────────────────────────── 调用原方法 ─────────────────────────────

        private static IEnumerator InvokeRegenerate(WorldGeneration world, bool twice)
        {
            try
            {
                _bypass++;
                try { return world.RegenerateWorld(twice); }   // 前缀看到 _bypass>0 放行原方法
                finally { _bypass--; }
            }
            catch (Exception e)
            {
                WorldLog.Once("WorldSeed.InvokeRegenerate", e);
                return null;
            }
        }

        private static IEnumerator InvokeInstantiate(WorldGeneration world, bool generate)
        {
            MethodInfo method = InstantiateMethod;
            if (method == null) return null;
            try
            {
                _bypass++;
                try { return method.Invoke(world, new object[] { generate }) as IEnumerator; }
                finally { _bypass--; }
            }
            catch (Exception e)
            {
                WorldLog.Once("WorldSeed.InvokeInstantiate", e);
                return null;
            }
        }

        private static void TrySetDoingRegen(WorldGeneration world, bool value)
        {
            if (world == null) return;
            FieldInfo field = DoingRegenField;
            if (field == null) return;
            try { field.SetValue(world, value); }
            catch (Exception e) { WorldLog.Once("WorldSeed.SetDoingRegen", e); }
        }
    }

    [HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
    internal static class WorldSeedRegeneratePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(WorldGeneration __instance, bool twice, ref IEnumerator __result)
        {
            return WorldSeedDriver.PrefixRegenerate(__instance, twice, ref __result);
        }
    }

    [HarmonyPatch(typeof(WorldGeneration), "InstantiateWorld")]
    internal static class WorldSeedInstantiatePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(WorldGeneration __instance, bool generate, ref IEnumerator __result)
        {
            return WorldSeedDriver.PrefixInstantiate(__instance, generate, ref __result);
        }
    }
}
