using System;
using Live.Core;
using UnityEngine;
using GameUtils = global::Utils;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 刷物品：分类 → 物品 → 数量 → 一键生成到玩家前方。
    /// AsmScan 复核（证据见 docs/MISC.md §1）：
    ///   · 生成入口 Utils::Create(String id, Vector2 pos, Single rot)，id 就是 Item::GlobalItems 的 Key
    ///     （原版 ConsoleScript::&lt;RegisterAllCommands&gt;b__51_5 把 pool 里的字符串原样喂给它）；
    ///   · 原版 spawn 命令（b__51_4）生成后只补两件事：
    ///       Item::SetCondition(1f)（prefab 序列化耐久不是 100，原版默认 1f）、
    ///       AmmoScript::rounds = RoundToInt(maxRounds * condition)（仅 AmmoScript::itemType == 1 的弹药类）；
    ///   · 注册由 Item::Start 自己完成（Item 上没有 Setup 方法），所以补完这两项就够。
    /// 纯主动调用，没有 Harmony 补丁：模块关闭时对游戏零影响。
    /// </summary>
    public sealed class SpawnItem : ModuleBase
    {
        /// <summary>生成点在玩家前方的距离（米）：避开玩家自身碰撞体。</summary>
        private const float SpawnDistance = 1.5f;

        /// <summary>一次生成多个时的环形散开半径，避免 N 个物品叠在同一格。</summary>
        private const float SpreadRadius = 0.35f;

        private readonly CategoryPicker _picker;
        private readonly SliderSetting _count;

        private bool _failed;

        public SpawnItem()
        {
            // 键名 / 显示名不变：category / item；两级下拉走 CategoryPicker（与 Search/Xray/IdPicker 同一份）。
            _picker = new CategoryPicker("SpawnItem", "category", L.T("分类", "Category"),
                "item", L.T("物品", "Item"), s => Add(s), PickerSignature, BuildItemGroups);
            _count = Add(new SliderSetting("count", L.T("数量", "Amount"), 1, 1, 10, 0));
            Add(new ActionSetting("spawn", SpawnText, Generate));
            SyncDatabase();
        }

        public override string Name => "SpawnItem";

        public override string DisplayName => L.T("刷物品", "Item Spawner");

        public override string Description => L.T(
            "在玩家前方生成指定物品（分类 → 物品 → 数量），按原版 spawn 命令补耐久与弹药。",
            "Spawns the selected item in front of the player (category → item → amount); durability and ammo are filled like the vanilla spawn command.");

        public override ModuleCategory Category => ModuleCategory.Misc;

        public override void OnEnable()
        {
            _failed = false;
            SyncDatabase();
        }

        public override void OnUpdate() => SyncDatabase();

        /// <summary>
        /// 建库是世界生成之后才可能的，这里做成版本号同步：数据库没变化时只有一次整数比较，
        /// 变化时重建分类 / 物品下拉（包括菜单里刚生成世界的那一帧）。分类序号保留（旧实现强制回 0，
        /// 是复制时的漂移：语言切换会把玩家选的分类重置），条目序号回 0（组变了，旧序号没有意义）。
        /// </summary>
        private void SyncDatabase() => _picker.Sync();

        private static int PickerSignature()
        {
            ItemDatabase.Ensure();
            return (ItemDatabase.Version * 397) ^ (int)L.Language;
        }

        private static void BuildItemGroups(CategoryPicker picker)
        {
            int count = ItemDatabase.CategoryCount;
            for (int i = 0; i < count; i++) picker.AddItemCategory(ItemDatabase.CategoryAt(i));
        }

        private string SpawnText()
        {
            // 设置弹层每次绘制都会取一次按钮文字，顺带把数据库 / 下拉同步好（版本号未变时开销为一次比较）。
            SyncDatabase();
            if (!Enabled) return L.T("未启用", "Disabled");
            if (PlayerBody() == null) return L.T("未进入游戏", "Not in game");
            if (_failed) return L.T("生成失败（见日志）", "Spawn failed (see log)");
            return L.T("生成", "Spawn");
        }

        private void Generate()
        {
            if (!Enabled) return;

            _failed = false;   // 再点一次就重试：旧失败标记先清掉（旧实现是分类变更时清）
            SyncDatabase();
            Body body = PlayerBody();
            // 未进入游戏时按钮文字已经是「未进入游戏」，按需求点击不做事（也不写日志）。
            if (body == null) return;

            string id = _picker.Current.Id;
            if (string.IsNullOrEmpty(id))
            {
                _failed = true;
                MiscLog.Once("SpawnItem.NoItem", new InvalidOperationException(
                    "no item selected (category=" + _picker.CategoryIndex + ", item=" + _picker.ItemIndex + ")"));
                return;
            }

            try
            {
                Vector2 origin = body.transform.position;
                Vector2 dir = AimDirection(body, origin);
                int amount = Mathf.Clamp(Mathf.RoundToInt(_count.ValueF), 1, 10);

                for (int i = 0; i < amount; i++)
                {
                    Vector2 pos = origin + dir * SpawnDistance + Spread(dir, i, amount);
                    GameObject spawned = GameUtils.Create(id, pos, 0f);
                    if (spawned == null)
                    {
                        _failed = true;
                        MiscLog.Once("SpawnItem.CreateNull:" + id, new InvalidOperationException(
                            "Utils.Create returned null for id \"" + id + "\""));
                        return;
                    }

                    Item item = spawned.GetComponent<Item>();
                    if (item != null)
                    {
                        item.SetCondition(1f);
                        AmmoScript ammo = spawned.GetComponent<AmmoScript>();
                        if (ammo != null && (int)ammo.itemType == 1) ammo.rounds = ammo.maxRounds;
                    }
                }

                _failed = false;
            }
            catch (Exception e)
            {
                _failed = true;
                MiscLog.Once("SpawnItem.Generate", e);
            }
        }

        /// <summary>唯一「自己」判据：PlayerCamera.main.body（不按 tag / 名字猜）。</summary>
        private static Body PlayerBody()
        {
            PlayerCamera camera = PlayerCamera.main;
            return camera != null ? camera.body : null;
        }

        /// <summary>
        /// 「前方」= 角色当前朝向：Body::targetLookPos 是游戏自己的瞄准点（唯一写入点 PlayerCamera::HandleInput，
        /// 双读点 Body::Attack / HandleVisuals / GrapplingHook::Facing 都拿它当朝向），比直接读鼠标更贴近"人物面向"。
        /// 拿不到时退回鼠标世界坐标，再退回朝上。
        /// </summary>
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

        /// <summary>多件物品绕生成点均匀散开；第一件仍在正前方。</summary>
        private static Vector2 Spread(Vector2 dir, int index, int count)
        {
            if (count <= 1) return Vector2.zero;
            float rad = index * (360f / count) * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            return new Vector2(dir.x * cos - dir.y * sin, dir.x * sin + dir.y * cos) * SpreadRadius;
        }
    }
}
