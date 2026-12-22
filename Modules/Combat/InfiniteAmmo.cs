using System;
using System.Collections.Generic;
using HarmonyLib;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 无限子弹（AIM.md §5）。
    ///
    /// 两种供弹结构，各自补在自己的那一层：
    ///   · 直供/管式枪（GunScript::FeedType.Direct）：弹量就在枪上，roundsInMag 唯一的递减点是
    ///     GunScript::Update 的「上膛成功」块（IL_016e–0177，stfld roundsInMag），Fire 完全不碰它，
    ///     所以补在 Update 的 postfix。
    ///   · 可拆卸弹匣枪（FeedType.Mag）：弹量在弹匣 Item 的 AmmoScript::rounds 上，插进去时由
    ///     LoadMag 的 Mag 分支写成 roundsInMag = ammo.rounds，弹匣 Item 随即被 Destroy；
    ///     而 GunScript::magCapacity 全程序集只有 LoadMag 的 Direct 分支读它（从无任何写入点）——
    ///     对弹匣枪它要么是 0（旧代码 capacity &lt;= 0 直接 return，这就是「无限子弹对步枪/手枪不起作用」），
    ///     要么根本不是这把枪的容量。所以弹匣枪按「装弹那一刻记下的弹匣真实容量」补，
    ///     并把背包里的弹匣 Item 回满：LoadMag 只收 rounds &gt; 0 的弹匣，空弹匣插不进去。
    ///
    /// 没插弹匣（hasMag == false）也要生效：GunScript::Update 的开火门禁（IL_0000–005b）与 Fire 完全不读
    /// hasMag / feedType，hasMag 在 Update 里唯一的用途是选贴图（IL_02e5–0321），所以「幽灵供弹」成立——
    /// 只要 roundsInMag 有数、枪膛里有弹、枪机闭锁就能持续开火。缺的两环是：
    ///   · 容量：LoadMag 的 Mag 分支从没跑过，AmmoScript::maxRounds 观察不到 —— 改从背包里同口径弹匣推（0.5s 节拍），
    ///     一个都没有时退化成 1 发（保证门禁 capacity &gt; 0 不拦死）；
    ///   · 上膛：没有边沿替它把子弹塞进枪膛（见 GunCycle 的 c 状态）—— 交给 GunCycle.Repair 补。
    /// 不写 hasMag：写它会让 GunEjectMag 凭空搓出一只弹匣（UnloadMag 会 Instantiate 弹匣 Item），属于复制漏洞。
    /// </summary>
    public sealed class InfiniteAmmo : ModuleBase
    {
        internal static bool Active;

        /// <summary>"空弹匣也补满"，默认开；关掉后只剩「非空弹匣补满」的旧行为。</summary>
        internal static bool FillEmpty = true;

        /// <summary>背包弹匣回满的节拍（秒）：绝不每帧遍历背包。</summary>
        private const float MagRefillInterval = 0.5f;

        /// <summary>补弹上限，防脏数据把 roundsInMag 拉到离谱值。</summary>
        internal const int MaxCapacity = 200;

        /// <summary>GunScript 实例 id -&gt; 该枪装弹时观测到的弹匣容量。</summary>
        private static readonly Dictionary<int, int> MagCapacities = new Dictionary<int, int>();

        /// <summary>被「幽灵供弹」的弹匣枪（没插弹匣仍补 roundsInMag）：关闭模块时对这些枪清零，避免残留免费子弹进存档。</summary>
        private static readonly Dictionary<int, GunScript> GhostFed = new Dictionary<int, GunScript>();

        internal static void NoteGhostFed(GunScript gun)
        {
            if (gun == null) return;
            if (GhostFed.Count > 64) GhostFed.Clear();
            GhostFed[gun.GetInstanceID()] = gun;
        }

        private readonly BoolSetting _fillEmpty;
        private float _nextMagRefill;

        public InfiniteAmmo()
        {
            _fillEmpty = Add(new BoolSetting("fillEmpty", L.K("infiniteammo_refill_empty_magazines_too"), true));
        }

        public override string Name => "InfiniteAmmo";

        public override string DisplayName => L.K("infiniteammo");

        public override string Description => L.K("tooltip_infiniteammo");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable()
        {
            FillEmpty = _fillEmpty.Value;
            _nextMagRefill = 0f;
            Active = true;
        }

        public override void OnDisable()
        {
            Active = false;
            MagCapacities.Clear();
            foreach (KeyValuePair<int, GunScript> kv in GhostFed)
            {
                GunScript gun = kv.Value;
                if (gun == null || gun.hasMag) continue;     // 已插上真弹匣的不动
                try { gun.roundsInMag = 0; }
                catch (Exception e) { CombatLog.Once("InfiniteAmmo.Cleanup", e); }
            }
            GhostFed.Clear();
        }

        public override void OnUpdate()
        {
            FillEmpty = _fillEmpty.Value;
            RefillMagazines();
        }

        /// <summary>
        /// 背包（Body::GetAllItemsThorough = 自身槽位 + 穿戴物 + 它们的容器）里没满的弹匣 Item 回满。
        /// 只在 0.5s 节拍上做一次，避免每帧遍历背包。
        /// </summary>
        private void RefillMagazines()
        {
            try
            {
                float now = Time.time;
                if (now < _nextMagRefill) return;
                _nextMagRefill = now + MagRefillInterval;

                PlayerCamera cam = PlayerCamera.main;
                Body body = cam == null ? null : cam.body;
                if (body == null) return;

                List<Item> items = body.GetAllItemsThorough();
                if (items == null) return;

                Item held = body.GetItem(body.handSlot);
                GunScript heldGun = held != null ? held.GetComponent<GunScript>() : null;
                bool magGun = heldGun != null && heldGun.feedType == GunScript.FeedType.Mag;
                int learnedCapacity = 0;

                for (int i = 0; i < items.Count; i++)
                {
                    Item item = items[i];
                    if (item == null) continue;
                    AmmoScript ammo = item.GetComponent<AmmoScript>();
                    if (ammo == null) continue;
                    if (ammo.itemType != AmmoScript.AmmoItemType.Magazine) continue;
                    if (ammo.maxRounds <= 0) continue;

                    // 没插弹匣时 LoadMag 的 Mag 分支从没跑过，AmmoScript::maxRounds 只能从背包里同口径的弹匣读到。
                    if (magGun && ammo.ammoType == heldGun.ammoType && ammo.maxRounds > learnedCapacity)
                        learnedCapacity = ammo.maxRounds;

                    // M8：关掉「空弹匣也补满」后，rounds == 0 的空弹匣不再无条件回满。
                    if (ammo.rounds <= 0 && !InfiniteAmmo.FillEmpty) continue;
                    if (ammo.rounds >= ammo.maxRounds) continue;
                    ammo.rounds = ammo.maxRounds;
                }

                if (learnedCapacity > 0) RecordMagCapacity(heldGun, learnedCapacity);
            }
            catch (Exception e)
            {
                CombatLog.Once("InfiniteAmmo.Magazines", e);
            }
        }

        /// <summary>弹匣枪容量：装弹时记下的弹匣容量 / magCapacity / 当前弹量三者取大，再钳上限。</summary>
        internal static int MagCapacityOf(GunScript gun)
        {
            if (gun == null) return 0;
            int recorded;
            MagCapacities.TryGetValue(gun.GetInstanceID(), out recorded);
            // 装弹时观测到的弹匣容量最可信；没有观测过才退回 magCapacity（弹匣枪上它通常没有意义）
            // 与当前弹量（把「已经见过多少发」当下限，保证只会越补越多、不会把弹匣改小）。
            int cap = recorded > 0 ? recorded : Mathf.Max(gun.magCapacity, gun.roundsInMag);
            if (cap > MaxCapacity) cap = MaxCapacity;
            if (cap < 0) cap = 0;
            // 弹匣枪连一个弹匣都没有时三种来源全是 0 —— 此时给 1 发，让「幽灵供弹」仍有可补的容量，
            // 否则 capacity <= 0 会把整条补弹路径整个拦死（这就是「没装弹夹时无限子弹不生效」）。
            if (cap == 0 && gun.feedType == GunScript.FeedType.Mag) cap = 1;
            return cap;
        }

        internal static void RecordMagCapacity(GunScript gun, int capacity)
        {
            if (gun == null || capacity <= 0) return;
            if (capacity > MaxCapacity) capacity = MaxCapacity;
            if (MagCapacities.Count > 64) MagCapacities.Clear();
            int existing;
            if (MagCapacities.TryGetValue(gun.GetInstanceID(), out existing) && existing > capacity) capacity = existing;
            MagCapacities[gun.GetInstanceID()] = capacity;
        }
    }

    [HarmonyPatch(typeof(GunScript), "Update")]
    internal static class InfiniteAmmoPatch
    {
        [HarmonyPostfix]
        private static void Postfix(GunScript __instance)
        {
            if (!InfiniteAmmo.Active || __instance == null) return;
            try
            {
                // 只补玩家手上那把枪：GunScript.get_body() 恒返回玩家身体，不能用来区分敌我（守卫的枪由
                // GuardScript::Die 用 Utils::Create("pistol") 生成，同样挂 GunScript + Update）。
                if (!GunCycle.IsHeldByPlayer(__instance)) return;

                bool magazineFed = __instance.feedType == GunScript.FeedType.Mag;
                int capacity = magazineFed ? InfiniteAmmo.MagCapacityOf(__instance) : __instance.magCapacity;
                if (capacity > 0)
                {
                    int inMag = __instance.roundsInMag;
                    // 不再因为「没插弹匣」早退：hasMag 不参与开火门禁，没弹匣的枪照样能靠 roundsInMag 开火。
                    if (inMag >= 0 && inMag < capacity && !(inMag == 0 && !InfiniteAmmo.FillEmpty))
                    {
                        __instance.roundsInMag = capacity;
                        // 弹匣枪没插弹匣仍被补弹 = 幽灵供弹：记下来，关闭模块时清零（Direct 枪的 roundsInMag 是它自己的弹仓，不算）。
                        if (magazineFed && !__instance.hasMag) InfiniteAmmo.NoteGhostFed(__instance);
                    }
                }

                // 补完弹还要让枪机真的能打出去：打空那一发 / 抛壳卡住 / 刚插上弹匣这三种冻结状态由 GunCycle 复原
                // （没有这一步，roundsInMag 补满也没用 —— 开火门禁要求 roundInChamber == Round 且 !racked）。
                GunCycle.Repair(__instance);
            }
            catch (Exception e)
            {
                CombatLog.Once("InfiniteAmmo.Postfix", e);
            }
        }
    }

    /// <summary>
    /// GunScript::LoadMag 的 postfix：弹匣枪插入弹匣（hasMag 由 false 变 true）时记下这个弹匣的
    /// AmmoScript::maxRounds —— 弹匣 Item 随后被 LoadMag 自己 Destroy，事后再也查不到这把枪的容量。
    /// </summary>
    [HarmonyPatch(typeof(GunScript), "LoadMag")]
    internal static class InfiniteAmmoLoadMagPatch
    {
        [HarmonyPostfix]
        private static void Postfix(GunScript __instance, AmmoScript ammo)
        {
            if (!InfiniteAmmo.Active || __instance == null) return;
            try
            {
                if (!__instance.hasMag) return;                                  // 只有 Mag 分支会把 hasMag 置真
                if (__instance.feedType == GunScript.FeedType.Direct) return;
                int capacity = ammo != null ? Mathf.Max(ammo.maxRounds, ammo.rounds) : 0;
                if (capacity < __instance.roundsInMag) capacity = __instance.roundsInMag;
                InfiniteAmmo.RecordMagCapacity(__instance, capacity);
            }
            catch (Exception e)
            {
                CombatLog.Once("InfiniteAmmo.LoadMag", e);
            }
        }
    }
}
