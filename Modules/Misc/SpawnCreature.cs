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
    /// 因此这里不另造名单：名单与分类（生物 / 陷阱 / 其它）全部由 SpawnCatalog 一处持有 ——
    /// 它同样从 Resources 枚举一次（判据：Body 或 BuildingEntity.animal = 生物；TrapRules.IsTrap = 陷阱；
    /// 其余可生成建造物 = 其它），名字走 EntityNames/ItemNames 同一套兜底（Locale::GetBuilding → id → 预制体名），
    /// 生成走 Utils::Create，并按 spawn 命令的做法补 blockPlacedOn（WorldToBlockPos(pos + down)）。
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
            // 数量已进选择器面板（耐久位上方那一行）：设置弹层里只隐藏，键 count 与默认值照旧作为面板默认值。
            _count = Add(new SliderSetting("count", L.K("spawncreature_amount"), 1, 1, 10, 0));
            _count.Visible = () => false;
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
        /// 生物源：名单（生物 / 陷阱 / 其它）由 SpawnCatalog 统一持有 —— 一次 Resources.LoadAll 建好、
        /// 进程内只建一次（游戏开控制台时也是同一份代价），这里只把窗口的三个动作翻译成它的调用。
        /// </summary>
        private sealed class CreatureSource : IPickerSource
        {
            private readonly SpawnCreature _owner;

            internal CreatureSource(SpawnCreature owner) => _owner = owner;

            public string Title => L.K("spawncreature");

            /// <summary>O(1)：SpawnCatalog 建好一次 / 换语言各变一次（窗口只在它变化时重新拉列表）。</summary>
            public int Revision => SpawnCatalog.Version;

            /// <summary>生物 / 陷阱没有耐久概念：中栏只有「数量 + 添加」，不画耐久滑条。</summary>
            public bool SupportsDurability => false;

            /// <summary>数量行：默认值就是模块设置里的 count（玩家在窗口里还能改 1-10）。</summary>
            public bool SupportsCount => true;

            public int DefaultCount => Mathf.Clamp(Mathf.RoundToInt(_owner._count.ValueF), 1, 10);

            public bool SupportsPlacement => true;

            public string ConfirmText => L.K("confirm");

            public IReadOnlyList<PickerCategory> Categories => SpawnCatalog.Categories;

            public void Search(string query, string category, List<PickerEntry> results)
                => SpawnCatalog.Search(query, category, results);

            public string[] Details(string id)
            {
                List<string> lines = new List<string>(8);
                lines.Add(SpawnCatalog.Name(id));
                lines.Add(L.K("picker_detail_id") + "：" + (id ?? string.Empty));

                string kind = SpawnCatalog.Kind(id);
                if (!string.IsNullOrEmpty(kind))
                    lines.Add(L.K("picker_detail_category") + "：" + SpawnCatalog.KindLabel(kind));

                GameObject prefab = SpawnCatalog.Prefab(id);
                if (prefab == null)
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

            public string Add(string id, int durability, int count)
            {
                if (!_owner.Enabled) return L.K("spawnitem_disabled");
                if (string.IsNullOrEmpty(id)) return L.K("picker_no_selection");

                // 面板是数量的唯一入口：把窗口里的值写回 count（setter 自带「未变则早退 + 钳到 1..10」，
                // 所以只有真的改了才落盘并触发自动保存，面板下次打开就沿用这个值）。
                _owner._count.Value = count;

                _owner._picks.Add(new PickerPick
                {
                    Id = id,
                    Display = SpawnCatalog.Name(id),
                    Durability = 100,
                    Count = Mathf.Clamp(count, 1, 10)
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

                            GameObject spawnedObject = Create(pick.Id, pos);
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

            /// <summary>
            /// 生成一个：优先用名单里已经分类过的那份预制体本体（Resources.LoadAll 期间拿到的引用），
            /// 而不是再把名字丢给 Utils.Create 让它 Resources.Load(name) 重新解析 —— 后者对嵌套路径/同名变体
            /// 会拿到 null，实测日志里的「The Object you want to instantiate is null」就是这条。
            /// </summary>
            private static GameObject Create(string id, Vector2 pos)
            {
                GameObject prefab = SpawnCatalog.Prefab(id);
                if (prefab != null) return UnityEngine.Object.Instantiate(prefab, pos, Quaternion.identity);
                return GameUtils.Create(id, pos, 0f);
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

        }
    }
}
