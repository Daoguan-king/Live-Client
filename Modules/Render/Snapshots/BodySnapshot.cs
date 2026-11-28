using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// Body 生物层（FindObjectsOfType&lt;Body&gt;，0.5s 一次）。
    /// 位置一律取 transform.position：本程序集未引用 Physics2DModule，禁止触碰 Body::rb。
    /// </summary>
    internal static class BodySnapshot
    {
        internal static readonly List<Entity> Bodies = new List<Entity>();

        internal static void Refresh()
        {
            Bodies.Clear();

            Body player = EntityCache.PlayerBody;
            Body[] found = UnityEngine.Object.FindObjectsOfType<Body>();
            for (int i = 0; i < found.Length; i++)
            {
                Body body = found[i];
                if (body == null) continue;
                // 玩家自己不是「实体」：唯一判据是与 PlayerCamera.main.body 引用相等（Body 的 prefab 名就叫
                // "Body"，不剔除的话关注列表里会出现一条冒充实体的 "Body"，ESP 也只是靠 DrawOne 的 exclude 挡掉）。
                if (body == player) continue;
                Bodies.Add(new Entity
                {
                    Transform = body.transform,
                    Label = EntityNames.BodyLabel(body),
                    Body = body
                });
            }
        }

        internal static void Clear()
        {
            Bodies.Clear();
        }
    }
}
