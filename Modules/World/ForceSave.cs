using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
    ///   · SaveSystem::SaveGame 是同步方法（IL_07be-07ed：get_persistentDataPath / "\" / Guid.NewGuid() / ".sv" / File.WriteAllBytes），
    ///     整段在一帧内完成，玩家输入插不进来，因此不需要锁输入/改 timeScale；
    ///     也刻意不动 GameInputBlocker.Blocked —— 它被 Plugin.SyncInputLock() 每帧写死为 ClickGui.Visible，模块改会被覆盖。
    ///   · 失败必须显式提示：SaveSystem::get_body 是 PlayerCamera.main.body（main 为空即 NullReferenceException），
    ///     写文件还会抛 IO 异常，所以 SaveGame / ToMainMenu 各自 try/catch + Notifications。
    ///
    /// 1.4.2 · 可选的存档档位（2026-12-15 起游戏是多存档槽：persistentDataPath 下每个 *.sv 一个槽，见 SaveFile.cs）：
    ///   · 下拉第 0 项「新建存档（默认）」= 游戏原生行为，SaveGame 每次写一个新的 GUID 名 *.sv；
    ///   · 选了已有槽时：先让 SaveGame 照常写出新文件 → 读它的字节 → 写 &lt;目标槽&gt;.tmp → File.Replace(tmp, 目标槽, 目标槽 + ".bak", true)：
    ///     与存档修改器的写回同一套原子替换（旧槽自动留 .bak，半途失败不会留下半截 .sv）→ 删掉游戏刚写的那个新 GUID 文件，
    ///     主菜单 PreRunScript::RefreshSaves 按 *.sv 枚举时就只会看到被覆盖的那一槽，不会多出一份重复存档。
    ///   · 目标槽用文件名（GUID）认，存在隐藏的 TextSetting slot_file 里——下拉标签带层数/时间，覆盖后会变，不能拿标签当身份。
    ///   · 所选槽在保存前被删掉 → 自动退回新建存档并提示；覆盖失败 → 新写出的那份仍保留（当作新建存档），并提示失败原因。
    /// </summary>
    public sealed class ForceSave : ModuleBase
    {
        /// <summary>二次确认窗口：3 秒内不再点就自动复位。</summary>
        private const float ConfirmWindow = 3f;

        /// <summary>AsmScan: ConsoleScript b__51_11 用 ldc.i4.s 9 + blt.s，即 biomeDepth &gt;= 9 时游戏自己拒绝存档。</summary>
        private const int ForbiddenDepth = 9;

        /// <summary>档位列表刷新间隔（秒）：EnumerateSlots 有 mtime+length 缓存，这里只是低频重读，避免每帧扫目录。</summary>
        private const float SlotRefreshInterval = 1.5f;

        private readonly ActionSetting _save;
        private readonly EnumSetting _slot;
        private readonly TextSetting _slotFile;
        private readonly List<SaveSlotInfo> _slots = new List<SaveSlotInfo>();
        private string[] _slotOptions = new string[0];

        private bool _armed;
        private float _armedAt;
        private bool _busy;
        private bool _syncingSlot;
        private float _nextSlotRefresh;

        public ForceSave()
        {
            _save = Add(new ActionSetting("save", () => ButtonText, Click));
            // 下拉第一项永远是「新建存档（默认）」，其余按 SaveFile.EnumerateSlots() 的顺序（修改时间倒序，与主菜单一致）。
            _slot = Add(new EnumSetting("slot", L.K("forcesave_slot"), new[] { L.K("forcesave_slot_new") }, 0));
            _slotFile = Add(new TextSetting("slot_file", "Save slot file", ""));
            _slotFile.Visible = () => false;   // 纯存储：所选档位的文件名（GUID），与下拉显示文字解耦
            _slot.Changed += OnSlotChosen;
        }

        public override string Name => "ForceSave";

        public override string DisplayName => L.K("forcesave");

        public override string Description => L.K("tooltip_forcesave");

        public override ModuleCategory Category => ModuleCategory.World;

        private string ButtonText => _armed
            ? L.K("forcesave_click_again_to_confirm_save_quit")
            : L.K("forcesave_force_save_return_to_main_menu");

        public override void OnEnable()
        {
            ResetArm();
            RefreshSlots(true);
        }

        public override void OnDisable() => ResetArm();

        public override void OnUpdate()
        {
            RefreshSlots(false);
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
                Notifications.Show(string.IsNullOrEmpty(_slotFile.Value)
                    ? L.K("forcesave_click_again_within_3s_to_save_and_quit")
                    : L.K("forcesave_click_again_overwrite_slot"), true);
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
            string savedSlot = null;
            try
            {
                // 复刻控制台 save：读档后回到本层起点（SaveInfo.biome = biomeDepth + 1）。
                world.biomeDepth = depth - 1;
                savedSlot = SaveToChosenSlot();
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

            try
            {
                Notifications.Show(savedSlot == null
                    ? L.K("forcesave_saved_returning_to_the_main_menu")
                    : L.T("已保存到所选档位 " + savedSlot + "，正在返回主菜单…",
                          "Saved to the chosen slot " + savedSlot + ", returning to the main menu..."), true);
            }
            catch (Exception e)
            {
                WorldLog.Once("ForceSave.Notify", e);
            }

            _nextSlotRefresh = 0f;   // 回到主菜单后尽快重读档位列表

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

        /// <summary>
        /// 保存一次：没选档位 / 所选槽已不存在 → 游戏原生保存（新建 GUID 槽），返回 null；
        /// 选了已有槽 → 把游戏新写出的存档原子替换进该槽并删掉新 GUID 文件，返回该槽的短名（8 位）用于提示。
        /// 覆盖这一步失败时：新写出的槽保留（等同新建存档），提示失败原因并返回 null。
        /// </summary>
        private string SaveToChosenSlot()
        {
            string folder = SaveFile.Folder;
            string slotFile = _slotFile.Value ?? "";
            string target = null;

            if (slotFile.Length > 0)
            {
                // 只接受纯文件名（不含目录分隔符），防止配置被手改成目录外的路径。
                if (string.Equals(System.IO.Path.GetFileName(slotFile), slotFile, StringComparison.Ordinal))
                {
                    string candidate = System.IO.Path.Combine(folder, slotFile);
                    if (File.Exists(candidate)) target = candidate;
                }
                if (target == null)
                {
                    _slotFile.Value = "";
                    Notifications.Show(L.K("forcesave_slot_missing_new_slot"), false);
                }
            }

            HashSet<string> before = null;
            if (target != null)
            {
                try
                {
                    before = new HashSet<string>(Directory.GetFiles(folder, "*.sv"), StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception e)
                {
                    WorldLog.Once("ForceSave.Slot.ListBefore", e);
                    target = null;   // 列不出目录就不碰已有档位，退回新建
                }
            }

            SaveSystem.SaveGame();

            if (target == null) return null;

            string created = null;
            DateTime newest = DateTime.MinValue;
            try
            {
                foreach (string file in Directory.GetFiles(folder, "*.sv"))
                {
                    if (before.Contains(file)) continue;
                    DateTime write = File.GetLastWriteTimeUtc(file);
                    if (created == null || write > newest)
                    {
                        created = file;
                        newest = write;
                    }
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("ForceSave.Slot.ListAfter", e);
            }

            if (created == null)
            {
                Notifications.Show(L.K("forcesave_saved_but_new_slot_file_not_found"), false);
                return null;
            }

            string tmp = target + ".tmp";
            try
            {
                byte[] bytes = File.ReadAllBytes(created);
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(target)) File.Replace(tmp, target, target + ".bak", true);
                else File.Move(tmp, target);
            }
            catch (Exception e)
            {
                try
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch (Exception cleanup)
                {
                    WorldLog.Once("ForceSave.Slot.Cleanup:" + cleanup.GetType().Name, cleanup);
                }
                WorldLog.Once("ForceSave.Slot.Overwrite", e);
                Notifications.Show(L.T("已新建存档，但覆盖所选档位失败：" + e.GetType().Name + "（详见日志）",
                    "Saved as a new slot, but overwriting the chosen slot failed: " + e.GetType().Name + " (see log)"), false);
                return null;
            }

            try
            {
                File.Delete(created);
            }
            catch (Exception e)
            {
                WorldLog.Once("ForceSave.Slot.DeleteNew", e);
            }

            return slotFile.Length > 8 ? slotFile.Substring(0, 8) : slotFile;
        }

        /// <summary>下拉选项变化（玩家选了别的档位）：把对应槽的文件名写进隐藏存储。</summary>
        private void OnSlotChosen()
        {
            if (_syncingSlot) return;
            int i = _slot.Index;
            string file = i > 0 && i - 1 < _slots.Count ? _slots[i - 1].FileName : "";
            if (!string.Equals(_slotFile.Value, file, StringComparison.Ordinal)) _slotFile.Value = file ?? "";
        }

        /// <summary>重建档位下拉：第 0 项新建，其后每个 *.sv 一行；按 _slotFile 里的文件名找回当前选中项（不靠下标）。</summary>
        private void RefreshSlots(bool force)
        {
            if (!force && Time.unscaledTime < _nextSlotRefresh) return;
            _nextSlotRefresh = Time.unscaledTime + SlotRefreshInterval;

            List<SaveSlotInfo> slots = SaveFile.EnumerateSlots();
            string[] options = new string[slots.Count + 1];
            options[0] = L.K("forcesave_slot_new");
            int index = 0;
            string wanted = _slotFile.Value ?? "";
            for (int i = 0; i < slots.Count; i++)
            {
                options[i + 1] = SlotLabel(slots[i], i);
                if (wanted.Length > 0 && string.Equals(slots[i].FileName, wanted, StringComparison.OrdinalIgnoreCase)) index = i + 1;
            }

            _slots.Clear();
            _slots.AddRange(slots);

            bool same = _slotOptions.Length == options.Length && _slot.Index == index;
            if (same)
            {
                for (int i = 0; i < options.Length; i++)
                {
                    if (string.Equals(_slotOptions[i], options[i], StringComparison.Ordinal)) continue;
                    same = false;
                    break;
                }
            }
            if (same) return;

            _slotOptions = options;
            _syncingSlot = true;
            try
            {
                _slot.SetOptions(options, index);
            }
            finally
            {
                _syncingSlot = false;
            }

            string chosen = index > 0 && index - 1 < _slots.Count ? _slots[index - 1].FileName : "";
            if (!string.Equals(_slotFile.Value, chosen, StringComparison.Ordinal)) _slotFile.Value = chosen;
        }

        /// <summary>下拉里的一行：与存档修改器 SlotLine 同源（短 GUID + 层数 + 修改时间）。</summary>
        private static string SlotLabel(SaveSlotInfo slot, int index)
        {
            int number = index + 1;
            if (slot == null) return "#" + number.ToString(CultureInfo.InvariantCulture);

            string key = string.IsNullOrEmpty(slot.Key) ? slot.FileName : slot.Key;
            if (!string.IsNullOrEmpty(key) && key.Length > 8) key = key.Substring(0, 8);
            string head = "#" + number.ToString(CultureInfo.InvariantCulture) + " " + (key ?? string.Empty);
            if (!slot.Readable) return head + " · " + L.K("forcesave_slot_unreadable");

            return head
                + " · " + L.T("第 " + (slot.Biome + 1) + " 层", "Layer " + (slot.Biome + 1))
                + " · " + slot.Modified.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
    }
}
