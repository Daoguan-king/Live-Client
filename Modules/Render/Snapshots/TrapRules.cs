using System;
using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 陷阱与危险判定：只回答「这个 BuildingEntity 算不算危险装置」，不负责扫描、不负责取名。
    /// 判据分三层（全部按行为判，不按类名白名单），细节见 IsTrap。
    /// </summary>
    internal static class TrapRules
    {
        /// <summary>
        /// 「这是陷阱」判据（三层，全部按行为判定，不按类名白名单）：
        ///   ① 结构：BuildingEntity 存在、health &gt; 0、可破坏（!indestructible）、不是生物、不是交互物；
        ///   ② 伤害/控制行为：物体**自己或子物体**上至少有一个组件命中 HazardScan 的 IL 判据
        ///      （子物体这一条是「老旧机械漏判」的一半原因，见 HazardScan.Damages）；
        ///   ③ 没有伤害字段的机关另补两条实例判据：辐射源（RadiationSource）与液体喷发器（LiquidErupter）。
        /// 生物与容器的归属：生物 → Hostiles（Esp 也画在生物层），容器/交互物 → Containers。
        /// </summary>
        internal static bool IsTrap(BuildingEntity bld)
        {
            if (bld.animal || bld.indestructible) return false;
            if (bld.health <= 0f) return false;

            Body body = bld.GetComponent<Body>();
            if (body != null && body.isActiveAndEnabled) return false;       // 有 Body 的是生物
            if (IsCreature(bld.gameObject)) return false;                     // 守卫/蜘蛛/显现体/商人
            if (IsInteractive(bld.gameObject)) return false;                  // 容器/可交互/水晶/灯/加热器

            return HazardOf(bld) || RadiationSource(bld.gameObject) || LiquidErupter(bld.gameObject);
        }

        /// <summary>
        /// 非 Body 生物：它们的伤害脚本同样会被 HazardScan 命中，必须先去重到 Hostiles 层。
        /// 吸血巢（bloodsuckerden = BuildingEntity + CircleCollider2D + BloodSuckerScript，health 10000，
        /// cantHit 1）不在这里排除：全程序集只有它一个预制体挂 BloodSuckerScript，它不是生物而是静止的巢
        /// （wiki 把「吸血巢」列进陷阱总览），BloodSuckerScript::BeginSucc 写 Limb::skinHealth 会被
        /// 伤害判据命中，所以让它进陷阱层。
        /// </summary>
        private static bool IsCreature(GameObject go)
        {
            return go.GetComponent<GuardScript>() != null
                || go.GetComponent<SpiderHandler>() != null
                || go.GetComponent<CrystalEnemy>() != null
                || go.GetComponent<TraderScript>() != null;
        }

        /// <summary>
        /// 辐射源判据（实例级，按剂量而不是按类名）：RadioactiveObject::Update IL_0031-0068 每帧把
        /// radAtZero / max(1, (0.3·距离)²) · deltaTime 累加到 Body::radiationSickness，即 radAtZero 就是
        /// 零距离剂量率。预制体实测（UnityPy 读序列化字段，GO path_id）：radbarrel(3528) 4.25、spentfuel(4145) 6.0
        /// —— wiki 的两种辐射型陷阱；glowshroom(5193) 0.325、fungalibungali(4659) 0.30 —— zh-CN.json 的
        /// glowshroomdsc 写的是「散发微量辐射」，wiki 陷阱总览也没把它们列进去（该页只说明辐蚀岩释放辐射但不算陷阱）。
        /// 取 1.0 作阈值，两类相距 4 倍以上，没有踩线实例。
        /// </summary>
        private const float RadiationTrapDose = 1f;

        private static bool RadiationSource(GameObject go)
        {
            RadioactiveObject rad = go.GetComponentInChildren<RadioactiveObject>(true);
            return rad != null && rad.radAtZero >= RadiationTrapDose;
        }

        /// <summary>
        /// 液体喷发机关（只此一条按组件类型补）：GeyserScript::Update IL_00fb-0107 直接往世界的液体字节网格
        /// 写格子（WorldToBlockPos + Random.Range + Byte[,]::Set），自己一个伤害字段都不写 —— 伤害来自它喷出的
        /// 液体（LiquidAffect::FixedUpdate 才写 Limb::muscleHealth / Limb::skinHealth），IL 伤害判据命中不了。
        /// 预制体证据：geyser(4888) / lavageyser(4889) = BuildingEntity(health 250) + 子物体 imbouttablow(GeyserScript)，
        /// 两者在 wiki 里属于「位移与控制型陷阱」。
        /// </summary>
        private static bool LiquidErupter(GameObject go)
        {
            return go.GetComponentInChildren<GeyserScript>(true) != null;
        }

        /// <summary>可交互/装饰/资源类：不是陷阱（容器、可拾取水晶、梯子、灯、加热器、尸体）。</summary>
        private static bool IsInteractive(GameObject go)
        {
            return go.GetComponent<Container>() != null
                || go.GetComponent<UsableObject>() != null
                || go.GetComponent<Openable>() != null
                || go.GetComponent<Climbable>() != null
                || go.GetComponent<CrystalBehaviour>() != null
                || go.GetComponent<CorpseScript>() != null
                || go.GetComponent<LampScript>() != null
                || go.GetComponent<Heater>() != null
                || go.GetComponent<Talker>() != null          // 医疗站/充电站/商人：对话组件写 consciousness 是演出，不是伤害
                || go.GetComponent<TechballScript>() != null; // 投掷用道具，不是固定装置
        }

        /// <summary>按预制体 id 缓存危险判定：同一 prefab 的实例只做一次组件/IL 扫描。</summary>
        private static readonly Dictionary<string, bool> _hazardByPrefab = new Dictionary<string, bool>();

        private static bool HazardOf(BuildingEntity bld)
        {
            string key = string.IsNullOrEmpty(bld.id) ? bld.gameObject.name : bld.id;
            bool hazard;
            if (_hazardByPrefab.TryGetValue(key, out hazard)) return hazard;

            try { hazard = HazardScan.Damages(bld.gameObject); }
            catch (Exception e)
            {
                RenderLog.Once("EntityCache.HazardScan", e);
                hazard = LegacyHazard(bld);      // IL 扫描不可用时至少不比旧版更差
            }
            _hazardByPrefab[key] = hazard;
            return hazard;
        }

        /// <summary>
        /// 兜底判据：HazardScan 本身抛异常（反射被裁剪/IL 读不到）时退回旧版那批装置类型，
        /// 避免整层突然变空。正常路径永远走 HazardScan，这里只用于异常兜底。
        /// </summary>
        private static bool LegacyHazard(BuildingEntity bld)
        {
            return bld.GetComponent<MineScript>() != null
                || bld.GetComponent<BearTrap>() != null
                || bld.GetComponent<FanTrap>() != null
                || bld.GetComponent<SpikeStabberScript>() != null
                || bld.GetComponent<CeilingTurret>() != null
                || bld.GetComponent<GunmineScript>() != null
                || bld.GetComponent<SawbladeScript>() != null
                || bld.GetComponent<LaserDroneScript>() != null
                || bld.GetComponent<TurretScript>() != null
                || bld.GetComponent<StalactiteDropper>() != null   // 碎颅者 / 钟乳石 / 落盖菇的菌盖
                || bld.GetComponent<DamagingCrate>() != null;
        }
    }
}
