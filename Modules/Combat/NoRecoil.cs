using System;
using HarmonyLib;
using Live.Core;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 无后坐力。AsmScan 复核：GunScript::knockBack / verticalSpread 在全程序集里各只有 1 个读取点，
    /// 均在 GunScript::Fire 内 —— knockBack 用于物理反冲（body.rb.velocity）与抬枪动画，verticalSpread 用于弹道散布。
    /// 因此这里在 Fire 前后包夹：前缀存原值并置 0，终结器无条件还原（Fire 抛异常也不会留下 0）。
    /// 注：PlayerCamera::screenShakeMult 路径（Shaker::get_multiplier）没有任何开火调用方，不适用于枪械后坐，故未使用。
    /// </summary>
    public sealed class NoRecoil : ModuleBase
    {
        internal static bool Active;
        internal static bool KillSpread;

        private readonly BoolSetting _killSpread;

        public NoRecoil()
        {
            _killSpread = Add(new BoolSetting("killSpread", L.K("norecoil_also_remove_bullet_spread"), false));
        }

        public override string Name => "NoRecoil";

        public override string DisplayName => L.K("norecoil");

        public override string Description => L.K("tooltip_norecoil");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable()
        {
            Active = true;
            KillSpread = _killSpread.Value;
        }

        public override void OnDisable() => Active = false;

        public override void OnUpdate() => KillSpread = _killSpread.Value;
    }

    [HarmonyPatch(typeof(GunScript), "Fire")]
    internal static class NoRecoilPatch
    {
        private struct Saved
        {
            public GunScript Gun;
            public float KnockBack;
            public float Spread;
            public bool Applied;
        }

        [HarmonyPrefix]
        private static void Prefix(GunScript __instance, out Saved __state)
        {
            __state = new Saved();
            if (!NoRecoil.Active || __instance == null) return;
            try
            {
                __state.Gun = __instance;
                __state.KnockBack = __instance.knockBack;
                __state.Spread = __instance.verticalSpread;
                __state.Applied = true;
                __instance.knockBack = 0f;
                if (NoRecoil.KillSpread) __instance.verticalSpread = 0f;
            }
            catch (Exception e)
            {
                CombatLog.Once("NoRecoil.Prefix", e);
            }
        }

        [HarmonyFinalizer]
        private static void Finalizer(Saved __state, Exception __exception)
        {
            if (!__state.Applied || __state.Gun == null) return;
            try
            {
                __state.Gun.knockBack = __state.KnockBack;
                __state.Gun.verticalSpread = __state.Spread;
            }
            catch (Exception e)
            {
                CombatLog.Once("NoRecoil.Finalizer", e);
            }
        }
    }
}
