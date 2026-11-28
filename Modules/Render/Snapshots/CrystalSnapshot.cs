using System.Collections.Generic;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 特殊水晶层（Esp 的水晶分类，与其余表同节拍，0.5s 一次）：场景里每个 CrystalBehaviour，
    /// 标签 = 水晶名 + 「·」+ 效果名（效果名照抄游戏 CrystalBehaviour::OnUse 的取名方式，
    /// 实现见 EntityNames.CrystalEffects）。证据链（AsmScan + UnityPy）：
    ///   · 生成：WorldGeneration/&lt;WorldGenerateTerrain&gt;d__204::MoveNext 用 Resources.Load 取
    ///     "crystalmini"/"crystalsmall"/"crystalmedium"/"crystalbig"/"crystalmassive"（str 模式全命中），
    ///     预制体组件表 = Transform + SpriteRenderer + BuildingEntity(health 25/50/150/350/600) +
    ///     BoxCollider2D|PolygonCollider2D + CrystalBehaviour(crystalSize 0.33/0.66/1.0/1.66/3.0) + Light2D
    ///     (+ UsableObject)；corecrystal 没有 CrystalBehaviour，crystalenemy 是生物（Hostiles 层）。
    ///   · 效果：CrystalBehaviour::GenerationFinished 调 SetUpEffects；SetUpEffects IL_0001 建
    ///     List&lt;CrystalEffect&gt; effects，IL_008a GetRandomEffect 取一个，IL_00b9 effects.Add，
    ///     IL_00d5 以 Random.value &lt; 0.66 决定再加一个（所以一颗水晶 1..N 个效果）；
    ///     IL_019f-01b2 effects.Count == 0 → Destroy(gameObject)，因此「effects 非空」正是「这颗水晶带效果」，
    ///     不需要自己复制它的 Random/crystalSize/深度筛选。
    ///   · 效果名：游戏自己在 CrystalBehaviour::OnUse IL_0066-0082 对每个 effect 做
    ///     Locale::GetBuilding(effect.GetType().Name.ToLower())，这里照抄同一套映射（zh-CN.json:758-774
    ///     的 crystalirradiated/crystalgravity/… 键），取不到才退回去掉 Crystal 前缀的类型名。
    /// </summary>
    internal static class CrystalSnapshot
    {
        internal static readonly List<Entity> Crystals = new List<Entity>();

        internal static void Refresh()
        {
            Crystals.Clear();

            CrystalBehaviour[] found = UnityEngine.Object.FindObjectsOfType<CrystalBehaviour>();
            for (int i = 0; i < found.Length; i++)
            {
                CrystalBehaviour crystal = found[i];
                if (crystal == null) continue;

                // effects 读不到（字段改了名 / 世界还没生成完）时只显示水晶名，不隐藏整类：
                // 没有任何效果的水晶在生成期就被 Destroy（SetUpEffects IL_019f-01b2），所以留下来的
                // 实例要么带效果、要么是生成未完成或控制台刷出来的，两种都值得标出来。
                string effects = EntityNames.CrystalEffects(crystal);

                BuildingEntity bld = crystal.build != null ? crystal.build : crystal.GetComponent<BuildingEntity>();
                string name = bld == null ? crystal.gameObject.name : EntityNames.BuildingLabel(bld);
                Crystals.Add(new Entity
                {
                    Transform = crystal.transform,
                    // 名字一行、效果各占一行：Esp 的多行标签按行绘制，不再把整串压成一行喂给 Draw.Fit。
                    Label = effects.Length == 0 ? name : name + "\n" + effects,
                    Body = null
                });
            }
        }

        internal static void Clear()
        {
            Crystals.Clear();
        }
    }
}
