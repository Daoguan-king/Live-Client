using System;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 定点传送。AsmScan 复核：PlayerCamera 成员表里没有相机字段，游戏自己的传送命令
    ///   （ConsoleScript 的 tp 实现）用 Camera.main.ScreenToWorldPoint(Input.mousePosition)，
    ///   同时写 PlayerCamera.main.body.transform.position 与 PlayerCamera.main.transform.position，且不清速度。
    /// 这里照同一路径实现，额外把刚体速度清零避免传送后继续滑行。
    /// 传送后自动关闭（一次性动作），按键默认 F，可在 GUI 里改。
    /// </summary>
    public sealed class Blink : ModuleBase
    {
        public Blink()
        {
            Bind.Value = KeyCode.F;
        }

        public override string Name => "Blink";

        public override string DisplayName => L.T("定点传送", "Blink");

        public override string Description => L.T(
            "传送到鼠标所指的世界位置，传送后自动关闭。默认快捷键 F。",
            "Teleports to the mouse world position, then switches itself off. Default key F.");

        public override ModuleCategory Category => ModuleCategory.Movement;

        public override void OnEnable()
        {
            try
            {
                Teleport();
            }
            catch (Exception e)
            {
                MovementLog.Once("Blink.Teleport", e);
            }
            finally
            {
                SetEnabled(false);
            }
        }

        public override void OnDisable()
        {
        }

        private static void Teleport()
        {
            if (MovementUtil.InputBlocked) return;
            Body body = MovementUtil.PlayerBody;
            Camera cam = Camera.main;
            if (body == null || cam == null) return;
            Vector3 world = cam.ScreenToWorldPoint(Input.mousePosition);
            Vector3 pos = body.transform.position;
            Vector3 dest = new Vector3(world.x, world.y, pos.z);
            if (body.rb != null) body.rb.velocity = Vector2.zero;
            body.transform.position = dest;
            PlayerCamera playerCamera = PlayerCamera.main;
            if (playerCamera != null)
            {
                Vector3 camPos = playerCamera.transform.position;
                playerCamera.transform.position = new Vector3(dest.x, dest.y, camPos.z);
            }
            MovementLog.Info("Blink to " + dest.x + ", " + dest.y);
        }
    }
}
