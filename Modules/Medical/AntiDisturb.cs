using System;
using System.Collections;
using HarmonyLib;
using Live.Core;
using Live.Modules.Player;

namespace Live.Modules.Medical
{
    /// <summary>
    /// 抗干扰：脑组织完整度低于 90% 之后，游戏会随机把「画面镜像 + 移动方向取反」抖起来。
    /// AsmScan 复核（Assembly-CSharp.dll）：只有一条写链，所以一处拦截就能全关。
    ///
    ///   · 唯一写方：Body/&lt;BrainControlReverse&gt;d__428::MoveNext
    ///       IL_0040-0042  ldc.i4.1 → stfld Body::reversedControls（开）
    ///       IL_0071-0073  ldc.i4.0 → stfld Body::reversedControls（关）
    ///     [fld "Body::reversedControls"] 全程序集只有 4 条访问：1 条 WRITE（上）＋3 条 read，
    ///     所以「这个协程不产生」就等于该布尔永远为 false。
    ///   · 三个读点就是「画面/操作翻转」本身：
    ///       Body::Update IL_0007-001b                     ldfld reversedControls → Vector2::op_UnaryNegation(moveDir)
    ///                                                     → stfld moveDir ⇒ 操作方向每帧取反一次
    ///       PlayerCamera::HandleScreenShaders IL_0798/07a3 ldstr "_FlipScreen" + ldfld reversedControls
    ///                                                     → Material::SetFloat ⇒ bonusPass 全屏镜像
    ///       PlayerCamera::HandleInput                     蹲/站键位互换（同一布尔）
    ///   · 启动点共 4 处，全部是字符串 StartCoroutine("BrainControlReverse")，方法体只有一个 ⇒ 一处前缀全覆盖：
    ///       Body::HandlePeriodicChecks（brainHealth &lt; 90 且 random &gt; brainHealth*0.01 且 &lt; 0.8）、
    ///       Item/&lt;&gt;c::&lt;SetupItems&gt;b__43_150、Liquids::HighGradeStimulantStep、Liquids::LowGradeStimulantStep
    ///   · 拦截方式：前缀塞一个空的 IEnumerator 并 return false ⇒ StartCoroutine(string) 拿到的是
    ///     一个立刻结束的协程（不会拿到 null 而抛 ArgumentNullException），原协程一次 MoveNext 都不跑。
    ///
    /// 默认关闭；开启后从下一帧起不再镜像/反向，开启前已经在抖的那一轮由 OnUpdate 兜底收敛。
    /// </summary>
    public sealed class AntiDisturb : ModuleBase
    {
        internal static bool Active;

        private static readonly ModuleLog Log = new ModuleLog("[Medical]");

        public override string Name => "AntiDisturb";

        public override string DisplayName => L.K("antidisturb");

        public override string Description => L.K("tooltip_antidisturb");

        public override ModuleCategory Category => ModuleCategory.Medical;

        public override void OnEnable()
        {
            Active = true;
            Clear();   // 开启前就已启动的那一轮：立刻扶正，不等它自己抖完
        }

        public override void OnUpdate()
        {
            // 兜底：协程若启动于本次开启之前会继续跑完（最多 12 轮）。只有真为 true 才写，
            // 正常情况每帧只是一次布尔读。
            Clear();
        }

        public override void OnDisable() => Active = false;

        private static void Clear()
        {
            try
            {
                Body body = PlayerUtil.PlayerBody;
                if (body == null || !body.reversedControls) return;
                body.reversedControls = false;
            }
            catch (Exception e)
            {
                Log.Once("AntiDisturb.Clear", e);
            }
        }
    }

    [HarmonyPatch(typeof(Body), "BrainControlReverse")]
    internal static class AntiDisturbPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(ref IEnumerator __result)
        {
            if (!AntiDisturb.Active) return true;

            __result = Empty();
            return false;
        }

        private static IEnumerator Empty()
        {
            yield break;
        }
    }
}
