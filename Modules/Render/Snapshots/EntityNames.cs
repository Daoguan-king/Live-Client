using System;
using System.Reflection;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 全部取名逻辑：每个快照层写进 Entity.Label 的字符串都出自这里（层只负责扫位置，不负责取名）。
    /// 名字来源逐条对应游戏自己的实现，证据链见各方法上的注释。
    /// </summary>
    internal static class EntityNames
    {
        /// <summary>
        /// 标签里最多列几行效果名（一颗水晶可有 1..17 个效果）。超出部分折叠成一行「… +N 种」，
        /// **不截断任何名字**：Esp 的标签改成多行绘制，每行单独 Fit，长中文名（「不稳定」「温度异常」）
        /// 不会再被逐字切掉。8 行 × 行高 ≈ 上限，标签宽仍是 170px。
        /// </summary>
        private const int MaxCrystalEffectLines = 8;

        /// <summary>effects 是 private List&lt;CrystalEffect&gt;（AsmScan members CrystalBehaviour）：反射读列表，0.5s 一次。</summary>
        private static readonly FieldInfo CrystalEffectsField =
            typeof(CrystalBehaviour).GetField("effects", BindingFlags.Instance | BindingFlags.NonPublic);

        private static bool _effectsFieldReported;

        internal static string CrystalEffects(CrystalBehaviour crystal)
        {
            if (CrystalEffectsField == null)
            {
                if (!_effectsFieldReported)
                {
                    _effectsFieldReported = true;
                    RenderLog.Once("EntityCache.CrystalEffectsField", new MissingFieldException("CrystalBehaviour.effects"));
                }
                return string.Empty;
            }

            string text = string.Empty;
            try
            {
                System.Collections.IList effects = CrystalEffectsField.GetValue(crystal) as System.Collections.IList;
                if (effects == null) return string.Empty;

                int named = 0;
                for (int i = 0; i < effects.Count; i++)
                {
                    object effect = effects[i];
                    if (effect == null) continue;
                    string part = CrystalEffectName(effect.GetType());
                    if (part.Length == 0) continue;

                    named++;
                    if (named > MaxCrystalEffectLines) continue;      // 先只数，最后补一行「… +N 种」
                    text = text.Length == 0 ? part : text + "\n" + part;
                }
                if (named > MaxCrystalEffectLines) text += L.T("\n… +" + (named - MaxCrystalEffectLines) + " 种", "\n… +" + (named - MaxCrystalEffectLines) + " more");
            }
            catch (Exception e) { RenderLog.Once("EntityCache.CrystalEffects", e); }
            return text;
        }

        /// <summary>
        /// 与 CrystalBehaviour::OnUse IL_0066-0082 同一套取名：Locale::GetBuilding(类型名小写)。
        /// 注意 Locale::GetString IL_0058 在词典查不到时**返回 key 本身**（不是空串），所以「结果等于 key」
        /// 才代表没有本地化名；这时用去掉 Crystal 前缀的类型名，避免标签里出现 "crystalxxx"。
        /// </summary>
        private static string CrystalEffectName(Type type)
        {
            string key = type.Name.ToLowerInvariant();
            try
            {
                string name = ItemNames.Strip(Locale.GetBuilding(key));
                if (name.Length > 0 && !string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) return name;
            }
            catch (Exception e) { RenderLog.Once("EntityCache.CrystalEffectName", e); }

            return key.StartsWith("crystal", StringComparison.Ordinal) ? type.Name.Substring(7) : type.Name;
        }

        /// <summary>生物显示名：BuildingEntity::fullName（Locale::GetBuilding 的结果），空则回查 id，最后才退 prefab 名。
        /// 商人先走游戏自己的物种名（见 TraderLabel）：否则 fullName 只会给出 zh-CN.json:830 的通用「幸存者」。</summary>
        internal static string BuildingLabel(BuildingEntity bld)
        {
            TraderScript trader = bld.GetComponent<TraderScript>();
            if (trader != null) return TraderLabel(trader);

            string name = ItemNames.Strip(bld.fullName);
            if (name.Length > 0) return name;

            try
            {
                if (!string.IsNullOrEmpty(bld.id))
                {
                    name = ItemNames.Strip(Locale.GetBuilding(bld.id));
                    if (name.Length > 0) return name;
                }
            }
            catch (Exception e) { RenderLog.Once("EntityCache.BuildingLabel", e); }

            return bld.gameObject == null ? string.Empty : bld.gameObject.name;
        }

        internal static string ItemLabel(Item item)
        {
            // 与 ESP 共用同一套名字来源：label（改名）→ ItemInfo.fullName（本地化）→ prefab 名兜底，剥掉富文本。
            return ItemNames.Of(item);
        }

        /// <summary>
        /// 身份细分靠挂载的脚本类型判定（它们都是独立 MonoBehaviour，不是 Body 子类）。
        /// 名字顺序：守卫 / 蜘蛛（模组合成名）→ 商人（游戏自己的物种名）→ BuildingEntity::fullName
        /// →「幸存者 A/B/C」这类稳定标签。**绝不回落 prefab 名**：prefab 名是 "trader1(Clone)" 这种英文
        /// 且带 (Clone)，既不是游戏内显示名，也会在关注列表里露出来。
        /// </summary>
        internal static string BodyLabel(Body body)
        {
            if (body.GetComponent<GuardScript>() != null) return L.K("guard");
            if (body.GetComponent<SpiderHandler>() != null) return L.K("spider");

            TraderScript trader = body.GetComponent<TraderScript>();
            if (trader != null) return TraderLabel(trader);

            BuildingEntity bld = body.GetComponent<BuildingEntity>();
            if (bld != null)
            {
                string named = ItemNames.Strip(bld.fullName);
                if (named.Length > 0) return named;
            }

            GameObject go = body.gameObject;
            return L.K("survivor") + StableLetter(go == null ? null : go.name);
        }

        /// <summary>
        /// 物种表 = 游戏自己的商人命名表。证据链：
        ///   · PlayerCamera::TraderIndexToLocaleName IL_0007-0047 读 TraderScript::character，用 switch
        ///     把 0/1/2/3 分别映射成 "experiment"/"milky"/"dune"/"roza"；
        ///   · PlayerCamera::ToggleTradeMenu IL_018d-01a0 把结果交给 Locale::GetOther 填 traderNameText，
        ///     IL_01d8 再拼 "traderdsc" 取描述 —— 所以游戏内商人名 = Locale.GetOther(这张表的键)；
        ///   · Lang/zh-CN.json:1527-1532 的 other 段就是 experiment="Experiment"、milky="Milky"、
        ///     dune="Dune"（另有 experimenttraderdsc / milkytraderdsc / dunetraderdsc 描述）。
        /// </summary>
        private static readonly string[] SpeciesKeys = { "experiment", "milky", "dune", "roza" };

        /// <summary>character / charType → 本地化物种名；表外的取值返回空串（调用方再退合成标签）。</summary>
        private static string SpeciesName(int index)
        {
            if (index < 0 || index >= SpeciesKeys.Length) return string.Empty;

            string key = SpeciesKeys[index];
            try
            {
                string name = ItemNames.Strip(Locale.GetOther(key));
                // Locale::GetString IL_003c-0041 在词典里查不到时**返回键本身**，所以「等于键」才代表没有本地化名。
                if (name.Length > 0 && !string.Equals(name, key, StringComparison.Ordinal)) return name;
            }
            catch (Exception e) { RenderLog.Once("EntityCache.SpeciesName", e); }

            return key.Substring(0, 1).ToUpperInvariant() + key.Substring(1);
        }

        private static string TraderLabel(TraderScript trader)
        {
            string species = trader == null ? string.Empty : SpeciesName(trader.character);
            return species.Length > 0 ? species : L.K("trader");
        }

        /// <summary>
        /// 稳定标签的字母：prefab 名尾号优先（trader1→A、trader2→B、trader3→C），没有尾号时用名字哈希取
        /// A..Z。只依赖 prefab 名，因此同一个 prefab 的实例永远是同一个字母，不会每 0.5s 跳变。
        /// </summary>
        private static string StableLetter(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return "?";

            int last = prefabName.Length - 1;
            while (last >= 0 && !char.IsDigit(prefabName[last])) last--;

            int index = -1;
            if (last >= 0)
            {
                int first = last;
                while (first > 0 && char.IsDigit(prefabName[first - 1])) first--;
                int number;
                if (int.TryParse(prefabName.Substring(first, last - first + 1), out number) && number > 0)
                    index = number - 1;
            }
            if (index < 0) index = prefabName.GetHashCode() & 0x7fffffff;   // int.MinValue 会让 Math.Abs 抛溢出

            return ((char)('A' + index % 26)).ToString();
        }

        /// <summary>
        /// 陷阱显示名。BuildingEntity::id 就是预制体名（UnityPy 读 resources.assets 的序列化字段：
        /// spikestabber 的 id 正是 "spikestabber"，skullcrusher 的 id 正是 "skullcrusher"），
        /// 所以旧装置按 id 给固定中文名（游戏给它们的本地化名大多是「老旧机械」，没信息量），
        /// 其余一律用 BuildingEntity::fullName（= Locale::GetBuilding(id)，BuildingEntity::Start IL_002d-0039）。
        /// zh-CN.json 里被本地化成「老旧机械」的 id 一共 5 个：beartrap(650)、piston(670)、jumppad(720)、
        /// spikestabber(787)、fan(792)；这 5 个全部在这里按 id 给出实际名字，否则玩家看到的永远是「老旧机械」。
        /// </summary>
        internal static string TrapLabel(BuildingEntity bld)
        {
            // 冷冻无人机先按**组件**判身份，不按名字/精灵 —— 它会伪装成物资箱：
            //   · 预制体 laserdrone（resources.assets，GO 3706/4439，layer 6）= Transform + SpriteRenderer +
            //     BuildingEntity(id "laserdrone", health 2000) + PolygonCollider2D + Rigidbody2D +
            //     LaserDroneScript + LookTarget；序列化实测 hidden=1、open=0 —— 开局就是「物资箱」的样子，
            //     因为 id "laserdrone" 的官方本地化名正是 zh-CN.json:666「物资箱」(EN.json:666 "Container crate")。
            //   · LaserDroneScript::Open IL_0009-0076 才现出真身：render.sprite = openSprite（换精灵）、
            //     BuildingEntity::fullName = Locale.GetBuilding("laserdrone2") = zh-CN.json:668「冷冻无人机」
            //     (EN.json:668 "Cryo-drone")、description = "laserdronedsc2"；Open 由 Update IL_01f4-0257
            //     在玩家靠近时调用，Close()（IL_01b0）既不还原精灵也不还原 fullName。
            //   ⇒ 若按 fullName/精灵取名，玩家不在附近时这里会显示成「物资箱」；按组件判定则永远显示真实身份。
            if (bld.GetComponent<LaserDroneScript>() != null) return L.K("laser_drone");

            switch (bld.id)
            {
                case "landmine": return L.K("mine");
                case "beartrap": return L.K("bear_trap");
                case "fan": return L.K("fan");
                case "spikestabber": return L.K("spikes");
                case "ceilingturret": return L.K("ceiling_turret");
                case "gunmine": return L.K("gun_mine");
                case "sawblade": return L.K("sawblade");
                // "laserdrone" 已由上面的 LaserDroneScript 组件判据处理（伪装态也要显示真名），不再按 id 分支。
                case "turret": return L.K("turret");
                case "coil": return L.K("coil");
                case "soundcannon": return L.K("sound_cannon");
                case "barbedwirefence": return L.K("barbed_wire");
                case "glassshards": return L.K("glass_shards");
                case "piston": return L.K("piston");                  // id 三件套 piston/pistonleft/pistonright 共用
                case "jumppad": return L.K("jump_pad");
                case "bananaplant": return L.K("banana_plant");
                case "lavageyser": return L.K("lava_geyser");    // zh-CN 与 geyser 共用「间歇泉」，会看不出危险
                case "spentfuel": return L.K("spent_fuel");
                case "bloodsuckerden": return L.K("blood_nest");     // zh-CN.json 没有这个 id 的条目
                case "mushroomdropperpayload": return L.K("mushroom_cap");   // 菌盖是独立 BuildingEntity，无本地化名
            }

            string name = BuildingLabel(bld);
            if (name.Length > 0) return name;
            return bld.gameObject == null ? "?" : bld.gameObject.name;
        }

        internal static string ContainerLabel(Container c)
        {
            int count;
            try { count = c.GetActualItemCount(); }
            catch (Exception e) { RenderLog.Once("EntityCache.ContainerCount", e); count = 0; }

            string name = c.gameObject.name;
            return count > 0 ? name + "  x" + count : name;
        }
    }
}
