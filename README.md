<div align="center">

[English](README.md) · [简体中文](README.zh-CN.md) · [Nexus Mods](https://www.nexusmods.com/scavprototype/mods/1153) · [Demo video](https://www.bilibili.com/video/BV1eSCRzzEoR/)

<img src="assets/readme/hero-en.svg" width="100%" alt="Live — Casualties Unknown mod menu: 80 cheats behind one in-game menu">

</div>

**Live** is a free, open-source **mod menu** for the single-player survival-horror game *Casualties Unknown* (Unity 2022.3, Mono, x64). It puts **80 cheats** behind one in-game menu — wall-hack **ESP**, an **aimbot** that only ever touches your own gun, a one-click **god-mode heal**, **infinite ammo**, **noclip**, **flight**, **teleport**, a **terrain editor**, even a **save editor** and a **music player**.

Press **R-SHIFT** mid-run, flip the switches, press it again (or **Esc**) and keep playing. No launcher, no second process, no save editing.

> Why "Live"? Because I just want the little dog to live. 🥲

<p align="center">
  <img src="docs/GUI.EN.png" width="100%" alt="The Live ClickGUI open over a Casualties Unknown run: category windows of module switches, a radar, a status HUD and the interface settings window">
</p>

<p align="center"><em>Real in-game capture — ClickGUI, radar, status HUD and settings, all in one screen. <a href="https://www.bilibili.com/video/BV1eSCRzzEoR/">Watch it in motion ▶</a></em></p>

| At a glance | |
| --- | --- |
| Game | Casualties Unknown (Unity 2022.3.62, Mono, x64) |
| Loader | BepInEx **5.4.x x64** (built against 5.4.23.5; BepInEx 6 is not supported) |
| Version | 1.4.2 — 80 modules in 8 categories |
| UI languages | 简体中文 / English, switchable in-game |
| License | MIT, free |

<p align="center"><img src="assets/readme/section-install-en.svg" width="100%" alt="01 — Get started"></p>

1. Install **BepInEx 5.4.x x64** into the game folder ([BepInEx 5 releases](https://github.com/BepInEx/BepInEx/releases)), then run the game once so `BepInEx\plugins` is created.
2. Drop `Live.dll` into:

   ```
   <Steam>\steamapps\common\Casualties Unknown\BepInEx\plugins\Live\Live.dll
   ```

3. Start the game and press **R-SHIFT**.

<details>
<summary>Check that it loaded (log lines)</summary>

Open `BepInEx\LogOutput.log` in the game folder. You should see:

```
[Live] 输入拦截补丁已挂载，覆盖 70 个方法
[Live] Live 1.4.2 已加载，模块 80 个
```

These two loader lines are hard-coded Chinese: the first says the input-blocking patches are mounted over N methods, the second says Live 1.4.2 loaded with 80 modules. If neither line appears, check that BepInEx is version 5 (not 6), that the game is the x64 build, and that the dll really sits in `plugins\Live\`.

</details>

<p align="center"><img src="assets/readme/section-inside-en.svg" width="100%" alt="02 — What is inside"></p>

Everything is a live toggle: no restart, no save file to edit. Module names below are the ones that exist in 1.4.2; the full table with per-module reasoning and known limits is in [docs/MODULES.md](docs/MODULES.md).

### Highlights

- **Aimbot & ESP** — every shot you fire bends toward the closest hostile inside your view cone (turret, guard and trap-gun fire is filtered out by call stack, so it never redirects anything but your own gun). ESP draws boxes and names for creatures, items, traps, containers and crystals, with health bars for hostiles.
- **God-mode heal & a body that listens** — one click heals every limb, bleeding, fracture, infection and radiation; no blackout, no ragdoll, no tinnitus. Pin temperature, stamina, mood or radiation to any value with a slider.
- **Infinite ammo & no durability loss** — magazines refill as you shoot, even an emptied one or none inserted; guns, armor and pack items stop wearing out.
- **Move like you mean it** — noclip, WASD flight, speed, jump, climb, cursor teleport (default **F**), air jump, anti-gravity, no fall damage, walk on fluids.
- **Time and terrain are yours** — **Time Controller** scales game speed 0.1–25× or freezes it (with a hotkey); **God Hand** paints or erases blocks and 7 liquids with circle/square brushes, line/rect fill, an eyedropper and 16-step undo/redo.
- **Life Editor & Save Editor** — a clickable body map: 15 hotspots coloured by condition, hover for skin/muscle integrity, click to jump to that limb; plus 21 torso fields, debuffs and skill XP. The Save Editor opens `save.sv` in seven tabs at the main menu, with a `.bak` backup and automatic rollback on mismatch.
- **Ninja & Kill Sense** — turrets and gun mines never raise the alarm, and mines, shock rings and bear traps let you walk away. Kill Sense draws the real reach of every trap — dropper lines, spike reach, turret lines that stop at the ground, blast circles and radiation isodose curves.
- **Everything else you'll want** — spawn 300+ items and any creature, search anything in Chinese *or* English with a watch list and off-screen arrows, local music with lyrics, macros, auto eat & drink, auto pickup, instant lockpick, skip layer, bargain, force save and more.

<details>
<summary><strong>Full module list — 80 modules in 8 categories</strong></summary>

### Combat (12)

- **Aimbot** — every shot you fire bends toward the closest hostile inside your view cone. Turret, guard and trap-gun fire is filtered out by call stack, so it never redirects anything but your own gun.
- **Infinite ammo** — magazines refill as you shoot, including a magazine you emptied; it also works with no magazine inserted at all.
- **Auto reload** — pulls matching ammo out of your pack and loads it for you (whole magazines or round by round for tube guns).
- **Auto rack** — pumps your shotgun or bolt gun after each shot so you never lose the rhythm.
- **Custom fire rate** — speeds up semi- and full-auto cycling, clamped so the bolt cannot lock open.
- **No jam / No recoil** — jams never happen, and recoil (optionally spread) is zeroed per shot.
- **Melee range / Melee speed** — longer swings and a shorter attack cooldown with fists and every melee weapon.
- **No durability loss** — guns stop wearing out per shot, armor stops taking damage, items in your pack stop decaying.
- **Auto break / Kill aura** — break the destructible props around you, or auto-attack the creature types you pick; both off by default, both use your own gun or melee.

### Player (15)

- **Temperature / Wetness / Stamina / Happiness** — pin each one to a value from a slider (temperature 32–41 °C).
- **No blackout / No ragdoll** — pain and shock can no longer knock you out or drop you into ragdoll; death still works normally.
- **No tinnitus** — the ringing and the muffled "deaf" filter after an explosion are gone.
- **Auto eat & drink** — eats or drinks when hunger or thirst drops, with per-item white/black lists.
- **Reach** — pick things up from farther away, optionally through walls.
- **Merchant favor / Clean / Fragile creatures / Injection HUD** — max trader reputation, never get dirty, drop a chosen creature to 1 HP, and read exactly how much of each drug went into you.
- **Ninja** — turrets and gun mines never raise the alarm, and mines, shock rings and bear traps let you walk away (the ceiling turret has no such branch, a known exception).
- **Conjure** — craft the recipe in your hand even with missing parts; empty slots stay empty and you get one product per craft.
- **Life editor** — a clickable body map with 15 hotspots, 21 torso fields, 9 per limb, debuffs and skill XP in one window, clamped to the game's own ranges, with one-click heal / full blood / clear debuffs / reset, and localised limb names (right upper arm, left foot…).

### Medical (7)

- **God mode (Immortal)** — a full-body heal in one click: every limb, bleeding, fractures, infection, radiation, internal injuries. It leaves hunger, thirst, temperature and weight alone unless you tick the box. It is a one-shot heal, not permanent invulnerability — bind it to a key.
- **Radiation** — pin radiation to a value in gy (0–30) instead of chasing it with pills.
- **Minigame helpers** — amputate, bone setting and shard removal finish instantly; bandaging keeps going only until the bleeding is covered.
- **Anti-disturb** — the mirrored screen and inverted controls from brain damage are stopped at the source (off by default).

### Movement (12)

- **Speed / Jump height / Climb speed** — multipliers on the real movement values, not teleporting.
- **Noclip** — walk through terrain and walls; switching it off puts you back on safe ground if you got stuck.
- **Flight** — WASD flight with separate horizontal and vertical speed, hover on release, and a fading trail.
- **Teleport** — jump to where your cursor points (default key F).
- **Air jump / Anti-gravity / No fall damage / No slipping / Jesus (walk on fluids) / Cargo walk** — the small quality-of-life ones.

### Render (13)

- **ESP** — boxes and names for items, creatures, traps, containers and crystals, with health bars for hostiles; carried items can be hidden.
- **Radar** and **Status HUD** — a draggable minimap-style radar, plus stamina, temperature, hunger, thirst, bleeding rate, radiation, intelligence and the current layer timer in one panel.
- **Eye / Night vision / Anti screen effects / FOV** — see past the line-of-sight mask, brighten the dark, kill the pain/blackout overlays, widen the camera.
- **Trajectory prediction** — the real bullet path for guns, a spread fan for shotguns, bouncing arcs for thrown items.
- **Freecam / Lock highlight / Explosive timers** — a camera you can fly around, glowing lockpick and keypad targets, and fuses counted down on screen.
- **KillSense** — the real attack range of each trap: dropper lines (40 m), spike reach (6 m), turret and gun-mine lines (200 m) that stop at blocks and the ground, the 12 m mine blast circle, radiation isodose curves, and a sonic cannon's line of sight instead of a fan (off by default).

### World (13)

- **Instant lockpick / Auto pickup / Super miner / Detonate / Force save / Bargain / Big cleanup / Skip layer** — open any lock instantly, hoover up loot, mine faster, blow what you place, save from anywhere, haggle to max, clean the map by item id, and drop straight to a chosen layer.
- **Save editor** — main menu only: read and write `save.sv` tab by tab (body 36 / skills 15 / limbs / items / world 14 / run settings / recipes), with a `.bak` backup before writing and an automatic rollback if the read-back does not match.
- **No place limit** — scrap, scaffolding and climbing rope go where you point instead of a fixed 5 units away.
- **Time controller / God hand** — `Timer` sets the game speed 0.1–25× (plus a freeze toggle and hotkey); `Terraform` paints or erases blocks and 7 liquids with 1–16 circle/square brushes, line/rect fill, an eyedropper and 16-step undo/redo (current layer only, not saved).

### Misc (7)

- **Spawn item** — 300+ items by wiki category, spawned with full condition and ammo.
- **Creature spawner** — search any creature prefab by name and spawn it at your cursor; the same picker now drives item spawning too.
- **Search** — highlight anything by name in Chinese *or* English, with a watch list and off-screen arrows.
- **Xray**, **Ignore intelligence**, **Music player** (local wav/ogg/mp3/flac with lyrics), **Language switch** (switches the *game* language, reloads the scene).

### Macro (1)

- **Macros** — build your own rules from a trigger and an action (15 triggers, 10 actions, plus cooldown, dose and body part), saved to `custom.json` and applied immediately, with a "test now" button.

</details>

<p align="center"><img src="assets/readme/section-controls-en.svg" width="100%" alt="03 — Controls"></p>

| Input | What it does |
| --- | --- |
| **R-SHIFT** | open / close the menu |
| Left-click a module row | toggle that module (the green/red square shows its state) |
| Click the arrow on the right of a row, or right-click the row | expand that module's settings |
| Click any keybind row, then press a key | rebind it; press **Esc** while capturing to clear the bind |
| Click the bar at the bottom left (`Open key [R-SHIFT] · click to rebind`) | rebind the menu key itself |
| **Esc** | close the menu (while nothing is being captured or edited) |
| Hover a module row | a tooltip explains what that module actually does |
| `Interface` window | scale, opacity, accent colour, invert scroll wheel, hide HUD outside the game, **language (中文 / English)**, reset window positions, collapse/expand all |
| Drag a title bar / drag a HUD panel | move windows; radar and status HUD can be positioned with the menu open |

Notes:

- **Esc** does double duty: while capturing a key or editing text it cancels that action, otherwise it closes the menu. Your open key (R-SHIFT by default) still works as before.
- While the menu is open, game input is blocked, so you cannot walk or shoot through it.
- Window hotkeys: the **Music window**, **Life Editor** and **God Hand (Terrain editor)** can each be bound to their own key in their module's settings (unbound by default).
- Everything you change is written to `BepInEx\config\com.live.casualties.cfg`: a `LiveGUI` section for appearance and window positions, one section per module for its switches and keybinds.
- Deleting that file (with the game closed) resets the whole mod to defaults.

## FAQ

**Can I get banned for this?**
*Casualties Unknown* is a single-player game with no online service behind it. Live runs entirely inside your local copy: it hooks the game's own assembly and draws with IMGUI, and it contacts no server. Do not use it in any multiplayer or co-op session should the game ever get one.

**Is it single-player only?**
Yes. That is the only supported use, and the only one the module set targets.

**Will it corrupt my save?**
Modules change live values in memory and put them back when you switch them off; they do not rewrite the save. The one feature that touches saving (**Force save**) calls the game's own save routine. Still, back up `save.sv` before your first session — cheap insurance with any mod.

**How do I get back to default settings?**
Close the game, delete `BepInEx\config\com.live.casualties.cfg`, and start again. Per module you can also just switch it off, which restores the values it changed.

**Where is the log?**
`BepInEx\LogOutput.log` in the game folder. Error lines from the mod start with `[Live]`.

**Is the menu in English?**
Yes. The UI ships with **Chinese and English**; the first launch picks your system language, and you can switch at any time in `Interface → Language` (or `LiveGUI/Language` in the config, `0` = Chinese, `1` = English). The switch applies immediately to the Live UI. To change the language of the game itself, use the **Language switch** module (it reloads the scene).

<details>
<summary><strong>Build from source</strong></summary>

Requirements: .NET SDK 8 or newer (it compiles the `net48` target) and a game install with BepInEx already in place.

```bat
build.cmd
rem same as
dotnet build -c Release

rem if the game is not at the default path:
dotnet build -c Release -p:GameFolder="D:\Steam\steamapps\common\Casualties Unknown"
```

`Live.csproj` reads the game's managed assemblies through `GameFolder` (default `D:\SteamLibrary\steamapps\common\Casualties Unknown`); override it with `-p:GameFolder=...`.

`deploy.cmd` builds and copies the result to `BepInEx\plugins\Live\` (it is `dotnet build -p:Deploy=true`). Close the game first — the dll is file-locked while it runs.

</details>

## Docs

| File | Contents |
| --- | --- |
| [CHANGELOG.md](CHANGELOG.md) | what changed in each version |
| [docs/MODULES.md](docs/MODULES.md) | all 80 modules, what each one patches, and the known limits |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | structure overview |
| [docs/GUI-API.md](docs/GUI-API.md) | the module ↔ GUI contract (setting types, routing, draw primitives) |
| [docs/AIM.md](docs/AIM.md) | aimbot evidence chain (FireInfo / TurretScript::Shoot / targetLookPos) |
| [docs/MISC.md](docs/MISC.md) | spawn, search, sound, language switch, intelligence notes |
| [docs/FEATURES.md](docs/FEATURES.md) | feasibility verdicts per candidate feature |
| [docs/EVIDENCE-EXTRA.md](docs/EVIDENCE-EXTRA.md) | additional assembly-level evidence |

## Notes on the game

- Built and tested against **Casualties Unknown** on Unity 2022.3.62 with **BepInEx 5.4.23.5 x64**. Other builds may shift method signatures; the mod logs and disables the affected patch instead of crashing.
- Single-player and local saves only — **multiplayer is untested**.

## Disclaimer

Single-player only. Live is an unofficial community mod for *Casualties Unknown*; it is not affiliated with or endorsed by the game's developer. It modifies your local game process only — use it at your own risk, and keep a backup of your save.

## License

MIT — see [LICENSE](LICENSE).

---

[![](https://img.shields.io/badge/powered_by-dsh-4D6BFE?style=flat-square&logo=deepseek&logoColor=white)](https://github.com/deepseek-ai/deepseek-harness)
