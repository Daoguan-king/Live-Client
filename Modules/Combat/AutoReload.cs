using System;
using System.Collections.Generic;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 自动装弹。取弹路径：PlayerCamera.main.body -> Body::GetItem(Body::handSlot) -> GunScript。
    /// 装填一律调用游戏自身的 GunScript::LoadMag(AmmoScript)（内部按 ammoType / feedType / itemType 校验，
    /// 不满足则静默返回），本模块不直接改 roundsInMag / hasMag，也不生成或复制任何物品。
    /// </summary>
    public sealed class AutoReload : ModuleBase
    {
        private readonly SliderSetting _interval;
        private readonly SliderSetting _maxPerCheck;
        private float _nextCheck;

        public AutoReload()
        {
            _interval = Add(new SliderSetting("interval", L.T("检查间隔", "Check interval"), 0.25, 0.05, 2.0, 2, " s"));
            _maxPerCheck = Add(new SliderSetting("maxPerCheck", L.T("每次最多装填", "Loads per check"), 1.0, 1.0, 5.0, 0));
        }

        public override string Name => "AutoReload";

        public override string DisplayName => L.T("自动装弹", "Auto Reload");

        public override string Description => L.T(
            "手持枪械缺弹时自动从背包取弹药装填：弹匣枪插弹匣（插着的弹匣打空会自动卸下换满的），管式枪逐发喂弹。",
            "Reloads the held gun from inventory ammo via the game's own LoadMag: magazine guns swap in a loaded magazine (an emptied one is unloaded first), tube guns feed round by round.");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable() => _nextCheck = 0f;

        public override void OnUpdate()
        {
            try
            {
                if (Time.time < _nextCheck) return;
                _nextCheck = Time.time + (float)_interval.Value;

                PlayerCamera cam = PlayerCamera.main;
                if (cam == null) return;
                Body body = cam.body;
                if (body == null) return;
                Item held = body.GetItem(body.handSlot);
                if (held == null) return;
                GunScript gun = held.GetComponent<GunScript>();
                if (gun == null) return;

                int max = Mathf.Max(1, (int)Math.Round(_maxPerCheck.Value));
                List<Item> items = body.GetAllItemsThorough();
                if (items == null) return;

                // 可拆卸弹匣枪：LoadMag 只在 !hasMag 时收弹匣（GunScript::LoadMag IL_0065–0x00c7 的 Mag 分支），
                // 所以「插着一个空弹匣」这种最常见的状态旧版永远补不上 —— 必须先用游戏自己的 UnloadMag
                // 把空弹匣退回背包（它会 Instantiate 一个 roundsInMag=0 的同型弹匣 Item 并 AutoPickUpItem），
                // 下一次检查再插满的。没有可用备用弹匣时不动手，免得白卸一趟。
                if (gun.feedType == GunScript.FeedType.Mag && gun.hasMag && gun.roundsInMag <= 0)
                {
                    if (!HasLoadedMagazine(gun, items, held)) return;
                    gun.UnloadMag();
                }

                if (!NeedsAmmo(gun)) return;

                int loaded = 0;
                for (int i = 0; i < items.Count && loaded < max; i++)
                {
                    Item item = items[i];
                    if (item == null || item == held) continue;
                    AmmoScript ammo = item.GetComponent<AmmoScript>();
                    if (ammo == null || !Matches(gun, ammo)) continue;
                    gun.LoadMag(ammo);
                    loaded++;
                    if (!NeedsAmmo(gun)) break;
                }
            }
            catch (Exception e)
            {
                CombatLog.Once("AutoReload.OnUpdate", e);
            }
        }

        /// <summary>背包里有没有这把枪能插的、已经压了弹的弹匣（Matches 已含 ammoType / itemType / rounds &gt; 0）。</summary>
        private static bool HasLoadedMagazine(GunScript gun, List<Item> items, Item held)
        {
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null || item == held) continue;
                AmmoScript ammo = item.GetComponent<AmmoScript>();
                if (ammo == null || !Matches(gun, ammo)) continue;
                return true;
            }
            return false;
        }

        private static bool NeedsAmmo(GunScript gun)
        {
            // 弹匣枪：缺弹匣，或插着的弹匣已经打空（打空的那只由上面的 UnloadMag 退回背包）
            if (gun.feedType == GunScript.FeedType.Mag) return !gun.hasMag || gun.roundsInMag <= 0;
            // 管式枪：弹仓未满，或枪机已开且枪膛空着（此时 LoadMag 会直接上膛）
            if (gun.roundsInMag < gun.magCapacity) return true;
            return gun.racked && gun.roundInChamber == GunScript.RoundInChamber.None;
        }

        private static bool Matches(GunScript gun, AmmoScript ammo)
        {
            if (ammo.ammoType != gun.ammoType) return false;
            if (gun.feedType == GunScript.FeedType.Mag)
                return ammo.itemType == AmmoScript.AmmoItemType.Magazine && ammo.rounds > 0;
            return ammo.itemType == AmmoScript.AmmoItemType.Round;
        }
    }
}
