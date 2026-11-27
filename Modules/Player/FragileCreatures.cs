using System;
using System.Collections.Generic;
using Live.Core;
using Live.Modules.Misc;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 脆皮生物：把选中的生物血量钳到 1，任何一次伤害都会直接打死它。
    ///
    /// 血量载体（AsmScan，Assembly-CSharp.dll）：
    ///   · BuildingEntity::_health : Single（private），唯一对外入口是属性
    ///     BuildingEntity::health { get; set; } —— setter IL_0000-000d 就是 _health = value; CheckDamage();
    ///   · 全程序集里 _health 只有两个写入点（fld '_health' 输出）：set_health 与 CheckDamage，
    ///     而 CheckDamage 的唯一调用者就是 set_health（calls 'BuildingEntity::CheckDamage' → TOTAL=1）
    ///     ⇒ 所有伤害都必然经过 health 属性，改它就是改这只生物的血量，不需要走伤害流程。
    ///   · BuildingEntity::CheckDamage IL_0000-000b: _health 小于 0.5 才进入死亡流程（动物额外
    ///     SendMessage("AnimalDeath")，IL_00c6-00d9）⇒ 写 1 本身不会打死它，血量 1 之后任何伤害都会掉到 0.5 以下。
    ///   · 生物都挂 BuildingEntity，取证：GuardScript::Start IL_0051-0056 GetComponent&lt;BuildingEntity&gt;() → bld；
    ///     SpiderHandler::Start IL_00d3-00da 同样；ElderThornbackBehaviour / TurretScript / CeilingTurret /
    ///     LaserDroneScript / CrystalEnemy 也都持有 BuildingEntity 字段（members 输出：build / bld）。
    ///     这些脚本没有独立血量字段，SpiderHandler 的 maxHealth 只是 Start 时从 BuildingEntity::health 抄的一份快照
    ///     （IL_00df-00eb），AnimalHit 只加眩晕/特效、不扣血。
    ///   · BuildingEntity::animal : Boolean 是 prefab 上的「这是动物」标记，CheckDamage 与 Body::Attack 都读它。
    ///   · 显示名：BuildingEntity::Start IL_002d-0039 用 Locale::GetBuilding(id) 覆盖 fullName
    ///     ⇒ 运行期 fullName 已是游戏本地化名，id 才是 prefab 键 ⇒ 选择器 Id = id、显示 = fullName。
    ///
    /// 边界（写清楚，不是「大概」）：
    ///   · 能可靠写入：所有 BuildingEntity 载体的生物（蜘蛛/守卫/雷暴兽/无人机/炮塔/水晶敌人…），
    ///     因为它们的血量就是 BuildingEntity::health，没有只读或必须走伤害流程的限制。
    ///   · 不覆盖：血量不在 BuildingEntity 上的实体（本次探测到的生物脚本全部持有 BuildingEntity，没有发现例外）；
    ///     以 Body::brainHealth / Limb::skinHealth 为血量的玩家与尸体不在此模块范围内（不是生物）。
    ///   · indestructible 的实体跳过（CheckDamage 对它们是「打不死」，钳血只会让每次受击都触发一次空转检查）。
    ///   · 扫描用 PlayerUtil.All&lt;T&gt;()（Object::FindObjectsOfType），未激活的 GameObject 不在结果里：
    ///     远处/未唤醒的敌人会在激活后的下一个 0.5s 拍被钳上，之前那一小段时间是正常血量。
    ///   · 关闭后不还原：血量不是我们造成的伤害，写回等于把它们救活；本模块只在开启时向下钳，不向上补。
    ///
    /// 目标选择：IdPicker（Live/Modules/Misc/IdPicker.cs，internal 静态类，未改动）——
    ///   分类下拉是「动物」/「其他实体」，条目下拉是该类里出现过的 prefab id，显示为本地化名。
    ///   候选来自当前场景里真实存在的 BuildingEntity（游戏没有建筑 prefab 注册表：types 'Building|Prefab|Database|Spawn'
    ///   只返回 BuildingEntity、CaveTickSpawner（+ 其 &lt;SpawnSpiders&gt;d__3）、GuardSpawner，都不含 prefab 列表），
    ///   所以进新层、遇到新生物时列表会自动重建。
    ///   名单为空 = 全部 animal == true 的实体（默认行为）；非空 = 只处理命中的 id（也接受命中本地化名）。
    /// </summary>
    public sealed class FragileCreatures : ModuleBase
    {
        internal static bool Active;

        /// <summary>钳制目标血量：CheckDamage 的死亡阈值是 0.5，1 保证「下一次伤害必死」。</summary>
        private const float TargetHealth = 1f;

        private const float Interval = 0.5f;

        private static string[] Selected = new string[0];

        private readonly TextSetting _targets;
        private readonly IdPicker _pick;

        private BuildingEntity[] _scan = new BuildingEntity[0];
        private string[] _scanIds = new string[0];
        private int _idSignature = int.MinValue;
        private int _cacheVersion;

        private float _next;
        private bool _reported;

        public FragileCreatures()
        {
            _targets = Add(new TextSetting("targets", L.T("目标生物", "Targets"), ""));
            _pick = new IdPicker("FragileCreatures.targets", "targets", _targets, Signature, BuildGroups, s => Add(s));
            Sync();
        }

        public override string Name => "FragileCreatures";

        public override string DisplayName => L.T("脆皮生物", "Fragile Creatures");

        public override string Description => L.T(
            "把选中生物的血量钳到 1：任何一次伤害都会直接打死它。每 0.5s 扫描一次场景里的 BuildingEntity，" +
            "把健康值高于 1 的向下钳到 1（已经是 1 或更低的不会被抬高——抬高等于替敌人回血）。" +
            "目标用选择器维护：先选分类（动物 / 其他实体），再选条目，按「加入 / 移出」维护，「清空」一次清掉；" +
            "候选项来自当前场景里真实存在的实体（进新层、遇到新生物时自动重建），显示名是游戏本地化名。" +
            "名单为空时默认处理所有 animal 标记为真的动物；名单非空时只处理命中的 prefab id。" +
            "关闭本模块不会还原血量：这些血不是我们造成的伤害，写回等于把它们救活。" +
            "不覆盖 indestructible（打不死）的实体；血量不在 BuildingEntity 上的对象不在本模块范围内。",
            "Clamps the health of the selected creatures to 1, so any single hit kills them. Every 0.5s the scene's " +
            "BuildingEntity components are scanned and health above 1 is clamped down to 1 (never raised back - raising would " +
            "heal the enemy). Targets are maintained with the picker: pick a category (animals / other entities), pick an entry, " +
            "then Add / Remove; entries come from entities actually present in the scene (rebuilt when a new layer spawns new " +
            "creatures) and are shown under their localized name. An empty list means every entity with the animal flag; a " +
            "non-empty list restricts the module to the matching prefab ids. Disabling the module does not restore health: that " +
            "damage is not ours, and writing it back would revive them. Indestructible entities are skipped, and anything whose " +
            "health does not live on BuildingEntity is out of scope.");

        public override ModuleCategory Category => ModuleCategory.Player;

        public override void OnEnable()
        {
            Active = true;
            _next = 0f;
            Sync();
        }

        public override void OnDisable()
        {
            Active = false;
            // 不写回血量（见类注释的「关闭后不还原」）。
        }

        public override void OnUpdate()
        {
            if (!Active) return;
            try
            {
                Sync();
                float now = Time.unscaledTime;
                if (now < _next) return;
                _next = now + Interval;
                Apply();
            }
            catch (Exception e) { PlayerLog.Once("FragileCreatures.Update", e); }
        }

        /// <summary>选择器每拍同步：raw 变化才重解析，数据源签名变化才重建分组。</summary>
        private void Sync()
        {
            _pick.Sync();
            string[] tokens = _pick.Tokens;
            if (!ReferenceEquals(tokens, Selected)) Selected = tokens;
        }

        /// <summary>0.5s 一次：扫描场景 → 更新 id 签名（供选择器重建）→ 钳血量。</summary>
        private void Apply()
        {
            BuildingEntity[] all = PlayerUtil.All<BuildingEntity>();
            _scan = all ?? new BuildingEntity[0];
            RefreshIds();

            string[] selected = Selected;
            int changed = 0;
            for (int i = 0; i < _scan.Length; i++)
            {
                BuildingEntity entity = _scan[i];
                if (entity == null) continue;
                if (entity.indestructible) continue;
                if (!IsTarget(entity, selected)) continue;
                // 只向下钳：已经小于等于 1 的不动，避免把正在死亡的实体救回来。
                if (entity.health <= TargetHealth) continue;
                entity.health = TargetHealth;
                changed++;
            }

            if (changed > 0 && !_reported)
            {
                _reported = true;
                PlayerLog.Info("FragileCreatures: 已钳制 " + changed + " 个实体到 " + TargetHealth + " 血");
            }
        }

        /// <summary>场景里出现过的 prefab id（去重、排序），并据此刷新 IdPicker 的数据源签名。</summary>
        private void RefreshIds()
        {
            HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _scan.Length; i++)
            {
                BuildingEntity entity = _scan[i];
                if (entity == null) continue;
                string id = entity.id;
                if (!string.IsNullOrEmpty(id)) ids.Add(id);
            }

            List<string> sorted = new List<string>(ids);
            sorted.Sort(StringComparer.OrdinalIgnoreCase);

            int signature = 17;
            for (int i = 0; i < sorted.Count; i++) signature = signature * 31 + sorted[i].GetHashCode();

            if (signature != _idSignature || _scanIds.Length != sorted.Count)
            {
                _idSignature = signature;
                _scanIds = sorted.ToArray();
                _cacheVersion++;
            }
        }

        /// <summary>IdPicker 的回调每拍都会调用，必须是 O(1)：只读缓存版本号。</summary>
        private int Signature() => (_cacheVersion * 397) ^ (int)L.Language;

        private void BuildGroups(IdPicker picker)
        {
            BuildingEntity[] scan = _scan;
            if (scan == null || scan.Length == 0) return;

            Dictionary<string, bool> animalById = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> displayById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < scan.Length; i++)
            {
                BuildingEntity entity = scan[i];
                if (entity == null) continue;
                string id = entity.id;
                if (string.IsNullOrEmpty(id) || displayById.ContainsKey(id)) continue;
                displayById[id] = DisplayOf(entity);
                animalById[id] = entity.animal;
            }
            if (displayById.Count == 0) return;

            List<IdPicker.Entry> animals = new List<IdPicker.Entry>();
            List<IdPicker.Entry> others = new List<IdPicker.Entry>();
            foreach (KeyValuePair<string, string> pair in displayById)
            {
                IdPicker.Entry entry = new IdPicker.Entry { Id = pair.Key, Display = pair.Value };
                if (animalById[pair.Key]) animals.Add(entry);
                else others.Add(entry);
            }

            animals.Sort(CompareEntry);
            others.Sort(CompareEntry);
            picker.Group(L.T("动物", "Animals"), animals);
            picker.Group(L.T("其他实体", "Other entities"), others);
        }

        private static int CompareEntry(IdPicker.Entry a, IdPicker.Entry b)
            => string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase);

        /// <summary>显示名：BuildingEntity::fullName 在 Start 里已被 Locale::GetBuilding(id) 换成本地化名。</summary>
        private static string DisplayOf(BuildingEntity entity)
        {
            string name = ItemNames.Strip(entity.fullName);
            return string.IsNullOrEmpty(name) ? entity.id : name;
        }

        private static bool IsTarget(BuildingEntity entity, string[] selected)
        {
            if (selected == null || selected.Length == 0) return entity.animal;

            string id = entity.id;
            if (!string.IsNullOrEmpty(id))
                for (int i = 0; i < selected.Length; i++)
                    if (string.Equals(id, selected[i], StringComparison.OrdinalIgnoreCase)) return true;

            string name = ItemNames.Strip(entity.fullName);
            if (!string.IsNullOrEmpty(name))
                for (int i = 0; i < selected.Length; i++)
                    if (string.Equals(name, selected[i], StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }
    }
}
