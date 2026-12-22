using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 危险组件判定：读组件类型的方法体 IL，判断它「能不能直接伤害玩家」。
    ///
    /// 为什么不用类型白名单：这游戏的陷阱没有共同基类/接口（AsmScan types：旧 8 个 + TurretScript +
    /// StalactiteDropper/PistonScript/CoilScript/SoundCannon/BarbedFence/GroundGlass 全是
    /// UnityEngine.MonoBehaviour），所以「算不算陷阱」只能按行为判，不能按类名判。
    ///
    /// 判据（命中任一即危险，扫根节点 + 全部子物体）：
    ///   · stfld/stsfld 写 Limb::muscleHealth / Limb::skinHealth / Body::consciousness；
    ///   · call/callvirt WorldGeneration::CreateExplosion（地雷一类的爆炸伤害）；
    ///   · call/callvirt TurretScript::Shoot（天花板炮塔/枪雷自己没有伤害字段，走这条共用射线）；
    ///   · call/callvirt Body::Ragdoll（位移/控制类机关：活塞、弹跳板、香蕉草，见 IsDamageCall）。
    ///
    /// IL 证据（AsmScan fld：写入点 = 谁在伤害玩家）：
    ///   BearTrap::OnTriggerEnter2D、FanTrap::OnWillRenderObject、SpikeStabberScript::CheckStab、
    ///   SawbladeScript::OnCollisionEnter2D、CoilScript::Shock、SoundCannon::Update、
    ///   BarbedFence::OnTriggerEnter2D、GroundGlass::OnCollisionEnter2D、DamagingCrate::OnCollisionEnter2D、
    ///   TurretScript::Shoot、LaserDroneScript::FireShot → Limb::muscleHealth / Limb::skinHealth /
    ///   Body::consciousness；MineScript IL_004a / IL_0076 → WorldGeneration::CreateExplosion。
    ///
    /// 预制体证据（UnityPy 直接读 resources.assets 的组件表 + 序列化字段）：
    ///   skullcrusher（碎颅者）= BuildingEntity + StalactiteDropper + DamagingCrate + CircleCollider2D，
    ///     Layer 6 (Ground)，BuildingEntity.id = "skullcrusher"，health = 800；
    ///     DamagingCrate::OnCollisionEnter2D IL_014e 写 Body::consciousness、IL_0165 写 Limb::muscleHealth。
    ///   spikestabber（尖刺）= BuildingEntity + SpikeStabberScript + BoxCollider2D ×2，Layer 6 (Ground)，
    ///     id = "spikestabber"，health = 800；SpikeStabberScript::CheckStab 写三个伤害字段。
    ///
    /// 判据覆盖不到的（由 TrapRules 的两条实例判据补齐，不塞进 IL 规则）：
    ///   · 辐射型陷阱（radbarrel/spentfuel）只写 Body::radiationSickness；写成 IL 规则会把「微量辐射」的
    ///     发光蘑菇也判成陷阱 → 改按剂量阈值判（TrapRules.RadiationSource）；
    ///   · 间歇泉的 GeyserScript 只往世界的液体网格写格子，一个伤害字段都没有 → 按组件补
    ///     （TrapRules.LiquidErupter）。
    /// 副作用（已知且接受）：Ragdoll 这条会让「抓缠草 / 抓握蘑菇」（GrabberPlant）也进陷阱层 —— 它们确实会
    /// 抓住并放倒玩家，属于同一类危险，不算误报。
    ///
    /// 成本：每个「组件类型」只扫一次（Dictionary 缓存），扫描只发生在 0.5s 的陷阱刷新里，不是每帧。
    /// </summary>
    internal static class HazardScan
    {
        private static readonly Dictionary<Type, bool> ByType = new Dictionary<Type, bool>();
        private static readonly OpCode[] OneByte = new OpCode[256];
        private static readonly OpCode[] TwoByte = new OpCode[256];

        // 伤害字段预解析成 FieldInfo 句柄（L23）：字段改名时句柄为 null，TypeDamages 会抛异常走 TrapRules.LegacyHazard，
        // 而不是把「一个字段都认不出」当成「这个类型无害」悄悄返回 false。
        private static readonly FieldInfo LimbMuscleHealth = typeof(Limb).GetField("muscleHealth", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo LimbSkinHealth = typeof(Limb).GetField("skinHealth", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo BodyConsciousness = typeof(Body).GetField("consciousness", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        static HazardScan()
        {
            FieldInfo[] ops = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < ops.Length; i++)
            {
                OpCode op = (OpCode)ops[i].GetValue(null);
                int value = op.Value & 0xFFFF;      // OpCode.Value 是 short：双字节操作码（0xFE01）直接转 int 会是负数
                if (value < 0x100) OneByte[value] = op;
                else if ((value & 0xff00) == 0xfe00) TwoByte[value & 0xff] = op;
            }
        }

        /// <summary>
        /// 物体自己或子物体上是否有组件命中下面的 IL 判据。
        /// 子物体这一条是「老旧机械漏判」的一半原因：香蕉草的 BananaPlantSlip 挂在 slipper 子物体、
        /// 间歇泉的 GeyserScript 挂在 imbouttablow 子物体（UnityPy 读资源包的组件表）；旧实现只
        /// GetComponents&lt;MonoBehaviour&gt;() 扫根节点，这类整类漏掉。另一半是活塞/弹跳板只调 Body::Ragdoll。
        /// 代价：每个 prefab id 只扫一次（TrapRules.HazardOf 按 id 缓存），扫描只发生在 0.5s 的陷阱刷新里。
        /// </summary>
        internal static bool Damages(GameObject go)
        {
            if (go == null) return false;

            MonoBehaviour[] components = go.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < components.Length; i++)
            {
                MonoBehaviour c = components[i];
                if (c == null) continue;
                // 子物体里挂着的「物品」（玩家放的/容器内容）与「受害者本体」（Body/Limb）都不算机关自身：
                // Item::Defibrillate 会写 Limb::skinHealth、Body 自己的 HandleBody 会写 consciousness，
                // 把它们算进来的话，任何摆着物品的建筑都会被当成陷阱（HazardOf 还按 prefab id 缓存，会一直脏）。
                if (c is Body || c is Limb) continue;
                if (c.GetComponent<Item>() != null) continue;
                if (Inspect(c.GetType())) return true;
            }
            return false;
        }

        private static bool Inspect(Type type)
        {
            bool hazard;
            if (ByType.TryGetValue(type, out hazard)) return hazard;

            // H6：异常不写缓存、直接向上抛给 TrapRules.HazardOf —— 那里有 catch 退回 LegacyHazard 旧名单。
            // 旧实现在这里 catch 并 ByType[type] = false，等于把「IL 读不出来」永久记成「这个类型无害」，
            // 让 LegacyHazard 兜底变成死代码。
            hazard = TypeDamages(type);
            ByType[type] = hazard;
            return hazard;
        }

        private static bool TypeDamages(Type type)
        {
            if (LimbMuscleHealth == null || LimbSkinHealth == null || BodyConsciousness == null)
            {
                RenderLog.Once("HazardScan.Fields", new MissingFieldException(
                    "Limb.muscleHealth / Limb.skinHealth / Body.consciousness not found"));
                throw new InvalidOperationException(
                    "HazardScan: damage fields could not be resolved (Limb.muscleHealth / Limb.skinHealth / Body.consciousness)");
            }

            MethodInfo[] methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                                   BindingFlags.Instance | BindingFlags.Static |
                                                   BindingFlags.DeclaredOnly);
            int withBody = 0;
            int readable = 0;
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo method = methods[i];
                MethodBody body;
                try { body = method.GetMethodBody(); }
                catch (Exception e)
                {
                    RenderLog.Once("HazardScan.Body." + type.Name + "." + method.Name, e);
                    continue;
                }
                if (body == null) continue;
                withBody++;

                byte[] il;
                try { il = body.GetILAsByteArray(); }
                catch (Exception e)
                {
                    RenderLog.Once("HazardScan.IL." + type.Name + "." + method.Name, e);
                    continue;
                }
                if (il == null || il.Length == 0) continue;
                readable++;

                if (ScanIl(method.Module, il)) return true;
            }

            // 有方法体但一个都读不出来：不能当作「无害」缓存，抛给 TrapRules 走旧名单兜底。
            if (withBody > 0 && readable == 0)
                throw new InvalidOperationException(
                    "HazardScan: " + type.FullName + " has " + withBody + " method body(ies) but none could be read");
            return false;
        }

        private static bool ScanIl(Module module, byte[] il)
        {
            int pos = 0;
            while (pos < il.Length)
            {
                OpCode op;
                if (il[pos] == 0xFE)
                {
                    if (pos + 1 >= il.Length) return false;
                    op = TwoByte[il[pos + 1]];
                    pos += 2;
                }
                else
                {
                    op = OneByte[il[pos]];
                    pos++;
                }

                int operandPos = pos;
                int size = OperandSize(op, il, operandPos);
                if (size <= 0) size = op.OperandType == OperandType.InlineSwitch ? 4 : 0;
                if (operandPos + size > il.Length) return false;
                pos = operandPos + size;
                if (size == 0) continue;

                if (op.OperandType == OperandType.InlineField)
                {
                    if (IsDamageField(ResolveField(module, BitConverter.ToInt32(il, operandPos)))) return true;
                }
                else if (op.OperandType == OperandType.InlineMethod)
                {
                    if (IsDamageCall(ResolveMethod(module, BitConverter.ToInt32(il, operandPos)))) return true;
                }
            }
            return false;
        }

        private static int OperandSize(OpCode op, byte[] il, int pos)
        {
            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    return 0;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    return 1;
                case OperandType.InlineVar:
                    return 2;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    return 8;
                case OperandType.InlineSwitch:
                    if (pos + 4 > il.Length) return -1;
                    int count = BitConverter.ToInt32(il, pos);
                    return count < 0 || count > 4096 ? -1 : 4 + 4 * count;
                default:
                    return 4;
            }
        }

        private static FieldInfo ResolveField(Module module, int token)
        {
            try { return module.ResolveField(token); }
            catch (Exception) { return null; }
        }

        private static MethodBase ResolveMethod(Module module, int token)
        {
            try { return module.ResolveMethod(token); }
            catch (Exception) { return null; }
        }

        private static bool IsDamageField(FieldInfo field)
        {
            if (field == null) return false;
            // 与预解析的句柄比较（而不是拼字段名字符串）：字段改名在 TypeDamages 入口就会被发现。
            return field.Equals(LimbMuscleHealth) || field.Equals(LimbSkinHealth) || field.Equals(BodyConsciousness);
        }

        private static bool IsDamageCall(MethodBase method)
        {
            if (method == null) return false;
            Type owner = method.DeclaringType;
            if (owner == typeof(WorldGeneration)) return method.Name == "CreateExplosion";
            if (owner == typeof(TurretScript)) return method.Name == "Shoot";
            // 位移/控制类机关没有伤害字段：活塞把带 Rigidbody2D 的 pushy 顶出去、弹跳板把肢体弹飞、
            // 香蕉草把人滑倒，三者都只调 Body::Ragdoll（PistonScript::Update / JumpPadScript::OnCollisionEnter2D
            // IL_0058-0063 / BananaPlantSlip::OnTriggerEnter2D IL_002c-002f）；wiki 把这一类算作陷阱
            // （位移与控制型）。Ragdoll 在程序集里有 40 个调用点，所以只在「该物体的组件」范围内认。
            if (owner == typeof(Body)) return method.Name == "Ragdoll";
            return false;
        }
    }
}
