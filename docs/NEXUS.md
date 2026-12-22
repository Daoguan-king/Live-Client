# Live — Casualties Unknown mod menu (v1.4.0)

> A BepInEx 5 plugin for **Casualties Unknown**: 80 modules in 8 categories, a Wurst-style ClickGUI
> (open with `R-SHIFT`), full English / 简体中文 UI, and a live status HUD.

## Requirements

- Casualties Unknown (Steam, 1.0+)
- [BepInEx 5.4.x (x64)](https://github.com/BepInEx/BepInEx/releases) — unpack into the game folder once

## Install

1. Install BepInEx 5 into the game folder and run the game once.
2. Drop `Live.dll` into `BepInEx/plugins/Live/`.
3. Launch the game, press **R-SHIFT** to open the menu.

Config lives in `BepInEx/config/com.live.casualties.cfg`; language tables can be overridden in
`BepInEx/config/Live/lang/*.json`.

## What's in it

| Category | Count | Highlights |
|---|---:|---|
| Combat | 12 | Aim Assist (real muzzle, wall/limb filtering, aim offset), Auto Fire-ish helpers, No Recoil, No Jam, Infinite Ammo, Melee Range/Speed, Kill Aura, Auto Break, No Durability Loss |
| Player | 15 | Panacea (heals 21 body fields, optional limb reattach), Bandage/Bone/Amputate/Shard Master, Keep Temperature/Mood, Auto Eat & Drink, No Ragdoll, Reach, Shake Off Water, Ninja, Conjure, Life Editor |
| Medical | 7 | Panacea, Bandage Master, Amputate Master, Bone Master, Shard Master, Radiation Shield, Anti-Disturb |
| Movement | 12 | Flight, No Clip, Speed, Jump Height, Air Jump, Anti Gravity, Blink, Jesus, No Fall Damage, No Slippery, Cargo Walk, Climb Speed |
| Render | 13 | ESP (items/creatures/traps/containers/crystals + trap cooldown), Radar, Trajectories, Kill Sense (trap reach visualisation), All-Seeing Eye, Night Vision, Freecam, Status HUD (24 rows), Injection Dose HUD, Lock Highlight, Field of View, Explosive Timer, Anti Effects |
| World | 13 | Pathfinder (Baritone-style A* with a quick-nav panel and `#` commands), Big Cleanup, Item/Creature Spawner panel, Save Editor (main menu only), Skip Layer, Force Save, One-Key Detonate, Instant Lockpick, Auto Pickup, Master Bargainer, Super Miner, Ignore Placement Range |
| Misc | 7 | Search, X-Ray, Ignore Intelligence, Language Switch, Item Spawner, Creature Spawner, Sound Player (local music with lyrics) |
| Macro | 1 | No-code macros: trigger + action + parameters, saved to `custom.json` |

## 1.4.0 highlights

- **New World modules (World 11 → 13)**: Time Controller (`Timer`, "Made in Heaven" — 0.1–25.0x time scale + freeze toggle/key) and God Hand (`Terraform` — free terrain sculpting: draw/erase, 1–16 circle/square brushes, freehand / line / rectangle fill, middle-click eyedropper, 16-step undo/redo, 128 cells/frame budget).
- **Music**: shuffle (Fisher-Yates per round, no immediate repeat), separate game-BGM volume 0–100%, and a clickable/draggable progress bar with seeking (native streams verified within 2 frames; FLAC re-decodes the tail from the target frame; lyrics follow).
- **Settings additions**: Module Debug window (debug-only settings, hidden from normal popups), native IMGUI text input for Chinese (shared `ImeTextInput`; the early IME test window was removed), version tag `v1.4.0`, rainbow UI (click the version tag 5 times within 1.5 s; click once more to turn it off silently), date-based seasonal themes (Christmas / New Year / Halloween), and a first-run open-source notice.
- **UI polish**: scrollbars share `Theme.ScrollBarWidth` (5 px at 1x, 8 px grab band, click-the-track-to-page, drag via `Input` polling); notifications auto-wrap (byte-width-limited to 320 px, dynamic height, 6-line ellipsis).
- **Terraform extra**: brush preview fixed; paint blocks **or** fluids (7 liquids, right-click erase writes 0, `freeze_fluid` freezes fluid simulation); Ninja now hides you from cryo drones (the drone's `Open` is swallowed; `drone`/`follow` default on, `safe` removed).
- **Fixes**: sliders and drags now poll `Input.GetMouseButton(0)` / `Input.mousePosition` instead of relying on unreliable `MouseDrag`/`MouseUp` events; Macro module picker shows localized names sorted by display name.
- **Music window hotkey**: new `window_key` setting (lang key `music_window_key`) toggles the MusicWindow from anywhere; ignored while rebinding / editing text / during the first-run notice, skipped with one log line if it collides with the module toggle key, and swallows Space/Esc on the opening frame.
- **Macro delete is undoable**: a removed rule is marked pending (not yet written) and can be restored with Undo remove (`customrules_undo_remove` / `customrules_removed_pending` / `customrules_undo_done`); `custom.json` is written atomically with deferred load and 5 s retry.
- **Audit round 2 (same 1.4.0 build)**: data safety (atomic tmp + `File.Replace` saves, read-back verify, guarded fragile-creature restore, per-slot caches), core (Faulted vs user intent `Running = Enabled && !Faulted`, batched config save, `ReflectionTypeLoadException` diagnostics, enum text+index persistence), reflection fail-loud/retry families, performance (Repaint gating on 7 render modules, single BuildingEntity scan per tick, 300-hit Search cap and more), and correctness fixes (Timer freeze across layer skip, `GravityArbiter`, alive gates, VisionMask unification, music auto-skip on failure). Language keys: 1126 (zh/en).
- **Volume in percent**: the music `volume` setting is now 0–100% (default 80%), matching the game-BGM volume; old fractional configs migrate ×100 via ConfigMigrations schema 2→3 + SoundPlayer's `IConfigMigration`. Language keys: 1127 per language.
- **Timer `exclude_natural`** (default on, key `timer_exclude_natural`): leaves the game's own natural speed-ups alone (UnconsciousFast 25x / DyingFast 3.5x are not overridden); waking up or any non-natural speed clears the override and Timer takes control again.
- **Fixes**: one-shot modules (Blink / Immortal / Baritone) self-disable safely (`SetEnabled(true)` sets `Enabled` before `OnEnable`, rolls back on exception); Skip-layer `CleanLeftovers` walks the captured item references; floating HUDs (Radar / Status HUD / Injection HUD) no longer get dragged through ClickGUI windows (`IsPointerOverWindow` / `PointerOverClickGui` gate); `Plugin` loads config only after `PatchAll` (fixes Baritone health check refusing to enable at startup); schema 3 migration only runs the legacy Ninja 1→2 bump when `fromSchema < 2`.
## 1.3.0 highlights

- **New categories**: Medical (7 modules moved/added) and Macro.
- **New modules**: Kill Sense, Creature Spawner, Save Editor, Life Editor, Ninja, Conjure, Anti-Disturb, Macro.
- **Unified picker panel** for every list (search, categories, draggable scrollbar, per-entry count, click-to-place).
- **Pathfinder** now refuses lava / hot blocks by default (toggle + cost multiplier), with `#` commands in the panel.
- **Music player**: wav / ogg / mp3 / **FLAC** (bundled decoder, verified against STREAMINFO MD5), lyrics from sidecar `.lrc`, JSON or **embedded ID3/FLAC tags**, optional spoken lyrics through the game's own talk channel, gapless-ish track switching (preload + streaming).
- **Save Editor**: six tabs (body / limbs / items / world / run settings / recipes), verified write-back with automatic `.bak` and rollback.
- **Status HUD**: 24 rows — brain integrity, consciousness, pain, health, bleeding, immunity, temperature, hunger, thirst, nausea, weight, happiness, energy, breathing, radiation, heart rate, blood pressure, blood oxygen, STR/RES/INT, time left, stamina, depth.
- Full bilingual UI (English / 简体中文) with JSON language tables.

## 1.3.1 (game update 2026-12-15)

- **Compatible with the Dec-15 game update**: full audit of every patch target against the new Assembly-CSharp (98 HarmonyPatch attributes → 65 unique targets, 0 missing, 0 signature breaks).
- **Skip-layer depth fixed**: the mod was landing one layer too deep (jump to 1 landed on 2). Layer numbers are 1-based (biomeDepth + 1) and RegenerateWorld adds +1 after the fade - the layer jump now compensates and also fixes the layer-10 edge (no longer triggers the ending). The Status HUD depth row is 1-based too.
- **Save Editor now understands multiple save slots**: a new first tab 'Saves' lists every *.sv slot (GUID file names) with layer, character, play time and timestamp; each slot gets its own .bak. Run settings went from 51 to 52 entries (Layer 5 major threat count) and the validator is now keyed by setting name instead of count.
- **Item table**: 302/302 items (new: flare, cooked animal flesh).

## Notes / known limits

- Pathfinder **only draws** a route; it does not walk for you.
- Save Editor only works from the **main menu** (the game deletes `save.sv` once a run starts).
- Ninja hides you from **cryo drones** too (their `Open` is swallowed; `drone` / `follow` default on, `safe` removed).
- Spikes / fans / turrets / falling traps / mines / bear traps / sound cannons / ceiling turrets can be neutralised; sawblades, barbed wire, ground glass, cacti, falling crates and radiation are pure physical contact and still hurt.
- Not done in audit round 2: structural de-duplication (HudFloatingWindow base, PinnedBodyModule/M36 merge, shared sight/health-bar/line helpers, GunScriptUpdateHub); FLAC seek still sequentially decodes the tail; explicit GUI `Config.Save` calls are not yet dirty+1s-throttled; ItemNames not moved into Snapshots.
- Single-player oriented; multiplayer is untested.

## Links

- Source & issues: https://github.com/Daoguan-king/Live-Client
- Full module table: `docs/MODULES.md` in the repository

---

## 中文简介

《Casualties Unknown》的 BepInEx 5 模组：**80 个模块 / 8 个分类**，Wurst 风格界面（`R-SHIFT` 开关），中英双语。

- 安装：先装 BepInEx 5，把 `Live.dll` 放进 `BepInEx/plugins/Live/`，进游戏按 `R-SHIFT`。
- 1.4.0 增补二：音量改 0–100%（默认 80%，旧小数配置自动 ×100 迁移）；时间控制器新增 `exclude_natural`（默认开，不压回昏迷/濒死的自然加速）；一次性模块自关修复（Blink/Immortal/Baritone）；跳层清旧物改用捕获的直接引用；HUD 悬浮窗与 ClickGUI 重叠时不再穿透拖动；插件改为 PatchAll 之后再读配置。
- 1.4.0 增补（第二版审计并入同版，未另开版本号）：音响新增「打开/关闭音乐窗口快捷键」`window_key`；宏删除可撤销；数据安全（存档原子替换 + 回读校验、宏配置原子写）、核心故障态与批量保存、反射失败重试、渲染/寻路性能与多项正确性修复；未做项见已知限制。
- 1.4.0 新增：时间控制器（时间流速 0.1–25x / 时间静止）、创世神（自由编辑地形）；音响支持随机播放、游戏 BGM 独立音量与进度条拖动；界面设置新增「模块调试」、版号小字、彩虹与节日彩蛋、首启开源提示；中文输入改用 IMGUI 原生文本框（ImeTextInput，测试窗已移除）；滑条/滚动条与拖动改为 Input 轮询；忍者现在也挡得住冷冻无人机；创世神可绘制液体。
- 1.3.0 新增：医疗分类（7 个）、宏（参数化自定义规则）、杀意感知、刷生物、存档修改器、人生修改器、忍者、无中生有、抗干扰；所有列表统一成可搜索面板；寻路默认不走岩浆；音响支持 FLAC 与内嵌歌词。
- 已知限制：寻路只画路线不代走；存档修改器只在主菜单可用；忍者现在也挡得住冷冻无人机（Open 被拦，drone/follow 默认开，safe 设置已移除）；电锯/铁丝网/地刺玻璃/仙人掌/落石/辐射仍会伤到你；联机未测试。
