# Live — Casualties Unknown mod menu (v1.5.0)

> A BepInEx 5 plugin for **Casualties Unknown**: 87 modules in 9 categories, a Wurst-style ClickGUI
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
| Combat | 12 | Aim Assist (real muzzle, wall/limb filtering, aim offset), Auto Fire-ish helpers, No Recoil, No Jam, Infinite Ammo, Melee Range/Speed, Kill Aura, Auto Break, Finger Blast (hotkey, blast radius 1–40, explodes at the cursor) |
| Player | 17 | Panacea (heals 21 body fields, optional limb reattach), Bandage/Bone/Amputate/Shard Master, Keep Temperature/Mood, Auto Eat & Drink, No Ragdoll, Reach, Shake Off Water, Ninja, Conjure, Life Editor (per-row value locks, Unchipped row, body silhouette), Character Swap (Experiment / Milky / Dune, applies on the next layer), Water Breathing |
| Medical | 8 | Panacea, Bandage Master, Amputate Master, Bone Master, Shard Master, Radiation Shield, Anti-Disturb, Drug Effects (timed-effect window + always-on-top HUD, custom timers, drugs and liquids) |
| Movement | 12 | Flight, No Clip, Speed, Jump Height, Air Jump, Anti Gravity, Blink, Jesus, No Fall Damage, No Slippery, Cargo Walk, Climb Speed |
| Render | 13 | ESP (items/creatures/traps/containers/crystals + trap cooldown), Radar, Trajectories, Kill Sense (trap reach visualisation), All-Seeing Eye (Show health panel), Night Vision, Freecam, Status HUD (24 rows), Injection Dose HUD, Lock Highlight, Field of View, Explosive Timer, Anti Effects (mindwipe grayscale/vignette, brain flash) |
| World | 15 | Pathfinder (Baritone-style A* with a quick-nav panel and `#` commands), Big Cleanup, Item/Creature Spawner panel, Save Editor (main menu only), Skip Layer, Force Save, One-Key Detonate, Instant Lockpick, Auto Pickup, Master Bargainer, Super Miner, Ignore Placement Range, Repair Durability (one-shot, replaces the old No Durability Loss), World Seed (seed prompt before each layer) |
| Misc | 7 | Search, X-Ray, Ignore Intelligence, Language Switch, Item Spawner, Creature Spawner, Sound Player (local music with lyrics) |
| Fun | 2 | Plushie Rub (squeezes a plushie in your inventory every 0.5–30 s, default 2 s), Mushroom (psychedelic screen effect: radial warp + chromatic aberration) |
| Macro | 1 | No-code macros: trigger + action + parameters, saved to `custom.json` |

## 1.5.0 highlights

- **New Fun category**: **Plushie Rub** squeezes a plushie in your inventory every N seconds (0.5–30 s, default 2 s); **Mushroom** lays a psychedelic screen effect — radial warp and chromatic aberration, intensity and speed sliders; switching it off restores the screen instantly.
- **Finger Blast** (Combat): default hotkey G, range 1–40 (default 12); explodes at the cursor's world position.
- **Character Swap** (Player): pick Experiment / Milky / Dune; takes effect when the next layer generates and keeps items, injuries and skills (bottom-right notice `将在下一层启用：<角色>` / `Will apply on the next layer: <name>`).
- **Water Breathing** (Player): underwater you no longer use up oxygen — no scuba gear needed.
- **Drug Effects** (Medical): a window plus an always-on-top HUD lists active timed effects (id, remaining time, bar) with -10/+10/+60 s, set value, freeze/release, stop one/all; custom timed effects; add opioids +40 / sleeping pills +300 / antidepressants +100; use any drug or liquid by drink/inject/topical at a chosen limb; the HUD is draggable while the menu is open.
- **World Seed** (World): before each layer generates, a prompt shows the random seed fully selected; confirm (a 5 s countdown auto-confirms while unmodified), typing stops the countdown, and **Random seed** rolls a new one; the chosen seed is applied before generation.
- **Repair Durability** (World): the old combat No Durability Loss is now a one-shot tool — repairs every carried item (containers included) to 100% and switches itself off; there is no permanent no-wear mode.
- **Life Editor** (Player): per-row value lock (a lock button on each row keeps pinning the value after the window is closed; toolbar **Unlock all**; disabling the module unlocks), a new **Unchipped** torso row, and the body map is now drawn with a body silhouette texture.
- **All-Seeing Eye** (Render): new **Show health panel** setting (default on) — shows the game's health info/UI in unchipped mode.
- **Anti Screen Effects** (Render): two new options — mindwipe grayscale/vignette and brain flash, both default off; fixed a restore leak so switching effects off fully restores the screen.
- **Interface**: new **Performance Monitor** button opens a standalone HUD-style panel (FPS 1 s average, average frame time, 1 % low, worst frame, time scale, GC/min + Gen0–2, managed memory; 0.25 s refresh) that never blocks game input; draggable and closable while the menu is open, position saved.
- **Drug Effects UI**: the window layout gives more room to the liquid list (effect list max 3 rows); the HUD is draggable while the menu is open.
- **Fixes**: the Life Editor and Drug Effects windows no longer pop up on game startup or when switching UI language (they still auto-open when the module is manually enabled in-game).

## 1.4.2 highlights

- **Force Save**: new **Save slot** dropdown. Keep the default "New save slot", or pick an existing slot — saving then overwrites that slot in place (the old contents are kept as a `.bak` backup, and no duplicate save appears in the main menu).
- **Life Editor**: new **Both eyes gone** toggle — writing it also sets **One eye gone** (the game clears both-eyes-gone unless the first eye is gone too); the old "Eye gone" label is now "One eye gone".

## 1.4.1 highlights

- **Life Editor**: a clickable body map with 15 hotspots (head, chest, abdomen, upper arms, forearms, hands, thighs, shins, feet) coloured by condition — green normal / amber injured / red severe. Hover or select a hotspot to see the part name plus skin% / muscle%; click it to select the part, expand its limb group and scroll straight to it. Limb names are now localised with left/right (right upper arm, left shin, …), and a new **Life Editor window hotkey** (unbound by default) opens the window.
- **God Hand (Terraform)**: block, group and liquid names now follow the UI language immediately — no need to wait for the game language or a scene reload. New **Terraform window hotkey** (unbound by default).
- **Kill Sense**: red trace lines are now cut off where a block gets in the way (Ground layer), matching how blocks stop turrets and disable traps in the game — the old line ran straight through every wall. Wall- and ceiling-mounted traps (stalactites, spikes, ceiling turrets, gun mines, …) are no longer clipped to zero by their own mounting surface.

## 1.4.0 highlights

- **Time Controller**: set the game's speed from 0.1× to 25×, or freeze time with a hotkey; the game's own unconscious / dying speed-ups are left alone by default.
- **God Hand**: paint or erase terrain freely — blocks and 7 liquids, round or square brushes, line and rectangle fill, an eyedropper, and 16-step undo/redo. Current layer only, never saved.
- **Music**: shuffle, a draggable progress bar that seeks, a separate game-BGM volume, a hotkey to open/close the music window, and volume in percent (0–100%, default 80%).
- **Interface**: sliders, scrollbars and windows now drag smoothly, and scrollbars are wider; Chinese input works again; a Module Debug window; a first-run notice; search shows at most the latest 300 hits; deleted macro rules can be undone; the macro window is smoother.
- **Ninja**: cryo drones can no longer see or hit you.
- **Seasonal look**: automatic Christmas / New Year / Halloween colours and decorations.
- **Fixes and stability**: one-shot tools (teleport, panacea) switch off after use; layer jump is blocked in the tutorial sandbox (it used to scramble the map) and in one-layer worlds; floating HUDs are no longer dragged through a menu window covering them; clearing old items after a layer jump is more reliable; infinite ammo no longer leaves phantom rounds; safer saves (temp file, read-back check, rollback); one faulty feature no longer takes the rest of the session down with it; general performance and startup improvements.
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

《Casualties Unknown》的 BepInEx 5 模组：**87 个模块 / 9 个分类**（战斗 12 / 玩家 17 / 医疗 8 / 移动 12 / 视觉 13 / 世界 15 / 杂项 7 / 好玩 2 / 宏 1），Wurst 风格界面（`R-SHIFT` 开关），中英双语。

- 安装：先装 BepInEx 5，把 `Live.dll` 放进 `BepInEx/plugins/Live/`，进游戏按 `R-SHIFT`。
- 1.5.0：新增「好玩」分类（揉搓玩偶、蘑菇），以及指爆、切换角色、水下呼吸、药物效果、世界种子与性能监视；「不掉耐久」改为世界分类的一次性「耐久修补」；人生修改器每一行可锁定、新增「未植入芯片」行并改用人体剪影贴图；全知之眼新增「显示医疗面板」；反屏幕特效新增精神抹除 黑白/暗角与脑闪屏并修复还原残留；修复启动或切换界面语言时人生修改器与药物效果窗口自动弹出。
- 1.4.2：强制保存新增「存档档位」下拉（默认新建槽，也可选已有槽覆盖，旧内容留 `.bak`）；人生修改器补上「双眼失明」（自动联动「单眼失明」）。
- 1.4.1：人生修改器新增可点击人体图（15 个部位热点按伤情着色，悬停/选中显示部位名与皮肤/肌肉完整度，点击跳到对应肢体）、带左右的本地化肢体名、窗口快捷键（默认无）；创世神的方块名/分组名/液体名随界面语言即时切换，并新增窗口快捷键（默认无）；杀意感知红线在遮挡方块处截断（与游戏里方块挡炮一致），贴墙/贴顶安装的陷阱不再被自身安装面误截。
- 1.4.0：时间控制器（时间流速 0.1–25× / 时间静止）、创世神（自由绘制方块与 7 种液体，可撤销）、音响随机播放/拖动进度条/独立 BGM 音量/音乐窗口快捷键/音量百分数；界面滑条与滚动条更好拖、中文输入可用、模块调试窗口、首启提示、搜索上限 300、删宏规则可撤销；忍者挡得住冷冻无人机；节日外观；以及一批稳定性与性能修复（沙盒禁止跳层、存档写入更安全、悬浮窗不再点穿等）。
- 1.3.0 新增：医疗分类（7 个）、宏（参数化自定义规则）、杀意感知、刷生物、存档修改器、人生修改器、忍者、无中生有、抗干扰；所有列表统一成可搜索面板；寻路默认不走岩浆；音响支持 FLAC 与内嵌歌词。
- 已知限制：寻路只画路线不代走；存档修改器只在主菜单可用；忍者现在也挡得住冷冻无人机（Open 被拦，drone/follow 默认开，safe 设置已移除）；电锯/铁丝网/地刺玻璃/仙人掌/落石/辐射仍会伤到你；联机未测试。
