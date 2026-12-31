using System;
using System.Collections.Generic;
using System.Reflection;

namespace Live.Modules.Player
{
    /// <summary>表里声明的目标类型。写入器拿它和 FieldInfo.FieldType 对账：对不上就记警告并跳过该字段。</summary>
    internal enum BodyFieldKind
    {
        Single,
        Boolean,
    }

    /// <summary>
    /// 躯干字段表的一行。字段名的唯一出处：写入器按 Name 反射取值赋值，方法体里不再逐个硬写 body.xxx。
    /// 语义变了只改这张表的期望值；游戏改名/改类型由 Resolve/ExpectedType 对账拦住，只跳过该字段并记警告。
    /// </summary>
    internal sealed class BodyFieldRow
    {
        private readonly float _number;
        private readonly bool _flag;
        private FieldInfo _resolved;

        private BodyFieldRow(string name, BodyFieldKind kind, float number, bool flag, bool onlyWhenAlive)
        {
            Name = name;
            Kind = kind;
            OnlyWhenAlive = onlyWhenAlive;
            _number = number;
            _flag = flag;
        }

        /// <summary>Body 上的字段名（反射用）。</summary>
        public string Name { get; }

        public BodyFieldKind Kind { get; }

        /// <summary>
        /// 只在玩家存活时写：Body::alive 就是「脑健康 &gt; 0」，死亡时把脑健康写回 100
        /// 会把尸体判定翻回「活着」——正是审计点名的「活着但数值荒谬」存档。
        /// </summary>
        public bool OnlyWhenAlive { get; }

        /// <summary>表里声明的目标类型（Single = float，Boolean = bool）。</summary>
        public System.Type ExpectedType => Kind == BodyFieldKind.Single ? typeof(float) : typeof(bool);

        public static BodyFieldRow Single(string name, float value, bool onlyWhenAlive = true)
        {
            return new BodyFieldRow(name, BodyFieldKind.Single, value, false, onlyWhenAlive);
        }

        public static BodyFieldRow Boolean(string name, bool value, bool onlyWhenAlive = true)
        {
            return new BodyFieldRow(name, BodyFieldKind.Boolean, 0f, value, onlyWhenAlive);
        }

        /// <summary>解析并缓存 Body 上的同名字段；不存在则返回 null，由写入器记警告并跳过。</summary>
        public FieldInfo Resolve()
        {
            if (_resolved == null)
                _resolved = typeof(Body).GetField(Name, BindingFlags.Instance | BindingFlags.Public);
            return _resolved;
        }

        /// <summary>FieldInfo.SetValue 只吃 object，这里把 float/bool 装箱一次（一次性模块，21 个盒子可忽略）。</summary>
        public object TargetValue => Kind == BodyFieldKind.Single ? (object)_number : _flag;
    }

    /// <summary>一次写入的结果：声明 M 行、实际写入 N 行、跳过了哪些。</summary>
    internal readonly struct BodyFieldReport
    {
        private readonly List<string> _skipped;

        public BodyFieldReport(int declared, int written, List<string> skipped)
        {
            Declared = declared;
            Written = written;
            _skipped = skipped;
        }

        public int Declared { get; }

        public int Written { get; }

        public int Skipped => _skipped == null ? 0 : _skipped.Count;

        public string SkippedNames => _skipped == null ? "" : string.Join(", ", _skipped.ToArray());
    }

    /// <summary>
    /// 躯干伤势/生命体征字段的唯一写入器。反射解析集中在这里；字段名只出现在下面这张表里一次。
    /// </summary>
    internal static class BodyFields
    {
        /// <summary>
        /// 21 个伤/生命体征字段。值对齐游戏自己的 Body::Heal(false) 对躯干的 stfld 清单；
        /// 常规数值与身体状态（饥饿/口渴/体温/体重/精力/心情/毒素/休克/气压伤/药物计时器…）不在这张表里，即不写。
        /// 辐射病（表里第 14 行）算伤：它持续扣脑/血/皮肤，自愈仅 0.033/s（100 点约 50 分钟）。
        /// </summary>
        private static readonly BodyFieldRow[] Table =
        {
            BodyFieldRow.Single("brainHealth", 100f),
            BodyFieldRow.Single("bloodVolume", 100f),
            BodyFieldRow.Single("bloodOxygen", 100f),
            BodyFieldRow.Single("bloodPressure", 120f),
            BodyFieldRow.Single("heartRate", 70f),
            BodyFieldRow.Single("bloodVesselSize", 1f),
            BodyFieldRow.Single("bloodViscosity", 0f),
            BodyFieldRow.Single("respiratoryRate", 100f),
            BodyFieldRow.Single("strokeAmount", 0f),
            BodyFieldRow.Boolean("hasPulmonaryEmbolism", false),
            BodyFieldRow.Single("fibrillationProgress", 0f),
            BodyFieldRow.Single("septicShock", 0f),
            BodyFieldRow.Single("sicknessAmount", 0f),
            BodyFieldRow.Single("radiationSickness", 0f),
            BodyFieldRow.Single("internalBleeding", 0f),
            BodyFieldRow.Single("hemothorax", 0f),
            BodyFieldRow.Single("traumaAmount", 0f),
            BodyFieldRow.Single("hearingLoss", 0f),
            BodyFieldRow.Single("clawHealth", 100f),
            BodyFieldRow.Boolean("disfigured", false),
            BodyFieldRow.Boolean("eyeGone", false),
            BodyFieldRow.Boolean("bothEyesGone", false),
        };

        /// <summary>
        /// 表本身（只读用途）：需要「按这张表逐字段生成编辑行」的地方（如人生修改器）直接读这里，
        /// 而不是反射私有静态字段——反射在表被改名时是静默失败，编译期能抓到的才是对的。
        /// </summary>
        internal static BodyFieldRow[] Rows => Table;

        /// <summary>
        /// 按表写一遍并返回报告。死亡/未生成一律不写（未生成是 body 为 null，玩家死亡由 OnlyWhenAlive 拒绝）。
        /// 失败只跳字段：缺字段、类型不符各记一条警告，单个字段写抛异常也只记一次并继续，从不整模块放弃。
        /// </summary>
        public static BodyFieldReport Apply(Body body)
        {
            bool alive = body != null && body.alive;
            List<string> skipped = null;
            int written = 0;

            for (int i = 0; i < Table.Length; i++)
            {
                BodyFieldRow row = Table[i];
                if (!alive && row.OnlyWhenAlive)
                {
                    AddSkipped(ref skipped, row.Name);
                    continue;
                }

                FieldInfo field = row.Resolve();
                if (field == null)
                {
                    Warn("字段 " + row.Name + " 在 Body 上不存在，已跳过（游戏改名？）");
                    AddSkipped(ref skipped, row.Name);
                    continue;
                }

                if (field.FieldType != row.ExpectedType)
                {
                    Warn("字段 " + row.Name + " 类型不符：表里是 " + row.ExpectedType.Name + "，Body 上是 " + field.FieldType.Name + "，已跳过");
                    AddSkipped(ref skipped, row.Name);
                    continue;
                }

                try
                {
                    field.SetValue(body, row.TargetValue);
                    written++;
                }
                catch (Exception e)
                {
                    PlayerLog.Once("Immortal.Field." + row.Name, e);
                    AddSkipped(ref skipped, row.Name);
                }
            }

            return new BodyFieldReport(Table.Length, written, skipped);
        }

        private static void AddSkipped(ref List<string> skipped, string name)
        {
            if (skipped == null) skipped = new List<string>();
            skipped.Add(name);
        }

        private static void Warn(string message)
        {
            LivePlugin.Log?.LogWarning("[Player] Immortal: " + message);
        }
    }
}
