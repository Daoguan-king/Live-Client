using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using Live.Modules.Render;
using UnityEngine;
using GameUtils = global::Utils;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 刷生物：与刷物品共用同一个 PickerWindow（第二个实例，配置段各用各的 picker.SpawnCreature.*）。
    ///
    /// 生物 id 表就是游戏自己的那张（AsmScan 证据）：
    ///   · ConsoleScript::RegisterSpawnEntities IL_001f Resources::LoadAll&lt;GameObject&gt;("") 取全部预制体，
    ///     IL_0009-0013 的 lambda b__30_0 只留下「有 Item 或有 BuildingEntity」的，b__30_1 用 Object::get_name()
    ///     当补全词 —— 也就是说 Resources 根下的预制体名就是 spawn 命令要的 id；
    ///   · 同一张表喂给 spawn 命令（b__51_4）：Utils::Create(id, pos, 0f) → 若 TryGetComponent&lt;Item&gt; 补状态/弹药，
    ///     若 TryGetComponent&lt;BuildingEntity&gt; 则 bld.blockPlacedOn = WorldToBlockPos(pos + down)（IL_012a-0141）；
    ///   · 生物同样走 Utils::Create(String)：GuardSpawner::CreateGuard IL_0035 "guard" → IL_0063 Utils::Create；
    ///     PlayerCamera::SpawnCharacter IL_0009 "Special/Characters/Experiment" → IL_0018 Utils::Create。
    /// 因此这里不另造名单：按同一判据（Body 或 BuildingEntity.animal）从 Resources 枚举一次，名字走
    /// EntityNames/ItemNames 同一套兜底（Locale::GetBuilding → id → 预制体名），生成走 Utils::Create。
    /// </summary>
    public sealed class SpawnCreature : ModuleBase
    {
        /// <summary>生成点在玩家前方的距离（米）：避开玩家自身碰撞体。</summary>
        private const float SpawnDistance = 1.5f;

        /// <summary>一次生成多个时的环形散开半径，避免 N 个生物叠在同一格。</summary>
        private const float SpreadRadius = 0.6f;

        private readonly SliderSetting _count;
        private readonly PickerWindow _window;
        private readonly List<PickerPick> _picks = new List<PickerPick>();

        public SpawnCreature()
        {
            _count = Add(new SliderSetting("count", L.K("spawncreature_amount"), 1, 1, 10, 0));
            Add(new ActionSetting("panel", PanelText, OpenPanel));
            _window = new PickerWindow("SpawnCreature", new CreatureSource(this));
        }

        public override string Name => "SpawnCreature";

        public override string DisplayName => L.K("spawncreature");

        public override string Description => L.K("tooltip_spawncreature");

        public override ModuleCategory Category => ModuleCategory.Misc;

        public override void OnDisable()
        {
            _window.Close();
            _picks.Clear();
        }

        private string PanelText()
        {
            if (!Enabled) return L.K("spawnitem_disabled");
            if (PlayerBody() == null) return L.K("spawnitem_not_in_game");
            return L.K("picker_open_panel");
        }

        private void OpenPanel()
        {
            if (!Enabled) return;
            _window.Toggle();
        }

        private static Body PlayerBody()
        {
            PlayerCamera camera = PlayerCamera.main;
            return camera != null ? camera.body : null;
        }

        /// <summary>与刷物品同一套「前方」判据：Body::targetLookPos → 鼠标世界坐标 → 朝上。</summary>
        private static Vector2 AimDirection(Body body, Vector2 origin)
        {
            Vector2 delta = body.targetLookPos - (Vector3)origin;
            if (delta.sqrMagnitude > 1e-4f) return delta.normalized;

            Camera cam = Camera.main;
            if (cam != null)
            {
                Vector2 mouse = cam.ScreenToWorldPoint(Input.mousePosition);
                delta = mouse - origin;
                if (delta.sqrMagnitude > 1e-4f) return delta.normalized;
            }
            return Vector2.up;
        }

        private static Vector2 Spread(Vector2 dir, int index, int count)
        {
            if (count <= 1) return Vector2.zero;
            float rad = index * (360f / count) * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            return new Vector2(dir.x * cos - dir.y * sin, dir.x * sin + dir.y * cos) * SpreadRadius;
        }

        // ───────────────────────── 数据源 ─────────────────────────

        /// <summary>
        /// 生物源：名单只建一次（Resources.LoadAll 是重活，和游戏自己的 spawn 补全同一份代价），
        /// 之后每次搜索只是对已建好的数组做过滤。枚举失败（换图/资源未就绪）时退回实时实体扫描，
        /// 面板不会空着。
        /// </summary>
        private sealed class CreatureSource : IPickerSource
        {
            private const int MaxEntries = 400;

            private static readonly List<PickerEntry> Cache = new List<PickerEntry>();
            private static readonly Dictionary<string, GameObject> Prefabs =
                new Dictionary<string, GameObject>(StringComparer.Ordinal);
            private static readonly Dictionary<string, string> Names =
                new Dictionary<string, string>(StringComparer.Ordinal);
            private static int _revision;
            private static bool _built;
            private static bool _failed;

            /// <summary>建名单时的界面语言：换语言只重算显示名（Locale 是运行期的），不重新 LoadAll。</summary>
            private static L.Lang _namesLanguage;

            private readonly SpawnCreature _owner;

            internal CreatureSource(SpawnCreature owner) => _owner = owner;

            public string Title => L.K("spawncreature");

            public int Revision
            {
                get
                {
                    EnsureBuilt();
                    return _revision;
                }
            }

            /// <summary>生物没有耐久概念：中栏只留「添加」，不画滑条。</summary>
            public bool SupportsDurability => false;

            public void Search(string query, List<PickerEntry> results)
            {
                EnsureBuilt();
                if (results == null) return;

                string q = query == null ? string.Empty : query.Trim();
                for (int i = 0; i < Cache.Count && results.Count < MaxEntries; i++)
                {
                    PickerEntry entry = Cache[i];
                    if (entry == null) continue;
                    if (q.Length > 0 && !Matches(entry, q)) continue;
                    results.Add(entry);
                }
            }

            private static bool Matches(PickerEntry entry, string query)
            {
                if (entry.Display != null && entry.Display.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                return entry.Id != null && entry.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            public string[] Details(string id)
            {
                List<string> lines = new List<string>(8);
                string display = Name(id);
                lines.Add(display);
                lines.Add(L.K("picker_detail_id") + "：" + (id ?? string.Empty));

                GameObject prefab;
                if (!Prefabs.TryGetValue(id ?? string.Empty, out prefab) || prefab == null)
                {
                    lines.Add(L.K("picker_detail_unavailable"));
                    return lines.ToArray();
                }

                try
                {
                    BuildingEntity building = prefab.GetComponent<BuildingEntity>();
                    if (building != null)
                    {
                        lines.Add(L.K("picker_detail_health") + "：" + building.health.ToString("0"));
                        lines.Add(L.K("picker_detail_animal") + "：" + (building.animal ? L.K("picker_yes") : L.K("picker_no")));

                        string description = ItemNames.Strip(building.description);
                        if (description.Length > 0)
                            lines.Add(L.K("picker_detail_description") + "：" + description);
                    }
                    else if (prefab.GetComponent<Body>() != null)
                    {
                        // 类人生物（幸存者 / 商人 / 守卫）：没有单一血量字段可读，只报身份。
                        lines.Add(L.K("picker_detail_animal") + "：" + L.K("picker_no"));
                    }
                }
                catch (Exception e)
                {
                    MiscLog.Once("SpawnCreature.Details", e);
                }

                return lines.ToArray();
            }

            public IReadOnlyList<PickerPick> Picks => _owner._picks;

            public string Add(string id, int durability)
            {
                if (!_owner.Enabled) return L.K("spawnitem_disabled");
                if (string.IsNullOrEmpty(id)) return L.K("picker_no_selection");

                _owner._picks.Add(new PickerPick
                {
                    Id = id,
                    Display = Name(id),
                    Durability = 100,
                    Count = Mathf.Clamp(Mathf.RoundToInt(_owner._count.ValueF), 1, 10)
                });
                return string.Empty;
            }

            public void Remove(int index)
            {
                if (index < 0 || index >= _owner._picks.Count) return;
                _owner._picks.RemoveAt(index);
            }

            /// <summary>
            /// 确认：逐个 Utils::Create。target 为 null = 玩家前方 1.5m，非 null = 鼠标世界坐标。
            /// 生成后的补正与游戏自己的 spawn 命令一致（b__51_4 IL_011f-0141）：BuildingEntity 补 id 与
            /// blockPlacedOn（WorldToBlockPos(pos + down)），名字由 BuildingEntity::Start 按 id 取本地化名。
            /// </summary>
            public string Confirm(Vector2? target)
            {
                if (!_owner.Enabled) return L.K("spawnitem_disabled");

                Body body = PlayerBody();
                if (body == null) return L.K("spawnitem_not_in_game");
                if (_owner._picks.Count == 0) return L.K("picker_nothing_added");

                int total = 0;
                for (int i = 0; i < _owner._picks.Count; i++)
                {
                    PickerPick pick = _owner._picks[i];
                    if (pick != null) total += Mathf.Max(1, pick.Count);
                }

                try
                {
                    Vector2 origin = body.transform.position;
                    Vector2 dir = AimDirection(body, origin);
                    Vector2 basePoint = target.HasValue ? target.Value : origin + dir * SpawnDistance;

                    int spawned = 0;
                    int slot = 0;

                    for (int i = 0; i < _owner._picks.Count; i++)
                    {
                        PickerPick pick = _owner._picks[i];
                        if (pick == null || string.IsNullOrEmpty(pick.Id)) continue;

                        int amount = Mathf.Clamp(pick.Count, 1, 10);
                        for (int n = 0; n < amount; n++)
                        {
                            Vector2 pos = basePoint + Spread(dir, slot, total);
                            slot++;

                            GameObject spawnedObject = GameUtils.Create(pick.Id, pos, 0f);
                            if (spawnedObject == null)
                            {
                                MiscLog.Once("SpawnCreature.CreateNull:" + pick.Id, new InvalidOperationException(
                                    "Utils.Create returned null for id \"" + pick.Id + "\""));
                                return L.K("spawnitem_spawn_failed_see_log");
                            }

                            Place(spawnedObject, pick.Id, pos);
                            spawned++;
                        }
                    }

                    return spawned == 0 ? L.K("picker_nothing_added") : string.Empty;
                }
                catch (Exception e)
                {
                    MiscLog.Once("SpawnCreature.Confirm", e);
                    return L.K("spawnitem_spawn_failed_see_log");
                }
            }

            /// <summary>spawn 命令的两条补正：没写 id 的补上（名字由 BuildingEntity::Start 按 id 取），再标所在格。</summary>
            private static void Place(GameObject spawned, string id, Vector2 pos)
            {
                BuildingEntity building = spawned.GetComponent<BuildingEntity>();
                if (building == null) return;

                if (string.IsNullOrEmpty(building.id)) building.id = id;

                try
                {
                    WorldGeneration world = WorldGeneration.world;
                    if (world != null) building.blockPlacedOn = world.WorldToBlockPos(pos + Vector2.down);
                }
                catch (Exception e)
                {
                    MiscLog.Once("SpawnCreature.Place", e);
                }
            }

            // ───────────────────── 名单构建 ─────────────────────

            private static string Name(string id)
            {
                if (string.IsNullOrEmpty(id)) return string.Empty;

                string name;
                if (Names.TryGetValue(id, out name) && name.Length > 0) return name;

                // 与 EntityNames.BuildingLabel 同一套兜底：Locale::GetBuilding 返回键本身 = 没有本地化名。
                try
                {
                    string localized = ItemNames.Strip(Locale.GetBuilding(id));
                    if (localized.Length > 0 && !string.Equals(localized, id, StringComparison.Ordinal)) return localized;
                }
                catch (Exception e) { MiscLog.Once("SpawnCreature.Name", e); }

                return id;
            }

            private static void EnsureBuilt()
            {
                if (_failed) return;

                if (_built)
                {
                    // 换语言后显示名是旧的（缓存里存的是当时 Locale 的结果）：只重算名字，代价可忽略。
                    if (_namesLanguage != L.Language) RefreshNames();
                    return;
                }

                _built = true;

                try
                {
                    // 游戏自己的 spawn 补全表就是这么来的（ConsoleScript::RegisterSpawnEntities IL_001f）。
                    GameObject[] prefabs = Resources.LoadAll<GameObject>(string.Empty);
                    if (prefabs == null) return;

                    for (int i = 0; i < prefabs.Length; i++)
                    {
                        GameObject prefab = prefabs[i];
                        if (prefab == null || string.IsNullOrEmpty(prefab.name)) continue;
                        if (Prefabs.ContainsKey(prefab.name)) continue;

                        BuildingEntity building = prefab.GetComponent<BuildingEntity>();
                        Body body = prefab.GetComponent<Body>();

                        // 「生物」判据与 ESP 一致：有 Body（幸存者/商人/守卫），或是标记 animal 的 BuildingEntity。
                        bool isCreature = body != null || (building != null && building.animal);
                        if (!isCreature) continue;

                        Prefabs[prefab.name] = prefab;
                        string display = Name(prefab.name);
                        Names[prefab.name] = display;
                        Cache.Add(new PickerEntry { Id = prefab.name, Display = display });
                    }

                    Cache.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase));
                    _namesLanguage = L.Language;
                    _revision++;
                    MiscLog.Info("生物名单已建立：" + Cache.Count + " 个预制体 (creature prefabs: " + Cache.Count + ")");
                }
                catch (Exception e)
                {
                    _failed = true;
                    MiscLog.Once("SpawnCreature.Build", e);
                }
            }

            /// <summary>按当前语言重算显示名（Names 与 Cache 同时刷新），并让窗口重新拉列表。</summary>
            private static void RefreshNames()
            {
                _namesLanguage = L.Language;
                Names.Clear();

                for (int i = 0; i < Cache.Count; i++)
                {
                    PickerEntry entry = Cache[i];
                    if (entry == null) continue;
                    entry.Display = Name(entry.Id);
                    Names[entry.Id] = entry.Display;
                }

                Cache.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase));
                _revision++;
            }
        }
    }
}
