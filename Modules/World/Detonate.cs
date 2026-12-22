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
            // M12：MineScript.pressed 反射不到时一次性留日志，别让地雷静默哑火。
            if (PressedField == null)
                WorldLog.Once("Detonate.PressedField",
                    new MissingFieldException("MineScript.pressed not found (game update?); mines cannot be detonated"));
            _trigger = Add(new KeybindSetting("trigger", L.K("detonate_detonate_key"), KeyCode.F8));
            _radius = Add(new SliderSetting("radius", L.K("detonate_blast_radius"), 12.0, 1.0, 60.0, 1, " m"));
            _includeCarried = Add(new BoolSetting("carried", L.K("detonate_include_carried_dynamite"), true));
        }

        public override string Name => "Detonate";

        public override string DisplayName => L.K("detonate");

        public override string Description => L.K("tooltip_detonate");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnUpdate()
        {
            if (_trigger.Value == KeyCode.None) return;
            if (!Input.GetKeyDown(_trigger.Value)) return;
            try
            {
                int count = DetonateNearby();
                string note = L.T("已引爆 " + count + " 处", "Detonated " + count);
                if (PressedField == null) note += L.T("（地雷：游戏版本不兼容）", " (mines: game version incompatible)");
                Notifications.Show(note, count > 0);
            }
            catch (Exception e)
            {
                WorldLog.Once("Detonate.Trigger", e);
            }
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

                    if (PlayerCarry.IsCarriedBy(item, body))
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

            // M12：字段反射不到就根本不去扫雷（省一次全场景扫描）；构造期已记过一次日志。
            if (PressedField != null)
            {
                var mines = UnityEngine.Object.FindObjectsOfType<MineScript>();
                if (mines != null)
                {
                    for (int i = 0; i < mines.Length; i++)
                    {
                        MineScript mine = mines[i];
                        if (mine == null) continue;
                        if (Vector2.Distance(mine.transform.position, self) > radius) continue;
                        PressedField.SetValue(mine, true);
                        mine.timeSincePressed = 1f;
                        count++;
                    }
                }
            }

            return count;
        }
    }
}
