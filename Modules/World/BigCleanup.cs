using System;
using System.Collections.Generic;
using Live.Core;
using Live.Modules.Misc;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 大扫除：按半径 + 指定 id 清理世界里的物品（默认清「弹壳」）。
    ///
    /// 证据（AsmScan，Assembly-CSharp.dll）：
    ///   · 物品全局清单 = <c>Item::allItems</c>（public static List&lt;Item&gt;，members "Item"）：
    ///     <c>Item::Start</c> IL_0048-004e 把自身 Add 进表，<c>Item::OnDestroy</c> IL_0000-000b 再 Remove
    ///     ⇒ 运行时表里永远是活着的物品，销毁后自动摘掉。
    ///   · 物品 id = <c>Item::id</c>（public String），与 <c>Item::GlobalItems</c> 的 Key、
    ///     <c>Utils::Create(String id, Vector2 pos, Single rot)</c> 的入参是同一套键（见 ItemDatabase 注释）。
    ///   · 位置 = <c>item.transform.position</c>：世界物品都是 <c>Object::Instantiate(prefab, Vector3, Quaternion)</c>
    ///     生成的无父物体（WorldGeneration::DistributeEntities IL_01a9、Utils::Create IL_001c），
    ///     所以 transform.position 就是世界坐标，不需要 WorldToBlockPos 换算。
    ///   · 「弹壳」的 id 是 <c>"casing"</c>：GunScript::Update IL_0251 ldstr "casing" → Resources.Load → Instantiate
    ///     （枪机抛壳时生成），Item::GlobalItems 里 category = "custom"、显示名「弹壳」
    ///     （SaveEditor/work/data/items.json: id "casing" / name "弹壳"）。
    ///
    /// 删除方式：<c>UnityEngine.Object.Destroy(item.gameObject)</c>，理由：
    ///   · 这就是游戏自己的物品销毁路径 —— Item::Update IL_016f-0175（耐久归零）与
    ///     WorldGeneration/&lt;Clear&gt;d__171::MoveNext IL_00c7-00ce 都是 "Destroy(item.gameObject)"，
    ///     销毁后 Item::OnDestroy 负责把它从 allItems 摘掉；
    ///   · 不走 <c>Container::ContainerBroke()</c>（Item::Update IL_00bb-00cc 的容器分支）：那条路径会把
    ///     容器里的东西 Unload 到地上（Container::UnloadItem 会 SetParent 到世界），等于把垃圾换个地方留下；
    ///     容器 GameObject 被销毁时其内部物品随层级一起销毁，不会再留在地上。
    ///   · 不走 <c>Body::PickUpItem</c> 之类的拾取路径：那会把物品塞进玩家身上，与「清理」语义相反。
    ///
    /// 边界：
    ///   · 只在点击「立即清理」时扫一次 <c>Item::allItems</c>，不做每帧扫描（OnUpdate 只同步选择器版本号）。
    ///   · 玩家携带物一律跳过：手上/背上/腰上/背包里的物品 parent 链最终都落到
    ///     <c>PlayerCamera.main.body.transform</c>（Body::PickUpItem / Body::WearWearable 用 Transform::SetParent 挂到肢体），
    ///     这里沿 parent 上溯，命中玩家 transform 就跳过；容器里的物品同理（Container::LoadItem set_parent 到容器）。
    ///   · 半径按物品中心点的 2D 距离算（米）；容器内部的物品用的是容器中心点，两者一起被选/被清。
    ///   · 目标 id 为空时不做任何事（空名单 = 不动，避免误清全场）。
    ///   · 危险操作：与跳层一致的两步确认 —— 先勾 ① 解锁，再点 ② 立即清理；每次执行后自动回到锁定状态。
    /// </summary>
    public sealed class BigCleanup : ModuleBase
    {
        private readonly SliderSetting _radius;
        private readonly TextSetting _targets;
        private readonly IdPicker _pick;
        private readonly BoolSetting _arm;

        public BigCleanup()
        {
            _radius = Add(new SliderSetting("radius", L.K("bigcleanup_radius"), 20.0, 1.0, 100.0, 1, "m"));
            // 隐藏存储项（IdPicker 维护），默认先放「弹壳」：装了就有一个可直接用的目标。
            _targets = Add(new TextSetting("targets", L.K("bigcleanup_targets"), "casing"));
            _pick = new IdPicker("BigCleanup.targets", "targets", _targets, Signature, BuildGroups, s => Add(s));
            _arm = Add(new BoolSetting("arm", L.K("bigcleanup_1_unlock_cleanup"), false));
            Add(new ActionSetting("clean", CleanText, Clean));
            _pick.Sync();
        }

        public override string Name => "BigCleanup";

        public override string DisplayName => L.K("bigcleanup");

        public override string Description => L.K("tooltip_bigcleanup");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnEnable() => _pick.Sync();

        public override void OnDisable() => _arm.Value = false;

        /// <summary>选择器每拍同步一次：raw 变了才重解析，数据源签名变了才重建分组（不是世界扫描）。</summary>
        public override void OnUpdate() => _pick.Sync();

        /// <summary>数据源版本号：物品库建好 / 换语言时重建候选（O(1)，IdPicker 每拍会读）。</summary>
        private int Signature() => (ItemDatabase.Version * 397) ^ (int)L.Language;

        /// <summary>候选分组 = 物品库的每个分类（与「刷物品」同一套数据源与显示名）。</summary>
        private void BuildGroups(IdPicker picker)
        {
            ItemDatabase.Ensure();
            int count = ItemDatabase.CategoryCount;
            for (int i = 0; i < count; i++)
                IdPicker.AddCategory(picker, ItemDatabase.CategoryAt(i));
        }

        private string CleanText()
        {
            // 设置弹层每次绘制都会取一次按钮文字，顺带把选择器同步好（版本号未变时只是一次比较）。
            _pick.Sync();
            if (!Enabled) return L.K("bigcleanup_disabled");
            if (PlayerBody() == null) return L.K("bigcleanup_not_in_game");
            if (!_arm.Value) return L.K("bigcleanup_1_tick_to_unlock");
            return L.T("② 立即清理 " + _radius.DisplayValue + " 内的目标", "2) Clean targets within " + _radius.DisplayValue);
        }

        /// <summary>点击时扫一次：Item::allItems 快照 → id 命中 → 半径内 → 非玩家携带 → Destroy。</summary>
        private void Clean()
        {
            if (!Enabled) return;
            _pick.Sync();

            Body body = PlayerBody();
            if (body == null)
            {
                Notifications.Show(L.K("bigcleanup_not_in_game"), false);
                return;
            }
            if (!_arm.Value)
            {
                Notifications.Show(L.K("bigcleanup_tick_to_unlock_first"), false);
                return;
            }

            string[] ids = _pick.Tokens;
            if (ids == null || ids.Length == 0)
            {
                Notifications.Show(L.K("bigcleanup_no_targets_add_ids_with_the_picker"), false);
                return;
            }

            // 每次点击都要重新解锁：清一次之后立刻回到锁定状态，手滑连点不会连清两轮。
            _arm.Value = false;

            Vector2 origin = body.transform.position;
            Transform player = body.transform;
            float radius = _radius.ValueF;
            float sqrRadius = radius * radius;

            int removed = 0;
            try
            {
                List<Item> all = Item.allItems;
                if (all != null && all.Count > 0)
                {
                    // 快照：Destroy 会改 allItems（Item::OnDestroy），不能在原表上迭代。
                    Item[] snapshot = all.ToArray();
                    for (int i = 0; i < snapshot.Length; i++)
                    {
                        Item item = snapshot[i];
                        if (item == null) continue;
                        if (!IsTarget(item.id, ids)) continue;
                        if (IsCarried(item.transform, player)) continue;
                        Vector2 pos = item.transform.position;
                        if ((pos - origin).sqrMagnitude > sqrRadius) continue;
                        UnityEngine.Object.Destroy(item.gameObject);
                        removed++;
                    }
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("BigCleanup.Clean", e);
                Notifications.Show(L.K("bigcleanup_cleanup_failed_see_log"), false);
                return;
            }

            LivePlugin.Log?.LogInfo("[World] BigCleanup: destroyed " + removed + " item(s) within " +
                radius.ToString("0.0") + "m (" + ids.Length + " target id(s))");
            Notifications.Show(L.T(
                "已清理 " + removed + " 个物品（" + radius.ToString("0.0") + " 米内）",
                "Removed " + removed + " item(s) within " + radius.ToString("0.0") + " m"), removed > 0);
        }

        /// <summary>唯一「自己」判据：PlayerCamera.main.body（与 SpawnItem / SkipLayer 一致，不按 tag 猜）。</summary>
        private static Body PlayerBody()
        {
            PlayerCamera camera = PlayerCamera.main;
            return camera != null ? camera.body : null;
        }

        private static bool IsTarget(string id, string[] ids)
        {
            if (string.IsNullOrEmpty(id)) return false;
            for (int i = 0; i < ids.Length; i++)
                if (string.Equals(id, ids[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// 玩家携带物：沿 parent 上溯命中玩家 transform 即算（Body::PickUpItem / WearWearable 用
        /// Transform::SetParent 挂到肢体，Container::LoadItem 挂到容器，容器再挂到玩家身上）。
        /// 深度封顶 16 层：正常挂载最多「肢体 → 容器 → 物品」三层，超过就是世界里的物体。
        /// </summary>
        private static bool IsCarried(Transform item, Transform player)
        {
            if (item == null || player == null) return false;
            Transform t = item;
            for (int depth = 0; depth < 16 && t != null; depth++)
            {
                if (t == player) return true;
                t = t.parent;
            }
            return false;
        }
    }
}
