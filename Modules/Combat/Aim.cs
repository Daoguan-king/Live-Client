using System;
using System.Collections.Generic;
using HarmonyLib;
using Live.Core;
using Live.Modules.Render;
using Live.Patches;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 自瞄（AIM.md §4 rank1）：设置项 + 模块生命周期 + Harmony 门禁。
    ///
    /// 选靶不在这里。目标枚举与瞄准点计算全部在 AimTargets.cs，候选只来自 EntityCache 的共享快照
    /// （Bodies / Hostiles / Traps）；本类不再有 FindObjectsOfType，也不再持有自己的扫描节拍 ——
    /// 锁靶的样本与 ESP 画出来的是同一次扫描的同一份数据。
    ///
    /// 证据（AIM.md §4.1 / §9）：FireInfo::dir 全程序集只有 1 个 READ 点，即 TurretScript::Shoot 本身
    /// （IL_0001 ldfld FireInfo::pos / IL_0007 ldfld FireInfo::dir → IL_003c Physics2D::RaycastAll）；
    /// GunScript::Fire 在 newobj FireInfo 之后立刻调用 Shoot（IL_021d），中间没有任何其它写 dir 的代码。
    /// 因此 prefix 改写 info.dir 是最后一手，不动视觉、不动朝向。
    ///
    /// 只对玩家开的枪生效（门禁 v2，见 AimFireGunPatch）：
    ///   ① FireInfo::ignoreBody 在 GunScript::Fire IL_01f4-01f9 恒为 (suicide == false)；
    ///   ② Shoot 必须发生在 GunScript::Fire 的调用栈里（_firing != null）。GunScript::Fire 的调用点只有两个
    ///      （AsmScan calls GunScript::Fire TOTAL=2）：GunScript::Update IL_005b（玩家扣扳机，triggerPressed
    ///      由输入置位）与 SelfHarmer/&lt;GunSuicide&gt;d__8（自杀枪，suicide=true 被 ① 挡掉）。
    ///      炮塔 / 天花板炮塔 / 枪雷 / 守卫走的是另外四个 Shoot 调用点（AsmScan calls TurretScript::Shoot
    ///      TOTAL=5：TurretScript::Update、CeilingTurret::OnWillRenderObject、GunmineScript::OnWillRenderObject、
    ///      GuardScript::Fire），它们的 Shoot 不在 GunScript::Fire 的调用栈里，因此不可能通过 ②。
    ///
    /// 旧版第二道门禁是「枪口 info.pos 距玩家 limbs[1] &lt;= 3m」的几何猜测，已删除。它错在两处：
    ///   · info.pos 不是手心，是 GunScript.barrel.transform.position（IL_017c-01a1：suicide 为假时取 barrel）；
    ///   · barrel 是枪械预制体的子物体，自身长度 pistol 0.958m / rifle 1.932m / shotgun 3.207m
    ///     （UnityPy 读 resources.assets 的 Transform m_LocalPosition：3524/3444/4703），
    ///     3m 的预算被枪身长度吃光 —— 这就是「只有手枪能自瞄」的来源。现在每类枪首次开火会打一条
    ///     含「枪口→limbs[1]」实测距离的门禁取证日志（NoteMuzzle），可对照确认。
    ///
    /// 「不是 Body 的敌人」（守卫 / shadecrawler / 显现体 CrystalEnemy）读 EntityCache.Hostiles，
    /// 「不是 Body 的装置」（尖刺 / 碎颅者 / 炮塔 / 地雷…）读 EntityCache.Traps —— 两张表都与 Esp 共用
    /// 同一张 0.5s 快照，判据见 HostileSnapshot / TrapSnapshot。
    ///
    /// FOV 的轴 = info.dir，即玩家这一枪当前的真实朝向（源 Body::targetLookPos →
    /// Body::HandleVisuals 转手持物 → GunScript::Fire 取 transform.right，AIM.md §3）；
    /// fov >= 180 时不限角度。
    /// </summary>
    public sealed class Aim : ModuleBase
    {
        /// <summary>功能总开关：补丁内第一行判定。</summary>
        internal static bool Active;

        internal static float Range = 20f;
        internal static float Fov = 30f;

        /// <summary>
        /// 最终瞄点的纵向偏移（世界单位/格，正数抬高、负数压低）：AimTargets 在算出
        /// bounds.center / ClosestPoint 之后统一叠加，生物 / 非 Body 敌对 / 陷阱三类全部生效。
        /// 细长或低矮目标（捕兽夹、尖刺条）的 collider 中心常高于实际要打的那一截，正是「擦头而过」的来源。
        /// </summary>
        internal static float AimOffsetY;

        /// <summary>0 = 最近，1 = 最靠近准星。</summary>
        internal static int Priority;

        /// <summary>true = 仅守卫 / tag "Scientist"（AIM.md §4.2 的可用敌我判据）。</summary>
        internal static bool HostileOnly = true;

        /// <summary>
        /// 瞄准陷阱（默认开）：候选来自 EntityCache.Traps 整层 —— 炮塔 / 天花板炮塔 / 激光无人机 / 枪雷 /
        /// 地雷 / 捕兽夹 / 风扇 / 尖刺 / 锯片 / 碎颅者（StalactiteDropper）等，判据见 TrapSnapshot.Refresh。
        /// 旧实现只收 TurretScript/CeilingTurret/LaserDroneScript/GunmineScript 四个类型，且默认关，
        /// 这正是「自瞄瞄不到陷阱」的两个直接原因。
        /// </summary>
        internal static bool AimTraps;

        private readonly SliderSetting _range;
        private readonly SliderSetting _fov;
        private readonly EnumSetting _priority;
        private readonly EnumSetting _targets;
        private readonly BoolSetting _traps;
        private readonly SliderSetting _offsetY;

        public Aim()
        {
            _range = Add(new SliderSetting("range", L.T("距离上限 (m)", "Max range (m)"), 20.0, 1.0, 40.0, 1));
            _fov = Add(new SliderSetting("fov", L.T("视野角度 (°)", "Aim cone (°)"), 30.0, 1.0, 180.0, 0));
            _priority = Add(new EnumSetting("priority", L.T("选靶优先级", "Target priority"), new[]
            {
                L.T("最近", "Nearest"),
                L.T("最靠近准星", "Closest to crosshair")
            }, 0));
            _targets = Add(new EnumSetting("targets", L.T("目标筛选", "Target filter"), new[]
            {
                L.T("仅敌对", "Hostiles only"),
                L.T("所有非本人生物", "All other bodies")
            }, 0));
            // key 从 "traps" 改成 "aimTraps"：旧配置里残留的 traps=0（老默认值）会把新默认值盖掉，
            // 正是「用户以为自瞄坏了」的来源。换 key 让新默认值对已存在的配置文件也生效（一次性重置）。
            _traps = Add(new BoolSetting("aimTraps", L.T("瞄准陷阱", "Aim at traps"), true));
            // 默认 0 = 与旧版逐字节一致（没有实机样本前不改默认行为）；打细长/低矮目标擦头时往下拉。
            _offsetY = Add(new SliderSetting("aimOffsetY",
                L.T("瞄点纵向偏移（格）", "Aim point vertical offset (tiles)"), 0.0, -0.5, 0.5, 2));
        }

        public override string Name => "Aim";

        public override string DisplayName => L.T("自瞄", "Aim Assist");

        public override string Description => L.T(
            "玩家开火瞬间把弹丸方向改向视野锥内最近/最贴近准星的敌人（含不是 Body 的守卫与「显现体」这类生物）。门禁：ignoreBody 为真且这一枪来自玩家自己的 GunScript::Fire，炮塔/地雷/守卫的射击不受影响。「瞄准陷阱」默认开，候选是整层危险装置（尖刺、碎颅者、炮塔、地雷、锯片…），只挑射线打得到的 collider。瞄点可整体上下偏移，用于修掉对细长/低矮目标的擦头而过。",
            "Redirects the player's own shots to the best target inside the cone (guards and non-Body creatures such as Manifestations included). Gated on ignoreBody plus the shot being fired from the player's own GunScript::Fire, so turrets, mines and guards' own shots are untouched. 'Aim at traps' is on by default and covers the whole hazard layer (spikes, skull crushers, turrets, mines, sawblades…), restricted to colliders the shot ray can actually hit. The aim point can be shifted vertically to fix grazing shots on thin or low targets.");

        public override ModuleCategory Category => ModuleCategory.Combat;

        /// <summary>
        /// 引用计数的 Acquire：自瞄存活的整段时间里快照有引用者（Bodies/Hostiles/Traps 才有内容）。
        /// 与 OnDisable 的 Release 成对，是 EntityCache 唯一允许的启停方式。
        /// </summary>
        public override void OnEnable()
        {
            Sync();
            Invalidate();
            LoggedOnce.Clear();
            _firing = null;
            EntityCache.Acquire();
            Active = true;
        }

        /// <summary>引用计数的 Release：Aim 关闭时归零（SnapshotScheduler.Release 归零即 Clear），不留残留开销。</summary>
        public override void OnDisable()
        {
            Active = false;
            _firing = null;
            EntityCache.Release();
            LoggedOnce.Clear();
        }

        public override void OnUpdate() => Sync();

        private void Sync()
        {
            Range = _range.ValueF;
            Fov = _fov.ValueF;
            Priority = _priority.Index;
            HostileOnly = _targets.Index == 0;
            AimTraps = _traps.Value;
            AimOffsetY = _offsetY.ValueF;
        }

        // ── 门禁 v2：玩家这一枪的来源 ────────────────────────────────────
        /// <summary>
        /// 当前正在执行的 GunScript::Fire 所属的枪械（null = 不在玩家开枪的调用栈里）。
        /// 由 AimFireGunPatch 的 prefix 登记、finalizer 清除，只在 TurretScript::Shoot 的 prefix 里读。
        /// </summary>
        private static GunScript _firing;

        internal static bool IsPlayerShot => _firing != null;

        internal static void EnterGun(GunScript gun) => _firing = gun;

        internal static void ExitGun() => _firing = null;

        /// <summary>
        /// 旧版门禁的 3m 预算。现在不再用于拦截（门禁 v2 用调用栈判来源），只用于 NoteMuzzle 的取证对比：
        /// 枪口到 limbs[1] 超过这个距离的枪，旧版一定会把它自己开的枪拒掉。
        /// </summary>
        internal const float LegacyMuzzleRange = 3f;

        /// <summary>让下一枪重新取样：缓存节拍归 SnapshotScheduler，这里只把它的时钟拨回去。</summary>
        internal static void Invalidate() => EntityCache.Invalidate();

        // ── 自证日志（每类只打一条，不刷屏）──────────────────────────────
        private static readonly HashSet<string> LoggedOnce = new HashSet<string>();

        /// <summary>日志去重表由 Aim 拥有：本类的 NoteMuzzle 与 AimTargets 的 NoteHit/NoteMiss 共用。</summary>
        internal static void LogOnce(string key, string message)
        {
            if (LoggedOnce.Add(key)) CombatLog.Line(message);
        }

        /// <summary>
        /// 每类枪（弹种）首次开火时打一条门禁取证：弹丸数 / 散布 / 枪口到 limbs[1] 的实测距离，
        /// 并标注旧版 3m 几何门禁会不会拒掉这一枪。三类各一条，之后不再刷。
        /// 为什么用 ammoType 做键：GunScript::Fire 对 pistol/rifle/shotgun 走的是同一条 IL（无 ammoType 分支），
        /// 三者的差别只有 barrel 位置、shotsPerFire、verticalSpread，所以「每弹种一条」正好覆盖三类枪。
        /// </summary>
        internal static void NoteMuzzle(FireInfo info)
        {
            GunScript gun = _firing;
            if (gun == null) return;

            string key = "muzzle" + gun.ammoType;
            if (LoggedOnce.Contains(key)) return;

            float hand = -1f;
            PlayerCamera camera = PlayerCamera.main;
            Body player = camera == null ? null : camera.body;
            if (player != null && player.limbs != null && player.limbs.Length > 1 && player.limbs[1] != null)
                hand = Vector2.Distance(info.pos, player.limbs[1].transform.position);

            string legacy = hand < 0f
                ? L.T("旧门禁：无法测量", "legacy gate: unmeasurable")
                : hand > LegacyMuzzleRange
                    ? L.T("旧 3m 几何门禁会拒掉这一枪", "legacy 3 m muzzle-to-hand gate WOULD reject this shot")
                    : L.T("旧 3m 几何门禁放行", "legacy 3 m gate would pass");

            LogOnce(key,
                L.T("自瞄门禁", "Aim gate") + ": ammo=" + gun.ammoType +
                " " + L.T("弹丸数", "pellets") + "=" + gun.shotsPerFire +
                " " + L.T("散布", "spread") + "=" + gun.verticalSpread.ToString("0.###") +
                " " + L.T("枪口→limbs[1]", "muzzle→limbs[1]") + "=" + hand.ToString("0.00") + "m (" + legacy + ")");
        }

        /// <summary>把 info.dir 指向 point。</summary>
        internal static void Redirect(FireInfo info, Vector2 point)
        {
            Vector2 dir = point - info.pos;
            if (dir.sqrMagnitude <= 0.0001f) return;
            info.dir = dir.normalized;
        }
    }

    /// <summary>
    /// 门禁 v2 的来源登记：GunScript::Fire 执行期间登记当前枪械，TurretScript::Shoot 的 prefix 只认这段区间。
    ///
    /// AsmScan 证据：GunScript::Fire 的调用点 TOTAL=2 —— GunScript::Update IL_005b（triggerPressed &&
    /// !firingPinStruck && roundInChamber == Round && !racked && !safe → Fire(false)，即玩家扣扳机）与
    /// SelfHarmer/&lt;GunSuicide&gt;d__8（自杀，Fire(true)，其 ignoreBody=false 被门禁 ① 挡掉）。
    /// 炮塔/天花板炮塔/枪雷/守卫的 Shoot 不在这个调用栈里，所以门禁 ② 对它们是恒假的。
    /// 这样就不再依赖「枪口离手 3 米内」这种几何猜测 —— 那个猜测对 rifle(barrel 1.932m)/
    /// shotgun(barrel 3.207m) 天然失效，正是「只有手枪能自瞄」的根因。
    /// </summary>
    [HarmonyPatch(typeof(GunScript), "Fire")]
    internal static class AimFireGunPatch
    {
        [HarmonyPrefix]
        private static void Prefix(GunScript __instance)
        {
            if (!Aim.Active) return;
            Aim.EnterGun(__instance);
        }

        [HarmonyFinalizer]
        private static void Finalizer()
        {
            if (!Aim.Active) return;
            Aim.ExitGun();
        }
    }

    /// <summary>rank1 补丁点：TurretScript::Shoot(FireInfo info)，参数是 class，直接改字段即可。</summary>
    [HarmonyPatch(typeof(TurretScript), "Shoot")]
    internal static class AimPatch
    {
        [HarmonyPrefix]
        private static void Prefix(FireInfo info)
        {
            if (!Aim.Active) return;
            if (info == null) return;

            try
            {
                // 门禁 ①：ignoreBody —— GunScript::Fire IL_01f4-01f9 里恒等于 (suicide == false)，即"玩家自己开的枪"。
                if (!info.ignoreBody) return;
                // 门禁 ②：这一枪必须在玩家自己的 GunScript::Fire 调用栈里（炮塔/枪雷/守卫/天花板炮塔的 Shoot
                // 不在这段区间）。旧版这里比的是「枪口距 limbs[1] <= 3m」，对长枪恒假，已删除。
                if (!Aim.IsPlayerShot) return;
                // GUI 打开时游戏侧输入已失效，不介入。
                if (GameInputBlocker.Blocked) return;

                Aim.NoteMuzzle(info);   // 每弹种一条门禁取证（含旧 3m 门禁的对照结论）

                Vector2 point;
                if (!AimTargets.PickPoint(info.pos, info.dir, out point)) return;

                Aim.Redirect(info, point);
            }
            catch (Exception e)
            {
                CombatLog.Once("Aim.Prefix", e);
            }
        }
    }
}
