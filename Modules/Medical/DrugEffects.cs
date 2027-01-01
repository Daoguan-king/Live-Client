using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Player;
using UnityEngine;

namespace Live.Modules.Medical
{
    /// <summary>
    /// 药物效果（Medical 分类）：把 CoUtils 当前生效的计时效果做成可调窗口 + 常驻 HUD。
    ///
    /// 游戏事实（AsmScan 复核当前 Assembly-CSharp.dll；与 SaveEditor/work/decompile/CoUtils.cs 一致）：
    ///   · CoUtils 是 DontDestroyOnLoad 的单例 MonoBehaviour；private Dictionary&lt;string, TimedOpState&gt; activeOps，
    ///     nested CoUtils/TimedOpState 两个 public Single 字段 remaining / maxHad。
    ///   · public Void DoTimedOp(String id, Action operation, Single duration)：id 已存在时只把 duration 加到
    ///     remaining（并抬高 maxHad），不重启协程；否则新建 state 并 StartCoroutine。
    ///   · public Boolean AddDuration(String id, Single delta) / SetDuration(String id, Single duration) /
    ///     ReduceDuration(String id, Single amount) / Stop(String id)；public Single DurationOf / HighestDurationOf。
    ///     四个改时长的公开方法都只改 remaining，且只在「新 remaining &gt; maxHad」时抬高 maxHad —— SetDuration
    ///     不会把 maxHad 改小（所以「设值」= 改剩余，不动上限）。ReduceDuration 把 remaining 钳到 &gt;= 0。
    ///   · Stop(id) 只把 remaining 置 0，条目要等协程下一拍检查循环条件时才 Remove。
    ///   · TimedOperationCoroutine：while (state.remaining &gt; 0) { operation?.Invoke(); yield WaitForSeconds(1);
    ///     state.remaining--; } 然后 activeOps.Remove(id)。IL 里 operation 用 dup / brtrue 空检
    ///     ⇒ 传入 null 安全，只当计时器用（自定义计时效果即走这条）。
    ///   · OnSceneChanged 调 CancelAll()：StopAllCoroutines + activeOps.Clear() ⇒ 切场景/读档时条目会消失，
    ///     所以本模块只做只读快照、冻结表按「SetDuration 返回 false = 条目已不在」自愈，绝不缓存旧行。
    ///
    /// 冻结：协程每拍对 remaining 减 1，且先减再判断循环条件，所以冻结值必须 &gt; 1 秒才能在两次 SetDuration
    /// 之间挺过那一拍（否则 0.4s 的效果会在下一拍被减成负数并被 Remove）。本模块冻结时把保持值抬到至少
    /// FreezeFloorSeconds（1.05s），OnUpdate（以及窗口/HUD 的绘制趟）每帧 SetDuration 写回保持值。
    /// 用户对冻结项做 −10/+10/+60/设值 时同步改冻结保持值（照第三方 frozenOps[id] = num 的做法）；
    /// 停止/全停/关闭模块/切换场景时移除冻结记录。
    ///
    /// 药物入口照第三方参考（_thirdparty/decomp/emb0.decompiled.cs:4435-4461）：给玩家 Body 挂/取
    /// Painkillers / SleepingPills / Antidepressants 组件后加量（opiateAmount / amount / amount）。这些组件不走
    /// CoUtils 计时器，所以不会出现在上方计时效果列表里。
    /// 液体入口照第三方 :4508-4560：LiquidType.onDrink(ml, body) / onHealthUse(ml, limb)，
    /// 与 WaterContainerItem.Drink / ApplyToLimb / Inject 调用的就是同一个回调（后者额外有注射疾病惩罚，此处不模拟）。
    /// </summary>
    public sealed class DrugEffects : ModuleBase
    {
        /// <summary>列表/快照中的一行（只读快照，不持有游戏对象）。</summary>
        internal struct EffectInfo
        {
            internal string Id;
            internal float Remaining;
            internal float Max;
            internal bool Frozen;
        }

        internal enum DrugKind
        {
            Opiates,
            SleepingPills,
            Antidepressants
        }

        /// <summary>冻结时的最小保持值（秒）：见类注释——协程先 remaining-- 再判 &gt; 0，需要保持值 &gt; 1s。</summary>
        internal const float FreezeFloorSeconds = 1.05f;

        /// <summary>自定义计时效果/设值的上限（秒），只防误输入天文数字，不是游戏限制。</summary>
        internal const float MaxCustomSeconds = 86400f;

        /// <summary>最新构造的模块实例（语言重建会重建实例，窗口/HUD 每次绘制时取最新的一份）。</summary>
        internal static DrugEffects Instance { get; private set; }

        private static readonly ModuleLog Log = new ModuleLog("[DrugEffects]");

        /// <summary>CoUtils.activeOps（private Dictionary&lt;string, TimedOpState&gt;）。只读反射，不写字典。</summary>
        private static readonly FieldInfo ActiveOpsField =
            typeof(CoUtils).GetField("activeOps", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>CoUtils._inst（private static）：为 null 时说明游戏还没创建过 CoUtils，不必去触发单例创建。</summary>
        private static readonly FieldInfo InstField =
            typeof(CoUtils).GetField("_inst", BindingFlags.Static | BindingFlags.NonPublic);

        private static Type _stateType;
        private static FieldInfo _remainingField;
        private static FieldInfo _maxHadField;

        /// <summary>id → 冻结期间要写回的 remaining（秒）。</summary>
        private readonly Dictionary<string, float> _frozen = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly DrugEffectsHud _hud = new DrugEffectsHud();
        private bool _fieldWarned;
        private readonly SliderSetting _hudPosX;
        private readonly SliderSetting _hudPosY;

        /// <summary>药物效果 HUD 的位置百分比设置（0–100%，左缘 / 上缘；HUD 拖动时直接写这两个值 → 自动保存）。</summary>
        internal SliderSetting HudPosX => _hudPosX;
        internal SliderSetting HudPosY => _hudPosY;

        public DrugEffects()
        {
            Instance = this;
            Add(new ActionSetting("open", () => L.K("drug_effects_open"), () => DrugEffectsWindow.Instance.Toggle()));
            // HUD 位置：默认 posX=100（贴右，CurrentRect 右缘保留 12*Scale 边距）/ posY=12（屏高 12%），
            // 与旧版右上角摆放同观感。标签复用状态栏 HUD 的「位置 X / 位置 Y」（语义相同：HUD 位置百分比）。
            _hudPosX = Add(new SliderSetting("posX", L.K("statushud_position_x"), 100.0, 0.0, 100.0, 1, "%"));
            _hudPosY = Add(new SliderSetting("posY", L.K("statushud_position_y"), 12.0, 0.0, 100.0, 1, "%"));
            if (ActiveOpsField == null)
                Log.Warn("CoUtils.activeOps 字段不存在：计时效果列表将为空（游戏版本不兼容）");
        }

        public override string Name => "DrugEffects";

        public override string DisplayName => L.K("drug_effects");

        public override string Description => L.K("tooltip_drug_effects");

        public override ModuleCategory Category => ModuleCategory.Medical;

        public override void OnEnable()
        {
            Instance = this;
            _frozen.Clear();
            HudLayer.Register(_hud);
            // 只在游戏内（玩家已生成）启用时自动打开窗口；启动时 ConfigStore 恢复 enables 时
            // PlayerCamera.main / body 还不存在，不弹窗（否则每次开游戏都先蹦出这个窗口）。
            // 启动后想打开窗口：展开本模块点「打开 / 收起药物效果窗口」。
            // 配置恢复（启动 / 语言切换重建）不弹窗：只有用户手动启用（且玩家已生成）时才自动打开。
            PlayerCamera cam = PlayerCamera.main;
            if (!ModuleBase.RestoringFromConfig && cam != null && cam.body != null) DrugEffectsWindow.Instance.Open();
        }

        public override void OnDisable()
        {
            DrugEffectsWindow.Instance.Close();
            HudLayer.Unregister(_hud);
            _frozen.Clear();
        }

        public override void OnUpdate()
        {
            ApplyFreeze();
        }

        // ───────────────────────────── 读取 ─────────────────────────────

        private static CoUtils CurrentUtil(bool create)
        {
            try
            {
                if (InstField != null)
                {
                    CoUtils existing = InstField.GetValue(null) as CoUtils;
                    if (existing != null) return existing;
                    if (!create) return null;   // 还没创建 = 没有任何计时效果；不为了读快照去触发单例
                }
            }
            catch (Exception e) { Log.Once("DrugEffects.InstField", e); }
            return create ? CoUtils.instance : null;
        }

        private static bool EnsureStateFields(Type type)
        {
            if (type == null) return false;
            if (_stateType == type && _remainingField != null && _maxHadField != null) return true;
            FieldInfo remaining = type.GetField("remaining", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo maxHad = type.GetField("maxHad", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (remaining == null || maxHad == null) return false;
            if (remaining.FieldType != typeof(float) || maxHad.FieldType != typeof(float)) return false;
            _stateType = type;
            _remainingField = remaining;
            _maxHadField = maxHad;
            return true;
        }

        /// <summary>
        /// 只读快照：把 activeOps 里每个条目取成 (id, remaining, maxHad, frozen)。
        /// 冻结中的条目用冻结保持值作为显示剩余（协程在两帧之间可能刚把它减了 1）。
        /// 不创建 CoUtils、不改任何游戏状态；任何反射失败只记一次日志并返回空列表。
        /// </summary>
        internal bool Snapshot(List<EffectInfo> into)
        {
            if (into == null) return false;
            into.Clear();
            if (ActiveOpsField == null) { WarnFieldOnce(); return false; }

            try
            {
                CoUtils util = CurrentUtil(false);
                if (util == null) return true;
                IDictionary dict = ActiveOpsField.GetValue(util) as IDictionary;
                if (dict == null) { WarnFieldOnce(); return false; }

                foreach (DictionaryEntry entry in dict)
                {
                    string id = entry.Key as string;
                    object state = entry.Value;
                    if (id == null || state == null) continue;
                    if (!EnsureStateFields(state.GetType())) { WarnFieldOnce(); continue; }

                    float remaining = (float)_remainingField.GetValue(state);
                    float max = (float)_maxHadField.GetValue(state);
                    if (float.IsNaN(remaining)) remaining = 0f;
                    if (float.IsNaN(max) || max < 0f) max = 0f;

                    float held;
                    bool frozen = _frozen.TryGetValue(id, out held);
                    if (frozen) remaining = held;
                    into.Add(new EffectInfo { Id = id, Remaining = remaining, Max = max, Frozen = frozen });
                }
                return true;
            }
            catch (Exception e)
            {
                Log.Once("DrugEffects.Snapshot", e);
                return false;
            }
        }

        private void WarnFieldOnce()
        {
            if (_fieldWarned) return;
            _fieldWarned = true;
            Log.Warn("CoUtils.activeOps 读取失败：计时效果列表为空（字段缺失或类型不符）");
        }

        // ───────────────────────────── 冻结 ─────────────────────────────

        internal bool IsFrozen(string id) => !string.IsNullOrEmpty(id) && _frozen.ContainsKey(id);

        /// <summary>
        /// 每帧把冻结项的 remaining 写回保持值（只走公开 SetDuration）。
        /// SetDuration 返回 false ⇒ 该 id 已不在 activeOps（自然到时 / Stop / 切场景 CancelAll）⇒ 丢弃冻结记录。
        /// </summary>
        internal void ApplyFreeze()
        {
            if (_frozen.Count == 0) return;
            CoUtils util = CurrentUtil(false);
            if (util == null) { _frozen.Clear(); return; }

            List<string> gone = null;
            foreach (KeyValuePair<string, float> pair in _frozen)
            {
                if (!util.SetDuration(pair.Key, pair.Value))
                {
                    if (gone == null) gone = new List<string>();
                    gone.Add(pair.Key);
                }
            }
            if (gone != null)
                for (int i = 0; i < gone.Count; i++) _frozen.Remove(gone[i]);
        }

        /// <summary>冻结一条效果：保持值 = max(1.05s, 当前剩余)，立即写一次并记入冻结表。</summary>
        internal bool Freeze(string id, float remaining)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (float.IsNaN(remaining) || remaining <= 0f) return false;

            float held = Mathf.Max(FreezeFloorSeconds, remaining);
            _frozen[id] = held;
            CoUtils util = CurrentUtil(true);
            if (util == null || !util.SetDuration(id, held))
            {
                _frozen.Remove(id);
                return false;
            }
            return true;
        }

        internal void Unfreeze(string id)
        {
            if (!string.IsNullOrEmpty(id)) _frozen.Remove(id);
        }

        internal int FreezeAll()
        {
            List<EffectInfo> rows = new List<EffectInfo>();
            Snapshot(rows);
            int count = 0;
            for (int i = 0; i < rows.Count; i++)
                if (Freeze(rows[i].Id, rows[i].Remaining)) count++;
            return count;
        }

        internal int UnfreezeAll()
        {
            int count = _frozen.Count;
            _frozen.Clear();
            return count;
        }

        // ───────────────────────────── 调整 ─────────────────────────────

        /// <summary>−10 / +10 / +60：正数走 AddDuration，负数走 ReduceDuration（后者把 remaining 钳到 0 以上）。</summary>
        internal bool Adjust(string id, float delta)
        {
            if (string.IsNullOrEmpty(id) || delta == 0f) return false;
            CoUtils util = CurrentUtil(true);
            if (util == null) return false;

            // 冻结项不能先走 ReduceDuration 再靠下一帧写回：协程可能在两帧之间把临时的低值减到 &lt;= 0 并移除条目。
            // 所以冻结项直接按「保持值 + delta」一次 SetDuration 到最终值（同样是公开方法，不碰字典内部）。
            float held;
            if (_frozen.TryGetValue(id, out held))
            {
                float next = held + delta;
                if (next <= 0f) { _frozen.Remove(id); return util.Stop(id); }
                next = Mathf.Max(FreezeFloorSeconds, next);
                if (!util.SetDuration(id, next)) { _frozen.Remove(id); return false; }
                _frozen[id] = next;
                return true;
            }

            // 非冻结项：正数 AddDuration；负数 ReduceDuration（remaining 钳到 &gt;= 0，可能让协程下一拍移除条目）。
            bool ok = delta > 0f ? util.AddDuration(id, delta) : util.ReduceDuration(id, -delta);
            if (!ok) _frozen.Remove(id);
            return ok;
        }

        /// <summary>
        /// 设值：只把 remaining 设成 seconds（SetDuration）；maxHad 只会被抬高、不会被改小（见类注释）。
        /// seconds &lt;= 0 视为停止；冻结中的条目同步把保持值改成 seconds（下限 FreezeFloorSeconds）。
        /// </summary>
        internal bool SetRemaining(string id, float seconds)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (float.IsNaN(seconds) || float.IsInfinity(seconds)) return false;
            if (seconds < 0f) seconds = 0f;
            if (seconds > MaxCustomSeconds) seconds = MaxCustomSeconds;

            CoUtils util = CurrentUtil(true);
            if (util == null) return false;

            if (seconds <= 0f)
            {
                _frozen.Remove(id);
                return util.Stop(id);
            }

            // 冻结中：一次把值定到「不低于 FreezeFloorSeconds」并同步保持值，避免先写低值、协程同帧把条目减没。
            bool frozen = _frozen.ContainsKey(id);
            if (frozen) seconds = Mathf.Max(FreezeFloorSeconds, seconds);

            if (!util.SetDuration(id, seconds))
            {
                _frozen.Remove(id);
                return false;
            }

            if (frozen) _frozen[id] = seconds;
            return true;
        }

        internal int AdjustAll(float delta)
        {
            CoUtils util = CurrentUtil(true);
            if (util == null) return 0;
            List<EffectInfo> rows = new List<EffectInfo>();
            Snapshot(rows);

            int count = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                string id = rows[i].Id;
                if (delta >= 0f)
                {
                    if (!util.AddDuration(id, delta)) continue;
                    float held;
                    if (_frozen.TryGetValue(id, out held)) _frozen[id] = held + delta;
                    count++;
                }
                else if (Adjust(id, delta)) count++;
            }
            return count;
        }

        /// <summary>停止一条：先从冻结表移除（否则下一帧 ApplyFreeze 会把 remaining 又写回 &gt; 0），再走公开 Stop。</summary>
        internal bool StopEffect(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            _frozen.Remove(id);
            CoUtils util = CurrentUtil(true);
            return util != null && util.Stop(id);
        }

        internal int StopAll()
        {
            _frozen.Clear();
            CoUtils util = CurrentUtil(true);
            if (util == null) return 0;
            List<EffectInfo> rows = new List<EffectInfo>();
            Snapshot(rows);
            int count = 0;
            for (int i = 0; i < rows.Count; i++)
                if (util.Stop(rows[i].Id)) count++;
            return count;
        }

        /// <summary>
        /// 自定义/添加计时效果：CoUtils.DoTimedOp(id, null, seconds)。operation 传 null（协程空检安全）。
        /// id 已存在时 DoTimedOp 只把 seconds 加到 remaining、不启动新协程也不替换原 operation；
        /// 若该 id 正在冻结，同步把冻结保持值也加长，避免被下一帧 ApplyFreeze 覆盖掉。
        /// </summary>
        internal bool AddCustom(string id, float seconds)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (float.IsNaN(seconds) || float.IsInfinity(seconds) || seconds <= 0f) return false;
            if (seconds > MaxCustomSeconds) seconds = MaxCustomSeconds;

            CoUtils util = CurrentUtil(true);
            if (util == null) return false;
            try
            {
                util.DoTimedOp(id, null, seconds);
            }
            catch (Exception e)
            {
                Log.Once("DrugEffects.AddCustom", e);
                return false;
            }

            float held;
            if (_frozen.TryGetValue(id, out held)) _frozen[id] = held + seconds;
            return true;
        }

        // ───────────────────────────── 药物组件入口 ─────────────────────────────

        /// <summary>
        /// 照第三方参考给玩家身体加/加量药物组件：阿片类 +40 → Painkillers.opiateAmount；
        /// 安眠药 +300 → SleepingPills.amount；抗抑郁药 +100 → Antidepressants.amount（字段名已 AsmScan 核对）。
        /// 组件不存在时 AddComponent 到玩家 Body 的 GameObject（组件 Awake 里 GetComponent&lt;Body&gt;()）。
        /// </summary>
        internal bool AddDrug(DrugKind kind)
        {
            Body body = PlayerUtil.PlayerBody;
            if (body == null) return false;
            try
            {
                switch (kind)
                {
                    case DrugKind.Opiates:
                        Painkillers painkillers = GetOrAdd<Painkillers>(body);
                        if (painkillers == null) return false;
                        painkillers.opiateAmount += 40f;
                        return true;
                    case DrugKind.SleepingPills:
                        SleepingPills pills = GetOrAdd<SleepingPills>(body);
                        if (pills == null) return false;
                        pills.amount += 300f;
                        return true;
                    case DrugKind.Antidepressants:
                        Antidepressants antidepressants = GetOrAdd<Antidepressants>(body);
                        if (antidepressants == null) return false;
                        antidepressants.amount += 100f;
                        return true;
                }
            }
            catch (Exception e)
            {
                Log.Once("DrugEffects.AddDrug." + kind, e);
            }
            return false;
        }

        private static T GetOrAdd<T>(Body body) where T : Component
        {
            T component = body.GetComponent<T>();
            if (component == null) component = body.gameObject.AddComponent<T>();
            return component;
        }

        // ───────────────────────────── 液体入口 ─────────────────────────────

        /// <summary>喝：与 WaterContainerItem.Drink 同一回调 LiquidType.onDrink(ml, body)。</summary>
        internal bool DrinkLiquid(LiquidType type, float ml)
        {
            if (type == null || type.onDrink == null || ml <= 0f) return false;
            Body body = PlayerUtil.PlayerBody;
            if (body == null) return false;
            try
            {
                type.onDrink.Invoke(ml, body);
                return true;
            }
            catch (Exception e)
            {
                Log.Once("DrugEffects.DrinkLiquid", e);
                return false;
            }
        }

        /// <summary>
        /// 对肢体用：与 WaterContainerItem.ApplyToLimb / Inject 同一回调 LiquidType.onHealthUse(ml, limb)。
        /// 第三方参考同样只判 onHealthUse != null 就调用；注射疾病惩罚（injectionSickness）属于 Inject 自己，这里不模拟。
        /// </summary>
        internal bool UseLiquidOnLimb(LiquidType type, float ml, Limb limb)
        {
            if (type == null || type.onHealthUse == null || limb == null || ml <= 0f) return false;
            try
            {
                type.onHealthUse.Invoke(ml, limb);
                return true;
            }
            catch (Exception e)
            {
                Log.Once("DrugEffects.UseLiquidOnLimb", e);
                return false;
            }
        }
    }
}
