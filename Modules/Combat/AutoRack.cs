using System;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Combat
{
    /// <summary>
    /// 自动拉栓。AsmScan 复核 GunScript::Update 状态机：半自动/全自动由 Fire + gasTime 自行完成
    /// （racked=true 后 gasTime 归零自动释放并上膛），只有 FiringMode.Pump 需要玩家手动两段拉栓。
    /// 这里只改写公开字段 racked，让游戏自己的 Update 去抛壳/上膛，不直接改 roundInChamber。
    /// </summary>
    public sealed class AutoRack : ModuleBase
    {
        private readonly SliderSetting _delay;
        private float _nextAction;

        public AutoRack()
        {
            _delay = Add(new SliderSetting("delay", L.T("每步延迟", "Step delay"), 0.05, 0.0, 1.0, 2, " s"));
        }

        public override string Name => "AutoRack";

        public override string DisplayName => L.T("自动拉栓", "Auto Rack");

        public override string Description => L.T(
            "泵动枪开火后自动完成「拉栓—推回」两段动作；半自动/全自动由游戏本身循环，无需干预。",
            "Automatically pumps pump-action guns after each shot; semi-auto and auto guns already cycle on their own.");

        public override ModuleCategory Category => ModuleCategory.Combat;

        public override void OnEnable() => _nextAction = 0f;

        public override void OnUpdate()
        {
            try
            {
                if (Time.time < _nextAction) return;

                PlayerCamera cam = PlayerCamera.main;
                if (cam == null) return;
                Body body = cam.body;
                if (body == null) return;
                Item held = body.GetItem(body.handSlot);
                if (held == null) return;
                GunScript gun = held.GetComponent<GunScript>();
                if (gun == null || gun.firingMode != GunScript.FiringMode.Pump) return;

                bool casing = gun.roundInChamber == GunScript.RoundInChamber.Casing;
                bool empty = gun.roundInChamber == GunScript.RoundInChamber.None;

                // 拉栓：抛出弹壳，或枪膛空但弹仓还有弹（拉到底后才能推回上膛）。枪膛里有实弹时绝不动，避免退掉好弹。
                if (!gun.racked && (casing || (empty && gun.roundsInMag > 0)))
                {
                    gun.racked = true;
                    _nextAction = Time.time + (float)_delay.Value;
                }
                // 推回：只在枪膛已空时上膛
                else if (gun.racked && empty)
                {
                    gun.racked = false;
                    _nextAction = Time.time + (float)_delay.Value;
                }
            }
            catch (Exception e)
            {
                CombatLog.Once("AutoRack.OnUpdate", e);
            }
        }
    }
}
