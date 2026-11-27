using System;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 无视智力：把玩家 Skills::INT 钉到目标值，一次性覆盖全部 8 类智力读取点。
    ///
    /// 事实（MISC.md §3 + AsmScan 复核）：程序集没有 intelligence 字段，"智力"就是 Skills::INT（Int32，
    /// 全程序集 25 处读写，全部是 ldfld/stfld/ldflda Skills::INT，没有属性包装、没有 onChanged 回调）。
    /// 读取方包括 Recognition::get_recognizable（min &lt;= INT）、Recipe::get_visible（INT &gt;= Recipe::INT - 3）、
    /// Body::get_canRead（INT &gt; 4）、LockpingMinigame::Start（pickLevel = INT - 10）等，
    /// 所以单点写字段仍是最省的覆盖方式；但**写字段本身必须隔离经验链**，见下。
    ///
    /// 卡死根因（AsmScan，2026-11 修复）——跳层与蓝图是同一根链条：
    ///   · Skills::AddExp IL_0196-01cd（stat==2 分支）：expINT += xp 后调 CheckForLevelUp(ref INT, expINT, ref maxINT)。
    ///   · Skills::CheckForLevelUp IL_0002-0016 是
    ///       while (expINT &gt;= maxINT) { INT++; UpdateExpBoundaries(); }
    ///     （IL_0004-000c 自增并重算，IL_0012-0016 回跳判条件）。
    ///   · Skills::UpdateExpBoundaries IL_0048-0067：maxINT = GetExperienceForLevel(INT + 1)。
    ///   · Skills::GetExperienceForLevel IL_000c-006a 用 float 累加（每级 ×1.18，&gt;20 级再 ×1.15，&gt;=30 级再 ×2），
    ///     第 42 级的入场经验就超过 int.MaxValue（实测 float32：41 级 2.065e9，42 级 5.60e9）；
    ///     Mathf.RoundToInt 的 IL 是 conv.r8 → Math.Round → conv.i4，Mono 的 conv.i4 对越界值走
    ///     cvttsd2si（mini-amd64.c emit_float_to_int），得到 int.MinValue。
    ///     ⇒ 只要 INT ≥ 41（maxINT 取 GetExperienceForLevel(INT+1)），阈值就是负数、while 条件恒真，
    ///     INT 无限自增且每轮还要 O(INT) 重算曲线，主线程永久卡死。
    ///   · 钉住 INT=100 时边界仍停在真实等级（Apply 只写 INT），于是下一次 INT 经验就进循环：
    ///     跳层必走 WorldGeneration::IncreaseDepthByLayer IL_001c-002d AddExp(2, 80)
    ///     （&lt;RegenerateWorld&gt;d__169 IL_0080 调用，恰好在 GlobalDark 变暗等待之后）；
    ///     蓝图 Item/&lt;&gt;c::&lt;SetupItems&gt;b__43_164 IL_000b-0017 AddExp(2, 25)（纳米机 b__43_208 是 200）。
    ///     两条路径都会先卡在 AddExp，再谈打开合成界面，所以和 RefreshRecipeList 无关。
    ///
    /// 修法：
    ///   ① 模块开启期间吞掉本体的 INT 经验（AddExp prefix 返回 false）——钉住的 INT 永远不进入升级循环，
    ///      也就不会有 101 级边界溢出。INT 被钉住时经验本身没有意义，关闭模块后恢复正常。
    ///   ② UpdateExpBoundaries postfix 把溢出产生的负数边界修回合法值（min→0，max→int.MaxValue），
    ///      覆盖控制台/旧存档已经把 INT 写到 42 以上的情况（阴性阈值永不成立，循环不再发生）。
    ///   ③ SkipLayer 在世界生成期间通过 SetSuspended(true) 暂停本模块写玩家状态。
    ///
    /// 已知副作用：WoundView::UpdateSkillUI 会显示被抬高的智力；开启期间不累计 INT 经验（关闭后恢复）。
    /// </summary>
    public sealed class IgnoreIntelligence : ModuleBase
    {
        internal static bool Active;

        /// <summary>世界生成期间由 SkipLayer 置位：暂停写玩家状态（HandleBody 在生成期本来就早退，写也没有意义）。</summary>
        private static bool _suspended;

        /// <summary>目标智力值：slider 变化后由构造时订阅的 Changed 事件写入。</summary>
        private static int _target = 100;

        private static Body _body;
        private static int _original;

        private static bool _expSkipLogged;

        private readonly SliderSetting _targetSetting;

        public IgnoreIntelligence()
        {
            _targetSetting = Add(new SliderSetting("target", L.T("目标智力值", "Target INT"), 100.0, 1.0, 100.0, 0));
            _targetSetting.Changed += SyncTarget;
            SyncTarget();
        }

        public override string Name => "IgnoreIntelligence";

        public override string DisplayName => L.T("无视智力", "Ignore intelligence");

        public override string Description => L.T(
            "把智力钉到目标值：物品识别、配方可见、读书、撬锁精度等全部按目标智力判定。" +
            "关闭后恢复开启前的智力值（技能面板里会看到被抬高的数值，这是预期的）。",
            "Pins INT to the target value, covering item recognition, recipe visibility, reading and lockpicking. " +
            "Disabling restores the previous INT; the skill panel shows the pinned value while enabled.");

        public override ModuleCategory Category => ModuleCategory.Misc;

        public override void OnEnable()
        {
            SyncTarget();
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            Restore();
        }

        /// <summary>世界生成期间暂停写玩家状态；由 SkipLayer 在 StartCoroutine 前调用，结束后恢复。</summary>
        internal static void SetSuspended(bool value)
        {
            _suspended = value;
        }

        /// <summary>该 Skills 是否就是被本模块钉住的本体（用于拦 INT 经验，避免流入 CheckForLevelUp 的溢出循环）。</summary>
        internal static bool IsPinned(Skills skills)
        {
            Body body = _body;
            return skills != null && body != null && ReferenceEquals(skills, body.skills);
        }

        private void SyncTarget()
        {
            int value = (int)Math.Round(_targetSetting.Value);
            _target = Math.Max(1, Math.Min(100, value));
        }

        /// <summary>每帧对玩家本体写入目标智力（HandleBody postfix 调用）；值没变就不写。</summary>
        internal static void Apply(Body body)
        {
            if (_suspended) return;

            Skills skills = body.skills;
            if (skills == null) return;

            if (!ReferenceEquals(body, _body))
            {
                _body = body;
                _original = skills.INT;
            }
            else if (skills.INT != _target)
            {
                // 游戏自己改过智力（升级 / Mindwipe）：以新值为恢复点，别拿开启时的旧值覆盖。
                _original = skills.INT;
            }

            if (skills.INT != _target) skills.INT = _target;
        }

        internal static void Restore()
        {
            Body body = _body;
            int original = _original;
            _body = null;

            if (body == null) return;

            try
            {
                Skills skills = body.skills;
                if (skills == null) return;
                // 只有字段仍是本模块写入的值时才回滚；否则保留游戏自己设的值。
                if (skills.INT != _target) return;
                skills.INT = original;
            }
            catch (Exception e)
            {
                MiscLog.Once("IgnoreIntelligence.Restore", e);
            }
        }

        /// <summary>供 AddExp prefix 记录一次「经验被吞」，避免每级刷屏。</summary>
        internal static void LogExpSkipOnce()
        {
            if (_expSkipLogged) return;
            _expSkipLogged = true;
            LivePlugin.Log?.LogInfo("[Misc] IgnoreIntelligence: INT exp blocked while pinned (Skills::CheckForLevelUp overflows at level 42+)");
        }
    }

    /// <summary>Body::Update 每帧调 HandleBody，postfix 对玩家本体写入目标智力。</summary>
    [HarmonyPatch(typeof(Body), "HandleBody")]
    internal static class IgnoreIntelligencePatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance)
        {
            if (!IgnoreIntelligence.Active) return;

            try
            {
                PlayerCamera cam = PlayerCamera.main;
                if (cam == null) return;

                Body player = cam.body;
                if (player == null || !ReferenceEquals(player, __instance)) return;
                if (!player.alive) return;

                IgnoreIntelligence.Apply(player);
            }
            catch (Exception e)
            {
                MiscLog.Once("IgnoreIntelligence.Postfix", e);
            }
        }
    }

    /// <summary>
    /// 拦截 INT 经验：Skills::AddExp 是 Skills::CheckForLevelUp 的唯一调用者（calls 取证），
    /// 而 CheckForLevelUp 在 INT 被钉到 41 级以上时会拿到负阈值并无限自增。
    /// 只拦 player.skills；其他 Body 的经验照常。
    /// </summary>
    [HarmonyPatch(typeof(Skills), "AddExp")]
    internal static class IgnoreIntelligenceExpPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Skills __instance, int stat)
        {
            if (!IgnoreIntelligence.Active) return true;
            if (stat != 2) return true;
            if (!IgnoreIntelligence.IsPinned(__instance)) return true;

            IgnoreIntelligence.LogExpSkipOnce();
            return false;
        }
    }

    /// <summary>
    /// 兜底：GetExperienceForLevel 的 float 累加在第 42 级超过 int.MaxValue，
    /// Mathf.RoundToInt 的 conv.i4 在 Mono 上得到 int.MinValue（cvttsd2si 越界值），会让
    /// Skills::CheckForLevelUp 的 while (xp &gt;= max) 永远成立。这里把非法的负边界修回：
    /// max 用 int.MaxValue（等价于「本级不再升级」），min 用 0（避免 Skills::Setup 把它写进 expINT）。
    /// 正常等级（INT/STR/RES &lt;= 20）永远不会进入这个分支。
    /// </summary>
    [HarmonyPatch(typeof(Skills), "UpdateExpBoundaries")]
    internal static class IgnoreIntelligenceExpBoundaryPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Skills __instance)
        {
            if (__instance == null) return;
            Repair(ref __instance.minSTR, ref __instance.maxSTR);
            Repair(ref __instance.minRES, ref __instance.maxRES);
            Repair(ref __instance.minINT, ref __instance.maxINT);
        }

        private static void Repair(ref int min, ref int max)
        {
            if (min < 0) min = 0;
            if (max < 0) max = int.MaxValue;
        }
    }
}
