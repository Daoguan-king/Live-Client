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

        public override string DisplayName => L.T("强制保存", "Force Save");

        public override string Description => L.T(
            "把当前进度写进存档并返回主菜单，等价于游戏控制台的 save 命令：先把 biomeDepth 减 1 再 SaveGame()，然后 PlayerCamera.ToMainMenu()（载入场景 PreGen）。点一次按钮会变成「再点一次确认」，3 秒不点自动复位。",
            "Saves the current run and returns to the main menu, exactly like the game's console save command. The button asks for a second click within 3 seconds.");

        public override ModuleCategory Category => ModuleCategory.World;

        private string ButtonText => _armed
            ? L.T("再点一次确认：保存并回主菜单", "Click again to confirm: save & quit")
            : L.T("强制保存并返回主菜单", "Force save & return to main menu");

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
                Notifications.Show(L.T("3 秒内再点一次即保存并返回主菜单", "Click again within 3s to save and quit"), true);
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
                Notifications.Show(L.T("还没有可保存的游戏", "No game in progress to save"), false);
                return;
            }

            WorldGeneration world = WorldGeneration.world;
            if (world == null)
            {
                Notifications.Show(L.T("世界尚未就绪，无法保存", "World not ready, cannot save"), false);
                return;
            }
            if (world.generatingWorld)
            {
                Notifications.Show(L.T("世界正在生成，稍后再试", "World is still generating, try again later"), false);
                return;
            }
            if (world.biomeDepth >= ForbiddenDepth)
            {
                Notifications.Show(
                    L.T("游戏在「WHERE WE MUST REACH」及之后的层禁止存档", "The game refuses to save at WHERE WE MUST REACH and beyond"),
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

            Notifications.Show(L.T("已保存，正在返回主菜单…", "Saved, returning to the main menu..."), true);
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
