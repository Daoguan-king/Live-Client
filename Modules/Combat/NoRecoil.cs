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
            _killSpread = Add(new BoolSetting("killSpread", L.T("同时消除弹道散布", "Also remove bullet spread"), false));
        }

        public override string Name => "NoRecoil";

        public override string DisplayName => L.T("无后坐力", "No Recoil");

        public override string Description => L.T(
            "开火瞬间把 knockBack（物理反冲 + 抬枪角度）置 0，可选同时把 verticalSpread（弹道散布）置 0；开火结束立即还原原值。",
            "Zeroes knockBack (kick + muzzle climb) during Fire and optionally verticalSpread; originals are restored right after.");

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
        private static GunScript _gun;
        private static float _knockBack;
        private static float _spread;
        private static bool _saved;

        [HarmonyPrefix]
        private static bool Prefix(GunScript __instance)
        {
            if (!NoRecoil.Active) return true;
            try
            {
                _gun = __instance;
                _knockBack = __instance.knockBack;
                _spread = __instance.verticalSpread;
                _saved = true;
                __instance.knockBack = 0f;
                if (NoRecoil.KillSpread) __instance.verticalSpread = 0f;
            }
            catch (Exception e)
            {
                CombatLog.Once("NoRecoil.Prefix", e);
            }
            return true;
        }

        [HarmonyFinalizer]
        private static void Finalizer(Exception __exception)
        {
            if (!_saved) return;
            _saved = false;
            GunScript gun = _gun;
            _gun = null;
            if (gun == null) return;
            try
            {
                gun.knockBack = _knockBack;
                gun.verticalSpread = _spread;
            }
            catch (Exception e)
            {
                CombatLog.Once("NoRecoil.Finalizer", e);
            }
        }
    }
}
