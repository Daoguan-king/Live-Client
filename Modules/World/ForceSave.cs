using System;
using Live.Core;
using Live.Utils;
using UnityEngine;

namespace Live.Modules.World
{
    /// <summary>
    /// 强制保存并返回主菜单。AsmScan 取证：
    ///   · 游戏自己的控制台 save 命令 ConsoleScript::&lt;RegisterAllCommands&gt;b__51_11(String[] args) 的 IL 就是全部流程：
    ///       CheckForCheats(); CheckForWorld();
    ///       if (WorldGeneration.world.biomeDepth &gt;= 9) throw new Exception("Cannot save the game at WHERE WE MUST REACH and beyond!");
    ///       WorldGeneration.world.biomeDepth -= 1;
    ///       SaveSystem.SaveGame();
    ///       PlayerCamera.main.ToMainMenu();
    ///     减 1 的原因在 SaveSystem::SaveGame 里：SaveInfo.biome = world.biomeDepth + 1（IL_067b ldfld biomeDepth; ldc.i4.1; add; stfld biome），
    ///     减 1 存盘读档才会回到「本层起点」。
    ///   · public Void PlayerCamera::ToMainMenu() 的 IL：GlobalDark.main.SetSpeedMultiplier(1f) → SceneManager.LoadScene("PreGen")。
    ///     主菜单场景名 "PreGen" 的唯一来源就是这里（不另猜别的场景名）。
    ///   · SaveSystem::SaveGame 是同步方法，单存档槽 Application.persistentDataPath + "\save.sv"（Zip → File.WriteAllBytes），
    ///     整段在一帧内完成，玩家输入插不进来，因此不需要锁输入/改 timeScale；
    ///     也刻意不动 GameInputBlocker.Blocked —— 它被 Plugin.SyncInputLock() 每帧写死为 ClickGui.Visible（Plugin.cs:85），模块改会被覆盖。
    ///   · 失败必须显式提示：SaveSystem::get_body 是 PlayerCamera.main.body（main 为空即 NullReferenceException），
    ///     写文件还会抛 IO 异常，所以 SaveGame / ToMainMenu 各自 try/catch + Notifications。
    /// </summary>
    public sealed class ForceSave : ModuleBase
    {
        /// <summary>二次确认窗口：3 秒内不再点就自动复位。</summary>
        private const float ConfirmWindow = 3f;

        /// <summary>AsmScan: ConsoleScript b__51_11 用 ldc.i4.s 9 + blt.s，即 biomeDepth &gt;= 9 时游戏自己拒绝存档。</summary>
        private const int ForbiddenDepth = 9;

        private readonly ActionSetting _save;

        private bool _armed;
        private float _armedAt;
        private bool _busy;

        public ForceSave()
        {
            _save = Add(new ActionSetting("save", () => ButtonText, Click));
        }

        public override string Name => "ForceSave";

        public override string DisplayName => L.K("forcesave");

        public override string Description => L.K("tooltip_forcesave");

        public override ModuleCategory Category => ModuleCategory.World;

        private string ButtonText => _armed
            ? L.K("forcesave_click_again_to_confirm_save_quit")
            : L.K("forcesave_force_save_return_to_main_menu");

        public override void OnEnable() => ResetArm();

        public override void OnDisable() => ResetArm();

        public override void OnUpdate()
        {
            if (!_armed) return;
            if (Time.unscaledTime - _armedAt > ConfirmWindow) _armed = false;
        }

        private void ResetArm()
        {
            _armed = false;
            _armedAt = 0f;
            _busy = false;
        }

        private void Click()
        {
            if (!Enabled) return;
            if (_busy) return;
            if (!_armed)
            {
                _armed = true;
                _armedAt = Time.unscaledTime;
                Notifications.Show(L.K("forcesave_click_again_within_3s_to_save_and_quit"), true);
                return;
            }

            _armed = false;
            _busy = true;
            try
            {
                SaveAndQuit();
            }
            finally
            {
                _busy = false;
            }
        }

        private void SaveAndQuit()
        {
            PlayerCamera cam = PlayerCamera.main;
            if (cam == null || cam.body == null)
            {
                Notifications.Show(L.K("forcesave_no_game_in_progress_to_save"), false);
                return;
            }

            WorldGeneration world = WorldGeneration.world;
            if (world == null)
            {
                Notifications.Show(L.K("forcesave_world_not_ready_cannot_save"), false);
                return;
            }
            if (world.generatingWorld)
            {
                Notifications.Show(L.K("forcesave_world_is_still_generating_try_again_later"), false);
                return;
            }
            if (world.biomeDepth >= ForbiddenDepth)
            {
                Notifications.Show(
                    L.K("forcesave_the_game_refuses_to_save_at_where_we_must_reach_and_beyond"),
                    false);
                return;
            }

            int depth = world.biomeDepth;
            bool saved = false;
            try
            {
                // 复刻控制台 save：读档后回到本层起点（SaveInfo.biome = biomeDepth + 1）。
                world.biomeDepth = depth - 1;
                SaveSystem.SaveGame();
                saved = true;
            }
            catch (Exception e)
            {
                WorldLog.Once("ForceSave.Save", e);
                Notifications.Show(L.T("保存失败：" + e.GetType().Name + "（详见日志）", "Save failed: " + e.GetType().Name), false);
            }
            finally
            {
                // 无论成败都还原层数：此刻玩家还在本场景里（ToMainMenu 尚未执行）。
                world.biomeDepth = depth;
            }

            if (!saved) return;

            Notifications.Show(L.K("forcesave_saved_returning_to_the_main_menu"), true);
            try
            {
                cam.ToMainMenu();
            }
            catch (Exception e)
            {
                WorldLog.Once("ForceSave.MainMenu", e);
                Notifications.Show(L.T("已保存，但返回主菜单失败：" + e.GetType().Name, "Saved, but returning to the menu failed: " + e.GetType().Name), false);
            }
        }
    }
}
