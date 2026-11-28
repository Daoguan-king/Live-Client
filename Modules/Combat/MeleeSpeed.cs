using HarmonyLib;
using Live.Core;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 近战攻速（AIM.md §6）。
    ///
    /// 证据：冷却挂在 Body::attackCooldown（public Single），由 Body::Attack IL_034b–037f 从
    /// AttackInfo::cooldown 换算写入，Body::HandleVariableUpdates IL_027b–0288 每帧 -deltaTime；
    /// UI 冷却圈读 PlayerCamera::lastAttackCool（Body::Attack IL_072c–0737 写）。
    ///
    /// 用 postfix 除冷却而不是在 prefix 改 atk.cooldown：这样 TryExertSound(atk.cooldown*1.15) 的气声节奏
    /// 保持原样，且命中后的 3.5x 惩罚（IL_0713–0727）也一并被同比缩短。
    /// </summary>
    public sealed class MeleeSpeed : ModuleBase
    {
        /// <summary>功能总开关：补丁内第一行判定。</summary>
        internal static bool Active;

        internal static float Multiplier = 1f;

        private readonly SliderSetting _mult;

        public MeleeSpeed()
        {
            _mult = Add(new SliderSetting("mult", L.T("攻速倍率", "Attack speed multiplier"), 1.5, 1.0, 5.0, 1, "x"));
        }

        public override string Name => "MeleeSpeed";

        public override string DisplayName => L.T("近战攻速", "Melee Speed");

        public override string Description => L.T(
            "近战命中/挥出后把角色攻击冷却按倍率缩短，并同步 UI 冷却圈；空手与所有近战武器一并生效。",
            "Divides the attack cooldown right after a successful melee attack and syncs the UI cooldown ring; covers unarmed and all melee weapons.");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable()
        {
            Multiplier = _mult.ValueF;
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            Multiplier = 1f;
        }

        public override void OnUpdate() => Multiplier = _mult.ValueF;
    }

    [HarmonyPatch(typeof(Body), "Attack")]
    internal static class MeleeSpeedPatch
    {
        [HarmonyPostfix]
        private static void Postfix(Body __instance, bool __result)
        {
            if (!MeleeSpeed.Active || !__result || __instance == null) return;
            float mult = MeleeSpeed.Multiplier;
            if (mult <= 1f) return;

            // Body::Attack 是玩家与所有 NPC 共用的方法（敌人挥击同样走这里），因此必须按引用相等
            // 判定「这次攻击的 Body 就是玩家本体」；否则敌人自己的冷却也被除，玩家还白白吃到一次
            // 别人的攻速加成。PlayerCamera::main 在开局前为 null，此时无法判定归属，一律不动。
            PlayerCamera camera = PlayerCamera.main;
            if (camera == null || !ReferenceEquals(camera.body, __instance)) return;

            if (__instance.attackCooldown > 0f) __instance.attackCooldown /= mult;

            // lastAttackCool 只供玩家的冷却圈读（PlayerCamera::HandleWorldUI 读它），
            // 所以只在玩家本体攻击后写；Body::Attack IL_072c/0a85 是不加判定直接写的（连敌人也写），
            // 这里补上玩家门禁后玩家自己的值仍然是最新的。
            camera.lastAttackCool = __instance.attackCooldown;
        }
    }
}
