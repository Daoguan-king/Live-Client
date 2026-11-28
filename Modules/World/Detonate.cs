using System;
using HarmonyLib;
using Live.Core;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 一键引爆。AsmScan 复核（types / members / fld / il / calls）：
    ///   · 炸药（物品 id "dynamite"）爆炸由 CustomItemBehaviour.DynamiteExplode() 完成：
    ///       Destroy(gameObject); WorldGeneration.CreateExplosion(new ExplosionParams{ position = transform.position, range = 18f, structuralDamage = 2000f });
    ///     原游戏是通过 Item/&lt;&gt;c::&lt;SetupItems&gt;b__43_223 里 Invoke("DynamiteExplode", 5f) 触发的，
    ///     所以这里直接调用同一个方法（calls DynamiteExplode TOTAL=0，只能从 CustomItemBehaviour 上取）。
    ///   · 地雷（MineScript）不提供公开引爆方法：Update 里
    ///       if (!pressed) return; timeSincePressed += dt; if (exploded) return;
    ///       if (timeSincePressed &gt; 0.8f) { exploded = true; build.health = 0f; WorldGeneration.CreateExplosion(...); }
    ///     所以要引爆只能把 pressed 置 true（private，用 AccessTools 反射）并把 timeSincePressed 顶到 0.8 以上，
    ///     爆炸、伤害、音效仍全部由游戏自己的 Update 执行。不自己造伤害。
    ///   · 携带中的炸药棒：Container::LoadItem 只把 transform.position 设成「装入那一刻的容器位置」，
    ///     之后不再跟随玩家（背包格里的则是 Body::PickUpItem 的 localPosition=0），所以原来的半径判定
    ///     会把身上带的炸药漏掉——这就是用户实测「无法引爆身上携带的炸药棒」的根因。
    ///     现在沿 transform.parent 向上找 Body 判定携带，命中就在玩家位置复刻同一套爆炸参数并销毁物品。
    /// </summary>
    public sealed class Detonate : ModuleBase
    {
        private static readonly System.Reflection.FieldInfo PressedField =
            AccessTools.Field(typeof(MineScript), "pressed");

        private readonly KeybindSetting _trigger;
        private readonly SliderSetting _radius;
        private readonly BoolSetting _includeCarried;

        public Detonate()
        {
            _trigger = Add(new KeybindSetting("trigger", L.T("引爆键", "Detonate key"), KeyCode.F8));
            _radius = Add(new SliderSetting("radius", L.T("引爆半径", "Blast radius"), 12.0, 1.0, 60.0, 1, " m"));
            _includeCarried = Add(new BoolSetting("carried", L.T("含随身携带的炸药棒", "Include carried dynamite"), true));
        }

        public override string Name => "Detonate";

        public override string DisplayName => L.T("一键引爆", "One-Key Detonate");

        public override string Description => L.T(
            "按引爆键把半径内的炸药（dynamite）和地雷（MineScript）交给游戏自己的爆炸逻辑引爆；随身携带的炸药棒也会一起炸。",
            "Press the key to trigger every dynamite and mine nearby through the game's own explosion logic; carried dynamite goes off too.");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnUpdate()
        {
            if (_trigger.Value == KeyCode.None) return;
            if (!Input.GetKeyDown(_trigger.Value)) return;
            try
            {
                int count = DetonateNearby();
                Notifications.Show(L.T("已引爆 " + count + " 处", "Detonated " + count), count > 0);
            }
            catch (Exception e)
            {
                WorldLog.Once("Detonate.Trigger", e);
            }
        }

        /// <summary>
        /// 是否由该玩家携带：沿 transform.parent 向上走，碰到 Body 就说明挂在玩家的插槽/肢体/随身容器之下。
        /// 地上的物品 parent 为 null（刚体在模拟），世界箱子里物品的父链只到箱子（Container::LoadItem），
        /// 所以这条判据天生只命中「玩家自己携带」，不碰世界里的其它爆炸物。
        /// 兜底：万一插槽/肢体层级不在 Body 之下，再用公开的插槽 API 复核一次。
        /// </summary>
        private static bool IsCarriedBy(Item item, Body body)
        {
            for (Transform t = item.transform.parent; t != null; t = t.parent)
            {
                Body owner = t.GetComponent<Body>();
                if (owner != null) return ReferenceEquals(owner, body);
            }

            if (body.HoldingItem(item)) return true;

            InventorySlot[] slots = body.slots;
            if (slots == null) return false;
            for (int i = 0; i < slots.Length; i++)
            {
                if (ReferenceEquals(body.GetItem(i), item)) return true;
            }

            return false;
        }

        /// <summary>
        /// 复刻 CustomItemBehaviour.DynamiteExplode 的爆炸参数（il 取证：range 18f / structuralDamage 2000f），
        /// 只把位置换成给定点：携带中的炸药不该在「装入那一刻的容器坐标」上炸。
        /// </summary>
        private static void ExplodeAt(Vector2 position)
        {
            WorldGeneration.CreateExplosion(new ExplosionParams
            {
                position = position,
                range = 18f,
                structuralDamage = 2000f
            });
        }

        private int DetonateNearby()
        {
            PlayerCamera camera = PlayerCamera.main;
            Body body = camera != null ? camera.body : null;
            if (body == null) return 0;

            Vector2 self = body.transform.position;
            float radius = _radius.ValueF;
            int count = 0;

            var all = Item.allItems;
            if (all != null)
            {
                for (int i = all.Count - 1; i >= 0; i--)
                {
                    Item item = all[i];
                    if (item == null || item.id != "dynamite") continue;
                    CustomItemBehaviour behaviour = item.GetComponent<CustomItemBehaviour>();
                    if (behaviour == null) continue;

                    if (IsCarriedBy(item, body))
                    {
                        if (!_includeCarried.Value) continue;
                        // 携带中的坐标不可靠（见类型注释），所以不看半径，直接在玩家位置炸并销毁物品。
                        ExplodeAt(self);
                        UnityEngine.Object.Destroy(item.gameObject);
                        count++;
                        continue;
                    }

                    if (Vector2.Distance(item.transform.position, self) > radius) continue;
                    behaviour.DynamiteExplode();
                    count++;
                }
            }

            var mines = UnityEngine.Object.FindObjectsOfType<MineScript>();
            if (mines != null)
            {
                for (int i = 0; i < mines.Length; i++)
                {
                    MineScript mine = mines[i];
                    if (mine == null) continue;
                    if (Vector2.Distance(mine.transform.position, self) > radius) continue;
                    if (PressedField == null) continue;
                    PressedField.SetValue(mine, true);
                    mine.timeSincePressed = 1f;
                    count++;
                }
            }

            return count;
        }
    }
}
