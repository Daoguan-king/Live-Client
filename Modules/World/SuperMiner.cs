using System;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 超级矿工。复核结论（types / str / il / calls）：
    ///   · 程序集里没有 Dig/Mine/Pickaxe/Drill/Excavate 这类"挖掘"类型或方法
    ///     （types "(Dig|Pickaxe|Drill|Excavat|Ore|Mining)" 只命中 CargoDrillPod / DrillPod，都是传送钻舱；
    ///      str "dig" 只命中物品 id "primitivediggingtool"/"makeshiftdiggingtool"/"wooddiggingtool"）。
    ///   · 挖方块唯一玩家路径是近战：Body::Attack(AttackInfo atk, Int32 slot) 内 IL_0804 起
    ///       world.DamageBlock(pos, atk.structuralDamage * 系数, hitSound, bonusMetal);
    ///     calls "WorldGeneration::DamageBlock" TOTAL=8，其中 6 个是炮塔/激光无人机/蜘蛛/夹子等地形伤害，
    ///     所以补 DamageBlock 会连 AI 一起放大；这里只补 Body::Attack，并限定 __instance == PlayerCamera.main.body。
    /// 只放大玩家攻击的结构伤害（structuralDamage），不改伤害/击退等其它字段，因此不会额外伤人。
    /// </summary>
    public sealed class SuperMiner : ModuleBase
    {
        internal static bool Active;
        internal static float Multiplier = 5f;
        internal static float Floor;

        private readonly SliderSetting _multiplier;
        private readonly SliderSetting _floor;

        public SuperMiner()
        {
            _multiplier = Add(new SliderSetting("multiplier", L.K("superminer_dig_multiplier"), 5.0, 1.0, 100.0, 1, "x"));
            _floor = Add(new SliderSetting("floor", L.K("superminer_minimum_structural_damage"), 0.0, 0.0, 100.0, 1));
        }

        public override string Name => "SuperMiner";

        public override string DisplayName => L.K("superminer");

        public override string Description => L.K("tooltip_superminer");

        public override ModuleCategory Category => ModuleCategory.World;

        public override void OnEnable()
        {
            Multiplier = _multiplier.ValueF;
            Floor = _floor.ValueF;
            _multiplier.Changed += Sync;
            _floor.Changed += Sync;
            Sync();
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            _multiplier.Changed -= Sync;
            _floor.Changed -= Sync;
        }

        private void Sync()
        {
            Multiplier = _multiplier.ValueF;
            Floor = _floor.ValueF;
        }
    }

    [HarmonyPatch(typeof(Body), "Attack")]
    internal static class SuperMinerPatch
    {
        [HarmonyPrefix]
        private static void Prefix(Body __instance, AttackInfo __0)
        {
            if (!SuperMiner.Active) return;
            try
            {
                if (__instance == null || __0 == null) return;
                PlayerCamera camera = PlayerCamera.main;
                if (camera == null || __instance != camera.body) return;
                float structural = __0.structuralDamage;
                if (structural <= 0f && SuperMiner.Floor <= 0f) return;
                if (SuperMiner.Floor > structural) structural = SuperMiner.Floor;
                __0.structuralDamage = structural * SuperMiner.Multiplier;
            }
            catch (Exception e)
            {
                WorldLog.Once("SuperMiner.Prefix", e);
            }
        }
    }
}
