using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using Live.Modules.Misc;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.Player
{
    /// <summary>
    /// 脆皮生物：把选中的生物血量向下钳到安全下限（普通 1，商人 200.01），任何一次伤害都会直接打死它。
    ///
    /// 血量载体（AsmScan，Assembly-CSharp.dll）：
    ///   · BuildingEntity::_health : Single（private），唯一对外入口是属性
    ///     BuildingEntity::health { get; set; } —— setter IL_0000-000d 就是 _health = value; CheckDamage();
    ///   · 全程序集里 _health 只有两个写入点（fld '_health' 输出）：set_health 与 CheckDamage，
    ///     而 CheckDamage 的唯一调用者就是 set_health（calls 'BuildingEntity::CheckDamage' → TOTAL=1）
    ///     ⇒ 所有伤害都必然经过 health 属性，改它就是改这只生物的血量，不需要走伤害流程。
    ///   · BuildingEntity::CheckDamage IL_0000-000b: _health 小于 0.5 才进入死亡流程（动物额外
    ///     SendMessage("AnimalDeath")，IL_00c6-00d9）⇒ 写 1 本身不会让 BuildingEntity 销毁。
    ///   · 「钳到 1 就变尸体」的真实原因（实机：商人）不是 CheckDamage，而是 TraderScript 自己的
    ///     存活判据：TraderScript::OnWillRenderObject IL_0869-0879 是
    ///       ldarg.0; ldfld build; callvirt get_health; ldc.r4 200; bge.un IL_09bb
    ///     即 health >= 200 才走「活着」分支；低于 200 立刻在 IL_087e-09b6 执行尸体流程：
    ///       standTarget = -0.1、eyes.sprite = eyeSprites[0]、DropInventory()、
    ///       build.description = Locale.GetBuilding("traderdscdead")、
    ///       build.fullName = Locale.GetBuilding("corpseseen")、Destroy(GetComponent<UsableObject>())）。
    ///     zh-CN.json:832 的 "traderdscdead" 正是「拜你所赐，对方已经不再呼吸了。」——与实机提示逐字一致。
    ///     TraderScript::PromptResponse / AnimalHit / LightBroken / TryPurchase / DoWakeUpGreet 也用 200
    ///     判存活（PromptResponse IL_000b-0010: 200; ble → return），所以商人的安全下限是 200.01：
    ///     钳到 200.01 时所有判据仍在「活着」分支，而任何 ≥0.01 的伤害都会把它压到 200 以下，
    ///     「一击必杀」的语义保留。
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
    ///   · 恢复：每只被钳实体在第一次钳制前记录 health 原值（Dictionary&lt;InstanceID, 记录&gt;；键命中还须核对
    ///     记录指向的是同一只实体——InstanceID 会被 Unity 复用），在名单变化（移出 / 清空）或模块关闭时立刻写回；
    ///     实体被销毁（Unity 假 null）时丢弃记录。
    ///     还原带存活门禁：只有当前血量仍在安全下限上沿（没被伤害推进死亡流程）才写回原值——
    ///     已受击 / 已进尸体流程的实体保留游戏给的受击值，不把尸体「救活」。
    ///     记录只保留一份原值，重复钳制不会把 1 当成原值（幂等）；销毁的实体在下一拍清掉，不持有引用。
    ///   · 空名单 = 没有目标，不是「全部动物」：IdPicker 的「清空」唯一结果就是空名单，而清空必须等号于
    ///     「立即把所有被改写的血量写回原值」。若空名单仍表示「全部 animal」，清空后同一拍 Apply 就会把
    ///     它们重新钳回去——这是旧实现的漏洞（清空看着像没恢复）。
    ///
    /// 目标选择：PickerWindow（Live/GUI/PickerWindow.cs，名单型数据源）——
    ///   分类行是「动物」/「其他实体」，列表是该类里出现过的 prefab id，显示为本地化名；
    ///   点「添加」进名单、行尾 × 移出，落盘仍是隐藏的 targets 逗号串（键名与默认值不变）。
    ///   候选来自当前场景里真实存在的 BuildingEntity（游戏没有建筑 prefab 注册表：types 'Building|Prefab|Database|Spawn'
    ///   只返回 BuildingEntity、CaveTickSpawner（+ 其 &lt;SpawnSpiders&gt;d__3）、GuardSpawner，都不含 prefab 列表），
    ///   所以进新层、遇到新生物时列表会自动重建。
    ///   名单非空 = 只处理命中的 id（也接受命中本地化名）；名单为空 = 没有目标（清空即恢复）。
    /// </summary>
    public sealed class FragileCreatures : ModuleBase
    {
        internal static bool Active;

        /// <summary>普通生物的钳制目标：CheckDamage 的死亡阈值是 0.5，1 保证「下一次伤害必死」。</summary>
        private const float TargetHealth = 1f;

        /// <summary>TraderScript 以 health &gt;= 200 判存活（OnWillRenderObject IL_0869-0879）。</summary>
        private const float TraderAliveThreshold = 200f;

        /// <summary>贴着阈值上沿留一点余量，避免浮点比较恰好落在 200 上。</summary>
        private const float ThresholdEpsilon = 0.01f;

        private const float Interval = 0.5f;

        /// <summary>空名单且选择器窗口关着时的扫描间隔：只为刷新候选池，不再每 0.5s 全场景扫描。</summary>
        private const float IdleInterval = 5f;

        /// <summary>上一次看到的名单快照；Sync 靠它判断「名单变了没有」。</summary>
        private string[] _selected = new string[0];

        private readonly TextSetting _targets;
        private readonly PickerWindow _window;
        private readonly TargetSource _source;

        // ── 候选池（当前场景里出现过的 BuildingEntity id），只在场景集合 / 语言变化时重建 ──
        private readonly List<PickerEntry> _animalEntries = new List<PickerEntry>();
        private readonly List<PickerEntry> _otherEntries = new List<PickerEntry>();
        private readonly Dictionary<string, string> _displayById =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<PickerCategory> _categories = new List<PickerCategory>();
        private int _poolVersion = int.MinValue;

        private BuildingEntity[] _scan = new BuildingEntity[0];
        private string[] _scanIds = new string[0];

        /// <summary>InstanceID → 钳制前的原值；只在第一次钳制时写入，关闭时写回。</summary>
        private readonly Dictionary<int, OriginalHealth> _originals = new Dictionary<int, OriginalHealth>();

        private sealed class OriginalHealth
        {
            public BuildingEntity Entity;
            public float Health;
        }
        private int _idSignature = int.MinValue;
        private int _cacheVersion;

        private float _next;
        private bool _reported;

        public FragileCreatures()
        {
            // 目标名单仍在键 targets（逗号串，默认空）里，界面改由选择器面板维护。
            _targets = Add(new TextSetting("targets", L.K("targets"), ""));
            _targets.Visible = () => false;
            _source = new TargetSource(this);
            _window = new PickerWindow("FragileCreatures", _source);
            Add(new ActionSetting("panel", PanelText, OpenPanel));
            Sync();
        }

        public override string Name => "FragileCreatures";

        public override string DisplayName => L.K("fragile_creatures");

        public override string Description => L.K("tooltip_fragilecreatures");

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
            // 先还原、后关窗口：Close 抛异常不能把还原跳过（原先 Close 在前，异常一抛记录就留着不还原）。
            try { RestoreAll(); }
            catch (Exception e) { PlayerLog.Once("FragileCreatures.Restore", e); }
            try { _window.Close(); }
            catch (Exception e) { PlayerLog.Once("FragileCreatures.Window", e); }
        }

        public override void OnUpdate()
        {
            if (!Active) return;
            try
            {
                Sync();
                float now = Time.unscaledTime;
                if (now < _next) return;
                // 空名单（默认状态）= 没有目标：扫描只用来刷新选择器候选池。
                // 窗口开着时 0.5s 一拍（候选要跟得上场景变化）；窗口关着时 5s 一拍，不再每 0.5s 全场景 FindObjectsOfType。
                bool idle = _selected.Length == 0 && !_window.IsOpen;
                _next = now + (idle ? IdleInterval : Interval);
                Apply();
            }
            catch (Exception e) { PlayerLog.Once("FragileCreatures.Update", e); }
        }

        /// <summary>
        /// 选择器每拍同步：raw 变化才重解析，数据源签名变化才重建分组。
        /// 名单一变（「清空」按钮、上一项的「移出」、外部改写配置导致的重新 Parse、构建重建）
        /// 就当场 Prune：被移出/被清空的目标立即写回原值，不等下一个 0.5s 的 Apply 拍。
        /// </summary>
        private void Sync()
        {
            string[] tokens = _source.Tokens ?? EmptySelection;
            if (SameTokens(tokens, _selected)) return;
            _selected = tokens;
            Prune(tokens);
        }

        private string PanelText()
        {
            Sync();
            return L.K("targets") + "（" + _selected.Length + "）";
        }

        private void OpenPanel()
        {
            if (!Enabled) return;
            Sync();
            _window.Toggle();
        }

        private static readonly string[] EmptySelection = new string[0];

        /// <summary>按内容比较（IdPicker 每次变化都给新数组，但外部重建可能产生同内容副本）。</summary>
        private static bool SameTokens(string[] a, string[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        /// <summary>0.5s 一次：扫描场景 → 更新 id 签名（供选择器重建）→ 记录原值并向下钳。</summary>
        private void Apply()
        {
            string[] selected = _selected;
            // 先 Prune（已移出/已清空的目标当场写回），再扫描：判空写在扫描之前，空名单不做钳制。
            Prune(selected);

            BuildingEntity[] all = PlayerUtil.All<BuildingEntity>();
            _scan = all ?? new BuildingEntity[0];
            RefreshIds();

            // 空名单 = 没有目标（清空即恢复）：不做钳制，避免清空后又被立刻钳回去。
            // 上面的扫描在空名单时由 OnUpdate 降频（窗口关着 5s 一拍），只用于刷新候选池。
            if (selected.Length == 0) return;

            int changed = 0;
            for (int i = 0; i < _scan.Length; i++)
            {
                BuildingEntity entity = _scan[i];
                if (entity == null) continue;
                if (entity.indestructible) continue;
                if (!IsTarget(entity, selected)) continue;

                // 只向下钳：已经到安全下限或更低的不动，避免把正在死亡的实体救回来。
                float floor = SafeHealth(entity);
                if (entity.health <= floor) continue;

                int key = entity.GetInstanceID();
                OriginalHealth old;
                // 键仍是 InstanceID，但必须同时确认记录指向的还是这一只实体：InstanceID 会被 Unity 复用，
                // 只按 key 命中会让新实体「继承」旧记录的原值，还原时张冠李戴。
                if (!_originals.TryGetValue(key, out old) || old.Entity != entity)
                    _originals[key] = new OriginalHealth { Entity = entity, Health = entity.health };

                entity.health = floor;
                changed++;
            }

            if (changed > 0 && !_reported)
            {
                _reported = true;
                PlayerLog.Info("FragileCreatures: 已钳制 " + changed + " 个实体（普通 1 血 / 商人 200.01 血）");
            }
        }

        /// <summary>
        /// 丢弃已销毁实体的记录（Unity 销毁后 == null，下一拍就能摘掉，不长期持有引用）；
        /// 目标被移出名单、或名单被清空（selected 为空 = 没有目标）时立刻写回原值并丢弃记录。
        /// 先写回再移除 ⇒ 重复清空不会重复写（幂等），写回过的值也不会被下一次钳制误当成原值。
        /// </summary>
        private void Prune(string[] selected)
        {
            List<int> drop = null;
            foreach (KeyValuePair<int, OriginalHealth> pair in _originals)
            {
                OriginalHealth record = pair.Value;
                if (record.Entity == null)
                {
                    if (drop == null) drop = new List<int>();
                    drop.Add(pair.Key);
                    continue;
                }
                if (IsTarget(record.Entity, selected)) continue;
                Restore(record);
                if (drop == null) drop = new List<int>();
                drop.Add(pair.Key);
            }
            if (drop == null) return;
            for (int i = 0; i < drop.Count; i++) _originals.Remove(drop[i]);
        }

        /// <summary>
        /// 模块关闭：把所有仍在的实体写回原值，然后清空记录（重复调用是空操作）。
        /// 名单被清空的路径不靠这里——Sync 的 Prune 已经当场写回，这里只兜住「关闭」。
        /// </summary>
        private void RestoreAll()
        {
            if (_originals.Count == 0) return;
            try
            {
                foreach (KeyValuePair<int, OriginalHealth> pair in _originals) Restore(pair.Value);
            }
            catch (Exception e) { PlayerLog.Once("FragileCreatures.Restore", e); }
            finally { _originals.Clear(); }
        }

        private static void Restore(OriginalHealth record)
        {
            if (record == null || record.Entity == null) return;
            BuildingEntity entity = record.Entity;
            // 存活门禁（与钳制侧对称）：只有当前血量仍在我们钳到的安全下限上沿（没被伤害推进死亡流程）才写回原值。
            // 已经被打过（含 BuildingEntity 不销毁、只进尸体流程的商人）保留游戏给的受击值，不把尸体救活。
            if (entity.health < SafeHealth(entity) - 1e-3f) return;
            entity.health = record.Health;
        }

        /// <summary>
        /// 每只实体的安全下限：默认 1（CheckDamage 在 0.5 以下才销毁）；
        /// 商人必须留在 TraderScript 的 &gt;= 200 存活分支，否则会立刻被写成尸体。
        /// </summary>
        private static float SafeHealth(BuildingEntity entity)
        {
            if (entity.GetComponent<TraderScript>() != null) return TraderAliveThreshold + ThresholdEpsilon;
            return TargetHealth;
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

        // ───────────────────────── 候选池（场景里出现过的 BuildingEntity）─────────────────────────

        private const string AnimalGroup = "animals";
        private const string OtherGroup = "others";

        /// <summary>
        /// 候选池 = 当前场景里真实出现过的 BuildingEntity（游戏没有建筑 prefab 注册表，见类注释），
        /// 分「动物 / 其他实体」两组，显示名用 BuildingEntity::fullName。只在场景集合 / 语言变化时重建。
        /// </summary>
        private void EnsurePool()
        {
            int version = (_cacheVersion * 397) ^ (int)L.Language;
            if (version == _poolVersion) return;
            _poolVersion = version;

            _animalEntries.Clear();
            _otherEntries.Clear();
            _displayById.Clear();
            _categories.Clear();

            BuildingEntity[] scan = _scan;
            for (int i = 0; i < scan.Length; i++)
            {
                BuildingEntity entity = scan[i];
                if (entity == null) continue;

                string id = entity.id;
                if (string.IsNullOrEmpty(id) || _displayById.ContainsKey(id)) continue;

                string display = DisplayOf(entity);
                _displayById[id] = display;

                PickerEntry entry = new PickerEntry { Id = id, Display = display };
                if (entity.animal) _animalEntries.Add(entry);
                else _otherEntries.Add(entry);
            }

            _animalEntries.Sort(CompareEntry);
            _otherEntries.Sort(CompareEntry);

            if (_animalEntries.Count > 0) _categories.Add(new PickerCategory { Id = AnimalGroup, Display = L.K("animals") });
            if (_otherEntries.Count > 0) _categories.Add(new PickerCategory { Id = OtherGroup, Display = L.K("other_entities") });
        }

        private static int CompareEntry(PickerEntry a, PickerEntry b)
            => string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase);

        // ───────────────────────── 数据源：目标名单（targets 逗号串）─────────────────────────

        /// <summary>
        /// 目标名单的数据源：候选 = 场景里的动物 / 其他实体，已添加列表 = 隐藏的 targets（逗号串，
        /// 键名与默认值不变）。名单型：没有耐久 / 数量 / 放置，「确认」显示「完成」并关窗；
        /// 名单一变 Sync() 的 Prune 就把被移出的实体血量写回（语义与旧 IdPicker 完全一致）。
        /// </summary>
        private sealed class TargetSource : PickerListSource
        {
            private const int MaxEntries = 400;

            private readonly FragileCreatures _owner;

            internal TargetSource(FragileCreatures owner)
                : base(() => owner._targets.Value, raw => owner._targets.Value = raw)
            {
                _owner = owner;
            }

            public override string Title => L.K("targets");

            /// <summary>只在场景集合 / 语言变化时变（_cacheVersion 由 0.5s 的扫描维护）。</summary>
            public override int Revision => (_owner._cacheVersion * 397) ^ (int)L.Language;

            public override IReadOnlyList<PickerCategory> Categories
            {
                get
                {
                    _owner.EnsurePool();
                    return _owner._categories;
                }
            }

            public override void Search(string query, string category, List<PickerEntry> results)
            {
                if (results == null) return;
                _owner.EnsurePool();

                string q = query == null ? string.Empty : query.Trim();
                string kind = string.IsNullOrEmpty(category) ? null : category;

                AddEntries(_owner._otherEntries, kind, OtherGroup, q, results);
                AddEntries(_owner._animalEntries, kind, AnimalGroup, q, results);
            }

            private static void AddEntries(List<PickerEntry> source, string kind, string group,
                string query, List<PickerEntry> results)
            {
                if (kind != null && !string.Equals(kind, group, StringComparison.Ordinal)) return;

                for (int i = 0; i < source.Count && results.Count < MaxEntries; i++)
                {
                    PickerEntry entry = source[i];
                    if (entry == null) continue;
                    if (query.Length > 0 && !Matches(entry.Id, entry.Display, query)) continue;
                    results.Add(entry);
                }
            }

            public override string[] Details(string id)
            {
                List<string> lines = new List<string>(4);
                lines.Add(DisplayOf(id));
                lines.Add(L.K("picker_detail_id") + "：" + (id ?? string.Empty));
                return lines.ToArray();
            }

            protected override string DisplayOf(string id)
            {
                if (string.IsNullOrEmpty(id)) return string.Empty;
                _owner.EnsurePool();

                string display;
                return _owner._displayById.TryGetValue(id, out display) ? display : id;
            }
        }

        private static bool Matches(string id, string display, string query)
        {
            if (display != null && display.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return id != null && id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>显示名：BuildingEntity::fullName 在 Start 里已被 Locale::GetBuilding(id) 换成本地化名。</summary>
        private static string DisplayOf(BuildingEntity entity)
        {
            string name = ItemNames.Strip(entity.fullName);
            return string.IsNullOrEmpty(name) ? entity.id : name;
        }

        private static bool IsTarget(BuildingEntity entity, string[] selected)
        {
            // 空名单 = 没有目标。IdPicker 的「清空」唯一结果就是空名单，而清空必须等于
            // 「立刻写回所有原值」；若空名单仍表示「全部 animal」，清空后下一拍就会被重新钳回去。
            if (selected == null || selected.Length == 0) return false;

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
