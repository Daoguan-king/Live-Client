using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>容器层（FindObjectsOfType&lt;Container&gt; + 球舱补扫，0.5s 一次）。</summary>
    internal static class ContainerSnapshot
    {
        internal static readonly List<Entity> Containers = new List<Entity>();

        internal static void Refresh()
        {
            Containers.Clear();

            Container[] found = UnityEngine.Object.FindObjectsOfType<Container>();
            for (int i = 0; i < found.Length; i++)
            {
                Container c = found[i];
                if (c == null) continue;
                // 玩家身上/背包里的容器（穿在身上的背包、拿在手里的箱子）不算世界容器：
                // 父链里有 Body / InventorySlot，或已被 ItemNames 记为携带物。与物品层同一个开关。
                if (ItemNames.Carried(c.transform)) continue;
                Containers.Add(new Entity
                {
                    Transform = c.transform,
                    Label = EntityNames.ContainerLabel(c),
                    Body = null
                });
            }

            // 「球舱」(techball)：ESP/查找都找不到它的精确原因 —— 它身上**没有 Container 组件**。
            // UnityPy 读 resources.assets 的组件表（GO path_id 5274）= Transform + SpriteRenderer +
            // Rigidbody2D + BuildingEntity(id "techball", health 300) + DamagingCrate + CircleCollider2D +
            // TechballScript + Light2D，一个 Container 都没有；而 FindObjectsOfType<Container> 是容器层的唯一来源。
            // 它也不是陷阱：IsInteractive 把 TechballScript 排除掉（见 TrapRules 的注释），于是它在任何层都不出现。
            // 归到容器层的依据：prefab 的 BuildingEntity.fullName = "Medical crate"、description =
            // "Has medical items in it."，运行时 BuildingEntity::Start IL_002d-0039 换成 Locale 名
            // （zh-CN.json:732 "techball": "球舱"）；TechballScript 自己没有任何物品逻辑（AsmScan members：
            // 只有 rb 字段 + 弹跳 Update），内容物走 BuildingEntity::CheckDamage 的掉落表。
            // 位置乱飞不影响 WorldToScreenPoint：位置一律取 transform.position（TechballScript::Update 只改
            // Rigidbody2D.velocity），不读 Body::rb。
            TechballScript[] balls = UnityEngine.Object.FindObjectsOfType<TechballScript>();
            for (int i = 0; i < balls.Length; i++)
            {
                TechballScript ball = balls[i];
                if (ball == null) continue;
                if (ball.GetComponent<Container>() != null) continue;   // 万一运行期又挂了 Container，别列两次
                BuildingEntity bld = ball.GetComponent<BuildingEntity>();
                Containers.Add(new Entity
                {
                    Transform = ball.transform,
                    Label = bld == null ? ball.gameObject.name : EntityNames.BuildingLabel(bld),
                    Body = null
                });
            }
        }

        internal static void Clear()
        {
            Containers.Clear();
        }
    }
}
