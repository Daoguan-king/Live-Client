using HarmonyLib;
using Live.Core;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 近战范围（AIM.md §7）。
    ///
    /// 证据：AttackInfo::distance 全程序集只有 1 个 READ 点（Body::Attack IL_050a / IL_079b，
    /// 直接作为 BoxCastAll / RaycastAll 的 distance 实参），没有任何 rangeMultiplier 参与；
    /// AttackInfo 实例每次攻击都 newobj 新建（同 §一），所以 prefix 乘倍率不会累积，也无需还原。
    /// </summary>
    public sealed class MeleeRange : ModuleBase
    {
        /// <summary>功能总开关：补丁内第一行判定。</summary>
        internal static bool Active;

        internal static float Multiplier = 1f;

        private readonly SliderSetting _range;

        public MeleeRange()
        {
            _range = Add(new SliderSetting("range", L.T("范围倍率", "Range multiplier"), 1.5, 1.0, 5.0, 1, "x"));
        }

        public override string Name => "MeleeRange";

        public override string DisplayName => L.T("近战范围", "Melee Range");

        public override string Description => L.T(
            "攻击瞬间把 AttackInfo.distance（挥击盒 / 刺击射线的长度）乘以倍率；空手与所有近战武器一并生效，不影响枪械。",
            "Scales AttackInfo.distance (swing box / thrust ray length) at attack time; covers unarmed and all melee weapons, never firearms.");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable()
        {
            Multiplier = _range.ValueF;
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            Multiplier = 1f;
        }

        public override void OnUpdate() => Multiplier = _range.ValueF;
    }

    [HarmonyPatch(typeof(Body), "Attack")]
    internal static class MeleeRangePatch
    {
        [HarmonyPrefix]
        private static void Prefix(Body __instance, AttackInfo atk)
        {
            if (!MeleeRange.Active || atk == null) return;
            float mult = MeleeRange.Multiplier;
            if (mult <= 1f) return;
            if (atk.distance <= 0f) return;

            // Body::Attack 玩家与全部 NPC 共用：不加归属判定就等于给敌人的挥击也加长。
            PlayerCamera camera = PlayerCamera.main;
            if (camera == null || !ReferenceEquals(camera.body, __instance)) return;

            atk.distance *= mult;
        }
    }
}
